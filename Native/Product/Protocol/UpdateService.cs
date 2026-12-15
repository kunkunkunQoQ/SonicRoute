using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.Core;

namespace SonicRoute.Updates
{
    internal enum UpdateState { Idle, Checking, Latest, Available, MissingPackage, Downloading, Ready, Preparing, Failed, Cancelled, Verifying }

    // One application-owned operation. UI windows only observe events; closing one never leaks a subscription.
    // No recurring timer, watcher, scan or resident HTTP connection while idle.
    internal sealed partial class UpdateService : IDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationToken _stopping;
        private CancellationTokenSource? _download;
        private CancellationTokenSource? _automatic;
        private int _disposed;
        private DateTime _lastManual = DateTime.MinValue;
        private string? _payload;
        private int _operation;
        private readonly Func<HttpMessageHandler>? _handlerFactory;
        private readonly string _version;
        private readonly string _edition;
        private readonly Func<Action, CancellationToken, Task> _onOwner;
        private readonly Action<string>? _validateTarget;

        internal UpdateService(string version, string edition, Func<Action, CancellationToken, Task> onOwner,
            Action<string>? validateTarget = null, Func<HttpMessageHandler>? handlerFactory = null)
        {
            _version = version;
            _stopping = _lifetime.Token;
            _edition = edition;
            _onOwner = onOwner;
            _validateTarget = validateTarget;
            _handlerFactory = handlerFactory;
        }
        internal event Action<string?>? Changed;
        internal UpdateState State { get; private set; }
        internal UpdateRelease? Release { get; private set; }
        internal long Bytes { get; private set; }
        internal double BytesPerSecond { get; private set; }
        internal string Error { get; private set; } = "";
        internal string ErrorHint => Error.StartsWith("UnauthorizedAccessException", StringComparison.Ordinal) ? "Upd.Permission"
            : Error.StartsWith("InvalidDataException", StringComparison.Ordinal) ? "Upd.IntegrityFailed"
            : Error.StartsWith("HttpRequestException", StringComparison.Ordinal) ? "Upd.NetworkFailed" : "Upd.RetryHint";
        internal string LastOutcome { get; private set; } = "";
        internal bool NotificationsDismissed { get; private set; }
        internal bool IsPackaged => AppRuntimeIdentity.Current.IsPackaged;
        internal bool Busy => Volatile.Read(ref _operation) != 0;
        internal bool ShouldNotify
        {
            get
            {
                if (Release == null || NotificationsDismissed) return false;
                var version = UpdateProtocol.ParseReleaseVersion(Release.Tag);
                return version > UpdateProtocol.ParseVersion(_version) &&
                    version != UpdateProtocol.ParseReleaseVersion(ConfigService.Load().IgnoredUpdateVersion ?? "");
            }
        }

        internal async Task StartAsync(Task warmup)
        {
            if (IsPackaged || _stopping.IsCancellationRequested) return;
            // The update-start handshake reads its outcome after the worker finishes.
            if (UpdateBootstrap.Pending == null) ReadOutcome();
            // Not due: do not allocate cancellation or delay work just to return after warmup.
            if (!AutomaticCheckDue()) return;
            using var automatic = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            _automatic = automatic;
            try
            {
                await warmup.ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(15), automatic.Token).ConfigureAwait(false);
                if (!AutomaticCheckDue()) return;
                await CheckAsync(false, automatic.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { /* Startup checks must never escape into the audio application's startup. */ }
            finally { _automatic = null; }
        }

        internal static bool AutomaticDue(DateTime last, DateTime now) => last > now || now - last >= TimeSpan.FromHours(24);

        private static bool AutomaticCheckDue()
        {
            var config = ConfigService.Load();
            return config.AutoCheckUpdates && AutomaticDue(config.LastUpdateCheckUtc, DateTime.UtcNow);
        }

        internal async Task CheckAsync(bool manual, CancellationToken automaticToken = default)
        {
            if (IsPackaged || Busy || _stopping.IsCancellationRequested) return;
            if (manual && DateTime.UtcNow - _lastManual < TimeSpan.FromSeconds(15)) return;
            if (Interlocked.CompareExchange(ref _operation, 1, 0) != 0) return;
            if (manual) { _lastManual = DateTime.UtcNow; NotificationsDismissed = false; }
            string? notes = null;
            try
            {
                _stopping.ThrowIfCancellationRequested();
                State = UpdateState.Checking; Error = ""; Notify();
                await RecordCheckAsync(manual).ConfigureAwait(false);
                using var transport = new UpdateTransport(_handlerFactory?.Invoke());
                var release = await transport.CheckAsync(_edition, UpdateBootstrap.Architecture,
                    _version, manual ? _stopping : automaticToken).ConfigureAwait(false);
                bool newer = UpdateProtocol.ParseReleaseVersion(release.Tag) > UpdateProtocol.ParseVersion(_version);
                notes = newer ? release.Notes : "";
                // Application state retains only install metadata. Notes belong to the open UI;
                // its existing WindowUiLifetime/ReleaseDeferredPages release all owning references.
                Release = new UpdateRelease { Tag = release.Tag, Url = release.Url, Package = release.Package, Asset = release.Asset };
                _payload = null;
                State = !newer ? UpdateState.Latest
                    : Release.Package == null ? UpdateState.MissingPackage : UpdateState.Available;
                if (State == UpdateState.Available && Release.Package != null)
                {
                    string path = Path.Combine(AppDataRoot.DirectoryPath, "Updates", "downloads", Release.Package.Sha256.ToLowerInvariant() + ".package");
                    if (File.Exists(path))
                    {
                        try { UpdateProtocol.RejectReparsePoints(path); UpdateProtocol.Verify(path, Release.Package.Sha256, Release.Package.Size); _payload = path; State = UpdateState.Ready; }
                        catch { /* Invalid caches are re-downloaded on demand. */ }
                    }
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested || !manual && automaticToken.IsCancellationRequested) { State = UpdateState.Idle; }
            catch (Exception e) { State = UpdateState.Failed; Error = e.GetType().Name + ": " + e.Message; }
            finally { Volatile.Write(ref _operation, 0); Notify(notes); }
        }

        internal void Dismiss(bool ignoreVersion)
        {
            NotificationsDismissed = true;
            if (ignoreVersion && Release != null)
            {
                var config = ConfigService.Load(); config.IgnoredUpdateVersion = Release.Tag; ConfigService.Save(config);
            }
            Notify();
        }

        private Task RecordCheckAsync(bool manual)
        {
            void Record()
            {
                _stopping.ThrowIfCancellationRequested();
                var config = ConfigService.Load();
                config.LastUpdateCheckUtc = DateTime.UtcNow;
                if (manual) config.IgnoredUpdateVersion = "";
                ConfigService.QueueSave(config);
            }
            return _onOwner(Record, _stopping);
        }

        internal async Task DownloadAsync()
        {
            var release = Release;
            if (IsPackaged || Busy || release?.Package == null || _stopping.IsCancellationRequested) return;
            if (Interlocked.CompareExchange(ref _operation, 1, 0) != 0) return;
            try
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
                _download = cancel;
                cancel.Token.ThrowIfCancellationRequested();
                State = UpdateState.Downloading; Bytes = 0; Error = ""; Notify();
                string cache = Path.Combine(AppDataRoot.DirectoryPath, "Updates", "downloads");
                UpdateProtocol.RejectReparsePoints(cache);
                Directory.CreateDirectory(cache);
                // Content-addressed, one stable filename per verified official package. No remote path names used.
                string path = Path.Combine(cache, release.Package.Sha256.ToLowerInvariant() + ".package");
                await Task.Run(() => Cleanup(cache, path), cancel.Token).ConfigureAwait(false);
                using var transport = new UpdateTransport(_handlerFactory?.Invoke());
                await transport.DownloadAsync(release, path, (bytes, speed) =>
                    { State = UpdateState.Downloading; Bytes = bytes; BytesPerSecond = speed; Notify(); }, cancel.Token,
                    () => { State = UpdateState.Verifying; Notify(); }).ConfigureAwait(false);
                _payload = path; State = UpdateState.Ready;
            }
            catch (Exception e)
            {
                State = _stopping.IsCancellationRequested || _download?.IsCancellationRequested == true
                    ? UpdateState.Cancelled : UpdateState.Failed;
                Error = e.GetType().Name + ": " + e.Message;
            }
            finally { _download = null; Volatile.Write(ref _operation, 0); Notify(); }
        }

        internal void CancelDownload() { try { _download?.Cancel(); } catch (ObjectDisposedException) { } }

        internal void AutomaticSettingChanged(bool enabled)
        { if (!enabled) { try { _automatic?.Cancel(); } catch (ObjectDisposedException) { } } }

        // Start and positively acknowledge the local helper before asking the main application to exit.
        internal async Task<bool> InstallAsync()
        {
            if (IsPackaged || Busy || State != UpdateState.Ready || Release == null || _payload == null || _stopping.IsCancellationRequested) return false;
            if (Interlocked.CompareExchange(ref _operation, 1, 0) != 0) return false;
            try
            {
                _stopping.ThrowIfCancellationRequested();
                State = UpdateState.Preparing; Error = ""; Notify();
                _validateTarget?.Invoke(UpdateBootstrap.ExecutablePath);
                return await PrepareAndStartAsync(Release, _payload, AppDataRoot.DirectoryPath, _stopping).ConfigureAwait(false);
            }
            catch (Exception e) { State = UpdateState.Failed; Error = e.GetType().Name + ": " + e.Message; return false; }
            finally { Volatile.Write(ref _operation, 0); Notify(); }
        }

        internal static async Task<bool> PrepareAndStartAsync(UpdateRelease release, string payload, string dataDirectory, CancellationToken cancellation)
        {
            var plan = await Task.Run(() => UpdateInstaller.Prepare(release, payload, UpdateBootstrap.ExecutablePath, dataDirectory), cancellation).ConfigureAwait(false);
            Process? process = null;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, plan.EventName("ready"));
                process = UpdateBootstrap.Start(plan.Runner, "--update-worker " + UpdateBootstrap.Quote(plan.PlanPath), plan.DataDirectory);
                if (!await Task.Run(() => ready.WaitOne(10000)).ConfigureAwait(false)) throw new IOException("Update helper did not become ready.");
                return true;
            }
            catch
            {
                // Never delete a helper's files while it might still complete the handshake.
                try { if (process == null || process.HasExited) ReclaimPrepared(plan.PlanPath, allowLiveParent: true); } catch { }
                throw;
            }
            finally { process?.Dispose(); }
        }

        internal void ReadOutcome()
        {
            try
            {
                string path = Path.Combine(AppDataRoot.DirectoryPath, "Updates", "last-result.json");
                if (!File.Exists(path) || new FileInfo(path).Length > 16384) return;
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.GetProperty("TargetExe").GetString()!.Equals(UpdateBootstrap.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return;
                string status = doc.RootElement.GetProperty("Status").GetString() ?? "";
                LastOutcome = status == "committed" ? "Upd.InstallSucceeded" : status == "rolledBack" ? "Upd.RolledBack" : status == "aborted" ? "Upd.Failed" : "Upd.RecoveryPending";
                Notify();
            }
            catch { }
        }

        private static void ReclaimPrepared(string path, bool allowLiveParent)
        {
            using var gate = new Mutex(false, UpdateInstaller.GateName(AppRuntimeIdentity.Current.CommandEdition));
            if (!UpdateBootstrap.TryAcquire(gate, 0)) return;
            try
            {
                var plan = UpdateInstaller.ReadPlan(path);
                UpdateInstaller.ValidatePlan(plan, plan.Package.Edition, UpdateBootstrap.Architecture);
                if (plan.Status != "prepared" || !string.Equals(path, plan.PlanPath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(plan.DataDirectory, AppDataRoot.DirectoryPath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(plan.TargetExe, UpdateBootstrap.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                    || UpdateInstaller.FindMarker(plan.TargetExe, plan.DataDirectory) != null) return;
                if (!allowLiveParent)
                {
                    try
                    {
                        using var parent = Process.GetProcessById(plan.ParentId);
                        if (!parent.HasExited && parent.StartTime.ToUniversalTime().Ticks == plan.ParentStartTicks) return;
                    }
                    catch (ArgumentException) { }
                }
                plan.Status = "aborted";
                UpdateInstaller.WritePlan(plan);
                UpdateInstaller.SafeDeleteTree(plan.WorkDirectory);
                UpdateInstaller.SafeDeleteTree(plan.CacheDirectory);
            }
            finally { gate.ReleaseMutex(); }
        }

        private static void Cleanup(string downloads, string keep)
        {
            // Only on a user-requested download; bounded to this updater-owned directory, never user data.
            foreach (var file in new DirectoryInfo(downloads).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(2).Take(128))
            {
                if (file.FullName == keep || DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromDays(7)) continue;
                try { UpdateProtocol.RejectReparsePoints(file.FullName); file.Delete(); } catch { }
            }
            string transactions = Path.Combine(Path.GetDirectoryName(downloads)!, "transactions");
            if (!Directory.Exists(transactions)) return;
            foreach (string directory in Directory.GetDirectories(transactions).Take(64))
            {
                try
                {
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) < TimeSpan.FromDays(7)) continue;
                    string path = Path.Combine(directory, "plan.json");
                    var plan = UpdateInstaller.ReadPlan(path);
                    UpdateInstaller.ValidatePlan(plan, plan.Package.Edition, plan.Package.Architecture);
                    if (plan.Status == "prepared")
                    {
                        ReclaimPrepared(path, allowLiveParent: false);
                        continue;
                    }
                    if (UpdateInstaller.FindMarker(plan.TargetExe, plan.DataDirectory) != null) continue;
                    if (plan.Status == "committed" || plan.Status == "rolledBack" || plan.Status == "aborted")
                    {
                        UpdateInstaller.SafeDeleteTree(plan.WorkDirectory);
                        UpdateInstaller.SafeDeleteTree(directory);
                    }
                }
                catch { }
            }
        }

        private void Notify(string? notes = null) { if (!_stopping.IsCancellationRequested) Changed?.Invoke(notes); }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _lifetime.Cancel(); }
            finally { Changed = null; _lifetime.Dispose(); }
        }
    }
}

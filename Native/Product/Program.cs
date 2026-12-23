using System.Runtime.InteropServices;
using System.Text.Json;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Monitoring;

namespace SonicRoute.Native.Product;

internal static partial class Program
{
    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32.dll")] private static partial void CoUninitialize();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--version"])
        {
            CommandOutput.Write(BuildIdentity.ProductVersion);
            return 0;
        }
        if (args.Length > 0 && args[0].Equals("--sr", StringComparison.OrdinalIgnoreCase))
        {
            return NativeCliClient.RunShortCommand(args[1..]);
        }
        CandidateEnvironment? environment = null;
        try
        {
            environment = CandidateEnvironment.Open();
            ExceptionDiagnostics.InstallProcessHandlers();
            AudioDiagnosticHook.Attach(static (category, error) => ExceptionDiagnostics.RecordRateLimited(category, error));
            ForegroundChangeSource.DiagnosticSink = static (category, error) => ExceptionDiagnostics.RecordRateLimited(category, error);
            ProcessTraceSubscription.DiagnosticSink = static (category, error) => ExceptionDiagnostics.RecordRateLimited(category, error);
            AudioProcessTree.ProtectedProcessDetected = static (pid, err) =>
                AudioDiagnostics.ReportProcessFlag(pid, AudioDiagnosticFlags.ProtectedProcessFallback, err);
            int hr = CoInitializeEx(0, 2);
            Marshal.ThrowExceptionForHR(hr);
            try { return Start(environment, args); }
            finally { CoUninitialize(); }
        }
        catch (Exception error)
        {
            if (environment != null) ExceptionDiagnostics.Record("NativeHost.Main", error);
            CommandOutput.Write(error.Message);
            return 8;
        }
    }

    private static int Start(CandidateEnvironment env, string[] args)
    {
        if (args.Length > 0 && args[0] == "--control")
            return NativeCliClient.RunControlCommand(env, args[1..]);
#if SONICROUTE_PLUGINS
        bool safeMode = args.Contains("--safe-mode", StringComparer.OrdinalIgnoreCase);
#endif
        bool handoff = RestartCoordinator.IsHandoff(args);
        if (!ProductProtocol.BeforeStartup(env, ref args)) return 0;
        (string Id, bool AllowScripts)? restore = null;
        bool reset = handoff && args is ["--reset-configuration"];
        if (reset) args = ["--main"];
        if (handoff && args is ["--restore-configuration", var id, var scripts])
        {
            if (!Guid.TryParseExact(id, "N", out _) || scripts is not ("allow-scripts" or "disable-scripts")) return 2;
            restore = (id, scripts == "allow-scripts");
            args = ["--main"];
        }
        var mode = ProductProtocol.ParseRule(args, out var selector);
        if (mode == RuleMode.Help)
        {
            SetEarlyLanguage();
            CommandOutput.Write(L10n.T("Auto.CliHelp"));
            return 0;
        }
        if (mode == RuleMode.Invalid) return WriteRule(RuleCommandLine.EncodeResult(new() { ExitCode = 2, Code = "invalid_arguments" }));

        using var instance = new ProductInstance(env);
        if (!instance.IsPrimary)
        {
            if (mode == RuleMode.Run) return WriteRule(instance.SendRuleAsync(selector).GetAwaiter().GetResult());
#if SONICROUTE_PLUGINS
            if (safeMode)
            {
                SetEarlyLanguage();
                string message = L10n.T("Plugin.SafeRestart");
                if (env.IsIsolated) CommandOutput.Write(message);
                else NativeDialogs.ShowWarning(0, BuildIdentity.DisplayName, message);
                return 6;
            }
#endif
            // WPF and Native publish the same activation HWND after acquiring their mutex.
            for (int attempt = 0; attempt < 50; attempt++)
            {
                if (NativeApplicationWindow.ActivateExisting(env.ActivationTitle, env.ActivationMessage)) return 0;
                Thread.Sleep(100);
            }
            return 6;
        }

        string? importMessage = null;
        if (reset || restore != null || ConfigurationFiles.RecoveryPending)
        {
            using var lease = ConfigurationTransfer.ProfileLease.TryAcquire();
            if (lease == null)
            {
                if (ConfigurationFiles.RecoveryPending)
                {
                    SetEarlyLanguage();
                    NativeDialogs.ShowError(0, BuildIdentity.DisplayName, L10n.T("Exp.ImportProfileBusy"));
                    return 8;
                }
                if (restore is { } busy) ConfigurationTransfer.Discard(busy.Id);
                importMessage = "Exp.ImportProfileBusy";
            }
            else
            {
                if (!RecoverConfiguration()) return 8;
                if (restore is { } settings)
                {
                    try
                    {
                        ConfigurationTransfer.Apply(settings.Id, settings.AllowScripts);
                        importMessage = "Exp.ImportRestored";
                    }
                    catch (Exception error)
                    {
                        ExceptionDiagnostics.Record("Config.Transfer.Apply", error);
                        // Finish interrupted rollback before any owner can write settings.
                        if (!RecoverConfiguration()) return 8;
                        importMessage = "Exp.ImportApplyFailed";
                    }
                }
                else if (reset && !ConfigService.TryResetToDefault(out _))
                    importMessage = "Tray.SaveFailed";
            }
        }
        var config = ApplicationHost.LoadSettings(env.IsIsolated);
        bool temporary = mode == RuleMode.Run;
        using var window = new NativeApplicationWindow(env.ActivationTitle, env.ActivationMessage, "", trayEnabled: !temporary);
#if SONICROUTE_PLUGINS
        using var host = new ApplicationHost(env, window, instance, config) { PluginSafeMode = safeMode };
#else
        using var host = new ApplicationHost(env, window, instance, config);
#endif
        return host.Run(args, temporary ? selector : null, importMessage);
    }

    private static bool RecoverConfiguration()
    {
        try { ConfigurationFiles.RecoverInterrupted(); return true; }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Config.Transfer.Rollback", error);
            SetEarlyLanguage();
            NativeDialogs.ShowError(0, BuildIdentity.DisplayName,
                string.Format(L10n.T("Exp.ImportRollbackPending"), ConfigurationFiles.BackupDirectory));
            return false;
        }
    }

    internal static void SetEarlyLanguage()
    {
        string? language = null;
        try { language = ConfigurationTransfer.ReadLocalSettings().Language; }
        catch (Exception error) { ExceptionDiagnostics.Record("Config.EarlyLanguage", error); }
        L10n.Instance.SetLanguage(string.IsNullOrWhiteSpace(language) ? HostStartup.DetectSystemLanguage() : language);
    }

    internal static int WriteRule(string json)
    {
        CommandOutput.Write(json);
        return RuleCommandLine.ReadResult(json)?.ExitCode ?? 6;
    }
}

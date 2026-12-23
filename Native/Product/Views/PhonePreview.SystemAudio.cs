#if SONICROUTE_PHONE
using System.Collections.Concurrent;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PhonePreview
{
    private static readonly Guid SystemPlaybackSession = new("5aca0ce1-1734-46ea-a53b-3319330b75da");
    private readonly AdbClient systemAdb;
    internal SystemPhoneStream.Capture? SystemCapture { private get; init; }
    private readonly ConcurrentDictionary<string, SystemPhoneStream> systemStreams = new();
    internal SystemPhoneStream? SystemStream(string profile) => systemStreams.GetValueOrDefault(profile);
    internal IEnumerable<SystemPhoneStream> SystemStreams => systemStreams.Values;
    internal SystemPhoneStream? FindSystemSource(string id)
    {
        int split = id.LastIndexOf(':');
        if (split <= ExternalAudioPreference.SystemPrefix.Length) return null;
        var stream = SystemStream(id[ExternalAudioPreference.SystemPrefix.Length..split]);
        return stream?.Id == id ? stream : null;
    }
    internal event Action<string, string>? SystemPlaybackFailed;

    private bool HasAppAudio(string profile) =>
        LocalAppOutputMirrors.HasPhoneOutput(d => Store.FindProfile(d)?.Id == profile) ||
        Pc.GetActiveRoutes().Any(route => Connections.ResolveKey(route.PhoneKey) is { } device && Store.FindProfile(device)?.Id == profile);

    internal async Task StartSystemAsync(string profileId, AndroidDevice target)
    {
        var profile = Store.Profile;
        if (profile.Id != profileId || !Connections.IsCurrent(target) ||
            Connections.ForFeature(profile.LastDevice, PhoneFeature.Playback) is not { } selected ||
            !AndroidDeviceIdentity.SameAttachment(selected, target))
            throw new SrapException("stale_session");
        if (SystemStream(profileId) != null) return;
        if (!SrapPcListening.Supported) throw new SrapException("unsupported");
        if (target.IsApp && HasAppAudio(profileId)) throw new InvalidOperationException(L10n.T("Phone.SystemBusy"));
        if (target.IsApp)
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(token, Connections.OperationToken(target));
            setup.CancelAfter(TimeSpan.FromSeconds(15));
            await PcListening.StartOnPhoneAsync(target, setup.Token).ConfigureAwait(false);
            return;
        }

        var stream = ReserveSystem(profileId, target, Connections.OperationToken(target));
        _ = Task.Run(() => RunSystemAsync(profileId, stream, null));
        await stream.Ready.ConfigureAwait(false);
    }

    private Task RunAppSystemAsync(IPhonePcmConnection output, CancellationToken cancel)
    {
        var profile = Store.FindProfile(output.Device) ?? throw new SrapException("stale_session");
        return RunSystemAsync(profile.Id, ReserveSystem(profile.Id, output.Device, cancel), output);
    }

    private SystemPhoneStream ReserveSystem(string profile, AndroidDevice device, CancellationToken attachment)
    {
        var stream = new SystemPhoneStream(device, profile, L10n.T("Phone.SystemAudio"), NotifyAudioSources, attachment,
            (pcm, endpoint, cancel) => endpoint != null && AndroidOutputIdentity.IsPhoneOutput(endpoint)
                ? CreatePhonePcmPlayer(pcm, endpoint, cancel)
                : new WasapiPcmPlayer(pcm, endpoint, SystemPlaybackSession),
            Settings, ExternalAudioBridge.ResolveSavedMirrorGain, AudioGroups.ExternalLevel);
        if (!systemStreams.TryAdd(profile, stream))
        {
            stream.Dispose();
            throw new SrapException("busy");
        }
        Notify();
        return stream;
    }

    private async Task RunSystemAsync(string profile, SystemPhoneStream stream, IPhonePcmConnection? app)
    {
        try
        {
            using var stop = token.Register(stream.Stop);
            stream.Token.ThrowIfCancellationRequested();
            if (!Connections.IsCurrent(stream.Device)) throw new SrapException("stale_session");
            if (stream.Device.IsApp && HasAppAudio(profile)) throw new InvalidOperationException(L10n.T("Phone.SystemBusy"));
            if (app != null) await stream.RunAsync(app, SystemCapture).ConfigureAwait(false);
            else
            {
                await using var output = await AndroidAudioOutputConnection.OpenAsync(systemAdb, stream.Device,
                    AndroidOutputSink.Current.Key, stream.Token, PublishObservedOutputs).ConfigureAwait(false);
                await stream.RunAsync(output, SystemCapture).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stream.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("Phone.SystemPlayback", ex);
            SystemPlaybackFailed?.Invoke(profile, TranslateError(ex));
            if (app != null) throw;
        }
        finally
        {
            systemStreams.TryRemove(profile, out _);
            stream.Dispose();
            NotifyAudioSources();
        }
    }
}
#endif

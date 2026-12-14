#if SONICROUTE_PHONE
using System.Net;
using SonicRoute.AndroidAudio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private CancellationTokenSource? _appDiscovery;
    private AndroidMdnsService[] _appCandidates = [];
    private bool _appSearchComplete;
    private NearbyPairing? _nearbyPairing;
    private (AndroidDevice Device, bool Screen)? _requestedSharing;

    private sealed class NearbyPairing(AndroidMdnsService service)
    {
        public AndroidMdnsService Service { get; } = service;
        private readonly string attempt = Guid.NewGuid().ToString("N");
        public string MatchAction => "phone.app.pair.match:" + attempt;
        public string CancelAction => "phone.app.pair.cancel:" + attempt;
        public string? ComparisonCode { get; set; }
        public TaskCompletionSource<bool>? Confirmation { get; set; }
    }

    private void AddAppBindingMenu(List<UiMenuItem> items, AndroidPhoneProfile profile)
    {
        if (profile.LastDevice is not { IsApp: false }) return;
        var phone = _actions.Host.Phone;
        bool Selected() => _active && !IsConnectionPage && !_busy && phone.Store.Profile.Id == profile.Id;
        if (profile.AppPublicKeySha256 is { } pin)
        {
            items.Add(new UiMenuItem { Text = L10n.T("Phone.SrapAliasForget"), Click = () =>
            {
                bool confirmed = false;
                if (Selected()) RunBusy(async _ => { confirmed = await phone.UnlinkAppAsync(profile.Id, pin); },
                    completedText: () => L10n.T(confirmed ? "Phone.TrustRemoved" : "Phone.SrapUnpairedLocally"));
            } });
            return;
        }
        var choices = new List<UiMenuItem>();
        if (_activeDevice is { IsApp: false } adb && AdbClient.SupportsAliasForward(adb))
        {
            foreach (var candidate in phone.Store.Profiles.Where(p => p.LastDevice?.IsApp == true))
            {
                if (phone.Connections.Resolve(candidate.LastDevice) is not { } app || !phone.Connections.CanBindApp(app)) continue;
                void Bind(bool keepAdb)
                {
                    if (!Selected()) return;
                    RunBusy(ct => phone.Connections.BindAppAsync(profile.Id, adb, candidate.Id, app, keepAdb, ct),
                        "Phone.SrapAliasBound", timeoutSeconds: 100);
                    SetStatus(L10n.T("Phone.SrapAliasConfirm"), false);
                }
                choices.Add(new UiMenuItem { Text = phone.Store.GetProfileDisplayName(candidate) + " · " + app.Serial[..12],
                    SubItems = [new() { Text = L10n.T("Phone.SrapAliasKeepAdb"), Click = () => Bind(true) },
                        new() { Text = L10n.T("Phone.SrapAliasKeepApp"), Click = () => Bind(false) }] });
            }
        }
        items.Add(new UiMenuItem { Text = L10n.T("Phone.SrapAliasBind"), Enabled = choices.Count != 0,
            Tooltip = choices.Count == 0 ? L10n.T("Phone.SrapAliasAvailability") : null, SubItems = choices });
    }

    private float RenderAppConnection(D2dTarget g, UiThemePalette t, float x, float y, float w)
    {
        if (_nearbyPairing is { } pairing) return RenderNearbyPairing(g, t, x, y, w, pairing);
        const float pad = DeviceCardPadding;
        float inner = MathF.Max(1f, w - 2 * pad);
        string guide = L10n.T(_appSearchComplete && _appCandidates.Length == 0 ? "Phone.SrapNoneNearby" : "Phone.SrapPairGuide");
        string findLabel = L10n.T(_appDiscovery == null ? "Phone.SrapFindNearby" : "Phone.SrapFinding");
        float findW = Math.Min(inner, Math.Max(90f, PhoneTextWidth(findLabel, 12f, 600) + 24f));
        bool beside = inner - findW - 16f >= 240f;
        float textWidth = beside ? inner - findW - 16f : inner;
        float hint = PhoneTextHeight(guide, textWidth);
        float bodyHeight = 24f + hint + (beside ? 0f : 40f);
        var card = new UiRect(x, y, w, pad * 2 + bodyHeight + 40f * _appCandidates.Length);
        UiPrimitives.DrawCard(g, t, card, DeviceCardRadius);
        var heading = new UiRect(x + pad, y + pad, textWidth, 20f);
        string title = L10n.T("Phone.SrapPairTitle");
        g.DrawText(title, heading, t.TextPrimary, DeviceHeadingSize, 600);
        _hit.DescribeText("phone.app.pair.heading", heading, title);
        var description = new UiRect(heading.X, heading.Bottom + 4f, textWidth, hint);
        g.DrawText(guide, description, t.TextSecondary, 12f, wrap: true);
        _hit.DescribeText("phone.app.pair.guide", description, guide);
        var find = new UiRect(beside ? card.Right - pad - findW : heading.X,
            beside ? heading.Y + (bodyHeight - 32f) / 2 : description.Bottom + 8f, findW, 32f);
        UiPrimitives.DrawAccentButton(g, t, _hit, "phone.app.find", find, findLabel,
            enabled: !_busy && _appDiscovery == null, fontSize: 12f);
        float row = heading.Y + bodyHeight + 8f;
        foreach (var service in _appCandidates)
        {
            UiPrimitives.DrawSecondaryButton(g, t, _hit, CandidateAction(service), new UiRect(heading.X, row, inner, 32f),
                CandidateLabel(service), enabled: !_busy, fontSize: 12f, icon: UiIcon.Phone);
            row += 40f;
        }
        return card.Bottom + DeviceCardGap;
    }

    private float RenderNearbyPairing(D2dTarget g, UiThemePalette t, float x, float y, float w, NearbyPairing pairing)
    {
        string guide = L10n.T(pairing.ComparisonCode == null ? "Phone.SrapStartingNearby" :
            pairing.Confirmation != null ? "Phone.SrapCompareCode" : "Phone.SrapWaitForPhone");
        return RenderPairingCard(g, t, x, y, w, CandidateLabel(pairing.Service), pairing.ComparisonCode, guide,
            pairing.Confirmation != null, pairing.MatchAction, pairing.CancelAction, "phone.app.pair");
    }

    private float RenderPairingCard(D2dTarget g, UiThemePalette t, float x, float y, float w, string title, string? code,
        string guide, bool needsDecision, string matchAction, string cancelAction, string accessibilityId)
    {
        const float pad = DeviceCardPadding;
        float inner = MathF.Max(1f, w - 2 * pad);
        float headingHeight = PhoneTextHeight(title, inner, DeviceHeadingSize);
        bool hasCode = code != null;
        float guideHeight = PhoneTextHeight(guide, inner);
        string agree = L10n.T("Phone.SrapCodesMatch"), cancel = L10n.T("Auto.Cancel");
        float agreeW = Math.Min(inner, Math.Max(82f, PhoneTextWidth(agree, 12f, 600) + 24f));
        float cancelW = Math.Min(inner, Math.Max(72f, PhoneTextWidth(cancel, 12f) + 24f));
        bool stacked = needsDecision && agreeW + cancelW + 8f > inner;
        var card = new UiRect(x, y, w, pad * 2 + headingHeight + (hasCode ? 47f : 0f) + 6f + guideHeight + 10f + (stacked ? 72f : 32f));
        UiPrimitives.DrawCard(g, t, card, DeviceCardRadius);
        var heading = new UiRect(x + pad, y + pad, inner, headingHeight);
        g.DrawText(title, heading, t.TextPrimary, DeviceHeadingSize, 600, wrap: true);
        _hit.DescribeText(accessibilityId + ".target", heading, title);
        float row = heading.Bottom;
        if (code != null)
        {
            var number = new UiRect(heading.X, row + 4f, inner, 43f);
            g.DrawText(code, number, t.Accent, 28f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            _hit.DescribeText(accessibilityId + ".comparison", number, code);
            row = number.Bottom;
        }
        var description = new UiRect(heading.X, row + 6f, inner, guideHeight);
        g.DrawText(guide, description, t.TextSecondary, 12f, wrap: true);
        _hit.DescribeText(accessibilityId + ".instruction", description, guide);
        float actionsY = description.Bottom + 10f;
        if (needsDecision)
            UiPrimitives.DrawAccentButton(g, t, _hit, matchAction, new UiRect(heading.X, actionsY, agreeW, 32f), agree);
        var dismiss = new UiRect(heading.X + (needsDecision && !stacked ? agreeW + 8f : 0f), actionsY + (stacked ? 40f : 0f), cancelW, 32f);
        UiPrimitives.DrawSecondaryButton(g, t, _hit, cancelAction, dismiss, cancel);
        return card.Bottom + DeviceCardGap;
    }

    private static string CandidateLabel(AndroidMdnsService service) => service.Name + " · " + service.Address;
    private static string CandidateAction(AndroidMdnsService service) => $"phone.app.nearby:{service.App!.Instance}/{service.Address}";

    private float? RenderMediaHeaderActions(D2dTarget g, UiThemePalette t, UiRect more, float nameX, AndroidDevice device)
    {
        var phone = _actions.Host.Phone;
        var app = _channels?.App;
        bool mayAsk = app != null && phone.CanRequestPhoneSharing(app);
        bool screen = mayAsk || _channels != null && phone.Connections.ForCurrentChannels(_channels, PhoneFeature.SharedScreen) != null;
        string package = CapturePackage(app);
        bool sound = mayAsk || _channels != null && phone.Connections.ForCurrentChannels(_channels, PhoneFeature.Capture, package) != null;
        // Phone-as-microphone runs over ADB or the app channel and keeps working beside phone audio playback.
        bool mic = _channels != null
            && phone.Connections.ForCurrentChannels(_channels, PhoneFeature.Capture, AndroidApp.DeviceMicPackage) != null;
        bool micOn = ActiveAudio(device, AndroidApp.DeviceMicPackage) != null;
        if (!screen && !sound && !mic) return null;
        bool playing = ActiveAudio(device, package) != null;
        string soundLabel = L10n.T(playing ? "Phone.SrapCaptureStop" : "Phone.PlayPhoneAudio");
        string screenLabel = L10n.T("Phone.MirrorPhone");
        string micLabel = L10n.T(micOn ? "Phone.StopPhoneMic" : "Phone.UsePhoneAsMic");
        float soundW = sound ? PhoneTextWidth(soundLabel, 12f) + 24f : 0f;
        float screenW = screen ? PhoneTextWidth(screenLabel, 12f) + 24f : 0f;
        float micW = mic ? PhoneTextWidth(micLabel, 12f) + 24f : 0f;
        bool icons = more.X - nameX - screenW - soundW - micW < 140f;
        float right = more.X - 6f;
        if (mic) Draw("phone.app.mic", micLabel, micOn ? UiIcon.Pause : UiIcon.Microphone, micW);
        if (sound) Draw("phone.app.sound", soundLabel, playing ? UiIcon.Pause : UiIcon.Headphones, soundW);
        if (screen) Draw("phone.app.screen", screenLabel, UiIcon.Phone, screenW);
        return right;

        void Draw(string action, string title, UiIcon icon, float buttonWidth)
        {
            float width = icons ? 30f : buttonWidth;
            right -= width;
            UiPrimitives.DrawSecondaryButton(g, t, _hit, action, new UiRect(right, more.Y, width, more.Height),
                icons ? "" : title, enabled: !_busy, fontSize: 12f, icon: icons ? icon : null, tooltip: title);
            right -= 6f;
        }
    }

    private AndroidAudioSource? ActiveAudio(AndroidDevice device, string package) => _actions.Host.Phone.Sources.Sources.FirstOrDefault(source =>
        AndroidDeviceIdentity.Matches(source.Device, device) && source.App.Package == package && source.Session.State.State != CaptureState.Failed);

    // Virtual-cable loopback pairs (VB-CABLE, VAC, …) whose render side accepts the phone mic
    // stream so apps can capture the pair's endpoint as a PC microphone.
    // ProductAudio.Devices initializes MTA: call only from a background thread (e.g. RunBusy).
    private static VirtualMicPair? FindVirtualMicPair()
    {
        var render = ProductAudio.Devices(SonicRoute.Native.Audio.Flow.Render);
        var capture = ProductAudio.Devices(SonicRoute.Native.Audio.Flow.Capture);
        var pairs = VirtualMicTargets.Match(
            render.Select(e => (e.Id, e.Name)).ToList(),
            capture.Select(e => (e.Id, e.Name)).ToList());
        return pairs.Count > 0 ? pairs[0] : null;
    }

    private string CapturePackage(AndroidDevice? app) => app == null ? AndroidApp.DeviceAudioPackage :
        _actions.Host.Phone.Operations.AppCapture(app)?.LocalSourceKey ?? AndroidApp.DeviceAudioPackage;

    private UiMenuItem? PcListeningMenu(AndroidDevice device, string profileId)
    {
        var phone = _actions.Host.Phone;
        bool Current() => !_busy && phone.Store.Profile.Id == profileId && CurrentApp(device);
        if (phone.PcListening.StoppableRequest(device) is { } playing)
            return new() { Text = L10n.T("Phone.StopPcAudioOnPhone") + " · App", Icon = UiIcon.Pause, Click = () =>
            {
                if (Current() && phone.PcListening.StoppableRequest(device) == playing) RunBusy(_ => phone.PcListening.StopOnPhoneAsync(device, playing));
            } };
        if (phone.PcListening.CanStartOnPhone(device))
            return new() { Text = L10n.T("Phone.PlayPcAudioOnPhone") + " · App", Icon = UiIcon.Speaker, Click = () =>
            {
                if (Current() && phone.PcListening.CanStartOnPhone(device)) RunBusy(ct => phone.PcListening.StartOnPhoneAsync(device, ct));
            } };
        return null;
    }

    private UiMenuItem VolumeMenu(AndroidManagedConnection channels, string profileId)
    {
        var phone = _actions.Host.Phone;
        var device = phone.Connections.ForCurrentChannels(channels, PhoneFeature.Volume);
        string title = L10n.T("Phone.SrapVolume") + " · " + ChannelLabel(device);
        if (device == null) return new() { Text = title, Enabled = false };
        void Volume(int step)
        {
            if (!_active || IsConnectionPage || _busy || phone.Store.Profile.Id != profileId ||
                phone.Connections.ForFeature(phone.Store.Profile.LastDevice, PhoneFeature.Volume) != device) return;
            int value = 0;
            RunBusy(async ct =>
            {
                value = await phone.Operations.VolumeAsync(device, null, ct).ConfigureAwait(false);
                if (step != 0) value = await phone.Operations.VolumeAsync(device, Math.Clamp(value + step, 0, 100), ct).ConfigureAwait(false);
            }, pauseWirelessPairing: false, completedText: () => L10n.T("Phone.SrapVolume") + " · " + value + "%");
        }
        bool adjust = phone.Operations.CanAdjustVolume(device);
        return new() { Text = title, SubItems =
        [
            new() { Text = "−", Enabled = adjust, Click = () => Volume(-10) },
            new() { Text = "+", Enabled = adjust, Click = () => Volume(10) },
            new() { Text = L10n.T("Apps.Refresh"), Click = () => Volume(0) }
        ] };
    }

    private bool CurrentApp(AndroidDevice device) => _active && !IsConnectionPage &&
        ReferenceEquals(_actions.Host.Phone.Connections.Get(_actions.Host.Phone.Store.Profile.LastDevice).App, device);

    private bool HandleAppDeviceAction(string id, UiRect anchor)
    {
        var host = _actions.Host;
        if (id == "phone.app.find")
        {
            SearchAppCandidates();
            return true;
        }
        if (id.StartsWith("phone.app.nearby:", StringComparison.Ordinal))
        {
            if (AndroidConnectionVisible && !_busy && _appCandidates.FirstOrDefault(s => CandidateAction(s) == id) is { } service)
                BeginNearbyPairing(service);
            return true;
        }
        if (AndroidConnectionVisible && _nearbyPairing is { } pairing)
        {
            if (id == pairing.MatchAction && pairing.Confirmation is { } answer)
            {
                pairing.Confirmation = null;
                answer.TrySetResult(true);
                _actions.Invalidate();
                return true;
            }
            if (id == pairing.CancelAction)
            {
                CancelViewOperation();
                RefreshData();
                SetStatus(L10n.T("Phone.StatusCancelled"), false);
                return true;
            }
        }
        if (id == "phone.app.smartvolume")
        {
            if (SelectedDeviceForTools is { IsApp: true })
                host.Phone.Store.SetAppSmartVolume(!host.Phone.Store.AppSmartVolumeEnabled);
            return true;
        }
        if (IsConnectionPage || _activeDevice == null || !id.StartsWith("phone.app.", StringComparison.Ordinal)) return false;
        var channels = host.Phone.Connections.Get(host.Phone.Store.Profile.LastDevice);
        var device = channels.App;
        if (id == "phone.app.sound")
        {
            var permission = device == null ? null : host.Phone.Operations.AppCapture(device);
            string package = permission?.LocalSourceKey ?? AndroidApp.DeviceAudioPackage;
            if (ActiveAudio(_activeDevice, package) is { } playing)
                RunBusy(ct => host.Phone.Sources.RemoveApplicationAsync(playing.Device, package).WaitAsync(ct));
            else if (host.Phone.Connections.ForFeature(_activeDevice, PhoneFeature.Capture, package) is { } target)
            {
                var app = package == AndroidApp.DeviceAudioPackage ? AndroidApp.DeviceAudio :
                    host.Phone.ResolveKnownAppMetadata(target, package, permission?.Label);
                bool awaitingPermission = false;
                RunBusy(async ct =>
                {
                    if (!target.IsApp) app = await host.Phone.ResolveAdbAppAsync(target, app).ConfigureAwait(false);
                    try { await host.Phone.Sources.AddAsync(target, app, keepPhoneAudio: true).WaitAsync(ct).ConfigureAwait(false); }
                    catch (Exception error) when (!target.IsApp && AndroidError.TryGetCode(error, out var code) &&
                        code == AndroidErrorCode.AudioCapturePermissionDenied && device != null)
                    {
                        if (await host.Phone.TryStartCooperativeAppCaptureAsync(target, app, false, ct).ConfigureAwait(false) == null)
                        {
                            await host.Phone.RequestPhoneSharingAsync(device, false, ct).ConfigureAwait(false);
                            awaitingPermission = true;
                        }
                    }
                }, completedText: () => awaitingPermission ? L10n.T("Phone.WaitPhoneSharing") : "");
            }
            else if (device != null && host.Phone.CanRequestPhoneSharing(device))
                RequestSharing(device, screen: false);
            return true;
        }
        if (id == "phone.app.mic")
        {
            if (ActiveAudio(_activeDevice, AndroidApp.DeviceMicPackage) is { } phoneMic)
                RunBusy(ct => host.Phone.Sources.RemoveApplicationAsync(phoneMic.Device, AndroidApp.DeviceMicPackage).WaitAsync(ct));
            else if (host.Phone.Connections.ForFeature(_activeDevice, PhoneFeature.Capture, AndroidApp.DeviceMicPackage) is { } micTarget)
            {
                // Endpoint enumeration initializes MTA (RoInitialize), so it must not run on
                // the STA UI thread — FindVirtualMicPair runs inside RunBusy's Task.Run.
                bool noVirtualDevice = false;
                string? micEndpoint = null;
                RunBusy(async ct =>
                {
                    var pair = FindVirtualMicPair();
                    if (pair == null) { noVirtualDevice = true; return; }
                    micEndpoint = pair.CaptureName;
                    await host.Phone.Sources.AddAsync(micTarget, AndroidApp.DeviceMic,
                        keepPhoneAudio: false, outputId: pair.RenderId).WaitAsync(ct).ConfigureAwait(false);
                }, completedText: () => noVirtualDevice ? L10n.T("Phone.NoVirtualMicDevice")
                    : micEndpoint == null ? "" : L10n.T("Phone.PhoneMicReady") + micEndpoint);
            }
            return true;
        }
        switch (id)
        {
            case "phone.app.screen":
                if (channels.Device is { } logical && host.Phone.Connections.ForCurrentChannels(channels, PhoneFeature.SharedScreen) != null)
                {
                    ViewNative.GetCursorPos(out var pt);
                    RunBusy(ct => host.Phone.ShowMirrorAsync(logical, pt.X, pt.Y, ct), "Phone.SrapScreenPresented");
                }
                else if (device != null && host.Phone.CanRequestPhoneSharing(device))
                    RequestSharing(device, screen: true);
                return true;
            case "phone.app.test" when device != null && host.Phone.Operations.CanTestRoute(device):
                RunBusy(async ct =>
                {
                    var outputs = await host.Phone.Operations.OutputsAsync(device, ct).ConfigureAwait(false);
                    host.TryPost(() =>
                    {
                        if (!_active || IsConnectionPage || !CurrentApp(device)) return;
                        var items = outputs.Select(output => new UiMenuItem
                        {
                            Text = PhoneAppPresentation.OutputLabel(output, host.Phone.Store.GetDisplayName(device)),
                            Click = () => TestAppRoute(device, output, outputs)
                        }).ToList();
                        if (items.Count != 0) _actions.ShowMenu(anchor, items);
                    });
                });
                return true;
            default:
                return false;
        }
    }

    private void RequestSharing(AndroidDevice device, bool screen)
    {
        bool busy = false;
        RunBusy(async ct =>
        {
            try { await _actions.Host.Phone.RequestPhoneSharingAsync(device, screen, ct).ConfigureAwait(false); }
            catch (SrapException error) when (error.Code == "busy") { busy = true; }
        }, completedText: () =>
        {
            _requestedSharing = (device, screen);
            return L10n.T(busy ? "Phone.SharingBusy" : "Phone.WaitPhoneSharing");
        });
    }

    private void RefreshSharingStatus(AndroidDevice? device)
    {
        if (_requestedSharing is not { } request) return;
        var operations = _actions.Host.Phone.Operations;
        if (_actions.Host.Phone.Connections.IsCurrentAudioAttachment(request.Device)
            && (ReferenceEquals(request.Device, device) || AndroidDeviceIdentity.Matches(request.Device, device))
            && !(request.Screen ? operations.CanViewSharedScreen(request.Device) :
            operations.AppCapture(request.Device)?.LocalSourceKey != null)) return;
        _requestedSharing = null;
        if (_statusMessage == L10n.T("Phone.WaitPhoneSharing")
            || _statusMessage == L10n.T("Phone.SharingBusy")
            || _statusMessage == L10n.T("Phone.CooperativeAppAudioRequested")) _statusMessage = null;
    }

    private void TestAppRoute(AndroidDevice device, AndroidOutputSink target, IReadOnlyList<AndroidOutputSink> outputs)
    {
        if (IsConnectionPage || !CurrentApp(device)) return;
        string routed = "";
        RunBusy(async ct =>
        {
            string actual = await _actions.Host.Phone.Operations.TestRouteAsync(device, target.Key, ct).ConfigureAwait(false);
            var result = outputs.FirstOrDefault(o => o.Key == actual);
            routed = result != null ? PhoneAppPresentation.OutputLabel(result, _actions.Host.Phone.Store.GetDisplayName(device)) : actual;
        }, completedText: () => L10n.T("Phone.SrapRouteVerified") + " " + routed);
    }

    private void BeginNearbyPairing(AndroidMdnsService service)
    {
        var pairing = new NearbyPairing(service);
        _nearbyPairing = pairing;
        _scroll.Offset = 0f;
        RunBusy(ct => _actions.Host.Phone.PairNearbyAppAsync(service, ConfirmCode, ct),
            "Phone.ConnectedStatus", openDevice: true, failed: _ => ClearNearbyPairing(), timeoutSeconds: 130);

        Task<bool> ConfirmCode(string code, CancellationToken stop)
        {
            if (code.Length != 8 || !code.All(char.IsAsciiDigit)) return Task.FromResult(false);
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_actions.Host.TryPost(() =>
            {
                if (!AndroidConnectionVisible || !ReferenceEquals(_nearbyPairing, pairing) || stop.IsCancellationRequested || pairing.ComparisonCode != null)
                {
                    reply.TrySetResult(false);
                    return;
                }
                pairing.ComparisonCode = code.Insert(4, " ");
                pairing.Confirmation = reply;
                _actions.Invalidate();
            })) return Task.FromResult(false);
            return reply.Task.WaitAsync(stop);
        }
    }

    private void ClearNearbyPairing()
    {
        var pairing = _nearbyPairing;
        _nearbyPairing = null;
        pairing?.Confirmation?.TrySetResult(false);
    }

    private void CancelAppDiscovery()
    {
        var searching = _appDiscovery;
        _appDiscovery = null;
        searching?.Cancel();
    }

    private void SearchAppCandidates()
    {
        if (!AndroidConnectionVisible || _busy || _appDiscovery != null) return;
        _appCandidates = [];
        _appSearchComplete = false;
        var searching = CancellationTokenSource.CreateLinkedTokenSource(_actions.Host.Phone.Lifetime);
        searching.CancelAfter(TimeSpan.FromSeconds(10));
        _appDiscovery = searching;
        _actions.Invalidate();
        _ = ReadAsync();

        async Task ReadAsync()
        {
            AndroidMdnsService[] found = [];
            Exception? failure = null;
            try
            {
                found = (await PhonePreview.DiscoverAppConnectionsAsync(searching.Token).ConfigureAwait(false))
                    .Where(s => s.App?.Pairing == true && IPEndPoint.TryParse(s.Address, out _))
                    .DistinctBy(s => (s.Name, s.App!.Instance)).Take(16).ToArray();
            }
            catch (OperationCanceledException) when (searching.IsCancellationRequested) { }
            catch (Exception error) { failure = error; }
            if (!_actions.Host.TryPost(() =>
            {
                searching.Dispose();
                if (!ReferenceEquals(_appDiscovery, searching)) return;
                _appDiscovery = null;
                if (!AndroidConnectionVisible) return;
                _appCandidates = found;
                _appSearchComplete = failure == null;
                if (failure != null) SetStatus(PhonePreview.TranslateError(failure), true);
                else _actions.Invalidate();
            })) searching.Dispose();
        }
    }
}
#endif

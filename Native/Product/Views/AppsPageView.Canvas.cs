using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AppsPageView
{
    private enum InteractionMode
    {
        None,
        DraggingAppVolume,
        DraggingForwardVolume,
        DraggingDeviceVolume,
        DraggingNode,
        PanningCanvas,
        DraggingWire,
    }

    private enum WireDragOriginKind { NativePort, ForwardPort, AddOutputPort, MicPort, RenderDevicePort, CaptureDevicePort }
    private enum RenderDeviceDropKind { None, Native, ForwardRow, AddOutput }

    private const string ForwardRowPrefix = "canvas.fwd.row:";
    private const string ForwardSliderPrefix = "canvas.fwd.vol:";
    private const string ForwardLimitEditorPrefix = "canvas.fwd.limit:";
    private static readonly int[] ForwardVolumeLimitPresets =
        [MirrorGainState.DefaultMaximumVolumePercent, 150, 200, 250, MirrorGainState.MaximumSupportedVolumePercent];

    // Reusable single canvas state (incrementally updated when switching apps)
    private readonly Dictionary<string, CanvasDeviceNode> _deviceNodes = new(IdCmp);
    private readonly HashSet<string> _seenNodeKeys = new(IdCmp);
    private readonly List<CanvasDeviceNode> _orderedRenderNodes = new();
    private readonly List<CanvasDeviceNode> _orderedCaptureNodes = new();
    private readonly List<string> _raisedCanvasCards = new();
    private readonly List<CanvasDeviceNode?> _canvasCardOrder = new(); // null is the app card
    private readonly List<CanvasWire> _wires = new();
    private readonly List<string> _forwardTargetIds = new();
    private readonly CanvasWireGeometryCache _wireCache = new();
    private readonly Dictionary<string, UiRect> _sliderWorldRects = new(IdCmp);
    // Per-app remembered node positions (for clean reconnect / mic-toggle restore without disk churn)
    private readonly Dictionary<string, Dictionary<string, RememberedNodePosition>> _rememberedNodePositions = new(IdCmp);

    private UiRect _canvasRect;
    private UiRect _canvasToolbarRect;
    private float _zoom = 1f;
    private float _panX;
    private float _panY;
    private float _appNodeX = AppsCanvasMetrics.DefaultStartX;
    private float _appNodeY = AppsCanvasMetrics.DefaultStartY;
    private float _appNodeHeight = 250f;
    private bool _appNodeUserPositioned;
    private string? _activeCanvasAppKey;
    private string? _lastLayoutSignature;
    private bool _needsInitialFit;
    private bool _layoutDirty;
    private string? _lastMovedDeviceLayoutKey;
    private IDisposable? _layoutSaveTimer;
    private OutputConnectionPopupWindow? _outputPopup;

    // Strict mutually exclusive input interaction state machine
    private InteractionMode _interaction;
    private float _dragStartScreenX;
    private float _dragStartScreenY;
    private float _dragOrigX;
    private float _dragOrigY;
    private bool _dragMoved;
    private string? _dragNodeKey; // null = app node, non-null = device node key
    private string? _dragForwardDeviceId;
    private string? _dragDeviceNodeKey;
    private int _dragVolumeVal;

    // Wire drag state
    private WireDragOriginKind _wireOriginKind;
    private string? _wireOriginDeviceId;
    private UiPoint _wireOriginWorld;
    private UiPoint _wireCursorWorld;
    private bool _wireDropInCanvas;
    private UiColor _wireDragColor;
    private bool _wireDragDashed;
    private string? _hoveredWireKey;

    private float CanvasOrigin(float origin) => MathF.Abs(_zoom - 1f) < 0.001f ? MathF.Round(origin) : origin;
    private float CanvasOriginX => CanvasOrigin(_canvasRect.X + _panX);
    private float CanvasOriginY => CanvasOrigin(_canvasRect.Y + _panY);
    private float ScreenToWorldX(float sx) => (sx - CanvasOriginX) / _zoom;
    private float ScreenToWorldY(float sy) => (sy - CanvasOriginY) / _zoom;
    private UiRect WorldToScreen(UiRect r) => CanvasViewport.WorldToScreen(r, CanvasOriginX, CanvasOriginY, _zoom);

    private Dictionary<string, RememberedNodePosition> GetRememberedMap(string appKey)
    {
        if (!_rememberedNodePositions.TryGetValue(appKey, out var map))
        {
            if (_rememberedNodePositions.Count >= AppConfig.MaxCanvasLayouts)
                _rememberedNodePositions.Remove(_rememberedNodePositions.Keys.First());
            map = new Dictionary<string, RememberedNodePosition>(IdCmp);
            _rememberedNodePositions[appKey] = map;
        }
        return map;
    }

    private void RememberNodePosition(string? appKey, CanvasDeviceNode node)
    {
        if (string.IsNullOrWhiteSpace(appKey) || !node.HasAssignedPosition) return;
        var map = GetRememberedMap(appKey);
        if (map.Count >= AppCanvasLayout.MaxDevices && !map.ContainsKey(node.LayoutKey))
        {
            foreach (var pair in map)
            {
                if (pair.Value.UserPositioned) continue;
                map.Remove(pair.Key);
                break;
            }
            if (map.Count >= AppCanvasLayout.MaxDevices) map.Remove(map.Keys.First());
        }
        map[node.LayoutKey] = new RememberedNodePosition(node.X, node.Y, node.IsUserPositioned);
    }

    private void ReleaseMicResources()
    {
        _inputs = Array.Empty<Endpoint>();
        foreach (var node in _orderedCaptureNodes)
        {
            RememberNodePosition(_activeCanvasAppKey, node);
            _deviceNodes.Remove(node.NodeKey);
        }
        _orderedCaptureNodes.Clear();
        _canvasCardOrder.RemoveAll(static node => node?.Flow == Flow.Capture);
        _wires.RemoveAll(w => w.Kind == CanvasWireKind.MicrophoneInput);
        _lastLayoutSignature = null;
    }

    private string BuildLayoutSignature(string appKey, bool showMic, float appHeight)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(appKey).Append('|').Append(showMic ? '1' : '0').Append('|').Append((int)MathF.Round(appHeight));
        foreach (var src in _sources)
        {
            sb.Append(src.Key).Append(':').Append((int)src.Height).Append(':').Append(src.Primary).Append(':').Append(src.Input);
            foreach (var f in src.Forwards) sb.Append(':').Append(f);
        }
        sb.Append("|R:");
        for (int i = 0; i < _orderedRenderNodes.Count; i++)
        {
            var n = _orderedRenderNodes[i];
            sb.Append(n.NodeKey).Append('@').Append((int)n.Height).Append(n.HasAssignedPosition ? '1' : '0').Append(';');
        }
        sb.Append("|C:");
        for (int i = 0; i < _orderedCaptureNodes.Count; i++)
        {
            var n = _orderedCaptureNodes[i];
            sb.Append(n.NodeKey).Append('@').Append((int)n.Height).Append(n.HasAssignedPosition ? '1' : '0').Append(';');
        }
        return sb.ToString();
    }

    private Dictionary<string, RememberedNodePosition> BuildMergedRememberedPositions(string appKey, AppCanvasLayout? saved)
    {
        var merged = new Dictionary<string, RememberedNodePosition>(IdCmp);
        if (saved?.Devices != null)
        {
            foreach (var pair in saved.Devices)
                merged[pair.Key] = new RememberedNodePosition(pair.Value.X, pair.Value.Y, UserPositioned: !pair.Value.Auto);
        }
        if (_rememberedNodePositions.TryGetValue(appKey, out var liveMap))
        {
            foreach (var pair in liveMap)
                merged[pair.Key] = pair.Value;
        }
        return merged;
    }

    private Func<CanvasDeviceNode, int> MakeRenderRank(AudioAppInfo? app)
    {
        string? nativeId = app != null ? GetDisplayedNativeOutputId(app) : null;
        var outputs = DisplayedOutputs;
        return n =>
        {
            if (nativeId != null && IdCmp.Equals(n.DeviceId, nativeId)) return 0;
            if (outputs.Contains(n.DeviceId, IdCmp)) return 1;
            if (n.IsSystemDefault) return 2;
            if (n.IsActualWindowsDefault) return 3;
            return n.IsPhoneOutput ? 5 : 4;
        };
    }

    private Func<CanvasDeviceNode, int> MakeCaptureRank(AudioAppInfo? app)
    {
        return n =>
        {
            if (app != null && !app.IsExternal && IdCmp.Equals(DisplayedInput, n.DeviceId)) return 0;
            if (n.IsSystemDefault) return 1;
            return n.IsActualWindowsDefault ? 2 : 3;
        };
    }

    private void SyncCanvasNodesAndLayout(bool forceInitialFit = false)
    {
        var app = _selectedApp;
        if (app == null)
        {
            _sources.Clear();
            _orderedRenderNodes.Clear();
            _orderedCaptureNodes.Clear();
            _canvasCardOrder.Clear();
            _deviceNodes.Clear();
            _wires.Clear();
            _wireCache.Clear();
            _lastLayoutSignature = null;
            return;
        }

        var cfg = _actions.Config;
        bool hadGroup = _sources.Count != 0;
        CollectSources(app);
        bool groupChanged = hadGroup != (_sources.Count != 0);
        string appKey = GetStableAppKey(app);
        bool switchedApp = !IdCmp.Equals(_activeCanvasAppKey, appKey);
        if (switchedApp && !string.IsNullOrWhiteSpace(_activeCanvasAppKey))
        {
            foreach (var oldNode in _deviceNodes.Values)
                RememberNodePosition(_activeCanvasAppKey, oldNode);
        }
        _activeCanvasAppKey = appKey;
        AppCanvasLayout? saved = cfg.AppCanvasLayouts.TryGetValue(appKey, out var foundLayout) ? foundLayout : null;

        if (switchedApp)
        {
            _lastLayoutSignature = null;
            _raisedCanvasCards.Clear();
            if (saved?.RaisedCards is { } raisedCards) _raisedCanvasCards.AddRange(raisedCards);
            if (saved != null)
            {
                _zoom = Math.Clamp(saved.Zoom, AppsCanvasMetrics.MinZoom, AppsCanvasMetrics.MaxZoom);
                _panX = saved.PanX;
                _panY = saved.PanY;
                if (saved.AppNode != null)
                {
                    _appNodeX = saved.AppNode.X;
                    _appNodeY = saved.AppNode.Y;
                    _appNodeUserPositioned = !saved.AppNode.Auto;
                }
                else
                {
                    _appNodeX = AppsCanvasMetrics.DefaultStartX;
                    _appNodeY = AppsCanvasMetrics.DefaultStartY;
                    _appNodeUserPositioned = false;
                }
                _needsInitialFit = false;
            }
            else
            {
                _zoom = 1f;
                _panX = 0f;
                _panY = 0f;
                _appNodeX = AppsCanvasMetrics.DefaultStartX;
                _appNodeY = AppsCanvasMetrics.DefaultStartY;
                _appNodeUserPositioned = false;
                _needsInitialFit = true;
            }

            // Reset existing node assignment flags so switched app loads its own layout cleanly
            foreach (var existing in _deviceNodes.Values)
            {
                existing.HasAssignedPosition = false;
                existing.IsUserPositioned = false;
            }
        }
        else if (forceInitialFit && saved == null)
        {
            _needsInitialFit = true;
        }

        var activeOutputs = _sources.Count == 0 ? DisplayedOutputs :
            _sources.SelectMany(c => c.Forwards.Prepend(c.Primary)).OfType<string>().Distinct(IdCmp).ToArray();
        bool ConnectedInput(string id) => _sources.Count != 0 ? _sources.Any(c => IdCmp.Equals(id, c.Input))
            : !app.IsExternal && IdCmp.Equals(DisplayedInput, id);
        _seenNodeKeys.Clear();
        bool topologyChanged = false;
        _orderedRenderNodes.Clear();
        _orderedCaptureNodes.Clear();

        void UpsertDevice(Flow flow, string id, string prefId, string rawName, bool isSysDefault, bool isActualDefault, bool isHiddenFallback)
        {
            string nodeKey = DeviceNodeKey(flow, id);
            if (!_seenNodeKeys.Add(nodeKey)) return;
            string layoutKey = GetStableDeviceLayoutKey(flow, id, prefId);
            if (!_deviceNodes.TryGetValue(nodeKey, out var node) || node == null)
            {
                node = new CanvasDeviceNode
                {
                    NodeKey = nodeKey,
                    DeviceId = id,
                    PreferenceId = prefId,
                    LayoutKey = layoutKey,
                    Flow = flow,
                };
                _deviceNodes[nodeKey] = node;
                topologyChanged = true;
            }

            bool isPhone = flow == Flow.Render && (PcRoutingApi.IsPhoneOutputDevice(id)
#if SONICROUTE_PHONE
                || IdCmp.Equals(id, AndroidAudioSession.SourcePhoneOutputId)
#endif
                );
            node.PreferenceId = prefId;
            node.LayoutKey = layoutKey;
            node.IsSystemDefault = isSysDefault;
            node.IsActualWindowsDefault = isActualDefault;
            node.IsPhoneOutput = isPhone;
            node.IsHiddenFallback = isHiddenFallback;
            node.Icon = AppsCanvasPalette.ClassifyDeviceIcon(flow, id, rawName);
            node.Height = isPhone ? AppsCanvasMetrics.PhoneDeviceNodeHeight : AppsCanvasMetrics.DeviceNodeHeight;

            bool hasCustomName = (flow == Flow.Render || !isSysDefault)
                && cfg.DeviceNames.TryGetValue(id, out string? custom) && !string.IsNullOrWhiteSpace(custom);
            if (isSysDefault)
            {
                node.PrimaryName = hasCustomName ? cfg.DeviceNames[id] : L10n.T(flow == Flow.Render ? "Dev.SystemDefaultOut" : "Dev.SystemDefaultIn");
                string? actualDefId = flow == Flow.Render ? _windowsDefaultRenderId : _windowsDefaultCaptureId;
                var list = flow == Flow.Render ? _outputs : _inputs;
                string? actualDefName = actualDefId == null ? null
                    : cfg.DeviceNames.TryGetValue(actualDefId, out var alias) && !string.IsNullOrWhiteSpace(alias)
                        ? alias
                        : list.FirstOrDefault(e => IdCmp.Equals(e.Id, actualDefId))?.Name;
                node.SecondaryName = !string.IsNullOrWhiteSpace(actualDefName)
                    ? L10n.T("Ov.Current") + AppsCanvasPalette.SplitFriendlyName(actualDefName).Primary
                    : "";
                node.FullTooltip = !string.IsNullOrWhiteSpace(actualDefName)
                    ? $"{node.PrimaryName}\n{L10n.T("Ov.Current")}{actualDefName}"
                    : node.PrimaryName;
            }
            else
            {
                var (primary, secondary) = AppsCanvasPalette.SplitFriendlyName(rawName);
                node.PrimaryName = hasCustomName ? cfg.DeviceNames[id] : (primary.Length > 0 ? primary : rawName);
                node.SecondaryName = hasCustomName ? rawName : secondary;
                node.FullTooltip = string.IsNullOrEmpty(node.SecondaryName) ? node.PrimaryName : $"{node.PrimaryName}\n{node.SecondaryName}";
            }

            if (isPhone)
            {
                node.IsAvailable = true;
                node.Volume = 100;
                node.Muted = false;
            }
            else if (_deviceVolumes.TryGetValue(nodeKey, out var volState))
            {
                node.Volume = volState.Volume;
                node.Muted = volState.Muted;
                node.IsAvailable = volState.Available;
            }
            else
            {
                node.IsAvailable = false;
            }

            if (flow == Flow.Render) _orderedRenderNodes.Add(node);
            else _orderedCaptureNodes.Add(node);
        }

        // 1. Build/update Render (Playback) Device Nodes (Windows + connected Phone outputs)
        if (_outputChoicesIdentity == _selectedIdentity)
        {
            bool showSysOut = cfg.IsDeviceShown(EDataFlow.eRender, AudioService.SystemDefaultDeviceId);
            if (showSysOut || activeOutputs.Contains(AudioService.SystemDefaultDeviceId, IdCmp))
            {
                UpsertDevice(Flow.Render, AudioService.SystemDefaultDeviceId, AudioService.SystemDefaultDeviceId,
                    L10n.T("Dev.SystemDefaultOut"), isSysDefault: true, isActualDefault: false, isHiddenFallback: !showSysOut);
            }

            foreach (var ep in _outputs)
            {
                bool shown = cfg.IsDeviceShown(EDataFlow.eRender, ep.PreferenceId);
                bool connected = activeOutputs.Contains(ep.Id, IdCmp);
                if (!shown && !connected) continue;
                bool isWinDef = _windowsDefaultRenderId != null && IdCmp.Equals(ep.Id, _windowsDefaultRenderId);
                UpsertDevice(Flow.Render, ep.Id, ep.PreferenceId, ep.Name, isSysDefault: false, isActualDefault: isWinDef, isHiddenFallback: !shown);
            }
        }

        if (ShowMic)
        {
            bool showSysIn = cfg.IsDeviceShown(EDataFlow.eCapture, AudioService.SystemDefaultInputDeviceId);
            if (showSysIn || ConnectedInput(AudioService.SystemDefaultInputDeviceId))
            {
                UpsertDevice(Flow.Capture, AudioService.SystemDefaultInputDeviceId, AudioService.SystemDefaultInputDeviceId,
                    L10n.T("Dev.SystemDefaultIn"), isSysDefault: true, isActualDefault: false, isHiddenFallback: !showSysIn);
            }
            foreach (var ep in _inputs)
            {
                bool shown = cfg.IsDeviceShown(EDataFlow.eCapture, ep.PreferenceId);
                bool connected = ConnectedInput(ep.Id);
                if (!shown && !connected) continue;
                bool isWinDef = _windowsDefaultCaptureId != null && IdCmp.Equals(ep.Id, _windowsDefaultCaptureId);
                UpsertDevice(Flow.Capture, ep.Id, ep.PreferenceId, ep.Name, isSysDefault: false, isActualDefault: isWinDef, isHiddenFallback: !shown);
            }
        }

        // Remember positions of departing/hidden/disconnected devices before removing them so reconnect can restore cleanly
        if ((topologyChanged || _seenNodeKeys.Count != _deviceNodes.Count)
            && _interaction is InteractionMode.DraggingWire or InteractionMode.DraggingDeviceVolume or InteractionMode.DraggingNode)
            CancelCanvasInteraction(commitLayout: false);
        foreach (string key in _deviceNodes.Keys)
            if (!_seenNodeKeys.Contains(key) && _deviceNodes.Remove(key, out var removed))
                RememberNodePosition(appKey, removed);

        // Compute true App Node height with current forwarding targets & mic setting
        var forwardIds = GetForwardTargetIds(app);
        bool showMic = ShowMic;
        _appNodeHeight = PrimaryCard?.Height ?? ComputeAppNodeHeight(app, forwardIds.Count, showMic);

        // Skip layout math entirely if topology, heights, mic visibility, and app identity did not change!
        string sig = BuildLayoutSignature(appKey, showMic, _appNodeHeight);
        if (!switchedApp && !_needsInitialFit && sig == _lastLayoutSignature)
            return;

        bool doFullArrange = saved == null && (switchedApp || groupChanged || _needsInitialFit);
        if (_sources.Count > 0)
        {
            bool oldSingleCard = saved != null && !saved.Devices.Keys.Any(k => k.StartsWith("source:", StringComparison.Ordinal));
            if (switchedApp || groupChanged) _autoSourceViewport = saved == null || oldSingleCard;
            ArrangeSources(false, saved, switchedApp, doFullArrange || _autoSourceViewport);
        }
        else if (doFullArrange)
        {
            ArrangeNodesDefault(fitViewport: !_canvasRect.IsEmpty);
        }
        else
        {
            var remembered = BuildMergedRememberedPositions(appKey, saved);
            AppsCanvasLayoutEngine.Reconcile(
                ref _appNodeX,
                ref _appNodeY,
                _appNodeHeight,
                ref _appNodeUserPositioned,
                _orderedRenderNodes,
                _orderedCaptureNodes,
                MakeRenderRank(app),
                MakeCaptureRank(app),
                fullArrange: false,
                remembered: remembered,
                restoreSavedStack: switchedApp && _raisedCanvasCards.Count > 0);
            RebuildCanvasCardOrder();
        }

        _lastLayoutSignature = BuildLayoutSignature(appKey, showMic, _appNodeHeight);
    }

    private void ReconcileCanvasIfAppHeightChanged()
    {
        var app = _selectedApp;
        if (app == null || string.IsNullOrWhiteSpace(_activeCanvasAppKey)) return;
        bool showMic = ShowMic;
        if (_sources.Count > 0 || VisibleGroup != null) { SyncCanvasNodesAndLayout(); return; }
        float nextH = ComputeAppNodeHeight(app, GetForwardTargetIds(app).Count, showMic);
        if (MathF.Abs(nextH - _appNodeHeight) < 0.5f) return;

        _appNodeHeight = nextH;
        AppCanvasLayout? saved = _actions.Config.AppCanvasLayouts.TryGetValue(_activeCanvasAppKey, out var found) ? found : null;
        var remembered = BuildMergedRememberedPositions(_activeCanvasAppKey, saved);
        AppsCanvasLayoutEngine.Reconcile(
            ref _appNodeX,
            ref _appNodeY,
            _appNodeHeight,
            ref _appNodeUserPositioned,
            _orderedRenderNodes,
            _orderedCaptureNodes,
            MakeRenderRank(app),
            MakeCaptureRank(app),
            fullArrange: false,
            remembered: remembered);
        _lastLayoutSignature = BuildLayoutSignature(_activeCanvasAppKey, showMic, _appNodeHeight);
    }

    private const float CardHeaderHeight = 60f;
    private const float MasterRowTop = CardHeaderHeight + 8f + 18f;

    private float ComputeAppNodeHeight(AudioAppInfo app, int forwardCount, bool showMic)
    {
        float h = MasterRowTop + 34f + forwardCount * 54f + 32f;
        if (showMic && !app.IsExternal) h += 38f;
        return h + (app.AudioGroupId != null ? 6f : 10f + 58f + 12f);
    }

    private const float CanvasFitPaddingX = 24f;
    private const float CanvasDefaultMinZoom = 0.78f;

    private void ArrangeNodesDefault(bool fitViewport)
    {
        var app = _selectedApp;
        if (_sources.Count != 0)
        {
            _autoSourceViewport = true;
            ArrangeSources(true, null, false, fitViewport);
            _lastLayoutSignature = BuildLayoutSignature(_activeCanvasAppKey!, ShowMic, _appNodeHeight);
            return;
        }
        int forwardCount = app != null ? GetForwardTargetIds(app).Count : 0;
        bool showMic = ShowMic;
        _appNodeHeight = app != null ? ComputeAppNodeHeight(app, forwardCount, showMic) : 250f;
        float twoColumnWidth = AppsCanvasMetrics.AppNodeWidth + AppsCanvasMetrics.DefaultColumnGap
            + 2f * AppsCanvasMetrics.DeviceNodeWidth + AppsCanvasMetrics.DefaultDeviceGapX;
        bool allowTwoColumns = _canvasRect.Width - 2f * CanvasFitPaddingX >= twoColumnWidth * CanvasDefaultMinZoom;

        AppsCanvasLayoutEngine.Reconcile(
            ref _appNodeX,
            ref _appNodeY,
            _appNodeHeight,
            ref _appNodeUserPositioned,
            _orderedRenderNodes,
            _orderedCaptureNodes,
            MakeRenderRank(app),
            MakeCaptureRank(app),
            fullArrange: true,
            remembered: null,
            allowTwoColumns: allowTwoColumns);
        RebuildCanvasCardOrder();

        if (!string.IsNullOrWhiteSpace(_activeCanvasAppKey))
            _lastLayoutSignature = BuildLayoutSignature(_activeCanvasAppKey, showMic, _appNodeHeight);

        if (fitViewport && !_canvasRect.IsEmpty)
        {
            FrameDefaultViewport();
            _needsInitialFit = false;
        }
    }

    private void FrameDefaultViewport()
    {
        if (_canvasRect.IsEmpty || _selectedApp == null) return;
        const float padX = CanvasFitPaddingX;
        const float padTop = 52f; // clear space below floating top-right toolbar
        const float padBottom = 24f;
        float availW = MathF.Max(160f, _canvasRect.Width - padX * 2f);
        float availH = MathF.Max(160f, _canvasRect.Height - padTop - padBottom);

        float minX = _appNodeX;
        float minY = _appNodeY;
        float maxX = _appNodeX + AppsCanvasMetrics.AppNodeWidth;
        float maxY = _appNodeY + _appNodeHeight;
        foreach (var n in _deviceNodes.Values)
        {
            if (n.X < minX) minX = n.X;
            if (n.Y < minY) minY = n.Y;
            if (n.X + n.Width > maxX) maxX = n.X + n.Width;
            if (n.Y + n.Height > maxY) maxY = n.Y + n.Height;
        }
        // Reserve space above topmost device node so the low-contrast partition header never touches the top-right toolbar
        if (_orderedRenderNodes.Count > 0 || _orderedCaptureNodes.Count > 0)
            minY -= AppsCanvasMetrics.SectionHeaderHeight;

        // Compute readable primary focus width (App Node + Column 1) so many devices never crush initial zoom below 78%
        float primaryMaxX = _appNodeX + AppsCanvasMetrics.AppNodeWidth + AppsCanvasMetrics.DefaultColumnGap + AppsCanvasMetrics.DeviceNodeWidth;
        float totalW = MathF.Max(100f, maxX - minX);
        float totalH = MathF.Max(100f, maxY - minY);
        float focusW = totalW <= primaryMaxX - minX + 10f ? totalW : MathF.Max(100f, primaryMaxX - minX);

        float scaleForWidth = availW / totalW;
        bool fitAllColumns = scaleForWidth >= CanvasDefaultMinZoom;
        float scaleAll = MathF.Min(scaleForWidth, availH / totalH);
        float scale;
        if (scaleAll >= CanvasDefaultMinZoom)
        {
            scale = Math.Clamp(scaleAll, CanvasDefaultMinZoom, 1.0f);
        }
        else
        {
            float focusScale = MathF.Min(availW / focusW, availH / MathF.Max(_appNodeHeight + 24f, 360f));
            scale = Math.Clamp(focusScale, CanvasDefaultMinZoom, 1.0f);
            if (fitAllColumns) scale = MathF.Min(scale, scaleForWidth);
        }

        _zoom = scale;
        float fittedW = (fitAllColumns ? totalW : focusW) * scale;
        _panX = (availW >= fittedW ? padX + (availW - fittedW) * 0.5f : padX) - minX * scale;
        float fittedH = totalH * scale;
        _panY = (availH >= fittedH ? padTop + (availH - fittedH) * 0.5f : padTop) - minY * scale;
    }

    private void FitCanvasToViewport(float clampMaxZoom = 1.10f)
    {
        if (_canvasRect.IsEmpty || _selectedApp == null) return;
        float minX = _appNodeX;
        float minY = _appNodeY;
        float maxX = _appNodeX + (PrimaryCard?.Width ?? AppsCanvasMetrics.AppNodeWidth);
        float maxY = _appNodeY + _appNodeHeight;
        foreach (var c in _sources)
        {
            minX = MathF.Min(minX, c.X); minY = MathF.Min(minY, c.Y);
            maxX = MathF.Max(maxX, c.X + c.Width); maxY = MathF.Max(maxY, c.Y + c.Height);
        }

        foreach (var n in _deviceNodes.Values)
        {
            if (n.X < minX) minX = n.X;
            if (n.Y < minY) minY = n.Y;
            if (n.X + n.Width > maxX) maxX = n.X + n.Width;
            if (n.Y + n.Height > maxY) maxY = n.Y + n.Height;
        }
        // Reserve space above topmost device node so the low-contrast partition header never touches the top-right toolbar
        if (_orderedRenderNodes.Count > 0 || _orderedCaptureNodes.Count > 0)
            minY -= AppsCanvasMetrics.SectionHeaderHeight;

        float contentW = MathF.Max(100f, maxX - minX);
        float contentH = MathF.Max(100f, maxY - minY);
        const float padX = 28f;
        const float padTop = 52f; // leave breathing room for floating top-right toolbar
        const float padBottom = 24f;
        float availW = MathF.Max(120f, _canvasRect.Width - padX * 2f);
        float availH = MathF.Max(120f, _canvasRect.Height - padTop - padBottom);

        float scale = Math.Clamp(MathF.Min(availW / contentW, availH / contentH), AppsCanvasMetrics.MinZoom, clampMaxZoom);
        _zoom = scale;
        float scaledW = contentW * scale;
        float scaledH = contentH * scale;
        _panX = (availW >= scaledW ? padX + (availW - scaledW) * 0.5f : padX) - minX * scale;
        _panY = (availH >= scaledH ? padTop + (availH - scaledH) * 0.5f : padTop) - minY * scale;
    }

    private void ScheduleCanvasLayoutSave()
    {
        if (_selectedApp == null) return;
        _layoutDirty = true;
        _layoutSaveTimer?.Dispose();
        _layoutSaveTimer = _actions.Host.ScheduleOnce(TimeSpan.FromMilliseconds(450), FlushCanvasLayoutSave);
    }

    private void FlushCanvasLayoutSave()
    {
        _layoutSaveTimer?.Dispose();
        _layoutSaveTimer = null;
        if (!_layoutDirty || _selectedApp == null || string.IsNullOrWhiteSpace(_activeCanvasAppKey)) return;
        _layoutDirty = false;

        var layout = new AppCanvasLayout
        {
            Zoom = Math.Clamp(_zoom, AppsCanvasMetrics.MinZoom, AppsCanvasMetrics.MaxZoom),
            PanX = MathF.Round(_panX * 10f) * 0.1f,
            PanY = MathF.Round(_panY * 10f) * 0.1f,
            AppNode = new CanvasPoint
            {
                X = MathF.Round(_appNodeX * 10f) * 0.1f,
                Y = MathF.Round(_appNodeY * 10f) * 0.1f,
                Auto = !_appNodeUserPositioned,
            },
            Devices = new Dictionary<string, CanvasPoint>(IdCmp),
            RaisedCards = _raisedCanvasCards,
        };

        void AddPosition(string key, float x, float y, bool auto)
        {
            if (layout.Devices.Count >= AppCanvasLayout.MaxDevices || layout.Devices.ContainsKey(key)) return;
            layout.Devices.Add(key, new CanvasPoint
            {
                X = MathF.Round(x * 10f) * 0.1f,
                Y = MathF.Round(y * 10f) * 0.1f,
                Auto = auto,
            });
        }

        var activeKeys = new HashSet<string>(IdCmp);
        foreach (var c in _sources)
        {
            activeKeys.Add(c.Key);
            if (c.Manual || c.Bus) AddPosition(c.Key, c.X, c.Y, !c.Manual);
        }
        foreach (var node in _deviceNodes.Values)
            if (node.HasAssignedPosition) activeKeys.Add(node.LayoutKey);

        // Keep the newest move and active manual positions ahead of offline and automatic positions.
        if (_lastMovedDeviceLayoutKey is { } movedKey)
            foreach (var node in _deviceNodes.Values)
                if (node.HasAssignedPosition && IdCmp.Equals(node.LayoutKey, movedKey))
                    AddPosition(node.LayoutKey, node.X, node.Y, auto: !node.IsUserPositioned);
        _lastMovedDeviceLayoutKey = null;
        foreach (var node in _deviceNodes.Values)
            if (node.HasAssignedPosition && node.IsUserPositioned)
                AddPosition(node.LayoutKey, node.X, node.Y, auto: false);
        if (_rememberedNodePositions.TryGetValue(_activeCanvasAppKey, out var remembered))
            foreach (var pair in remembered)
                if (pair.Value.UserPositioned && !activeKeys.Contains(pair.Key))
                    AddPosition(pair.Key, pair.Value.X, pair.Value.Y, auto: false);
        if (_actions.Config.AppCanvasLayouts.TryGetValue(_activeCanvasAppKey, out var prevSaved))
            foreach (var pair in prevSaved.Devices)
                if (!pair.Value.Auto && !activeKeys.Contains(pair.Key))
                    AddPosition(pair.Key, pair.Value.X, pair.Value.Y, auto: false);
        foreach (var node in _deviceNodes.Values)
            if (node.HasAssignedPosition)
                AddPosition(node.LayoutKey, node.X, node.Y, auto: !node.IsUserPositioned);

        _actions.Config.SaveCanvasLayout(_activeCanvasAppKey, layout);
        ConfigService.QueueSave(_actions.Config);
    }

    private void ResetCurrentAppCanvasLayout()
    {
        if (_selectedApp == null) return;
        _layoutSaveTimer?.Dispose();
        _layoutSaveTimer = null;
        _layoutDirty = false;
        _lastMovedDeviceLayoutKey = null;
        _raisedCanvasCards.Clear();
        string key = GetStableAppKey(_selectedApp);
        _rememberedNodePositions.Remove(key);
        if (_actions.Config.AppCanvasLayouts.Remove(key))
            ConfigService.QueueSave(_actions.Config);
        ArrangeNodesDefault(fitViewport: true);
        _actions.Invalidate();
    }

    private static string GetStableDeviceLayoutKey(Flow flow, string id, string prefId)
    {
        string prefix = flow == Flow.Capture ? "capture:" : "render:";
        if (AudioService.IsSystemDefault(id)) return prefix + id;
#if SONICROUTE_PHONE
        if (flow == Flow.Render && PcRoutingApi.IsPhoneOutputDevice(id))
            return prefix + (PcRoutingApi.GetPersistentOutputId(id) ?? prefId);
#endif
        return prefix + prefId;
    }

    private List<string> GetForwardTargetIds(AudioAppInfo app)
    {
        string? nativeId = GetDisplayedNativeOutputId(app);
        var list = _forwardTargetIds;
        list.Clear();
        foreach (string id in DisplayedOutputs)
            if (!IdCmp.Equals(id, nativeId)) list.Add(id);
        return list;
    }

    private void RenderCanvasWorkspace(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect viewport)
    {
        _canvasRect = viewport;
        _sliderWorldRects.Clear();
        _mainPorts.Forwards.Clear();

        // Canvas outer card
        g.FillRoundedRect(viewport, UiMetrics.CardCornerRadius, t.SurfaceCard.WithAlphaFraction(t.OpacityPercent / 100f));
        g.DrawRoundedRect(viewport, UiMetrics.CardCornerRadius, t.Border, 1f);

        var app = _selectedApp;
        if (app == null || _activeCanvasAppKey == null)
        {
            string hint = app != null ? L10n.T("Tray.Loading") : L10n.T(_apps.Count == 0 ? "Apps.Canvas.NoApps" : "Apps.SelectHint");
            g.DrawText(hint, viewport.Deflate(24f), t.TextSecondary, 14f, 400, UiTextAlign.Center, UiVertAlign.Center, wrap: true);
            return;
        }

        if (_needsInitialFit)
        {
            ArrangeNodesDefault(fitViewport: true);
            _needsInitialFit = false;
        }

        // Update theme-dependent wire colors
        foreach (var node in _deviceNodes.Values)
            node.WireColor = AppsCanvasPalette.DeviceWireColor(t, node.Flow, node.LayoutKey, node.IsSystemDefault);

        var innerClip = viewport.Deflate(1f);
        g.PushClip(innerClip);
        hit.PushClip(innerClip);

        // Blank canvas background hit target (panning)
        hit.Add("canvas.bg", innerClip, _interaction == InteractionMode.PanningCanvas ? UiCursorKind.Hand : UiCursorKind.Arrow);

        // Low-contrast subtle dot grid in screen space
        CanvasViewport.DrawDotGrid(g, t, innerClip, _zoom, _panX, _panY);

        // Compute App Node layout & ports BEFORE drawing wires so endpoints are 100% exact on frame 0
        var forwardIds = GetForwardTargetIds(app);
        bool showMic = ShowMic;
        _wires.Clear();
        if (_sources.Count == 0)
        {
            _appNodeHeight = ComputeAppNodeHeight(app, forwardIds.Count, showMic);
            ComputeAppNodePorts(app, forwardIds, showMic);
            BuildCanvasWires(t, app, forwardIds, showMic);
        }
        else
        {
            foreach (var c in _sources) ComputeAppNodePorts(c.App, c.Forwards, c.Mic, c);
            foreach (var c in _sources) BuildCanvasWires(t, c.App, c.Forwards, c.Mic, c);
        }

        // Unified World Transform (Pan + Zoom)
        float tx = CanvasOriginX;
        float ty = CanvasOriginY;
        g.PushTransform(D2dMatrix3x2.ScaleTranslate(_zoom, tx, ty));
        hit.PushTransform(_zoom, tx, ty);

        // 1. Unified Wire Layer (strictly underneath all nodes!)
        RenderWireLayer(g, t, hit);

        // 2. Low-contrast partition headers (Playback above, Microphone strictly below)
        var appBounds = new UiRect(_appNodeX, _appNodeY, AppsCanvasMetrics.AppNodeWidth, _appNodeHeight);
        if (_sources.Count == 0 && _orderedRenderNodes.Count > 0 && AppsCanvasLayoutEngine.TryGetSectionHeaderRect(_orderedRenderNodes, _orderedCaptureNodes, appBounds, out var outLblRect))
        {
            g.DrawIcon(UiIcon.Speaker, new UiRect(outLblRect.X, outLblRect.CenterY - 6f, 12f, 12f), t.TextSecondary.WithAlphaFraction(0.8f), 1.6f);
            g.DrawText(L10n.T("Apps.Output"), new UiRect(outLblRect.X + 16f, outLblRect.Y, outLblRect.Width - 16f, 18f),
                t.TextSecondary.WithAlphaFraction(0.85f), 11f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        }
        if (_sources.Count == 0 && showMic && _orderedCaptureNodes.Count > 0 && AppsCanvasLayoutEngine.TryGetSectionHeaderRect(_orderedCaptureNodes, _orderedRenderNodes, appBounds, out var micLblRect))
        {
            g.DrawIcon(UiIcon.Microphone, new UiRect(micLblRect.X, micLblRect.CenterY - 6f, 12f, 12f), AppsCanvasPalette.MicWireColor(t), 1.7f);
            g.DrawText(L10n.T("Apps.Input"), new UiRect(micLblRect.X + 16f, micLblRect.Y, micLblRect.Width - 16f, 18f),
                t.TextSecondary, 11f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        }

        // 3. Draw cards and register their hit regions in the same order.
        var activeOutputs = DisplayedOutputs;
        string? nativeId = GetDisplayedNativeOutputId(app);
        bool draggingCard = _interaction == InteractionMode.DraggingNode && _dragMoved;
        CanvasDeviceNode? draggedDevice = null;
        if (draggingCard && _dragNodeKey is { } key) _deviceNodes.TryGetValue(key, out draggedDevice);

        void DrawCard(CanvasDeviceNode? node)
        {
            if (node == null)
            {
                if (_sources.Count == 0) RenderAppNode(g, t, hit, app, forwardIds, showMic);
                else foreach (var c in _sources)
                    if (!draggingCard || c != _dragSource) RenderAppNode(g, t, hit, c.App, c.Forwards, c.Mic, c);
                return;
            }
            bool playback = node.Flow == Flow.Render;
            if (!playback && !showMic) return;
            bool connected = playback ? activeOutputs.Contains(node.DeviceId, IdCmp)
                : !app.IsExternal && IdCmp.Equals(DisplayedInput, node.DeviceId);
            bool isNative = connected && (!playback || IdCmp.Equals(node.DeviceId, nativeId));
            if (_sources.Count > 0)
            {
                connected = isNative = false;
                foreach (var wire in _wires)
                {
                    if (!IdCmp.Equals(wire.DeviceId, node.DeviceId) ||
                        (wire.Kind == CanvasWireKind.MicrophoneInput) == playback) continue;
                    connected = true;
                    if (wire.Kind != CanvasWireKind.CaptureForward) isNative = true;
                }
            }
            RenderDeviceNode(g, t, hit, node, connected, isNative);
        }

        bool liftCard = draggingCard && (_dragNodeKey == null || draggedDevice != null);
        foreach (var node in _canvasCardOrder)
            if (!liftCard || node != draggedDevice) DrawCard(node);
        if (liftCard) DrawCard(draggedDevice);
        if (draggingCard && _dragSource is { } moving)
            RenderAppNode(g, t, hit, moving.App, moving.Forwards, moving.Mic, moving);

        // 4. Active Wire-Drag Preview Curve (only once pointer passes drag threshold)
        if (_interaction == InteractionMode.DraggingWire && _dragMoved)
            RenderDraggingWirePreview(g, t);

        hit.PopTransform();
        g.PopTransform();

        // 5. Floating Canvas Toolbar (Screen-space overlay, crisp at any zoom)
        RenderCanvasToolbar(g, t, hit, innerClip);

        hit.PopClip();
        g.PopClip();
    }

    private float GetOuterPortHitReach() =>
        Math.Clamp(16f / MathF.Max(0.25f, _zoom), AppsCanvasMetrics.PortHitRadius, 26f);

    private float GetAppPortHitHalfY() =>
        // Keep vertical hit radius <= 16.5 world units so adjacent Native / Forward / '+' ports (34u apart) never overlap
        Math.Clamp(13f / MathF.Max(0.25f, _zoom), AppsCanvasMetrics.PortHitRadius, 16.5f);

    private UiRect GetDeviceDropRect(CanvasDeviceNode node)
    {
        float leftPad = GetOuterPortHitReach() + 2f;
        return new UiRect(node.X - leftPad, node.Y - 6f, node.Width + leftPad + 6f, node.Height + 12f);
    }

    private UiRect GetAppDropRect(SourceCard? source = null)
    {
        if (source != null) return source.Bounds.Deflate(-GetOuterPortHitReach() - 4, -6);
        float rightPad = GetOuterPortHitReach() + 4f;
        return new UiRect(_appNodeX - 10f, _appNodeY - 10f, AppsCanvasMetrics.AppNodeWidth + 10f + rightPad, _appNodeHeight + 20f);
    }

    private RenderDeviceDropKind ResolveRenderDeviceDropTarget(float wx, float wy, out string? forwardDeviceId, SourceCard? source = null)
    {
        var p = source?.Ports ?? _mainPorts;
        forwardDeviceId = null;
        if (_selectedApp == null) return RenderDeviceDropKind.None;

        float outerX = GetOuterPortHitReach() + 4f;
        float snapY = GetAppPortHitHalfY() + 1f;
        bool HitsAppPort(UiPoint p) =>
            wx >= p.X - 16f && wx <= p.X + outerX && MathF.Abs(wy - p.Y) <= snapY;

        // 1. Direct hits on specific App Node right-edge ports take highest priority
        if (p.MicZone.Contains(wx, wy)) return RenderDeviceDropKind.None;
        if (_wireOriginKind == WireDragOriginKind.RenderDevicePort && AudioGroup.IsTarget(_wireOriginDeviceId))
            return source is { Bus: false } && (HitsAppPort(p.Native) || p.MasterZone.Contains(wx, wy))
                ? RenderDeviceDropKind.Native : RenderDeviceDropKind.None;
        if (HitsAppPort(p.Native))
            return RenderDeviceDropKind.Native;

        foreach (var pair in p.Forwards)
        {
            if (HitsAppPort(pair.Value))
            {
                forwardDeviceId = pair.Key;
                return RenderDeviceDropKind.ForwardRow;
            }
        }

        if (HitsAppPort(p.Add))
            return RenderDeviceDropKind.AddOutput;

        // 2. Fallback to broad drop zones across the App Node card + right-edge port band
        if (p.MasterZone.Contains(wx, wy))
            return RenderDeviceDropKind.Native;

        if (p.ForwardZone.Contains(wx, wy) || GetAppDropRect(source).Contains(wx, wy))
            return RenderDeviceDropKind.AddOutput;

        return RenderDeviceDropKind.None;
    }

    private bool IsCaptureDeviceDropOnApp(float wx, float wy, SourceCard? source = null)
    {
        var p = source?.Ports ?? _mainPorts;
        if (source != null ? !source.Mic : _selectedApp == null || _selectedApp.IsExternal || !ShowMic) return false;
        float outerX = GetOuterPortHitReach() + 4f;
        float snapY = GetAppPortHitHalfY() + 1f;
        if (AudioGroup.IsTarget(_wireOriginDeviceId) &&
            (source?.Member == null || !IdCmp.Equals(source.Group?.Target, _wireOriginDeviceId))) return false;
        if (wx >= p.Mic.X - 16f && wx <= p.Mic.X + outerX && MathF.Abs(wy - p.Mic.Y) <= snapY)
            return true;
        return p.MicZone.Contains(wx, wy) || !AudioGroup.IsTarget(_wireOriginDeviceId) &&
            !p.MasterZone.Contains(wx, wy) && !p.ForwardZone.Contains(wx, wy) && GetAppDropRect(source).Contains(wx, wy);
    }

    private void ComputeAppNodePorts(AudioAppInfo app, List<string> forwardIds, bool showMic, SourceCard? source = null)
    {
        var p = source?.Ports ?? _mainPorts;
        p.Forwards.Clear();
        float x = source?.X ?? _appNodeX, y = source?.Y ?? _appNodeY;
        float width = source?.Width ?? AppsCanvasMetrics.AppNodeWidth;
        float right = x + width;
        bool bus = source?.Bus == true;
        float pad = GetOuterPortHitReach() + 4;
        float master = y + MasterRowTop;
        p.Native = new(right, master + 16);
        if (bus) p.Inlet = new(x, p.Native.Y);
        p.MasterZone = new(x, y, width + pad, master + 34 - y);
        float top = master + 34;
        for (int i = 0; i < forwardIds.Count; i++)
            p.Forwards[forwardIds[i]] = new(right, top + i * 54 + 25);
        float row = top + forwardIds.Count * 54;
        p.Add = new(right, row + 16);
        p.AddBounds = new(right - 10, row + 6, 20, 20);
        p.ForwardZone = new(x, top, width + pad, row - top + 32);
        if (showMic && !app.IsExternal)
        {
            p.Mic = new(right, row + 51);
            if (bus) p.MicOut = new(x, p.Mic.Y);
            p.MicZone = new(x, row + 32, width + pad, 38);
        }
        else p.MicZone = default;
    }

    private static UiColor GroupWireColor(SourceCard group, UiThemePalette theme) =>
        AppsCanvasPalette.DeviceWireColor(theme, Flow.Render, group.App.Identity, false);

    private void BuildCanvasWires(UiThemePalette t, AudioAppInfo app, List<string> forwardIds, bool showMic, SourceCard? source = null)
    {
        var p = source?.Ports ?? _mainPorts;
        bool outputPending = source == null && _pendingOutputs != null;
        bool appOffline = app.IsExternalOffline;
        int appPid = !app.IsExternal && app.ProcessId > 0 ? (int)app.ProcessId : 0;
        string? nativeId = source == null ? GetDisplayedNativeOutputId(app) : source.Primary;
        if (nativeId != null)
        {
            var key = DeviceNodeKey(Flow.Render, nativeId);
            var device = _deviceNodes.GetValueOrDefault(key);
            var group = GroupCard(nativeId);
            var nativeDiag = appPid > 0 ? AudioDiagnostics.GetWireFlags(appPid, nativeId, isForwardWire: false) : AudioDiagnosticFlags.None;
            if ((device?.PortCenter ?? group?.Ports.Inlet) is { } inlet)
                _wires.Add(new CanvasWire
                {
                    Key = source?.Id(key) ?? key, SourceKey = source?.Key,
                    Kind = CanvasWireKind.NativeOutput, DeviceId = nativeId,
                    X0 = p.Native.X, Y0 = p.Native.Y, X1 = inlet.X, Y1 = inlet.Y,
                    Color = device?.WireColor ?? GroupWireColor(group!, t),
                    Pending = outputPending, Unavailable = appOffline || device is { IsAvailable: false },
                    Diagnostic = nativeDiag,
                    DiagnosticTooltip = nativeDiag != AudioDiagnosticFlags.None ? AudioDiagnostics.FormatTooltip(nativeDiag) : null,
                });
        }

        // Capture forwarding wires (dashed)
        for (int i = 0; i < forwardIds.Count; i++)
        {
            string fid = forwardIds[i];
            if (source?.Standby.Contains(fid) == true) continue;
            if (!_deviceNodes.TryGetValue(DeviceNodeKey(Flow.Render, fid), out var devNode)) continue;
            if (!p.Forwards.TryGetValue(fid, out var port)) continue;
            var gain = source?.Gain(fid) ?? GetForwardGain(fid);
            var fwdDiag = appPid > 0 ? AudioDiagnostics.GetWireFlags(appPid, fid, isForwardWire: true) : AudioDiagnosticFlags.None;
            _wires.Add(new CanvasWire
            {
                Key = source?.Id(devNode.NodeKey) ?? devNode.NodeKey, SourceKey = source?.Key,
                Kind = CanvasWireKind.CaptureForward,
                DeviceId = fid,
                X0 = port.X,
                Y0 = port.Y,
                X1 = devNode.PortCenter.X,
                Y1 = devNode.PortCenter.Y,
                Color = devNode.WireColor,
                Dashed = true,
                Pending = outputPending,
                Unavailable = appOffline || !devNode.IsAvailable || gain.Muted,
                Diagnostic = fwdDiag,
                DiagnosticTooltip = fwdDiag != AudioDiagnosticFlags.None ? AudioDiagnostics.FormatTooltip(fwdDiag) : null,
            });
        }

        // Capture uses the same geometry, with the arrow pointing toward the app.
        var input = source == null ? DisplayedInput : source.Input;
        if (!showMic || app.IsExternal || input == null) return;
        string micKey = DeviceNodeKey(Flow.Capture, input);
        var micNode = _deviceNodes.GetValueOrDefault(micKey);
        var shared = GroupCard(input);
        if ((micNode?.PortCenter ?? shared?.Ports.MicOut) is { } micPort)
            _wires.Add(new CanvasWire
            {
                Key = source?.Id(micKey) ?? micKey, SourceKey = source?.Key,
                Kind = CanvasWireKind.MicrophoneInput, DeviceId = input,
                X0 = p.Mic.X, Y0 = p.Mic.Y, X1 = micPort.X, Y1 = micPort.Y,
                Color = AppsCanvasPalette.MicWireColor(t),
                Pending = _pendingInput != null && app.Identity == _selectedIdentity,
                Unavailable = appOffline || micNode is { IsAvailable: false } or { Muted: true }
            });
    }

    private readonly List<UiRect> _wireObstacles = [];

    private void RenderWireLayer(D2dTarget g, UiThemePalette t, UiHitMap hit)
    {
        _wireObstacles.Clear();
        if (_sources.Count == 0)
            _wireObstacles.Add(new(_appNodeX, _appNodeY, AppsCanvasMetrics.AppNodeWidth, _appNodeHeight));
        foreach (var source in _sources) _wireObstacles.Add(source.Bounds);
        foreach (var device in _orderedRenderNodes) _wireObstacles.Add(device.Bounds);
        foreach (var device in _orderedCaptureNodes) _wireObstacles.Add(device.Bounds);

        int count = _wires.Count;
        Span<nint> geometries = count <= 64 ? stackalloc nint[count] : new nint[count];
        _wireCache.UpdateFrame(_wireObstacles, _wires, geometries);
        for (int i = 0; i < count; i++)
        {
            var wire = _wires[i];
            bool hot = _hoveredWireKey == wire.Key;
            float alpha = wire.Pending ? 0.48f : wire.Unavailable ? 0.36f : hot ? 1f : 0.88f;
            float width = (wire.Kind == CanvasWireKind.NativeOutput ? 2.4f : 2.15f) + (hot ? 0.8f : 0f);
            UiColor col = wire.Color.WithAlphaFraction(alpha);

            g.DrawGeometry(geometries[i], col, width, wire.Dashed);
            CanvasWireGeometryCache.DrawWireChevron(g, wire, col, strokeWidth: hot ? 2.2f : 1.85f);

#if SONICROUTE_PLUGINS
            if (PluginUi.Active && PluginUi.Shared("canvas.wire.badge").Any())
            {
                var point=CanvasWireGeometryCache.GetWireMidpoint(wire);
                PluginPainter.Shared(_actions.OwnerWindow,g,t,new(point.X-32,point.Y-28,64,20),"canvas.wire.badge",wire.Key,_canvasRect);
            }
#endif
            if (wire.Diagnostic != AudioDiagnosticFlags.None)
            {
                var mid = CanvasWireGeometryCache.GetWireMidpoint(wire);
                DrawDiagnosticPill(g, t, hit, "canvas.wire.diag:" + wire.Key, mid, wire.Diagnostic, wire.DiagnosticTooltip);
            }
        }
    }

    private static UiColor DiagnosticTone(UiThemePalette t, AudioDiagnosticFlags flags) =>
        AudioDiagnostics.IsErrorSeverity(flags)
            ? t.Fail
            : (t.IsDark ? UiColor.FromRgb(0xF5, 0xB8, 0x41) : UiColor.FromRgb(0xD9, 0x77, 0x06));

    private static void DrawDiagnosticPill(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiPoint center, AudioDiagnosticFlags flags, string? tooltip)
    {
        string label = AudioDiagnostics.FormatShortBadge(flags);
        if (string.IsNullOrEmpty(label)) return;
        float textW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily, 9.5f, 600, 96f, 16f, false).Width);
        float pillW = MathF.Min(78f, MathF.Max(34f, textW + 18f));
        const float pillH = 18f;
        var rect = new UiRect(center.X - pillW * 0.5f, center.Y - pillH * 0.5f, pillW, pillH);
        var tone = DiagnosticTone(t, flags);
        hit.Add(id, rect, UiCursorKind.Arrow, tooltip);
        g.FillRoundedRect(rect, 9f, t.SurfaceBg);
        g.FillRoundedRect(rect, 9f, tone.WithAlpha(t.IsDark ? (byte)42 : (byte)28));
        g.DrawRoundedRect(rect, 9f, tone.WithAlpha(200), 1f);
        g.FillEllipse(rect.X + 7f, rect.CenterY, 2.6f, 2.6f, tone);
        g.DrawText(label, new UiRect(rect.X + 12f, rect.Y, rect.Width - 15f, rect.Height), tone, 9.5f, 600,
            UiTextAlign.Center, UiVertAlign.Center);
    }

    private void RenderDraggingWirePreview(D2dTarget g, UiThemePalette t)
    {
        float x0, y0, x1, y1;
        bool dashed = _wireDragDashed;
        if (_wireOriginKind is WireDragOriginKind.RenderDevicePort or WireDragOriginKind.CaptureDevicePort)
        {
            if (_wireCursorWorld.X <= _wireOriginWorld.X)
            {
                x0 = _wireCursorWorld.X; y0 = _wireCursorWorld.Y;
                x1 = _wireOriginWorld.X; y1 = _wireOriginWorld.Y;
            }
            else
            {
                x0 = _wireOriginWorld.X; y0 = _wireOriginWorld.Y;
                x1 = _wireCursorWorld.X; y1 = _wireCursorWorld.Y;
            }

            if (_wireDropInCanvas && _wireOriginKind == WireDragOriginKind.RenderDevicePort)
            {
                var dropKind = ResolveRenderDeviceDropTarget(_wireCursorWorld.X, _wireCursorWorld.Y, out _, SourceAt(_wireCursorWorld.X, _wireCursorWorld.Y));
                if (dropKind is RenderDeviceDropKind.ForwardRow or RenderDeviceDropKind.AddOutput)
                    dashed = true;
                else if (dropKind == RenderDeviceDropKind.Native)
                    dashed = false;
            }
        }
        else
        {
            x0 = _wireOriginWorld.X; y0 = _wireOriginWorld.Y;
            x1 = _wireCursorWorld.X; y1 = _wireCursorWorld.Y;
        }
        CanvasWireGeometryCache.ComputeControlPoints(x0, y0, x1, y1, out float cx1, out float cy1, out float cx2, out float cy2);
        g.DrawCubicBezier(x0, y0, cx1, cy1, cx2, cy2, x1, y1, _wireDragColor.WithAlphaFraction(0.85f), 2.3f, dashed);
        g.FillEllipse(_wireCursorWorld.X, _wireCursorWorld.Y, 4.5f, 4.5f, _wireDragColor);
    }

    private void RenderAppNode(D2dTarget g, UiThemePalette t, UiHitMap hit, AudioAppInfo app, List<string> forwardIds, bool showMic, SourceCard? source = null)
    {
        var p = source?.Ports ?? _mainPorts;
        string Id(string control) => source?.Id(control) ?? control;
        bool bus = source?.Bus == true;
        var card = source?.Bounds ?? new UiRect(_appNodeX, _appNodeY, AppsCanvasMetrics.AppNodeWidth, _appNodeHeight);
        string? procName = app.ProcessName;
        bool hasProc = !string.IsNullOrWhiteSpace(procName);
        bool outputReady = source != null || _outputChoicesIdentity == app.Identity && !app.IsExternalOffline;
        float appPortOuter = GetOuterPortHitReach();
        float appPortRy = GetAppPortHitHalfY();
        const float appPortInner = 12f; // Never overlaps forward-row '×' button (card.Right - 16) or volume percentage text

        // Determine exact live drop target when dragging a wire from a device port onto the App Node
        RenderDeviceDropKind renderDropTarget = RenderDeviceDropKind.None;
        string? renderDropFwdId = null;
        bool micDropHot = false;
        if (_interaction == InteractionMode.DraggingWire && _dragMoved)
        {
            if (_wireDropInCanvas && _wireOriginKind == WireDragOriginKind.RenderDevicePort)
                renderDropTarget = ResolveRenderDeviceDropTarget(_wireCursorWorld.X, _wireCursorWorld.Y, out renderDropFwdId, source);
            else if (_wireDropInCanvas && _wireOriginKind == WireDragOriginKind.CaptureDevicePort)
                micDropHot = IsCaptureDeviceDropOnApp(_wireCursorWorld.X, _wireCursorWorld.Y, source);
            else if (_wireDropInCanvas && _wireOriginKind == WireDragOriginKind.MicPort &&
                bus && source?.Input != null && _dragSource?.Member != null && _dragSource.Group?.Id == app.AudioGroupId)
                micDropHot = GetAppDropRect(source).Contains(_wireCursorWorld.X, _wireCursorWorld.Y);
        }

        // Subtle clean elevation shadow
        g.FillRoundedRect(card.Offset(0f, 3f), AppsCanvasMetrics.NodeCornerRadius, new UiColor(0, 0, 0, t.IsDark ? (byte)55 : (byte)18));
        g.FillRoundedRect(card, AppsCanvasMetrics.NodeCornerRadius, t.SurfaceBg);

        bool wireHoverApp = renderDropTarget != RenderDeviceDropKind.None || micDropHot ||
            _interaction == InteractionMode.DraggingWire && _dragMoved && _wireDropInCanvas &&
            bus && _dragSource is { Bus: false } && _wireOriginKind == WireDragOriginKind.NativePort &&
            GetAppDropRect(source).Contains(_wireCursorWorld.X, _wireCursorWorld.Y);
        UiColor borderCol = wireHoverApp || (_interaction == InteractionMode.DraggingNode && _dragNodeKey == source?.Key)
            ? t.Accent : t.Border;
        if (bus && !wireHoverApp && source != null && UiColor.TryParseHex(source.Group?.Color, out var accent))
            borderCol = accent.WithAlpha(180);
        g.DrawRoundedRect(card, AppsCanvasMetrics.NodeCornerRadius, borderCol, wireHoverApp || bus ? 1.6f : 1.1f);

        // Register node drag body FIRST so inner interactive controls take priority in UiHitMap
        hit.Add(Id("canvas.node.app"), card, UiCursorKind.Arrow);

        float pad = 12f;
        float x = card.X + pad;
        float w = card.Width - pad * 2f;
        float y = card.Y + 12;

        // --- 1. App Header ---
        var iconTile = new UiRect(x, y, 40, 40);
        var logical = bus ? Groups.Find(app.AudioGroupId) : null;
        g.FillRoundedRect(iconTile, 9f, UiColor.TryParseHex(logical?.Color, out var groupColor)
            ? groupColor.WithAlpha(66) : t.SurfaceAlt);
        g.DrawRoundedRect(iconTile, 9f, t.Border, 1f);
        DrawAppIcon(g, t, app, iconTile.Deflate(6f));
        if (hasProc || logical != null)
            hit.Add(Id("canvas.app.icon"), iconTile, UiCursorKind.Hand, L10n.T(bus ? "Group.IconHint" : "AppIcons.Hint"));

        var moreBtn = new UiRect(card.Right - pad - 26f, y, 26f, 26f);
        p.More = moreBtn;
        UiPrimitives.DrawGhostIconButton(g, t, hit, Id("canvas.app.more"), moreBtn, UiIcon.More, 15f, tooltip: L10n.T("Auto.More"));
        _clicks[Id("canvas.app.more")] = () =>
        {
            if (app.IsExternalOffline && source?.Member != null) ShowSourceMenu(source, WorldToScreen(p.More));
            else ShowAppContextMenu(app, WorldToScreen(p.More));
        };

        float titleX = iconTile.Right + 10f;
        float titleMaxW = MathF.Max(40f, moreBtn.X - titleX - 28f);
        string titleText = GetAppDisplayLabel(app);
        float measuredW = MathF.Min(titleMaxW, D2dSharedContext.Instance.MeasureText(titleText, UiMetrics.FontFamily, 14.5f, 600, titleMaxW, 24f, false).Width + 4f);
        p.Rename = new UiRect(titleX, y, MathF.Max(80f, MathF.Min(titleMaxW + 20f, moreBtn.X - titleX - 6f)), 24f);

        if (source is { Bus: true } && _pendingGroupRename != null) ScheduleGroupRename(source);
        if (_actions.ActiveInlineEditTag == Id("apps.rename"))
        {
            UiPrimitives.DrawTextBox(g, t, hit, Id("apps.rename"), p.Rename, titleText, focused: true, fontSize: 13f);
        }
        else
        {
            var titleBox = new UiRect(titleX, y, titleMaxW, 22f);
            g.DrawText(titleText, titleBox, t.TextPrimary, 14.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            var editBtn = new UiRect(titleX + measuredW + 2f, y - 1f, 22f, 22f);
            UiPrimitives.DrawGhostIconButton(g, t, hit, Id("apps.rename"), editBtn, UiIcon.Edit, 12.5f, enabled: hasProc || logical != null, tooltip: L10n.T("Apps.RenameHint"));
            if (hasProc || logical != null) _clicks[Id("apps.rename")] = () => RenameCard(app);
        }

        // PID / process / session status line (keep compact without awkward truncation; full status in tooltip)
        string pidPart = logical != null ? L10n.T("Group.Members") + " · " + logical.Members.Length :
            app.IsExternalOffline ? L10n.T("Group.Offline") : app.IsExternal
            ? (app.SourceLabel ?? "")
            : $"PID {(int)app.ProcessId} · {app.ProcessName ?? "?"}";
        string statusPart = logical != null ? Groups.Status(logical.Id).Text :
            source?.Member is { } m && Groups.Error(m.Key) is { Length: > 0 } reason
                ? reason == "unsupported" ? L10n.T("Group.Unsupported") : reason : app.IsExternalOffline
            ? L10n.T("Phone.Disconnected")
            : app.HasActiveSession ? L10n.T("Apps.AudioActive") : L10n.T("Apps.AudioInactive");
        UiColor statusColor = app.IsExternalOffline ? t.TextSecondary : app.HasActiveSession ? t.Success : t.TextSecondary;
        if (logical != null) statusColor = Groups.Status(logical.Id).Success ? groupColor : t.Fail;
        float metaY = y + 24f;
        var appDiag = !app.IsExternal && app.ProcessId > 0
            ? AudioDiagnostics.GetProcessFlags((int)app.ProcessId)
            : AudioDiagnosticFlags.None;
        float diagBadgeW = 0f;
        if (appDiag != AudioDiagnosticFlags.None)
        {
            string badgeText = AudioDiagnostics.FormatShortBadge(appDiag);
            float bw = MathF.Min(72f, MathF.Max(30f, MathF.Ceiling(D2dSharedContext.Instance.MeasureText(badgeText, UiMetrics.FontFamily, 9.5f, 600, 72f, 15f, false).Width) + 14f));
            var badgeRect = new UiRect(card.Right - pad - bw, metaY, bw, 15f);
            var tone = DiagnosticTone(t, appDiag);
            g.FillRoundedRect(badgeRect, 7.5f, tone.WithAlpha(t.IsDark ? (byte)42 : (byte)28));
            g.DrawRoundedRect(badgeRect, 7.5f, tone.WithAlpha(185), 0.9f);
            g.DrawText(badgeText, badgeRect.Deflate(4f, 0f), tone, 9.5f, 600, UiTextAlign.Center, UiVertAlign.Center);
            hit.Add(Id("canvas.app.diag"), badgeRect, UiCursorKind.Arrow, AudioDiagnostics.FormatTooltip(appDiag));
            diagBadgeW = bw + 6f;
        }
        var metaRect = new UiRect(titleX, metaY, MathF.Max(40f, card.Right - pad - titleX - diagBadgeW), 15f);
        g.FillEllipse(titleX + 3.5f, metaY + 7.5f, 3.2f, 3.2f, statusColor);
        g.DrawText(pidPart, new UiRect(titleX + 11f, metaY, MathF.Max(30f, metaRect.Width - 11f), 15f),
            t.TextSecondary, 10.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        hit.Add(Id("canvas.app.meta"), metaRect, UiCursorKind.Arrow, $"{pidPart}\n{statusPart}");

        if (bus && source != null)
            DrawPort(g, t, hit, Id("canvas.port.inlet"), p.Inlet, GroupWireColor(source, t),
                connected: logical?.Members.Length > 0, dashed: false, emphasized: wireHoverApp,
                hitLeft: appPortOuter, hitRight: 10, hitY: appPortRy,
                tooltip: L10n.T("Group.Inlet") + " · " + titleText);

        y = card.Y + CardHeaderHeight;
        g.DrawLine(card.X + 10f, y, card.Right - 10f, y, t.Border, 1f, roundCaps: false);
        y += 8f;

        // --- 2. Playback Output & App Master Volume (Native Output Port right-aligned to Master Volume!) ---
        string? nativeId = source == null ? GetDisplayedNativeOutputId(app) : source.Primary;
        string nativeName = nativeId != null ? DeviceLabel(nativeId, Flow.Render) : L10n.T("Ov.Unset");
        bool switching = _pendingOutputs != null && app.Identity == _selectedIdentity;
        string outLabel = L10n.T("Apps.Output");
        float outLblW = MathF.Min(w * 0.62f, UiPrimitives.MeasureTextWidth(outLabel, 11f, 600) + 4f);
        g.DrawText(outLabel, new UiRect(x, y, outLblW, 16f), t.TextSecondary, 11f, 600);
        float outDevX = x + outLblW + 6f;
        g.DrawText(switching ? L10n.T("Apps.Canvas.SwitchingShort") : UiPrimitives.ShortDeviceName(nativeName),
            new UiRect(outDevX, y, MathF.Max(24f, x + w - outDevX), 16f),
            switching ? t.Accent : t.TextSecondary, 10.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        y = card.Y + MasterRowTop;

        int volume = source?.Volume ?? _selectedVolume;
        bool muted = source?.Muted ?? _selectedMuted;
        bool volumeKnown = volume >= 0;
        bool volReady = volumeKnown && !app.IsExternalOffline;
        int shownVol = _interaction == InteractionMode.DraggingAppVolume && _dragSource == source ? _dragVolumeVal : Math.Max(0, volume);

        // Highlight drop zone when dragging a render device port over master volume or native port
        bool nativeDropHot = renderDropTarget == RenderDeviceDropKind.Native;
        if (nativeDropHot)
        {
            g.FillRoundedRect(new UiRect(x - 4f, y - 2f, w + 8f, 34f), 8f, t.NavSelected);
        }

        var muteBtn = new UiRect(x, y + 3f, 28f, 26f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, Id("canvas.app.mute"), muteBtn, "",
            enabled: volReady, radius: 6f,
            icon: muted ? UiIcon.SpeakerMuted : UiIcon.Speaker,
            active: muted,
            tooltip: L10n.T(muted ? "Auto.MuteOff" : "Auto.MuteOn"));
        if (volReady) _clicks[Id("canvas.app.mute")] = () => ToggleCardMute(source);

        var pctRect = new UiRect(x + w - 38f, y, 36f, 32f);
        g.DrawText(volumeKnown ? $"{shownVol}%" : "—", pctRect, volReady ? t.TextPrimary : t.TextSecondary,
            12f, 600, UiTextAlign.Trailing, UiVertAlign.Center, wrap: false, ellipsis: false);

        var masterSliderRect = new UiRect(muteBtn.Right + 6f, y, MathF.Max(40f, pctRect.X - muteBtn.Right - 10f), 32f);
        _sliderWorldRects[Id("canvas.app.vol")] = masterSliderRect;
        bool showPeak = logical != null && logical.Id == VisibleGroup?.Id && _actions.Config.ShowAppPeakMeter;
        float peak = showPeak ? _groupPeak : 0f;
#if SONICROUTE_PHONE
        if (_externalPeakSourceId != null && _externalPeakSourceId == app.ExternalSourceId)
        {
            showPeak = true;
            peak = _externalPeak;
        }
#endif
        UiPrimitives.DrawVolumeSlider(g, t, hit, Id("canvas.app.vol"), masterSliderRect,
            volumeKnown ? shownVol / 100f : 0f, peak, muted, showPeak: showPeak,
            enabled: volReady, compact: true, dimUnavailable: app.IsExternalOffline);
        if (hit.AccessibilityEnabled)
            hit.DescribeVolume(Id("canvas.app.vol"), masterSliderRect, titleText, volReady, volumeKnown ? shownVol : null,
                app.ExternalSourceId ?? app.Identity, (_, value) => { SetCardVolume(source, (int)Math.Round(value)); _actions.Host.FlushVolumeWrites(); });

        // Native output port directly to the right of App Master Volume row
        UiColor nativePortColor = nativeDropHot
            ? _wireDragColor
            : nativeId != null && _deviceNodes.TryGetValue(DeviceNodeKey(Flow.Render, nativeId), out var natDev)
                ? natDev.WireColor
                : GroupCard(nativeId) is { } groupCard ? GroupWireColor(groupCard, t) : t.Border;
        DrawPort(g, t, hit, Id("canvas.port.native"), p.Native, nativePortColor,
            connected: nativeId != null, dashed: false, emphasized: nativeDropHot,
            hitLeft: appPortInner, hitRight: appPortOuter, hitY: appPortRy,
            tooltip: $"{L10n.T("Apps.Canvas.NativeBadge")}: {nativeName}\n{L10n.T(bus || source == null && Groups.All.Length == 0 ? "Apps.Canvas.PortDragHint" : "Group.OutputHint")}");

        y += 34f;

        // --- 3. Capture Forwarding Rows (Independent volume, mute, port per forwarded target) ---
        if (renderDropTarget == RenderDeviceDropKind.AddOutput)
        {
            g.FillRoundedRect(new UiRect(x - 4f, y - 2f, w + 8f, MathF.Max(34f, forwardIds.Count * 54f + 34f)), 8f, t.Overlay);
        }

        for (int i = 0; i < forwardIds.Count; i++)
        {
            string fid = forwardIds[i];
            var devNode = _deviceNodes.GetValueOrDefault(DeviceNodeKey(Flow.Render, fid));
            UiColor fwdColor = devNode?.WireColor ?? t.Accent;
            string fwdName = devNode?.PrimaryName ?? DeviceLabel(fid, Flow.Render);
            var gain = source?.Gain(fid) ?? GetForwardGain(fid);
            int fwdVol = gain.VolumePercent;
            bool standby = source?.Standby.Contains(fid) == true;
            bool fwdReady = !standby && outputReady && (devNode?.IsAvailable ?? true);
            bool canSetLimit = fwdReady && _pendingOutputs == null && (source != null || ProductAudio.SupportsMirrorVolumeLimit(app, fid));
            bool fwdDropHot = renderDropTarget == RenderDeviceDropKind.ForwardRow && renderDropFwdId != null && IdCmp.Equals(renderDropFwdId, fid);

            var subRow = new UiRect(x, y + 2f, w, 48f);
            g.FillRoundedRect(subRow, 8f, fwdDropHot ? t.NavSelected : t.SurfaceAlt);
            g.DrawRoundedRect(subRow, 8f, fwdDropHot ? _wireDragColor : t.Border, fwdDropHot ? 1.3f : 0.8f);
            string? limitHint = canSetLimit ? string.Format(L10n.T("Apps.Canvas.ForwardVolumeLimitHint"), gain.MaximumVolumePercent) : null;
            if (canSetLimit) hit.Add(Id(ForwardRowPrefix + fid), subRow, UiCursorKind.Arrow, limitHint);

            // Top line: color dot + name + remove button
            g.FillEllipse(subRow.X + 9f, subRow.Y + 11f, 3.2f, 3.2f, fwdColor);
            var removeBtn = new UiRect(subRow.Right - 22f, subRow.Y + 3f, 18f, 18f);
            string remId = Id("canvas.fwd.remove:" + fid);
            UiPrimitives.DrawGhostIconButton(g, t, hit, remId, removeBtn, UiIcon.Close, 9.5f, enabled: outputReady, tooltip: L10n.T("Apps.Canvas.DisconnectOne"));
            string capturedFid = fid;
            if (outputReady) _clicks[remId] = () => { if (source != null) SetCardForward(source, capturedFid, null); else DisconnectOutputDevice(app, capturedFid); };

            string badgeStr = L10n.T("Apps.Canvas.ForwardBadge");
            float badgeW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(badgeStr, UiMetrics.FontFamily, 9.5f, 600, 96f, 16f, false).Width) + 16f;
            var tagR = new UiRect(removeBtn.X - 4f - badgeW, subRow.Y + 4f, badgeW, 15f);
            UiPrimitives.DrawBadge(g, t, tagR, badgeStr, t.SurfaceBg, t.TextSecondary, fontSize: 9.5f);

            g.DrawText(fwdName, new UiRect(subRow.X + 17f, subRow.Y + 3f, MathF.Max(20f, tagR.X - subRow.X - 21f), 17f),
                t.TextPrimary, 11.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);

            if (standby)
            {
                g.DrawText(L10n.T("Group.ForwardStandby"), new UiRect(subRow.X + 8f, subRow.Y + 21f, w - 16f, 24f),
                    t.TextSecondary, 10.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                y += 54f;
                continue;
            }

            // Bottom line: independent forwarding mute + slider + pct (NO peak bar)
            float ctrlY = subRow.Y + 21f;
            var fMuteR = new UiRect(subRow.X + 6f, ctrlY + 2f, 24f, 22f);
            string fMuteId = Id("canvas.fwd.mute:" + fid);
            UiPrimitives.DrawGhostIconButton(g, t, hit, fMuteId, fMuteR,
                gain.Muted ? UiIcon.SpeakerMuted : UiIcon.Speaker, 12.5f,
                iconColor: gain.Muted ? t.Fail : t.TextSecondary, active: gain.Muted, enabled: fwdReady,
                tooltip: L10n.T(gain.Muted ? "Auto.MuteOff" : "Auto.MuteOn"));
            if (fwdReady) _clicks[fMuteId] = () => SetCardGain(source, capturedFid, toggle: true);

            var fPctR = new UiRect(subRow.Right - 38f, ctrlY, 33f, 26f);
            g.DrawText($"{fwdVol}%", fPctR, fwdReady ? t.TextPrimary : t.TextSecondary, 11f, 600, UiTextAlign.Trailing, UiVertAlign.Center, wrap: false, ellipsis: false);

            var fSliderR = new UiRect(fMuteR.Right + 4f, ctrlY, MathF.Max(30f, fPctR.X - fMuteR.Right - 6f), 26f);
            string fSliderId = Id(ForwardSliderPrefix + fid);
            _sliderWorldRects[fSliderId] = fSliderR;
            if (canSetLimit && _actions.ActiveInlineEditTag is { } editorId
                && IdCmp.Equals(editorId, Id(ForwardLimitEditorPrefix + fid)))
            {
                UiPrimitives.DrawTextBox(g, t, hit, editorId, fSliderR, "",
                    placeholder: L10n.T("Apps.Canvas.ForwardVolumeLimit"), focused: true, fontSize: 11f, centered: true);
            }
            else
            {
                UiPrimitives.DrawVolumeSlider(g, t, hit, fSliderId, fSliderR,
                    (float)fwdVol / gain.MaximumVolumePercent, 0f, gain.Muted, showPeak: false, enabled: fwdReady, compact: true,
                    tooltip: limitHint);
                if (hit.AccessibilityEnabled)
                    hit.DescribeVolume(fSliderId, fSliderR, fwdName, fwdReady, fwdVol, app.ExternalSourceId ?? app.Identity,
                        (_, value) => SetCardGain(source, capturedFid, (int)Math.Round(value)), maximum: gain.MaximumVolumePercent);
            }

            // Forwarding port on right edge of App Node
            if (p.Forwards.TryGetValue(fid, out var fwdPort))
            {
                DrawPort(g, t, hit, Id("canvas.port.fwd:" + fid), fwdPort, fwdDropHot ? _wireDragColor : fwdColor,
                    connected: true, dashed: true, emphasized: fwdDropHot,
                    hitLeft: appPortInner, hitRight: appPortOuter, hitY: appPortRy,
                    tooltip: $"{L10n.T("Apps.Canvas.ForwardBadge")}: {fwdName}\n{L10n.T("Apps.Canvas.PortDragHint")}");
            }

            y += 54f;
        }

        // --- 4. Right-Edge Draggable '+' Output Endpoint (vertically aligned with native & forwarding ports) ---
        bool plusOpen = _popupSource == source && _outputPopup is { IsDisposed: false, IsVisible: true };
        bool plusDragging = _dragSource == source && _interaction == InteractionMode.DraggingWire && _wireOriginKind == WireDragOriginKind.AddOutputPort;
        bool plusDropHot = renderDropTarget == RenderDeviceDropKind.AddOutput;
        float plusCenterY = p.Add.Y;
        string addOutputShort = L10n.T("Apps.Canvas.AddOutputShort");
        if (outputReady)
        {
            // Cover both the right-edge circular '+' port and its full adjacent right-aligned trigger label
            float addLblW = UiPrimitives.MeasureTextWidth(addOutputShort, 10.5f, 600);
            float labelHitLeft = MathF.Max(x, x + w - 10f - addLblW - 8f);
            float labelHitW = MathF.Max(82f, p.Add.X - 10f - labelHitLeft);
            var labelHit = new UiRect(labelHitLeft, y + 3f, labelHitW, 26f);
            hit.Add(Id("canvas.port.addOutput"), labelHit, UiCursorKind.Hand, L10n.T("Apps.Canvas.AddOutputHint"));
            hit.Add(Id("canvas.port.addOutput"),
                new UiRect(p.Add.X - 14f, plusCenterY - appPortRy, 14f + appPortOuter, appPortRy * 2f),
                UiCursorKind.Hand, L10n.T("Apps.Canvas.AddOutputHint"));
        }
        bool plusHot = outputReady && (plusOpen || plusDragging || plusDropHot || hit.IsHover(Id("canvas.port.addOutput")));
        UiColor addLabelCol = !outputReady ? t.TextSecondary.WithAlphaFraction(0.35f)
            : plusHot ? t.Accent : t.TextSecondary.WithAlphaFraction(0.75f);
        g.DrawText(addOutputShort,
            new UiRect(x, y + 5f, w - 10f, 22f),
            addLabelCol, 10.5f, plusHot ? 600 : 400, UiTextAlign.Trailing, UiVertAlign.Center);

        float pr = plusHot ? AppsCanvasMetrics.AddPortRadius + 1f : AppsCanvasMetrics.AddPortRadius;
        UiColor plusBg = !outputReady ? t.SurfaceAlt.WithAlphaFraction(0.55f)
            : plusOpen || plusDragging || plusDropHot ? t.NavSelected : plusHot ? t.NavHover : t.SurfaceAlt;
        UiColor plusBorder = !outputReady ? t.Border.WithAlphaFraction(0.5f)
            : plusHot ? t.Accent : t.Border;
        UiColor plusFg = !outputReady ? t.TextSecondary.WithAlphaFraction(0.45f)
            : plusHot ? t.Accent : t.TextPrimary;
        // Clean halo separating the circular '+' endpoint from the card right border
        g.FillEllipse(p.Add.X, plusCenterY, pr + 2.2f, pr + 2.2f, t.SurfaceBg);
        g.FillEllipse(p.Add.X, plusCenterY, pr, pr, plusBg);
        g.DrawEllipse(p.Add.X, plusCenterY, pr - 0.5f, pr - 0.5f, plusBorder, plusHot ? 1.4f : 1.15f);
        var plusGlyph = new UiRect(p.Add.X - 4.5f, plusCenterY - 4.5f, 9f, 9f);
        g.DrawIcon(UiIcon.Plus, plusGlyph, plusFg, 1.85f);

        y += 32f;

        if (showMic && !app.IsExternal)
        {
            var ink = AppsCanvasPalette.MicWireColor(t);
            string? input = source == null ? DisplayedInput : source.Input;
            string label = input == null ? L10n.T("Ov.Unset") : DeviceLabel(input, Flow.Capture);
            string tooltip = $"{L10n.T("Apps.Input")}: {label}\n{L10n.T("Apps.Canvas.MicPortDragHint")}";
            var row = new UiRect(x, p.Mic.Y - 14, w, 28);
            g.DrawLine(card.X + 10, y + 2, card.Right - 10, y + 2, t.Border, 1, roundCaps: false);
            if (micDropHot) g.FillRoundedRect(row, 7, t.NavSelected);
            g.DrawIcon(UiIcon.Microphone, new(x, p.Mic.Y - 6, 12, 12), ink, 1.7f);
            string inLabel = L10n.T("Apps.Input");
            float inLblW = MathF.Min(w * 0.62f - 16f, UiPrimitives.MeasureTextWidth(inLabel, 11f, 600) + 4f);
            g.DrawText(inLabel, new(x + 16, row.Y, inLblW, 28), t.TextSecondary, 11, 600);
            float inDevX = x + 16 + inLblW + 6f;
            g.DrawText(UiPrimitives.ShortDeviceName(label), new(inDevX, row.Y, MathF.Max(24f, x + w - inDevX), 28),
                input == null ? t.TextSecondary : ink, 11, 500, UiTextAlign.Trailing, UiVertAlign.Center);
            hit.Add(Id("canvas.mic.row"), row, UiCursorKind.Hand, tooltip);
            _clicks[Id("canvas.mic.row")] = () => OpenPortPicker(source, Flow.Capture);
            DrawPort(g, t, hit, Id("canvas.port.mic"), p.Mic, ink, input != null, false, micDropHot,
                appPortInner, appPortOuter, appPortRy, tooltip);
            if (bus && input != null)
                DrawPort(g, t, hit, Id("canvas.port.micOut"), p.MicOut, ink,
                    logical?.Members.Any(m => m.Input == null && !m.Key.StartsWith("ext:", StringComparison.Ordinal)) == true,
                    false, micDropHot, appPortOuter, appPortInner, appPortRy,
                    L10n.T("Apps.Input") + " · " + titleText);
            y += 38f;
        }
        if (bus) return;

        // --- 6. Quick Controls (directly visible inside App Node) ---
        g.DrawLine(card.X + 10f, y + 2f, card.Right - 10f, y + 2f, t.Border, 1f, roundCaps: false);
        y += 10f;

        bool disableAuto = hasProc && _actions.Config.DisabledAutoSwitchApps.Contains(procName!, IdCmp);
        var sw1Row = new UiRect(x, y, w, 26f);
        if (hasProc) hit.Add(Id("apps.ctrl.disableAuto"), sw1Row, UiCursorKind.Hand);
        g.DrawText(L10n.T("Apps.DisableAuto"), new UiRect(sw1Row.X, sw1Row.Y, sw1Row.Width - 42f, sw1Row.Height),
            hasProc ? t.TextPrimary : t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        UiPrimitives.DrawSwitch(g, t, hit, Id("apps.ctrl.disableAuto"), new UiRect(sw1Row.Right - 36f, sw1Row.CenterY - 12f, 34f, 24f), disableAuto, hasProc);
        if (hasProc) _clicks[Id("apps.ctrl.disableAuto")] = () => ToggleDisableAutoSwitch(app);

        y += 28f;

        bool showInPanel = !hasProc || !_actions.Config.HiddenPanelApps.Contains(procName!, IdCmp);
        var sw2Row = new UiRect(x, y, w, 26f);
        if (hasProc) hit.Add(Id("apps.ctrl.showPanel"), sw2Row, UiCursorKind.Hand);
        g.DrawText(L10n.T("Apps.PanelVisible"), new UiRect(sw2Row.X, sw2Row.Y, sw2Row.Width - 42f, sw2Row.Height),
            hasProc ? t.TextPrimary : t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        UiPrimitives.DrawSwitch(g, t, hit, Id("apps.ctrl.showPanel"), new UiRect(sw2Row.Right - 36f, sw2Row.CenterY - 12f, 34f, 24f), showInPanel, hasProc);
        if (hasProc) _clicks[Id("apps.ctrl.showPanel")] = () => ToggleShowInQuickPanel(app);
#if SONICROUTE_PLUGINS
        PluginPainter.Shared(_actions.OwnerWindow,g,t,card,"canvas.node.overlay",app.Identity,_canvasRect,overlay: true);
#endif
    }

    private void RenderDeviceNode(D2dTarget g, UiThemePalette t, UiHitMap hit, CanvasDeviceNode node, bool connected, bool isNative)
    {
        var card = node.Bounds;
        bool draggingThis = _interaction == InteractionMode.DraggingNode && IdCmp.Equals(_dragNodeKey, node.NodeKey);
        bool wireCompatible = _interaction == InteractionMode.DraggingWire && _dragMoved && IsWireCompatibleWithDevice(node);
        bool wireTargetHot = _wireDropInCanvas && wireCompatible && GetDeviceDropRect(node).Contains(_wireCursorWorld.X, _wireCursorWorld.Y);

        g.FillRoundedRect(card.Offset(0f, 2.5f), AppsCanvasMetrics.NodeCornerRadius, new UiColor(0, 0, 0, t.IsDark ? (byte)45 : (byte)15));
        g.FillRoundedRect(card, AppsCanvasMetrics.NodeCornerRadius, t.SurfaceBg);

        UiColor borderCol = wireTargetHot || draggingThis
            ? node.WireColor
            : connected
                ? node.WireColor.WithAlphaFraction(t.IsDark ? 0.65f : 0.72f)
                : t.Border;
        g.DrawRoundedRect(card, AppsCanvasMetrics.NodeCornerRadius, borderCol, wireTargetHot || draggingThis ? 1.6f : (connected ? 1.25f : 1f));

        // Node body hit rect FIRST
        hit.Add("canvas.node.dev:" + node.NodeKey, card, UiCursorKind.Arrow);

        float pad = 10f;
        float x = card.X + pad + 4f; // slight left clearance for connection port
        float y = card.Y + 10f;

        // Device Icon Tile
        var iconTile = new UiRect(x, y + 2f, 30f, 30f);
        g.FillRoundedRect(iconTile, 8f, connected ? node.WireColor.WithAlphaFraction(t.IsDark ? 0.20f : 0.14f) : t.SurfaceAlt);
        g.DrawIcon(node.Icon, iconTile.Deflate(6.5f), connected ? node.WireColor : t.TextSecondary, 1.7f);

        // More button
        var moreBtn = new UiRect(card.Right - pad - 24f, y, 24f, 24f);
        string moreId = "canvas.dev.more:" + node.NodeKey;
        UiPrimitives.DrawGhostIconButton(g, t, hit, moreId, moreBtn, UiIcon.More, 14f, tooltip: L10n.T("Auto.More"));
        _clicks[moreId] = () => ShowDeviceMoreMenu(node, WorldToScreen(moreBtn));

        // Optional default badge
        float rightLimit = moreBtn.X - 4f;
        if (node.IsActualWindowsDefault)
        {
            string defTxt = L10n.T("Qp.DefaultOutputBadge");
            float defW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(defTxt, UiMetrics.FontFamily, 9.5f, 600, 96f, 16f, false).Width) + 16f;
            var defR = new UiRect(rightLimit - defW, y + 4f, defW, 16f);
            UiPrimitives.DrawBadge(g, t, defR, defTxt, t.NavSelected, t.Accent, fontSize: 9.5f);
            rightLimit = defR.X - 4f;
        }

        // Primary & Secondary Name
        float textX = iconTile.Right + 8f;
        float nameW = MathF.Max(20f, rightLimit - textX);
        float subW = MathF.Max(20f, moreBtn.X - 4f - textX);
        string renameTag = "canvas.dev.rename:" + node.NodeKey;
        if (_actions.ActiveInlineEditTag == renameTag)
        {
            UiPrimitives.DrawTextBox(g, t, hit, renameTag, new UiRect(textX, y, MathF.Max(40f, moreBtn.X - 4f - textX), 24f),
                node.PrimaryName, focused: true, fontSize: 12f);
        }
        else
        {
            var titleRect = new UiRect(textX, y, nameW, 18f);
            g.DrawText(node.PrimaryName, titleRect, node.IsAvailable ? t.TextPrimary : t.TextSecondary,
                12.5f, connected ? 600 : 400, UiTextAlign.Leading, UiVertAlign.Center);
            hit.Add("canvas.dev.tip:" + node.NodeKey, new UiRect(textX, y, subW, 34f), UiCursorKind.Arrow, node.FullTooltip);
        }

        if (!string.IsNullOrEmpty(node.SecondaryName))
        {
            g.DrawText(node.SecondaryName, new UiRect(textX, y + 18f, subW, 15f),
                t.TextSecondary, 10.25f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }

        // System Volume Row (real Windows endpoints only; remote phone outputs show concise remote status)
        float volY = card.Y + 48f;
        if (node.IsPhoneOutput)
        {
            string remoteHint = L10n.T("Apps.Canvas.RemoteDeviceHint");
            var hintRect = new UiRect(x, volY - 4f, card.Width - pad * 2f - 4f, 26f);
            float hintFont = UiPrimitives.MeasureTextWidth(remoteHint, 10.5f, 400) > hintRect.Width ? 9.8f : 10.5f;
            g.DrawText(remoteHint, hintRect, t.TextSecondary, hintFont, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
            if (UiPrimitives.MeasureTextWidth(remoteHint, hintFont, 400) > hintRect.Width)
                hit.Add("canvas.dev.remotehint:" + node.NodeKey, hintRect, UiCursorKind.Arrow, remoteHint);
        }
        else
        {
            var muteR = new UiRect(x, volY + 4f, 26f, 24f);
            string muteId = "canvas.dev.mute:" + node.NodeKey;
            UiIcon spkIcon = node.Flow == Flow.Capture
                ? (node.Muted ? UiIcon.MicMuted : UiIcon.Microphone)
                : (node.Muted ? UiIcon.SpeakerMuted : UiIcon.Speaker);
            UiPrimitives.DrawGhostIconButton(g, t, hit, muteId, muteR, spkIcon, 13.5f,
                iconColor: node.Muted ? t.Fail : t.TextSecondary, active: node.Muted, enabled: node.IsAvailable,
                tooltip: L10n.T(node.Muted ? "Auto.MuteOff" : "Auto.MuteOn"));
            if (node.IsAvailable) _clicks[muteId] = () => ToggleDeviceMute(node);

            var pctR = new UiRect(card.Right - pad - 36f, volY, 36f, 32f);
            int shownVol = (_interaction == InteractionMode.DraggingDeviceVolume && IdCmp.Equals(_dragDeviceNodeKey, node.NodeKey))
                ? _dragVolumeVal : node.Volume;
            g.DrawText(node.IsAvailable ? $"{shownVol}%" : "—", pctR,
                node.IsAvailable ? t.TextPrimary : t.TextSecondary, 11.5f, 600, UiTextAlign.Trailing, UiVertAlign.Center, wrap: false, ellipsis: false);

            var sliderR = new UiRect(muteR.Right + 4f, volY, MathF.Max(30f, pctR.X - muteR.Right - 6f), 32f);
            string sliderId = "canvas.dev.vol:" + node.NodeKey;
            _sliderWorldRects[sliderId] = sliderR;
            // Section 3.4: NO peak meter bars!
            UiPrimitives.DrawVolumeSlider(g, t, hit, sliderId, sliderR,
                node.IsAvailable ? shownVol / 100f : 0f, 0f, node.Muted, showPeak: false,
                enabled: node.IsAvailable, compact: true, dimUnavailable: !node.IsAvailable);
            if (hit.AccessibilityEnabled)
                hit.DescribeVolume(sliderId, sliderR, node.PrimaryName, node.IsAvailable, node.IsAvailable ? shownVol : null,
                    node.DeviceId, (_, value) => { ApplyDeviceSliderVolume(node, (int)Math.Round(value)); _actions.Host.FlushVolumeWrites(); });
        }

#if SONICROUTE_PLUGINS
        PluginPainter.Shared(_actions.OwnerWindow,g,t,card,"canvas.node.overlay",node.DeviceId,_canvasRect,overlay: true);
#endif
        // Left-edge connection port: extend generously to the left at low zoom, cap right inside card at 12u so mute button (card.X + 14) is never overlapped
        float devPortOuter = GetOuterPortHitReach();
        float devPortY = MathF.Min(20f, devPortOuter);
        DrawPort(g, t, hit, "canvas.port.dev:" + node.NodeKey, node.PortCenter, node.WireColor,
            connected: connected, dashed: connected && !isNative && node.Flow == Flow.Render,
            emphasized: wireTargetHot,
            hitLeft: devPortOuter, hitRight: 12f, hitY: devPortY,
            tooltip: connected
                ? $"{node.PrimaryName}\n{L10n.T("Apps.Canvas.DevicePortConnectedHint")}"
                : $"{node.PrimaryName}\n{L10n.T("Apps.Canvas.DevicePortConnectHint")}");
    }

    private static void DrawPort(
        D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiPoint center, UiColor color,
        bool connected, bool dashed, bool emphasized = false,
        float hitLeft = AppsCanvasMetrics.PortHitRadius,
        float hitRight = AppsCanvasMetrics.PortHitRadius,
        float hitY = AppsCanvasMetrics.PortHitRadius,
        string? tooltip = null)
    {
        hit.Add(id, new UiRect(center.X - hitLeft, center.Y - hitY, hitLeft + hitRight, hitY * 2f), UiCursorKind.Hand, tooltip);
        bool hot = emphasized || hit.IsHover(id);
        float r = hot ? AppsCanvasMetrics.PortRadius + 1.5f : AppsCanvasMetrics.PortRadius;

        // Outer halo for clean separation from node border
        g.FillEllipse(center.X, center.Y, r + 2f, r + 2f, t.SurfaceBg);

        if (connected || hot)
        {
            g.FillEllipse(center.X, center.Y, r, r, color);
            if (dashed)
                g.FillEllipse(center.X, center.Y, r * 0.45f, r * 0.45f, t.SurfaceBg);
            else
                g.FillEllipse(center.X, center.Y, r * 0.36f, r * 0.36f, t.OnAccent);
        }
        else
        {
            g.FillEllipse(center.X, center.Y, r - 0.5f, r - 0.5f, t.SurfaceAlt);
            g.DrawEllipse(center.X, center.Y, r - 0.5f, r - 0.5f, t.Border, 1.4f);
        }
    }

    private void RenderCanvasToolbar(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect clip)
    {
        string zoomText = $"{(int)MathF.Round(_zoom * 100f)}%";
        const float btnS = 26f;
        const float zoomW = 42f;
        float barW = 6f + btnS * 3f + 4f + 9f + btnS + zoomW + btnS + 6f;
        float barH = 32f;
        var bar = _canvasToolbarRect = new UiRect(clip.Right - 12f - barW, clip.Y + 10f, barW, barH);

        g.FillRoundedRect(bar.Offset(0f, 1.5f), 9f, new UiColor(0, 0, 0, t.IsDark ? (byte)40 : (byte)14));
        g.FillRoundedRect(bar, 9f, t.SurfaceBg.WithAlphaFraction(0.95f));
        g.DrawRoundedRect(bar, 9f, t.Border, 1f);

        float bx = bar.X + 4f;
        float by = bar.Y + 3f;

        UiPrimitives.DrawGhostIconButton(g, t, hit, "canvas.tool.arrange", new UiRect(bx, by, btnS, btnS),
            UiIcon.AutoArrange, 14f, tooltip: L10n.T("Apps.Canvas.AutoArrange"));
        _clicks["canvas.tool.arrange"] = () =>
        {
            ArrangeNodesDefault(fitViewport: true);
            ScheduleCanvasLayoutSave();
            _actions.Invalidate();
        };
        bx += btnS + 2f;

        UiPrimitives.DrawGhostIconButton(g, t, hit, "canvas.tool.fit", new UiRect(bx, by, btnS, btnS),
            UiIcon.FitCanvas, 13.5f, tooltip: L10n.T("Apps.Canvas.FitCanvas"));
        _clicks["canvas.tool.fit"] = () =>
        {
            _autoSourceViewport = false;
            FitCanvasToViewport();
            ScheduleCanvasLayoutSave();
            _actions.Invalidate();
        };
        bx += btnS + 2f;

        UiPrimitives.DrawGhostIconButton(g, t, hit, "canvas.tool.reset", new UiRect(bx, by, btnS, btnS),
            UiIcon.Reset, 13.5f, tooltip: L10n.T("Apps.Canvas.ResetLayout"));
        _clicks["canvas.tool.reset"] = ResetCurrentAppCanvasLayout;
        bx += btnS + 5f;

        g.DrawLine(bx, bar.Y + 7f, bx, bar.Bottom - 7f, t.Border, 1f, roundCaps: false);
        bx += 5f;

        UiPrimitives.DrawGhostIconButton(g, t, hit, "canvas.tool.zoomOut", new UiRect(bx, by, btnS, btnS),
            UiIcon.Minus, 12f, enabled: _zoom > AppsCanvasMetrics.MinZoom + 0.01f, tooltip: L10n.T("Apps.Canvas.ZoomOut"));
        _clicks["canvas.tool.zoomOut"] = () => ZoomAtPoint(_canvasRect.CenterX, _canvasRect.CenterY, _zoom / 1.15f);
        bx += btnS;

        var zoomRect = new UiRect(bx, by, zoomW, btnS);
        hit.Add("canvas.tool.zoomReset", zoomRect, UiCursorKind.Hand, L10n.T("Apps.Canvas.ZoomReset"));
        if (hit.IsHover("canvas.tool.zoomReset")) g.FillRoundedRect(zoomRect, 6f, t.NavHover);
        g.DrawText(zoomText, zoomRect, t.TextPrimary, 11f, 600, UiTextAlign.Center, UiVertAlign.Center);
        _clicks["canvas.tool.zoomReset"] = () => ZoomAtPoint(_canvasRect.CenterX, _canvasRect.CenterY, 1f);
        bx += zoomW;

        UiPrimitives.DrawGhostIconButton(g, t, hit, "canvas.tool.zoomIn", new UiRect(bx, by, btnS, btnS),
            UiIcon.Plus, 12f, enabled: _zoom < AppsCanvasMetrics.MaxZoom - 0.01f, tooltip: L10n.T("Apps.Canvas.ZoomIn"));
        _clicks["canvas.tool.zoomIn"] = () => ZoomAtPoint(_canvasRect.CenterX, _canvasRect.CenterY, _zoom * 1.15f);
    }

    private void ZoomAtPoint(float screenX, float screenY, float targetZoom)
    {
        float next = Math.Clamp(targetZoom, AppsCanvasMetrics.MinZoom, AppsCanvasMetrics.MaxZoom);
        if (MathF.Abs(next - _zoom) < 0.001f) return;
        float worldX = ScreenToWorldX(screenX);
        float worldY = ScreenToWorldY(screenY);
        _autoSourceViewport = false;
        _zoom = next;
        _panX = screenX - _canvasRect.X - worldX * _zoom;
        _panY = screenY - _canvasRect.Y - worldY * _zoom;
        _actions.CloseInlineEdit(commit: true);
        ScheduleCanvasLayoutSave();
        _actions.Invalidate();
    }

    // --- Output Connection Continuous-Click Popup (Section 3.5) ---

    private void ToggleOutputConnectionPopup(SourceCard? source = null)
    {
        if (_outputPopup is { IsDisposed: false, IsVisible: true })
        {
            ClosePopups();
            _actions.Invalidate();
            return;
        }
        var app = source?.App ?? _selectedApp;
        if (app == null || source == null && (_outputChoicesIdentity != app.Identity || app.IsExternalOffline)) return;
        _popupSource = source;

        var (connectable, disconnectable) = BuildOutputPopupGroups(app, source);
        var anchor = WorldToScreen((source?.Ports ?? _mainPorts).AddBounds);
        _outputPopup = OutputConnectionPopupWindow.ShowFor(
            _actions.Theme,
            _actions.OwnerWindow,
            anchor,
            connectable,
            disconnectable,
            onConnect: deviceId =>
            {
                if (source == null && (_selectedApp?.Identity != app.Identity || _selectedApp.ExternalSourceId != app.ExternalSourceId)) return;
                if (AudioGroup.IsTarget(deviceId)) SetPrimary(source, deviceId);
                else SetForward(source, null, deviceId);
            },
            onDisconnect: deviceId =>
            {
                if (source != null)
                {
                    if (IdCmp.Equals(source.Primary, deviceId)) SetCardPrimary(source, null);
                    else SetCardForward(source, deviceId, null);
                }
                else if (_selectedApp is { } current && current.Identity == app.Identity && current.ExternalSourceId == app.ExternalSourceId)
                    DisconnectOutputDevice(current, deviceId);
            });
        _outputPopup.Closed += () =>
        {
            _outputPopup = null; _popupSource = null;
            if (_active) _actions.Invalidate();
        };
        _actions.Invalidate();
    }

    private void SyncOutputPopupIfOpen()
    {
        if (_outputPopup is not { IsDisposed: false, IsVisible: true } popup) return;
        var source = _popupSource;
        var app = source?.App ?? _selectedApp;
        if (app == null || source != null && !_sources.Contains(source) || source == null && (_outputChoicesIdentity != app.Identity || app.IsExternalOffline))
        {
            ClosePopups();
            return;
        }
        var (connectable, disconnectable) = BuildOutputPopupGroups(app, source);
        popup.RefreshItems(connectable, disconnectable);
    }

    private (List<OutputConnectionItem> Connectable, List<OutputConnectionItem> Disconnectable) BuildOutputPopupGroups(AudioAppInfo app, SourceCard? source = null)
    {
        var connectable = new List<OutputConnectionItem>();
        var disconnectable = new List<OutputConnectionItem>();
        var activeOutputs = source == null ? DisplayedOutputs : source.Forwards.Prepend(source.Primary).OfType<string>().ToArray();
        string? nativeId = source == null ? GetDisplayedNativeOutputId(app) : source.Primary;
        bool pending = _pendingOutputs != null;

        foreach (var node in _orderedRenderNodes)
        {
            bool connected = activeOutputs.Contains(node.DeviceId, IdCmp);
            bool isNative = connected && nativeId != null && IdCmp.Equals(node.DeviceId, nativeId);
            bool canDisconnect = connected && (!isNative || !AudioService.IsSystemDefault(node.DeviceId) || source == null && activeOutputs.Length > 1);
            var item = new OutputConnectionItem(
                DeviceId: node.DeviceId,
                PrimaryName: node.PrimaryName,
                SecondaryName: node.SecondaryName,
                FullTooltip: node.FullTooltip,
                Icon: node.Icon,
                AccentColor: node.WireColor,
                Connected: connected,
                IsNative: isNative,
                CanDisconnect: canDisconnect,
                IsPending: pending);

            if (!connected) connectable.Add(item);
            else if (canDisconnect) disconnectable.Add(item);
        }
        if (app.AudioGroupId == null)
            foreach (var choice in source?.Member != null ? Groups.All : Groups.TargetsFor(app))
            {
                bool connected = IdCmp.Equals(nativeId, choice.Target);
                var color = AppsCanvasPalette.DeviceWireColor(_actions.Theme, Flow.Render, choice.Target, false);
                var item = new OutputConnectionItem(choice.Target, Groups.Label(choice),
                    L10n.T("Apps.Canvas.NativeBadge"), choice.Name, UiIcon.Templates, color,
                    connected, true, connected, pending, ComboAppIcon.ForGroup(Groups.CustomIcon(choice)));
                (connected ? disconnectable : connectable).Add(item);
            }
        return (connectable, disconnectable);
    }

    private void ShowDeviceMoreMenu(CanvasDeviceNode node, UiRect anchorScreen)
    {
        var app = _selectedApp;
        var items = new List<UiMenuItem>();
        if (app != null && !app.IsExternalOffline)
        {
            if (node.Flow == Flow.Render)
            {
                var activeOutputs = DisplayedOutputs;
                bool connected = activeOutputs.Contains(node.DeviceId, IdCmp);
                string? nativeId = GetDisplayedNativeOutputId(app);
                bool isNative = connected && nativeId != null && IdCmp.Equals(node.DeviceId, nativeId);
                bool canDisconnect = connected && (activeOutputs.Length > 1 || !AudioService.IsSystemDefault(node.DeviceId));

                if (!isNative && (!node.IsPhoneOutput || app.IsExternal))
                {
                    items.Add(new UiMenuItem
                    {
                        Text = L10n.T("Apps.Canvas.SetAsNativeOutput"),
                        Icon = UiIcon.Link,
                        Click = () => SwitchNativeOutputDevice(app, node.DeviceId),
                    });
                }
                if (!connected && (!app.IsExternal || PlaybackSelection.IsMultiOutputExternal(_actions.Host.Audio, app)))
                {
                    items.Add(new UiMenuItem
                    {
                        Text = L10n.T("Apps.Canvas.AddCaptureForward"),
                        Icon = UiIcon.Plus,
                        Click = () => ConnectOutputDevice(app, node.DeviceId),
                    });
                }
                if (canDisconnect)
                {
                    items.Add(new UiMenuItem
                    {
                        Text = L10n.T("Apps.Canvas.DisconnectOne"),
                        Icon = UiIcon.Close,
                        Click = () => DisconnectOutputDevice(app, node.DeviceId),
                    });
                }
            }
            else if (!app.IsExternal)
            {
                bool connected = IdCmp.Equals(DisplayedInput, node.DeviceId);
                if (!connected)
                {
                    items.Add(new UiMenuItem
                    {
                        Text = L10n.T("Apps.Canvas.UseMicForApp"),
                        Icon = UiIcon.Microphone,
                        Click = () => SelectInputRoute(node.DeviceId),
                    });
                }
                else if (!AudioService.IsSystemDefault(node.DeviceId))
                {
                    items.Add(new UiMenuItem
                    {
                        Text = L10n.T("Apps.Canvas.DisconnectOne"),
                        Icon = UiIcon.Close,
                        Click = () => SelectInputRoute(AudioService.SystemDefaultInputDeviceId),
                    });
                }
            }
            if (items.Count > 0) items.Add(UiMenuItem.Separator());
        }

#if SONICROUTE_PLUGINS
        if (!node.IsSystemDefault && !node.IsPhoneOutput && !PluginHost.IsSink(node.DeviceId) && node.IsAvailable)
#else
        if (!node.IsSystemDefault && !node.IsPhoneOutput && node.IsAvailable)
#endif
        {
            items.Add(new UiMenuItem
            {
                Text = L10n.T(node.Flow == Flow.Render ? "Auto.ActionSystemOutput" : "Auto.ActionSystemInput"),
                Icon = UiIcon.Check,
                Checked = node.IsActualWindowsDefault,
                Click = () => SetWindowsSystemDefault(node),
            });
        }

        if (!node.IsPhoneOutput)
        {
            items.Add(new UiMenuItem
            {
                Text = L10n.T("Apps.Rename"),
                Icon = UiIcon.Edit,
                Click = () => BeginDeviceInlineRename(node),
            });
        }

        items.Add(new UiMenuItem
        {
            Text = L10n.T("Apps.Canvas.HideDevice"),
            Icon = UiIcon.Close,
            Click = () =>
            {
                _actions.Config.SetDeviceShown(node.Flow == Flow.Capture ? EDataFlow.eCapture : EDataFlow.eRender, node.PreferenceId, false);
                _actions.CommitSettings(notify: true);
            },
        });

        items.Add(UiMenuItem.Separator());

#if SONICROUTE_PHONE
        if (node.IsPhoneOutput)
        {
            string? profileId = FindPhoneProfileIdForOutput(node.DeviceId);
            items.Add(new UiMenuItem
            {
                Text = L10n.T("Phone.ConfigureTab"),
                Icon = UiIcon.Settings,
                Click = () => _actions.Host.OpenPhoneManagement(profileId ?? _actions.Host.Phone.Store.Profile.Id, airPlay: false),
            });
        }
        else
#endif
        {
            items.Add(new UiMenuItem
            {
                Text = L10n.T("Apps.Canvas.OpenDeviceSettings"),
                Icon = UiIcon.Settings,
                Click = () => _actions.NavigateTo(MainNavTab.Settings),
            });
        }

#if SONICROUTE_PLUGINS
        UiMenuItem.AddPlugin(items,"canvas.context_menu",node.DeviceId);
        UiMenuItem.AddPlugin(items,"device.context_menu",node.DeviceId);
#endif
        _actions.ShowMenu(anchorScreen, items);
    }

    private void SetWindowsSystemDefault(CanvasDeviceNode node)
    {
        var flow = node.Flow;
        string id = node.DeviceId;
        _actions.Host.SubmitPanelAudio(() =>
        {
            try
            {
                _actions.Host.Audio.SetDefault(flow, id);
                _actions.Host.NotifyAudioVisualChanged();
            }
            catch
            {
                _actions.Host.TryPost(() => _actions.ShowNotice(L10n.T("St.SysDefaultSetFail")));
            }
        });
    }

#if SONICROUTE_PHONE
    private string? FindPhoneProfileIdForOutput(string deviceId)
    {
        if (!AndroidOutputIdentity.TryParseDeviceId(deviceId, out string key, out _)) return null;
        var store = _actions.Host.Phone.Store;
        foreach (var p in store.Profiles)
        {
            if (p.LastDevice != null && IdCmp.Equals(AndroidDeviceIdentity.Key(p.LastDevice), key))
                return p.Id;
        }
        return null;
    }
#endif

    // --- Input Handling & Strict Gesture Isolation ---

    public bool OnPointerMove(float x, float y, bool leftDown)
    {
        if (_groupPress != null)
        {
            if (!leftDown) return EndGroupDrag(null);
            _groupPointer = new(x, y);
            if (_order.Pressed) _order.Move(y, Dock.Scroller, Dock.Viewport);
            return true;
        }
        if (leftDown && _dockResultsScroll.DragMove(y)) return true;

        if (_interaction != InteractionMode.None && !leftDown)
        {
            CancelCanvasInteraction(commitLayout: _interaction is InteractionMode.DraggingNode or InteractionMode.PanningCanvas);
            return true;
        }

        switch (_interaction)
        {
            case InteractionMode.DraggingAppVolume:
            {
                if (_sliderWorldRects.TryGetValue(_dragSource?.Id("canvas.app.vol") ?? "canvas.app.vol", out var sr))
                {
                    int next = UiPrimitives.VolumeSliderValueFromX(sr, ScreenToWorldX(x), compact: true);
                    if (next != _dragVolumeVal)
                    {
                        _dragVolumeVal = next;
                        SetCardVolume(_dragSource, next);
                    }
                }
                return true;
            }
            case InteractionMode.DraggingForwardVolume:
            {
                if (_dragForwardDeviceId is { } fid && _sliderWorldRects.TryGetValue(_dragSource?.Id(ForwardSliderPrefix + fid) ?? ForwardSliderPrefix + fid, out var sr))
                {
                    int next = UiPrimitives.VolumeSliderValueFromX(sr, ScreenToWorldX(x), compact: true,
                        maximum: (_dragSource?.Gain(fid) ?? GetForwardGain(fid)).MaximumVolumePercent);
                    if (next != _dragVolumeVal)
                    {
                        _dragVolumeVal = next;
                        SetCardGain(_dragSource, fid, next, persist: false);
                    }
                }
                return true;
            }
            case InteractionMode.DraggingDeviceVolume:
            {
                if (_dragDeviceNodeKey != null && _sliderWorldRects.TryGetValue("canvas.dev.vol:" + _dragDeviceNodeKey, out var sr)
                    && _deviceNodes.TryGetValue(_dragDeviceNodeKey, out var node))
                {
                    int next = UiPrimitives.VolumeSliderValueFromX(sr, ScreenToWorldX(x), compact: true);
                    if (next != _dragVolumeVal)
                    {
                        _dragVolumeVal = next;
                        ApplyDeviceSliderVolume(node, next);
                    }
                }
                return true;
            }
            case InteractionMode.DraggingNode:
            {
                bool wasMoving = _dragMoved;
                if (CanvasViewport.TryDrag(x, y, new(_dragStartScreenX, _dragStartScreenY), ref _dragMoved, out var delta))
                {
                    if (!wasMoving) _actions.CloseInlineEdit(commit: true);
                    float wx = _dragOrigX + delta.X / _zoom;
                    float wy = _dragOrigY + delta.Y / _zoom;
                    if (_dragSource is { } source) { source.X = wx; source.Y = wy; SyncPrimaryBounds(); }
                    else if (_dragNodeKey == null)
                    {
                        _appNodeX = wx;
                        _appNodeY = wy;
                    }
                    else if (_deviceNodes.TryGetValue(_dragNodeKey, out var node))
                    {
                        node.X = wx;
                        node.Y = wy;
                    }
                }
                return true;
            }
            case InteractionMode.PanningCanvas:
            {
                float dx = x - _dragStartScreenX;
                float dy = y - _dragStartScreenY;
                if (!_dragMoved && (MathF.Abs(dx) >= 2f || MathF.Abs(dy) >= 2f))
                {
                    _dragMoved = true;
                    _actions.CloseInlineEdit(commit: true);
                }
                if (_dragMoved)
                {
                    _panX = _dragOrigX + dx;
                    _panY = _dragOrigY + dy;
                }
                return true;
            }
            case InteractionMode.DraggingWire:
            {
                if (!_dragMoved && HasWireDragDistance(x, y))
                {
                    _dragMoved = true;
                    if (_wireOriginKind == WireDragOriginKind.AddOutputPort)
                        ClosePopups();
                }
                _wireDropInCanvas = IsWireDropInCanvas(x, y);
                _wireCursorWorld = new UiPoint(ScreenToWorldX(x), ScreenToWorldY(y));
                return true;
            }
        }

        // Hover hit-testing for wires when cursor is over blank canvas
        string? prevWire = _hoveredWireKey;
        if (_canvasRect.Contains(x, y) && !IsDockOverlayAt(x, y) && _wires.Count > 0)
        {
            _hoveredWireKey = HitTestWire(ScreenToWorldX(x), ScreenToWorldY(y))?.Key;
        }
        else
        {
            _hoveredWireKey = null;
        }
        return prevWire != _hoveredWireKey;
    }

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        string? originalId = targetId;
        var source = SourceByHit(ref targetId);
        var ports = source?.Ports ?? _mainPorts;
        var cardApp = source?.App ?? _selectedApp;
        bool routable = source != null || cardApp is { IsExternalOffline: false } && _outputChoicesIdentity == _selectedIdentity;
        bool overTools = _dockToolsOpen && _dockToolsRect.Contains(e.X, e.Y);
        if (_dockToolsOpen && !overTools && targetId != DockToolsId) CloseDockTools();
        if (e.Button == UiMouseButton.Right)
        {
            if (_interaction != InteractionMode.None)
            {
                CancelCanvasInteraction(commitLayout: false);
                return true;
            }
            var anchor = new UiRect(e.X, e.Y, 1f, 1f);
            if (targetId != null && _appRows.TryGetValue(targetId, out var clickedApp))
            {
                ResetDockHover();
                if (!_multiSelected.Contains(clickedApp.Identity)) SelectSingleApp(clickedApp);
                ShowAppContextMenu(clickedApp, anchor, fromAppList: true);
                return true;
            }
            if (overTools || targetId is DockToolsId or DockCreateGroupId) return true;
            if (targetId?.StartsWith("canvas.fwd.", StringComparison.Ordinal) == true)
            {
                int separator = targetId.IndexOf(':');
                if (separator >= 0 && ShowForwardVolumeLimitMenu(targetId[(separator + 1)..], new UiRect(e.X, e.Y, 1f, 1f), source))
                    return true;
            }
            if (source != null)
            {
                if (targetId == "canvas.app.icon" && !source.App.IsExternalOffline) ShowAppIconContextMenu(source.App, anchor);
                else ShowSourceMenu(source, anchor);
                return true;
            }
            if (targetId == "canvas.app.icon" && _selectedApp != null)
            {
                ShowAppIconContextMenu(_selectedApp, anchor);
                return true;
            }
            if (targetId is "canvas.node.app" or "canvas.app.meta" && _selectedApp != null)
            {
                ShowAppContextMenu(_selectedApp, anchor);
                return true;
            }
            if (targetId != null && (targetId.StartsWith("canvas.node.dev:", StringComparison.Ordinal) || targetId.StartsWith("canvas.dev.tip:", StringComparison.Ordinal)))
            {
                string devKey = targetId.StartsWith("canvas.node.dev:", StringComparison.Ordinal)
                    ? targetId["canvas.node.dev:".Length..]
                    : targetId["canvas.dev.tip:".Length..];
                if (_deviceNodes.TryGetValue(devKey, out var rDev))
                {
                    ShowDeviceMoreMenu(rDev, new UiRect(e.X, e.Y, 1f, 1f));
                    return true;
                }
            }
            if (_canvasRect.Contains(e.X, e.Y) && HitTestWire(ScreenToWorldX(e.X), ScreenToWorldY(e.Y)) is { } wire)
            {
                ShowWireContextMenu(wire);
                return true;
            }
            return false;
        }

        if (e.Button != UiMouseButton.Left) return false;
        _dragSource = source;

        if (targetId == "apps.results.scroll")
        {
            ResetDockHover();
            return _dockResultsScroll.BeginDrag(e.Y);
        }

        if (targetId != null && _appRows.TryGetValue(targetId, out var app))
        {
            if (app.AudioGroupId != null && !e.Ctrl && !e.Shift && targetId.StartsWith(DockItemPrefix, StringComparison.Ordinal))
            {
                BeginGroupDrag(app, e);
                return true;
            }
            if (!e.Ctrl && !e.Shift && targetId.StartsWith(DockResultPrefix, StringComparison.Ordinal))
                CloseDockTools();
            HandleAppRowClick(app, e.Ctrl, e.Shift);
            return true;
        }

        if (targetId == DockCreateGroupId)
        {
            // Pointer focus replaces keyboard focus on press. Keep the expanded
            // label under the pointer until the normal click is resolved on release.
            Dock.UpdateHover(targetId);
            return true;
        }
        if (ResetDockHover()) _actions.Invalidate();
        if (targetId == null) return false;

        // 1. Sliders (never drag node!)
        if (targetId == "canvas.app.vol" && cardApp is { IsExternalOffline: false } && (source?.Volume ?? _selectedVolume) >= 0
            && _sliderWorldRects.TryGetValue(originalId!, out var appSr))
        {
            _interaction = InteractionMode.DraggingAppVolume;
            _actions.Host.BeginVolumeDrag();
            _dragVolumeVal = UiPrimitives.VolumeSliderValueFromX(appSr, ScreenToWorldX(e.X), compact: true);
            SetCardVolume(source, _dragVolumeVal);
            return true;
        }

        if (targetId.StartsWith(ForwardSliderPrefix, StringComparison.Ordinal) && routable
            && _sliderWorldRects.TryGetValue(originalId!, out var fwdSr))
        {
            string fid = targetId[ForwardSliderPrefix.Length..];
            _interaction = InteractionMode.DraggingForwardVolume;
            _actions.Host.BeginVolumeDrag();
            _dragForwardDeviceId = fid;
            _dragVolumeVal = UiPrimitives.VolumeSliderValueFromX(fwdSr, ScreenToWorldX(e.X), compact: true,
                maximum: (source?.Gain(fid) ?? GetForwardGain(fid)).MaximumVolumePercent);
            SetCardGain(source, fid, _dragVolumeVal, persist: false);
            return true;
        }

        if (targetId.StartsWith("canvas.dev.vol:", StringComparison.Ordinal) && _sliderWorldRects.TryGetValue(targetId, out var devSr))
        {
            string nodeKey = targetId["canvas.dev.vol:".Length..];
            if (_deviceNodes.TryGetValue(nodeKey, out var node) && !node.IsPhoneOutput && node.IsAvailable)
            {
                _interaction = InteractionMode.DraggingDeviceVolume;
                _actions.Host.BeginVolumeDrag();
                _dragDeviceNodeKey = nodeKey;
                _dragVolumeVal = UiPrimitives.VolumeSliderValueFromX(devSr, ScreenToWorldX(e.X), compact: true);
                ApplyDeviceSliderVolume(node, _dragVolumeVal);
                return true;
            }
        }

        // 2. Connection Ports (wire dragging!)
        if (targetId == "canvas.port.inlet" && source is { Bus: true })
        {
            BeginWireDrag(WireDragOriginKind.RenderDevicePort, source.App.Identity, ports.Inlet,
                GroupWireColor(source, _actions.Theme), false, e.X, e.Y);
            return true;
        }
        if (targetId == "canvas.port.native" && routable)
        {
            BeginWireDrag(WireDragOriginKind.NativePort, null, ports.Native, _actions.Theme.Accent, dashed: false, e.X, e.Y);
            return true;
        }

        if (targetId.StartsWith("canvas.port.fwd:", StringComparison.Ordinal) && routable)
        {
            string fid = targetId["canvas.port.fwd:".Length..];
            if (ports.Forwards.TryGetValue(fid, out var port))
            {
                UiColor col = _deviceNodes.GetValueOrDefault(DeviceNodeKey(Flow.Render, fid))?.WireColor ?? _actions.Theme.Accent;
                BeginWireDrag(WireDragOriginKind.ForwardPort, fid, port, col, dashed: true, e.X, e.Y);
                return true;
            }
        }

        if (targetId == "canvas.port.addOutput" && routable)
        {
            BeginWireDrag(WireDragOriginKind.AddOutputPort, null, ports.Add, _actions.Theme.Accent, dashed: true, e.X, e.Y);
            return true;
        }

        if (targetId == "canvas.port.micOut" && source is { Bus: true, Input: not null })
        {
            BeginWireDrag(WireDragOriginKind.CaptureDevicePort, source.App.Identity, ports.MicOut,
                AppsCanvasPalette.MicWireColor(_actions.Theme), false, e.X, e.Y);
            return true;
        }
        if (targetId == "canvas.port.mic" && cardApp is { IsExternal: false } && ShowMic)
        {
            BeginWireDrag(WireDragOriginKind.MicPort, null, ports.Mic, AppsCanvasPalette.MicWireColor(_actions.Theme), dashed: false, e.X, e.Y);
            return true;
        }

        if (targetId.StartsWith("canvas.port.dev:", StringComparison.Ordinal) && _selectedApp is { IsExternalOffline: false })
        {
            string nodeKey = targetId["canvas.port.dev:".Length..];
            if (_deviceNodes.TryGetValue(nodeKey, out var node))
            {
                if (node.Flow == Flow.Render && _outputChoicesIdentity != _selectedIdentity) return false;
                if (node.Flow == Flow.Capture && _selectedApp.IsExternal && _sources.Count == 0) return false;
                bool isConnectedFwd = node.Flow == Flow.Render
                    && DisplayedOutputs.Contains(node.DeviceId, IdCmp)
                    && !IdCmp.Equals(GetDisplayedNativeOutputId(_selectedApp), node.DeviceId);
                BeginWireDrag(
                    node.Flow == Flow.Capture ? WireDragOriginKind.CaptureDevicePort : WireDragOriginKind.RenderDevicePort,
                    node.DeviceId, node.PortCenter, node.WireColor, dashed: isConnectedFwd, e.X, e.Y);
                return true;
            }
        }

        // 3. Node Body Dragging (ignore clicks on buttons/switches/combos/inputs!)
        if (targetId is "canvas.node.app" or "canvas.app.icon" or "canvas.app.meta"
            || targetId.StartsWith(ForwardRowPrefix, StringComparison.Ordinal))
        {
            _interaction = InteractionMode.DraggingNode;
            _dragNodeKey = source?.Key;
            _dragStartScreenX = e.X;
            _dragStartScreenY = e.Y;
            _dragOrigX = source?.X ?? _appNodeX;
            _dragOrigY = source?.Y ?? _appNodeY;
            _dragMoved = false;
            return true;
        }

        if (targetId.StartsWith("canvas.node.dev:", StringComparison.Ordinal) || targetId.StartsWith("canvas.dev.tip:", StringComparison.Ordinal))
        {
            string nodeKey = targetId.StartsWith("canvas.node.dev:", StringComparison.Ordinal)
                ? targetId["canvas.node.dev:".Length..]
                : targetId["canvas.dev.tip:".Length..];
            if (_deviceNodes.TryGetValue(nodeKey, out var node))
            {
                _interaction = InteractionMode.DraggingNode;
                _dragNodeKey = nodeKey;
                _dragStartScreenX = e.X;
                _dragStartScreenY = e.Y;
                _dragOrigX = node.X;
                _dragOrigY = node.Y;
                _dragMoved = false;
                return true;
            }
        }

        // 4. Blank Canvas Panning
        if (targetId == "canvas.bg")
        {
            _interaction = InteractionMode.PanningCanvas;
            _dragStartScreenX = e.X;
            _dragStartScreenY = e.Y;
            _dragOrigX = _panX;
            _dragOrigY = _panY;
            _dragMoved = false;
            return true;
        }

        return false;
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;

        if (_groupPress != null) return EndGroupDrag(e);
        if (_dockResultsScroll.Dragging)
        {
            _dockResultsScroll.EndDrag();
            return true;
        }

        var mode = _interaction;
        if (mode != InteractionMode.None)
        {
            switch (mode)
            {
                case InteractionMode.DraggingAppVolume:
                case InteractionMode.DraggingDeviceVolume:
                    _interaction = InteractionMode.None;
                    _dragDeviceNodeKey = null;
                    _dragSource = null;
                    _actions.Host.FlushVolumeWrites();
                    return true;

                case InteractionMode.DraggingForwardVolume:
                    CancelCanvasInteraction(commitLayout: false);
                    return true;

                case InteractionMode.DraggingNode:
                case InteractionMode.PanningCanvas:
                    bool moved = _dragMoved;
                    string? draggedKey = _dragNodeKey;
#if SONICROUTE_PLUGINS
                    if (moved && mode == InteractionMode.DraggingNode && PluginUi.Active && _actions.OwnerWindow is MainWindowShell shell)
                    {
                        var device = draggedKey != null ? _deviceNodes.GetValueOrDefault(draggedKey) : null;
                        string value = device?.DeviceId ?? _dragSource?.App.Identity ?? _selectedApp?.Identity ?? "";
                        if (shell.DropOnExtension(e.X, e.Y, device == null ? "app" : "device", value))
                        {
                            CancelCanvasInteraction(commitLayout: false);
                            return true;
                        }
                    }
#endif
                    _interaction = InteractionMode.None;
                    _dragNodeKey = null;
                    _dragSource = null;
                    _dragMoved = false;
                    if (moved)
                    {
                        _autoSourceViewport = false;
                        if (mode == InteractionMode.DraggingNode)
                            CommitCanvasCardDrag(draggedKey);
                        ScheduleCanvasLayoutSave();
                        return true;
                    }
                    break;

                case InteractionMode.DraggingWire:
                    bool wireDragged = _dragMoved || HasWireDragDistance(e.X, e.Y);
                    if (!(wireDragged && DropOnDock(e)) && IsWireDropInCanvas(e.X, e.Y))
                        CompleteWireDrag(ScreenToWorldX(e.X), ScreenToWorldY(e.Y), wireDragged);
                    _interaction = InteractionMode.None;
                    _wireOriginDeviceId = null;
                    _dragSource = null;
                    _dragMoved = false;
                    return true;
            }
        }

        _dragSource = null;
        if (clickId != null && _clicks.TryGetValue(clickId, out var click))
        {
            click();
            return true;
        }

        return false;
    }

    public bool ActivateFocused(UiPointerEventArgs e, string id)
    {
        string? local = id;
        var source = SourceByHit(ref local);
        if (local is "canvas.port.addOutput" or "canvas.port.native" or "canvas.port.mic")
        {
            if (local == "canvas.port.addOutput") ToggleOutputConnectionPopup(source);
            else OpenPortPicker(source, local == "canvas.port.mic" ? Flow.Capture : Flow.Render);
            return true;
        }
        if (!_appRows.TryGetValue(id, out var app)) return OnPointerUp(e, id);
        if (!e.Ctrl && !e.Shift && id.StartsWith(DockResultPrefix, StringComparison.Ordinal))
            CloseDockTools();
        HandleAppRowClick(app, e.Ctrl, e.Shift);
        return true;
    }

    public bool OnFocusedKey(string id, int vk)
    {
        string? local = id;
        var source = SourceByHit(ref local);
        id = local!;
        var volume = source?.Volume ?? _selectedVolume;
        if (id == "canvas.app.vol" && volume >= 0
            && ViewSliderKeys.TryChange(vk, volume, 0, 100, 1, 10, out double nextApp))
        {
            SetCardVolume(source, (int)nextApp);
            _actions.Host.FlushVolumeWrites();
            return true;
        }
        if (id.StartsWith(ForwardSliderPrefix, StringComparison.Ordinal) && _selectedApp is { IsExternalOffline: false })
        {
            string fid = id[ForwardSliderPrefix.Length..];
            var cur = source?.Gain(fid) ?? GetForwardGain(fid);
            if (ViewSliderKeys.TryChange(vk, cur.VolumePercent, 0, cur.MaximumVolumePercent, 1, 10, out double nextFwd))
            {
                SetCardGain(source, fid, (int)nextFwd);
                return true;
            }
        }
        if (id.StartsWith("canvas.dev.vol:", StringComparison.Ordinal))
        {
            string nodeKey = id["canvas.dev.vol:".Length..];
            if (_deviceNodes.TryGetValue(nodeKey, out var node) && !node.IsPhoneOutput && node.IsAvailable
                && ViewSliderKeys.TryChange(vk, node.Volume, 0, 100, 1, 10, out double nextDev))
            {
                ApplyDeviceSliderVolume(node, (int)nextDev);
                _actions.Host.FlushVolumeWrites();
                return true;
            }
        }
        return false;
    }

    public bool OnMouseWheel(float x, float y, float delta, bool horizontal)
    {
        if (horizontal || delta == 0f) return false;
        if (_interaction != InteractionMode.None) return true;
        if (_dockToolsOpen && _dockToolsRect.Contains(x, y))
        {
            if (!_dockResultsRect.Contains(x, y)) return false;
            float before = _dockResultsScroll.Offset;
            _dockResultsScroll.OnWheel(delta);
            return _dockResultsScroll.Offset != before;
        }
        if (Dock.HandlesWheel(_hit, x, y)) return Dock.Scroll(delta);

        if (!_canvasRect.Contains(x, y) || _activeCanvasAppKey == null) return false;
        // Use the same clipped, frontmost target as pointer and keyboard input.
        int step = Math.Clamp(_actions.Config.VolumeStep, 1, 20);
        int change = delta > 0 ? step : -step;
        string? target = _hit?.HitTest(x, y)?.Id;
        var source = SourceByHit(ref target);
        if (target == "canvas.app.vol")
            SetCardVolume(source, Math.Clamp((source?.Volume ?? _selectedVolume) + change, 0, 100));
        else if (target?.StartsWith(ForwardSliderPrefix, StringComparison.Ordinal) == true)
        {
            string id = target[ForwardSliderPrefix.Length..];
            var gain = source?.Gain(id) ?? GetForwardGain(id);
            SetCardGain(source, id, Math.Clamp(gain.VolumePercent + change, 0, gain.MaximumVolumePercent));
        }
        else if (target?.StartsWith("canvas.dev.vol:", StringComparison.Ordinal) == true
            && _deviceNodes.TryGetValue(target["canvas.dev.vol:".Length..], out var node))
            ApplyDeviceSliderVolume(node, Math.Clamp(node.Volume + change, 0, 100));
        else
            ZoomAtPoint(x, y, _zoom * (delta > 0 ? 1.12f : 1f / 1.12f));
        return true;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (!ctrl && !alt && (vk == 0x5D /*VK_APPS*/ || (shift && vk == 0x79 /*VK_F10*/))
            && _interaction == InteractionMode.None && _hit != null && _hit.TryGetFocus(out var target, out var bounds))
        {
            string? id = target.Id;
            var source = SourceByHit(ref id);
            if (id?.StartsWith(ForwardSliderPrefix, StringComparison.Ordinal) == true)
                return ShowForwardVolumeLimitMenu(id[ForwardSliderPrefix.Length..], bounds, source);
        }

        if (vk == 0x1B /*VK_ESCAPE*/)
        {
            if (_pendingGroupRename != null) { _pendingGroupRename = null; return true; }
            if (_groupPress != null) return EndGroupDrag(null);
            if (_dockToolsOpen)
            {
                CloseDockTools();
                return true;
            }
            if (_outputPopup is { IsDisposed: false, IsVisible: true })
            {
                ClosePopups();
                return true;
            }
            if (_interaction != InteractionMode.None)
            {
                CancelCanvasInteraction(commitLayout: false);
                return true;
            }
        }

        if (ctrl && vk == 'A' && _filteredApps.Count > 0)
        {
            _multiSelected.Clear();
            foreach (var app in _filteredApps) _multiSelected.Add(app.Identity);
            if (_selectedApp == null) SetPrimarySelectedApp(_filteredApps[0]);
            return true;
        }

        if (ctrl && vk == '0' && _selectedApp != null)
        {
            ZoomAtPoint(_canvasRect.CenterX, _canvasRect.CenterY, 1f);
            return true;
        }
        return false;
    }

    private void RebuildCanvasCardOrder()
    {
        _canvasCardOrder.Clear();
        _canvasCardOrder.AddRange(_orderedRenderNodes);
        _canvasCardOrder.AddRange(_orderedCaptureNodes);
        _canvasCardOrder.Add(null);
        foreach (string key in _raisedCanvasCards)
        {
            for (int i = 0; i < _canvasCardOrder.Count; i++)
            {
                var card = _canvasCardOrder[i];
                if (!IdCmp.Equals(key, card?.LayoutKey ?? AppCanvasLayout.AppCardKey)) continue;
                _canvasCardOrder.RemoveAt(i);
                _canvasCardOrder.Add(card);
                break;
            }
        }
    }

    private void CommitCanvasCardDrag(string? draggedNodeKey)
    {
        ResolveNodeOverlap(draggedNodeKey);
        string cardKey;
        if (draggedNodeKey != null && _sources.Exists(c => c.Key == draggedNodeKey)) cardKey = draggedNodeKey;
        else if (draggedNodeKey == null)
        {
            _appNodeUserPositioned = true;
            cardKey = AppCanvasLayout.AppCardKey;
        }
        else if (_deviceNodes.TryGetValue(draggedNodeKey, out var node))
        {
            node.IsUserPositioned = true;
            node.HasAssignedPosition = true;
            _lastMovedDeviceLayoutKey = node.LayoutKey;
            RememberNodePosition(_activeCanvasAppKey, node);
            cardKey = node.LayoutKey;
        }
        else return;

        int index = _raisedCanvasCards.FindIndex(key => IdCmp.Equals(key, cardKey));
        if (index >= 0) _raisedCanvasCards.RemoveAt(index);
        _raisedCanvasCards.Add(cardKey);
        if (_raisedCanvasCards.Count > AppCanvasLayout.MaxDevices + 1) _raisedCanvasCards.RemoveAt(0);
        RebuildCanvasCardOrder();
    }

    private void BeginWireDrag(WireDragOriginKind kind, string? originDevId, UiPoint originWorld, UiColor color, bool dashed, float sx, float sy)
    {
        _actions.CloseInlineEdit(commit: true);
        _interaction = InteractionMode.DraggingWire;
        _wireOriginKind = kind;
        _wireOriginDeviceId = originDevId;
        _wireOriginWorld = originWorld;
        _wireDropInCanvas = true;
        _wireCursorWorld = new UiPoint(ScreenToWorldX(sx), ScreenToWorldY(sy));
        _wireDragColor = color;
        _wireDragDashed = dashed;
        _dragStartScreenX = sx;
        _dragStartScreenY = sy;
        _dragMoved = false;
    }

    private bool IsWireCompatibleWithDevice(CanvasDeviceNode node) => _wireOriginKind switch
    {
        WireDragOriginKind.NativePort => node.Flow == Flow.Render,
        WireDragOriginKind.ForwardPort => node.Flow == Flow.Render && !IdCmp.Equals(node.DeviceId, _wireOriginDeviceId),
        WireDragOriginKind.AddOutputPort => node.Flow == Flow.Render && !DisplayedOutputs.Contains(node.DeviceId, IdCmp),
        WireDragOriginKind.MicPort => node.Flow == Flow.Capture,
        WireDragOriginKind.RenderDevicePort => node.Flow == Flow.Render
            && _wireOriginDeviceId != null
            && !IdCmp.Equals(node.DeviceId, _wireOriginDeviceId)
            && DisplayedOutputs.Contains(_wireOriginDeviceId, IdCmp),
        WireDragOriginKind.CaptureDevicePort => node.Flow == Flow.Capture
            && _wireOriginDeviceId != null
            && !IdCmp.Equals(node.DeviceId, _wireOriginDeviceId)
            && IdCmp.Equals(DisplayedInput, _wireOriginDeviceId),
        _ => false,
    };

    private bool HasWireDragDistance(float x, float y)
    {
        float dx = x - _dragStartScreenX, dy = y - _dragStartScreenY;
        const float threshold = AppsCanvasMetrics.DragThresholdDip;
        return dx * dx + dy * dy >= threshold * threshold;
    }

    private bool IsWireDropInCanvas(float x, float y) =>
        _canvasRect.Deflate(1f).Contains(x, y) && !_canvasToolbarRect.Contains(x, y) && !IsDockOverlayAt(x, y);

    private bool IsDockOverlayAt(float x, float y) =>
        (_dockToolsOpen && _dockToolsRect.Contains(x, y)) ||
        _hit?.IsOverlayAt(x, y) == true ||
        Dock.OwnsItem(_hit?.HitTest(x, y)?.Id);

    private bool IsBlankWireDrop(float x, float y) =>
        (_sources.Count == 0 ? !GetAppDropRect().Contains(x, y) : SourceAt(x, y) == null)
        && HitTestDeviceNode(Flow.Render, x, y) == null
        && HitTestDeviceNode(Flow.Capture, x, y) == null;

    private void SetPrimary(SourceCard? card, string? target)
    {
        if (card != null) SetCardPrimary(card, target);
        else if (_selectedApp is { } app)
        {
            if (target != null) SwitchNativeOutputDevice(app, target);
            else if (GetDisplayedNativeOutputId(app) is { } old) DisconnectOutputDevice(app, old);
        }
    }

    private void SetForward(SourceCard? card, string? previous, string? target)
    {
        if (AudioGroup.IsTarget(target)) return;
        if (card != null) SetCardForward(card, previous, target);
        else if (_selectedApp is { } app)
        {
            if (previous != null && target != null) RetargetForwardOutput(app, previous, target);
            else if (previous != null) DisconnectOutputDevice(app, previous);
            else if (target != null) ConnectOutputDevice(app, target);
        }
    }

    private void SetInput(SourceCard? card, string? target)
    {
        if (card != null) SetCardInput(card, target);
        else if (!AudioGroup.IsTarget(target)) SelectInputRoute(target ?? AudioService.SystemDefaultInputDeviceId);
    }

    private void CompleteWireDrag(float x, float y, bool dragged)
    {
        var app = _selectedApp;
        if (app == null || _sources.Count == 0 && app.IsExternalOffline) return;
        var primary = PrimaryCard;
        var source = _dragSource;
        string? origin = _wireOriginDeviceId;
        string? current = primary == null ? GetDisplayedNativeOutputId(app) : primary.Primary;
        string? mic = primary == null ? DisplayedInput : primary.Input;
        bool forward = origin != null && (primary?.Forwards.Contains(origin, IdCmp) ?? DisplayedOutputs.Contains(origin, IdCmp));
        if (!dragged)
        {
            if (_wireOriginKind is WireDragOriginKind.NativePort or WireDragOriginKind.MicPort)
                OpenPortPicker(source, _wireOriginKind == WireDragOriginKind.MicPort ? Flow.Capture : Flow.Render);
            else if (_wireOriginKind == WireDragOriginKind.AddOutputPort) ToggleOutputConnectionPopup(source);
            else if (_wireOriginKind == WireDragOriginKind.RenderDevicePort && origin != null)
            {
                if (IdCmp.Equals(current, origin)) SetPrimary(primary, null);
                else if (AudioGroup.IsTarget(origin)) SetPrimary(primary, origin);
                else if (forward) SetForward(primary, origin, null);
                else SetForward(primary, null, origin);
            }
            else if (_wireOriginKind == WireDragOriginKind.CaptureDevicePort && !app.IsExternal)
                SetInput(primary, IdCmp.Equals(mic, origin) ? null : origin);
            return;
        }

        var card = SourceAt(x, y);
        bool hitSource = card != null || _sources.Count == 0;
        string? render = HitTestDeviceNode(Flow.Render, x, y)?.DeviceId;
        bool blank = IsBlankWireDrop(x, y);
        switch (_wireOriginKind)
        {
            case WireDragOriginKind.NativePort:
                if (card?.Bus == true && source is { Bus: false }) SetPrimary(source, card.App.Identity);
                else if (render != null || blank) SetPrimary(source, render);
                break;
            case WireDragOriginKind.AddOutputPort:
                if (render != null) SetForward(source, null, render);
                break;
            case WireDragOriginKind.ForwardPort:
                if (render != null || blank) SetForward(source, origin, render);
                break;
            case WireDragOriginKind.MicPort:
                var input = HitTestDeviceNode(Flow.Capture, x, y)?.DeviceId;
                if (card is { Bus: true, Input: not null } && source?.Member != null && source.Group?.Id == card.App.AudioGroupId)
                    SetInput(source, card.App.Identity);
                else if (input != null || blank) SetInput(source, input);
                break;
            case WireDragOriginKind.RenderDevicePort when origin != null:
                if (hitSource)
                {
                    var kind = ResolveRenderDeviceDropTarget(x, y, out var previous, card);
                    if (kind == RenderDeviceDropKind.Native) { SetPrimary(card, origin); break; }
                    if (kind != RenderDeviceDropKind.None) { SetForward(card, previous, origin); break; }
                }
                if (IdCmp.Equals(origin, render) || render == null && !blank) break;
                if (IdCmp.Equals(current, origin)) SetPrimary(primary, render);
                else if (forward) SetForward(primary, origin, render);
                break;
            case WireDragOriginKind.CaptureDevicePort when origin != null:
                if (hitSource && IsCaptureDeviceDropOnApp(x, y, card)) SetInput(card, origin);
                else if (IdCmp.Equals(mic, origin))
                {
                    var other = HitTestDeviceNode(Flow.Capture, x, y)?.DeviceId;
                    if (other != null || blank) SetInput(primary, other);
                }
                break;
        }
    }

    private CanvasDeviceNode? HitTestDeviceNode(Flow flow, float wx, float wy)
    {
        for (int i = _canvasCardOrder.Count - 1; i >= 0; i--)
        {
            var n = _canvasCardOrder[i];
            if (n != null && n.Flow == flow && GetDeviceDropRect(n).Contains(wx, wy)) return n;
        }
        return null;
    }

    private CanvasWire? HitTestWire(float wx, float wy)
    {
        CanvasWire? best = null;
        float bestDistSq = 64f; // 8 DIP world tolerance
        for (int i = 0; i < _wires.Count; i++)
        {
            float d2 = CanvasWireGeometryCache.DistanceSquaredToWire(_wires[i], wx, wy);
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = _wires[i];
            }
        }
        return best;
    }

    private bool ShowForwardVolumeLimitMenu(string targetDeviceId, UiRect anchor, SourceCard? source = null)
    {
        if ((source?.App ?? _selectedApp) is not { } app) return false;
        bool CanEdit() => source == null ? CanChangeForwardVolumeLimit(app, targetDeviceId)
            : _sources.Contains(source) && !source.Standby.Contains(targetDeviceId) && source.Forwards.Contains(targetDeviceId, IdCmp);
        if (!CanEdit()) return false;

        int maximum = (source?.Gain(targetDeviceId) ?? GetForwardGain(targetDeviceId)).MaximumVolumePercent;
        var items = new List<UiMenuItem>(ForwardVolumeLimitPresets.Length + 2)
        {
            new() { Text = $"{L10n.T("Apps.Canvas.ForwardVolumeLimit")} · {maximum}%", Enabled = false },
        };
        foreach (int preset in ForwardVolumeLimitPresets)
        {
            items.Add(new UiMenuItem
            {
                Text = $"{preset}%",
                Checked = maximum == preset,
                Click = () => SetMaximum(preset),
            });
        }
        items.Add(new UiMenuItem
        {
            Text = string.Format(L10n.T("Apps.Canvas.ForwardVolumeLimitCustom"),
                MirrorGainState.MinimumSupportedVolumePercent, MirrorGainState.MaximumSupportedVolumePercent),
            Checked = !ForwardVolumeLimitPresets.Contains(maximum),
            Click = () =>
            {
                if (!CanEdit()
                    || !_sliderWorldRects.TryGetValue(source?.Id(ForwardSliderPrefix + targetDeviceId) ?? ForwardSliderPrefix + targetDeviceId, out var slider)) return;
                _actions.StartInlineEdit(source?.Id(ForwardLimitEditorPrefix + targetDeviceId) ?? ForwardLimitEditorPrefix + targetDeviceId, WorldToScreen(slider),
                    (source?.Gain(targetDeviceId) ?? GetForwardGain(targetDeviceId)).MaximumVolumePercent.ToString(CultureInfo.InvariantCulture),
                    null, (text, _) =>
                    {
                        if (int.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int percent))
                            SetMaximum(percent);
                    }, selectAll: true, maxLength: 4, centered: true);
            },
        });

        _actions.ShowMenu(anchor, items);
        return true;

        void SetMaximum(int percent)
        {
            if (CanEdit()) SetCardGain(source, targetDeviceId, max: percent);
        }
    }

    private bool CanChangeForwardVolumeLimit(AudioAppInfo app, string targetDeviceId) =>
        _selectedApp is { IsExternalOffline: false } selected && selected.Identity == app.Identity
        && _outputChoicesIdentity == selected.Identity && _pendingOutputs == null
        && _selectedOutputs.Contains(targetDeviceId, IdCmp)
        && !IdCmp.Equals(GetDisplayedNativeOutputId(selected), targetDeviceId)
        && ProductAudio.SupportsMirrorVolumeLimit(selected, targetDeviceId)
        && (!_deviceNodes.TryGetValue(DeviceNodeKey(Flow.Render, targetDeviceId), out var node) || node.IsAvailable);

    private void ShowWireContextMenu(CanvasWire wire)
    {
        var source = _sources.Find(c => c.Key == wire.SourceKey);
        var app = source?.App ?? _selectedApp;
        if (app == null || source == null && app.IsExternalOffline) return;
        var items = new List<UiMenuItem>();
        if (wire.Kind == CanvasWireKind.CaptureForward && (!PcRoutingApi.IsPhoneOutputDevice(wire.DeviceId) || app.IsExternal))
            items.Add(new() { Text = L10n.T("Apps.Canvas.SetAsNativeOutput"), Icon = UiIcon.Link,
                Click = () => SetPrimary(source, wire.DeviceId) });
        if (wire.Kind == CanvasWireKind.NativeOutput)
            items.Add(new() { Text = L10n.T("Apps.Output"), Icon = UiIcon.Speaker, Click = () => OpenPortPicker(source, Flow.Render) });
        if (wire.Kind == CanvasWireKind.MicrophoneInput)
            items.Add(new() { Text = L10n.T("Apps.Input"), Icon = UiIcon.Microphone, Click = () => OpenPortPicker(source, Flow.Capture) });
        if (!AudioService.IsSystemDefault(wire.DeviceId) || wire.Kind == CanvasWireKind.CaptureForward ||
            wire.Kind == CanvasWireKind.MicrophoneInput && source != null ||
            wire.Kind == CanvasWireKind.NativeOutput && source == null && DisplayedOutputs.Length > 1)
            items.Add(new() { Text = L10n.T("Apps.Canvas.DisconnectOne"), Icon = UiIcon.Close, Click = () =>
            {
                if (wire.Kind == CanvasWireKind.NativeOutput) SetPrimary(source, null);
                else if (wire.Kind == CanvasWireKind.MicrophoneInput) SetInput(source, null);
                else SetForward(source, wire.DeviceId, null);
            }});
#if SONICROUTE_PLUGINS
        UiMenuItem.AddPlugin(items,"canvas.context_menu",wire.Key);
#endif
        if (items.Count > 0) _actions.ShowMenuAtCursor(items);
    }

    private void CancelCanvasInteraction(bool commitLayout)
    {
        if (_interaction == InteractionMode.None) return;
        if (_interaction is InteractionMode.DraggingAppVolume or InteractionMode.DraggingDeviceVolume)
            _actions.Host.FlushVolumeWrites();
        else if (_interaction == InteractionMode.DraggingForwardVolume && _dragForwardDeviceId is { } target)
        {
            if (!_actions.Host.Audio.HasAppLinks)
                SetCardGain(_dragSource, target, (_dragSource?.Gain(target) ?? GetForwardGain(target)).VolumePercent);
            _actions.Host.FlushVolumeWrites();
        }
        if (!commitLayout)
        {
            if (_interaction == InteractionMode.DraggingNode && _dragMoved)
            {
                if (_dragSource != null) { _dragSource.X = _dragOrigX; _dragSource.Y = _dragOrigY; SyncPrimaryBounds(); }
                else if (_dragNodeKey == null)
                {
                    _appNodeX = _dragOrigX;
                    _appNodeY = _dragOrigY;
                }
                else if (_deviceNodes.TryGetValue(_dragNodeKey, out var node))
                {
                    node.X = _dragOrigX;
                    node.Y = _dragOrigY;
                }
            }
            else if (_interaction == InteractionMode.PanningCanvas && _dragMoved)
            {
                _panX = _dragOrigX;
                _panY = _dragOrigY;
            }
        }
        else if (_dragMoved && _interaction is InteractionMode.DraggingNode or InteractionMode.PanningCanvas)
        {
            if (_interaction == InteractionMode.DraggingNode)
                CommitCanvasCardDrag(_dragNodeKey);
            ScheduleCanvasLayoutSave();
        }
        _interaction = InteractionMode.None;
        _dragNodeKey = null;
        _dragSource = null;
        _dragForwardDeviceId = null;
        _dragDeviceNodeKey = null;
        _wireOriginDeviceId = null;
        _dragMoved = false;
    }
}

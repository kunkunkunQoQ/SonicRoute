using System.Diagnostics;
using System.Globalization;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PluginsPageView(IViewHostActions actions) : IViewPage
{
    private readonly UiScrollState _scroll = new();
    private readonly Dictionary<string, Action> _clicks = new();
    private PluginHost? _host;
    private IDisposable? _refresh;
    private string? _expanded;
    private string _search = "";
    private int _filter; // 0=All, 1=Enabled, 2=Disabled, 3=DSP
    private PluginImport? _report;
    private Task<float[]>? _preview;
    private UiRect _viewport;
    private bool _busy, _active, _disposed;

    private static string PermissionName(string id) => id switch
    {
        "control.read" => L10n.T("Plugin.ControlRead"),
        "osd.show" => L10n.T("Plugin.OsdAccess"),
        "control.write" => L10n.T("Plugin.ControlWrite"),
        "ui.page" => L10n.T("Plugin.PageAccess"),
        "ui.modify_existing" => L10n.T("Plugin.ModifyAccess"),
        "ui.visuals" => L10n.T("Plugin.VisualAccess"),
        "events.subscribe" => L10n.T("Plugin.EventsAccess"),
        "audio.apps" => L10n.T("Plugin.SourceAccess"),
        "audio.capture" => L10n.T("Plugin.CaptureAccess"),
        "audio.background" => L10n.T("Plugin.BackgroundAccess"),
        "plugins.connect" => L10n.T("Plugin.Peers"),
        "ui.shell" => L10n.T("Plugin.Shell"),
        "automation_condition" => L10n.T("Plugin.Condition"),
        "audio.analysis" => L10n.T("Plugin.AudioAccess"),
        "audio_sink" => L10n.T("Plugin.AudioSink"),
        "audio_source" => L10n.T("Plugin.AudioSource"),
        "audio_dsp" => L10n.T("Plugin.AudioDsp"),
        "automation_action" => L10n.T("Plugin.Action"),
        "automation_trigger" => L10n.T("Plugin.Trigger"),
        "driver_installer" => L10n.T("Plugin.Driver"),
        _ => id
    };

    public void OnActivated()
    {
        if (_active || _disposed) return;
        _active = true;
        _host = actions.Host.Plugins;
        Work(() => _host.RestoreAsync(browse: true));
    }

    public void RefreshData() { } // Audio refreshes must not trigger directory scans.

    public void OnDeactivated()
    {
        _active = false;
        CloseCatalog();
        _refresh?.Dispose();
        _refresh = null;
        _preview = null;
        _scroll.EndDrag();
        _reorder.End(false);
        _clicks.Clear();
        if (!_busy) Release();
    }

    private void Release()
    {
        _host?.ReleaseIfIdle();
        _host = null;
    }

    public void OnFilesDropped(string[] paths) => Import(paths);

    private void Import(string[] paths)
    {
        if (paths.Length == 0 || !_active || _disposed || _host is not { } host) return;
        if (_busy) { actions.ShowNotice(L10n.T("Plugin.ImportBusy")); return; }
        _report = null;
        _scroll.Offset = 0;
        CloseCatalog();
        FinishImport(host, host.ImportAsync(paths));
    }

    private void FinishImport(PluginHost host, Task<PluginImport> batch)
    {
        Work(() => batch, completed: () =>
        {
            var result = batch.GetAwaiter().GetResult();
            if (result.Failures.Length == 0) actions.ShowNotice(Summary(result));
            else _report = result;
            var approved = result.Consent.Where(s => !s.Enabled && ConfirmEnable(s)).ToArray();
            if (approved.Length > 0) Work(() => host.ManageAsync(async () =>
            {
                foreach (var item in approved)
                    if (host.Slots.Contains(item)) await item.SetAsync(true).ConfigureAwait(false);
            }));
        });
        actions.Invalidate();
    }

    private static string RuntimeName(PluginManifest m) => L10n.T(m.Runtime switch
    {
        "native_dsp" => "Plugin.Native", "hybrid" => "Plugin.Hybrid",
        "declarative" => "Plugin.Declarative", _ => "Plugin.Process"
    });

    private static string Paths(PluginSlot slot) =>
        Path.Combine(slot.DirectoryPath, slot.Manifest.Entry ?? "plugin.json") +
        (slot.Manifest.DspEntry is { } dll ? "\n" + Path.Combine(slot.DirectoryPath, dll) : "");

    private bool ConfirmEnable(PluginSlot slot)
    {
        var m = slot.Manifest;
        string prompt = $"{m.Id}  ·  {RuntimeName(m)}\n{string.Join(", ", m.Grants.Select(PermissionName))}\n{Paths(slot)}\n\n";
        if (m.HasProcess) prompt += L10n.T("Plugin.Trust") + "\n";
        if (m.HasDsp) prompt += L10n.T("Plugin.Danger");
        if (m.Ui != null) prompt += L10n.T("Plugin.DeclarationTrust");
        return NativeDialogs.Confirm(actions.OwnerWindow.Handle, m.Title, prompt);
    }

    private static string Summary(PluginImport result) =>
        string.Format(L10n.T("Plugin.ImportResult"), result.Imported, result.Failures.Length);

    private async void Work(Func<Task> work, PluginSlot? slot = null, Action? completed = null)
    {
        if (_busy || _disposed) return;
        _busy = true;
        string? error = null;
        try { await work().ConfigureAwait(false); }
        catch (Exception e)
        {
            error = e.Message;
            if (slot != null) slot.State.LastError = error;
        }
        actions.Host.TryPost(() =>
        {
            _busy = false;
            if (!_active) { Release(); return; }
            if (error != null) actions.ShowNotice(error);
            else completed?.Invoke();
            actions.Invalidate();
        });
    }

    public void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect)
    {
        if (!_active || _host is not { } host) return;
        _clicks.Clear();
        var slots = host.Slots;
        float x = contentRect.X, y = contentRect.Y, width = contentRect.Width;
        var title = contentRect with { Height = 30 };
        g.DrawText(L10n.T("Plugin.Title"), title, t.TextPrimary, 22, 600);
        hit.DescribeText("plugins.title", title, L10n.T("Plugin.Title"));
        y += 40;
        float bx = x;
        void Button(string id, string key, Action click, bool primary = false)
        {
            string label = L10n.T(key);
            float w = Math.Min(width, UiPrimitives.MeasureSecondaryButtonWidth(label, 12, primary, primary, 90));
            if (bx + w > contentRect.Right + .1f) { bx = x; y += 38; }
            var box = new UiRect(bx, y, w, 31);
            if (primary) UiPrimitives.DrawAccentButton(g, t, hit, id, box, label, !_busy, 12, icon: UiIcon.Plus);
            else UiPrimitives.DrawSecondaryButton(g, t, hit, id, box, label, !_busy, 12);
            _clicks[id] = click;
            bx += w + 8;
        }
        nint owner = actions.OwnerWindow.Handle;
        Button("plugins.import", "Plugin.Import", () => Import(NativeDialogs.OpenMultiple(owner,
            "SonicRoute (*.srplugin)|*.srplugin", L10n.T("Plugin.Import"))), true);
        Button("plugins.folder", "Plugin.Folder", () => Import(NativeDialogs.BrowseFolders(owner, L10n.T("Plugin.Folder"))));
        Button("plugins.open", "Plugin.Open", () => Work(() => Task.Run(host.Files.OpenPackages)));
        Button("plugins.get", "Plugin.Get", () => Work(() => Task.Run(() =>
        {
            using var launcher = Process.Start(new ProcessStartInfo("https://github.com/kunkunkunQoQ/SonicRoute-Plugins")
                { UseShellExecute = true });
        })));
        Button("plugins.catalog", _catalog == null ? "Plugin.Catalog" : "Window.Close", () =>
        {
            if (_catalog == null) BrowseCatalog(host);
            else CloseCatalog();
        });
        if (_catalog != null) Button("plugins.catalog.refresh", "Plugin.CatalogCheck", () => BrowseCatalog(host));
        y += 41;
        if (slots.Length > 0 || _catalog != null)
        {
            float filterW = Math.Min(260, width * 0.48f);
            float searchW = Math.Max(100, width - filterW - 8);
            var searchBox = new UiRect(x, y, searchW, 30);
            const string searchId = "plugins.search";
            UiPrimitives.DrawTextBox(g, t, hit, searchId, searchBox, _search, L10n.T("Plugin.Search"),
                focused: actions.ActiveInlineEditTag == searchId, fontSize: 12, enabled: !_busy, search: true);
            hit.DescribeControl(searchId, searchBox, L10n.T("Plugin.Search"), UiAccessibleRole.TextBox, null, !_busy);
            _clicks[searchId] = () => actions.StartInlineEdit(searchId, searchBox, _search, null, (text, _) =>
            {
                _search = text.Trim();
                _scroll.Offset = 0;
                actions.Invalidate();
            }, maxLength: 64);
            if (_catalog != null)
            {
                var categories = _catalog.Select(c => c.Category).Distinct().Order().ToArray();
                var category = new UiRect(searchBox.Right + 8, y, filterW, 30);
                const string categoryKey = "plugins.catalog.category";
                UiPrimitives.DrawComboBox(g, t, hit, categoryKey, category, _category ?? L10n.T("Plugin.FilterAll"), enabled: !_busy);
                _clicks[categoryKey] = () => actions.ShowCombo(category,
                    [new ComboChoice("", L10n.T("Plugin.FilterAll")), .. categories.Select(k => new ComboChoice(k, k))],
                    _category ?? "", c => { _category = c.Key == "" ? null : c.Key; _scroll.Offset = 0; actions.Invalidate(); });
            }
            else
            {
                string[] filterLabels = [L10n.T("Plugin.FilterAll"), L10n.T("Plugin.Enable"), L10n.T("Plugin.Disabled"), "DSP"];
                float fx = searchBox.Right + 8;
                float fw = (filterW - 12) / 4f;
                for (int fi = 0; fi < filterLabels.Length; fi++)
                {
                    int captured = fi;
                    string fid = "plugins.filter." + fi;
                    var fRect = new UiRect(fx + fi * (fw + 4), y, fw, 30);
                    UiPrimitives.DrawSecondaryButton(g, t, hit, fid, fRect, filterLabels[fi], !_busy, 11.5f, active: _filter == fi);
                    _clicks[fid] = () => { _filter = captured; _scroll.Offset = 0; actions.Invalidate(); };
                }
            }
            y += 38;
        }
        else y += 4;
        _viewport = new(x, y, width, Math.Max(0, contentRect.Bottom - y));
        _scroll.ViewportHeight = _viewport.Height;
        float start = y - _scroll.Offset;
        y = start;
        width -= UiMetrics.ScrollBarWidth;
        g.PushClip(_viewport);
        hit.PushClip(_viewport);
        if (host.SafeMode)
        {
            string message = L10n.T("Plugin.SafeMode");
            var banner = new UiRect(x, y, width, UiPrimitives.MeasureWrappedTextHeight(message, 13, width));
            g.DrawText(message, banner, t.Accent, 13, wrap: true);
            hit.DescribeText("plugins.safe", banner, message);
            y = banner.Bottom + 12;
        }
        if (_report is { } result)
        {
            string titleText = Summary(result);
            var heading = new UiRect(x, y, width - 36, 30);
            g.DrawText(titleText, heading, t.TextPrimary, 13, 600);
            hit.DescribeText("plugins.result", heading, titleText);
            UiPrimitives.DrawGhostIconButton(g, t, hit, "plugins.dismiss", new(x + width - 30, y, 30, 30),
                UiIcon.Close, tooltip: L10n.T("Window.Close"));
            _clicks["plugins.dismiss"] = () => _report = null;
            y += 32;
            for (int i = 0; i < result.Failures.Length; i++)
            {
                string line = result.Failures[i];
                var row = new UiRect(x, y, width, UiPrimitives.MeasureWrappedTextHeight(line, 12, width));
                g.DrawText(line, row, t.Fail, 12, wrap: true);
                hit.DescribeText("plugins.failure." + i, row, line);
                y = row.Bottom + 6;
            }
            y += 6;
        }
        if (host.Error.Length != 0)
        {
            var error = new UiRect(x, y, width, UiPrimitives.MeasureWrappedTextHeight(host.Error, 12, width));
            g.DrawText(host.Error, error, t.Fail, 12, wrap: true);
            hit.DescribeText("plugins.error", error, host.Error);
            y = error.Bottom + 10;
        }
        if (_catalog != null)
        {
            _reorder.ClearRows();
            y = DrawCatalog(g, t, hit, host, x, y, width);
        }
        else
        {
            if (slots.Length == 0)
            {
                string hint = _busy ? L10n.T("Tray.Loading") : L10n.T("Plugin.Drop") + "\n" + L10n.T("Plugin.Empty");
                var card = new UiRect(x, y, width, 90 + UiPrimitives.MeasureWrappedTextHeight(hint, 13, width - 40));
                UiPrimitives.DrawCard(g, t, card);
                g.DrawIcon(UiIcon.Plugins, new(card.CenterX - 13, y + 22, 26, 26), t.Accent);
                g.DrawText(hint, card.Deflate(20, 60, 20, 20), t.TextSecondary, 13, 400, UiTextAlign.Center, wrap: true);
                hit.DescribeText("plugins.empty", card, hint);
                y = card.Bottom;
            }
            else if (_report == null)
            {
                string hint = L10n.T(_busy ? "Tray.Loading" : "Plugin.Drop");
                var row = new UiRect(x, y, width, UiPrimitives.MeasureWrappedTextHeight(hint, 12, width));
                g.DrawText(hint, row, t.TextSecondary, 12, wrap: true);
                hit.DescribeText("plugins.drop", row, hint);
                y = row.Bottom + 10;
            }
            y = Chain(g, t, hit, host, x, y, width);
            var visibleSlots = slots.Where(MatchesFilter).OrderBy(s => s.Manifest.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (slots.Length > 0 && visibleSlots.Length == 0)
            {
                string none = L10n.T("Plugin.NoMatch");
                var row = new UiRect(x, y, width, 34);
                g.DrawText(none, row, t.TextSecondary, 13, 400, UiTextAlign.Center);
                hit.DescribeText("plugins.nomatch", row, none);
                y = row.Bottom + 10;
            }
            else
            {
                foreach (var slot in visibleSlots) y = Card(g, t, hit, slot, x, y, width) + 10;
            }
        }
        hit.PopClip();
        g.PopClip();
        _scroll.ContentHeight = y - start;
        float before = _scroll.Offset;
        _scroll.Clamp();
        if (before != _scroll.Offset) actions.Invalidate();
        _scroll.Draw(g, t, hit, "plugins.scroll", _viewport);

        // Read only live counters. Hiding the page cancels the pending one-shot.
        if (_catalog == null && _refresh == null && !host.SafeMode && slots.Any(s => s.Enabled && s.Manifest.Ui == null))
            _refresh = actions.Host.ScheduleOnce(TimeSpan.FromSeconds(1), () =>
            {
                _refresh = null;
                if (_active) actions.Invalidate();
            });
    }

    private bool MatchesFilter(PluginSlot slot)
    {
        if (_filter == 1 && !slot.Enabled) return false;
        if (_filter == 2 && slot.Enabled) return false;
        if (_filter == 3 && !slot.Manifest.HasDsp) return false;
        if (_search.Length == 0) return true;
        var m = slot.Manifest;
        return m.Title.Contains(_search, StringComparison.OrdinalIgnoreCase) ||
               m.Id.Contains(_search, StringComparison.OrdinalIgnoreCase) ||
               (m.Summary?.Contains(_search, StringComparison.OrdinalIgnoreCase) == true) ||
               (m.Author?.Contains(_search, StringComparison.OrdinalIgnoreCase) == true);
    }

    internal static string FormatDspTarget(PluginHost host, string? target, string? edge)
    {
        if (string.IsNullOrEmpty(target)) return "—";
        string label;
        if (target.StartsWith("device:", StringComparison.Ordinal))
            label = PluginDisplay.ResolveDevice(target[7..], host.Config, host.Shell);
        else if (target.StartsWith("capture:", StringComparison.Ordinal))
            label = PluginDisplay.ResolveDevice(target[8..], host.Config, host.Shell);
        else if (target.StartsWith("group:", StringComparison.Ordinal))
            label = PluginDisplay.ResolveGroup(target, host.Audio.Groups);
        else
            label = PluginDisplay.ResolveApp(target, host.Config, host.Audio, host.Shell);
        label = label.Replace('\n', ' ');
        if (edge == null) return label;
        string edgeLabel = PluginDisplay.ResolveDevice(edge, host.Config, host.Shell).Replace('\n', ' ');
        return label + " → " + edgeLabel;
    }

    private float Card(D2dTarget g, UiThemePalette t, UiHitMap hit, PluginSlot slot, float x, float y, float w)
    {
        var m = slot.Manifest;
        string id = "plugins/" + m.Id + "/";
        bool expanded = _expanded == m.Id, enabled = slot.Enabled, native = m.HasDsp;
        var dsp = slot.Dsp;
        var pages = expanded && slot.Online
            ? PluginUi.Pages().Where(p => p.Client.Slot == slot).OrderBy(p => p.Order).ToArray() : [];
        var preview = dsp is { Bypassed: false } ? dsp.Preview : null;
        if (preview?.IsValueCreated == true && preview.Value.IsCompletedSuccessfully && preview.Value.Result.Length == 0)
            preview = null;
        string state = L10n.T(slot.State.Tripped ? "Plugin.Fused" : !enabled ? "Plugin.Disabled" :
            slot.Host.SafeMode ? "Plugin.Paused" : dsp?.Bypassed == true || slot.State.DspBypass && native ? "Plugin.Bypass" : slot.Online ? "Plugin.Online" : "Plugin.Starting");
        string runtime = RuntimeName(m);
        float left = x + 16, inner = w - 32, right = left + inner;
        var title = new UiRect(left, y + 10, inner - 160, 24);
        string? subtitle = null;
        bool subtitleError = false;
        if (!expanded)
        {
            if (slot.State.Tripped || dsp?.Bypassed == true || !string.IsNullOrWhiteSpace(slot.State.LastError))
            {
                subtitle = slot.State.LastError ?? dsp?.FaultReason ?? L10n.T("Plugin.Fused");
                subtitleError = true;
            }
            else if (m.Summary is { Length: > 0 } summary)
            {
                subtitle = summary;
            }
        }
        float bottom = y + (subtitle != null ? 94 : 75);
        List<(UiRect Rect, string Name)>? tags = null;
        string info = "";
        UiRect details = default;
        if (expanded)
        {
            float tx = left;
            tags = [];
            foreach (string permission in m.Grants.Select(PermissionName))
            {
                float width = UiPrimitives.MeasureTextWidth(permission, 10.5f, 600) + 16;
                if (tx + width > right) { bottom += 26; tx = left; }
                tags.Add((new(tx, bottom, width, 21), permission));
                tx += width + 6;
            }
            bottom += 30;
            info = m.Id + (m.Author != null ? $"  ·  {L10n.T("Plugin.Author")}: {m.Author}" : "") + "  ·  " + Paths(slot);
            if (m.Summary is { Length: > 0 } desc) info = desc + "\n" + info;
            if (native) info += "\n" + L10n.T("Plugin.DspHint");
            if (dsp != null) info += $"\n{L10n.T("Plugin.Time")}  {dsp.LastMs:F3} ms   ·   {L10n.T("Plugin.Latency")}  {dsp.Latency / 48d:F2} ms";
            if (slot.Session is { } session) info += "\n" + session.Diagnostics();
            slot.RecordFaults();
            if (slot.Journal.Tail(4, preview: 320) is { Length: > 0 } log) info += "\n" + log;
            if (slot.State.LastError is { Length: > 0 } error) info += "\n" + L10n.T("Plugin.LastError") + "  " + error;
            details = new(left, bottom, inner, UiPrimitives.MeasureWrappedTextHeight(info, 12, inner));
            int rows = 2 + (m.SettingsSchema?.Length ?? 0) + (native ? 2 + (slot.State.Instances?.Length ?? 0) : 0) + (!slot.Host.SafeMode && m.DriverInstaller != null ? 1 : 0);
            bottom = details.Bottom + 16 + (rows + (dsp?.Fields.Length ?? 0)) * 38 + (preview != null ? 110 : 0);
            if (pages.Length > 0) bottom += 28 + pages.Length * 38;
        }
        if (bottom <= _viewport.Y || y >= _viewport.Bottom) return bottom;
        UiPrimitives.DrawCard(g, t, new(x, y, w, bottom - y));
        string name = m.Title + "   " + m.Version;
        g.DrawText(name, title, t.TextPrimary, 14, 600);
        float badge = UiPrimitives.MeasureTextWidth(runtime, 10.5f, 600) + 18;
        UiPrimitives.DrawBadge(g, t, new(left, y + 39, badge, 21), runtime, t.NavSelected, t.Accent);
        g.DrawText(state, new(left + badge + 10, y + 38, inner - badge - 10, 23),
            slot.State.Tripped || dsp?.Bypassed == true ? t.Fail : t.TextSecondary, 12);
        if (subtitle != null)
            g.DrawText(subtitle, new(left, y + 66, inner, 20), subtitleError ? t.Fail : t.TextSecondary, 11.5f);
        hit.DescribeText(id + "title", title, $"{name} · {runtime} · {state}");
        var toggle = new UiRect(right - 152, y + 21, 42, 30);
        Switch(g, t, hit, id + "enable", toggle, enabled, L10n.T(enabled ? "Plugin.Disable" : "Plugin.Enable") + " · " + m.Title, () =>
        {
            if (enabled || ConfirmEnable(slot))
                Work(() => slot.Host.ManageAsync(() => slot.SetAsync(!enabled)), slot);
        }, available: enabled || !slot.Host.SafeMode);
        void Icon(string key, float offset, UiIcon icon, string label, Action click, bool available = true)
        {
            UiPrimitives.DrawGhostIconButton(g, t, hit, id + key, new(right - offset, y + 20, 32, 32),
                icon, enabled: available && !_busy, tooltip: L10n.T(label) + " · " + m.Title);
            if (available) _clicks[id + key] = click;
        }
        Icon("restart", 104, UiIcon.Refresh, "Plugin.Restart",
            () => Work(() => slot.Host.ManageAsync(() => slot.SetAsync(true)), slot), enabled && !slot.Host.SafeMode);
        Icon("remove", 68, UiIcon.Delete, "Plugin.Remove", () =>
        {
            if (NativeDialogs.Confirm(actions.OwnerWindow.Handle, m.Title,
                L10n.T("Plugin.RemovePrompt") + "\n\n" + slot.DirectoryPath))
                Work(() => slot.Host.RemoveAsync(slot), slot);
        });
        Icon("expand", 32, expanded ? UiIcon.ChevronUp : UiIcon.ChevronDown, "Exp.CollapseTip",
            () => _expanded = expanded ? null : m.Id);
        if (tags == null) return bottom;
        foreach (var tag in tags)
        {
            UiPrimitives.DrawBadge(g, t, tag.Rect, tag.Name, t.SurfaceAlt, t.TextSecondary, t.Border);
            hit.DescribeText(id + tag.Name, tag.Rect, tag.Name);
        }
        g.DrawText(info, details, t.TextSecondary, 12, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
        hit.DescribeText(id + "info", details, info);
        var row = new UiRect(left, details.Bottom + 10, inner, 30);
        float btnX = left;
        float copyW = Math.Min(132, UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("History.CopyDetail"), 12, false, true, 84));
        var copy = new UiRect(btnX, row.Y, copyW, row.Height);
        UiPrimitives.DrawSecondaryButton(g, t, hit, id + "logs", copy, L10n.T("History.CopyDetail"), !_busy, 12, icon: UiIcon.Copy);
        _clicks[id + "logs"] = () => actions.ShowNotice(L10n.T(NativeTextClipboard.TryWrite(actions.OwnerWindow.Handle,
            m.Id + Environment.NewLine + Paths(slot) + Environment.NewLine + slot.Session?.Diagnostics() + Environment.NewLine + slot.Journal.Tail()) ? "History.Copied" : "History.CopyFailed"));
        btnX = copy.Right + 6;
        float dataW = Math.Min(110, UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("Plugin.OpenData"), 12, false, false, 72));
        var dataBtn = new UiRect(btnX, row.Y, dataW, row.Height);
        UiPrimitives.DrawSecondaryButton(g, t, hit, id + "data", dataBtn, L10n.T("Plugin.OpenData"), !_busy, 12);
        _clicks[id + "data"] = () => Work(() => Task.Run(() => slot.Files.OpenData(m.Id)), slot);
        btnX = dataBtn.Right + 6;
        if (Directory.Exists(slot.Files.Data(m.Id)))
        {
            float clearW = Math.Min(110, UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("Plugin.ClearData"), 12, false, false, 72));
            var clearBtn = new UiRect(btnX, row.Y, clearW, row.Height);
            bool canClear = !_busy && !enabled && !slot.Online;
            UiPrimitives.DrawSecondaryButton(g, t, hit, id + "cleardata", clearBtn, L10n.T("Plugin.ClearData"), canClear, 12, danger: true);
            if (canClear)
                _clicks[id + "cleardata"] = () =>
                {
                    if (NativeDialogs.Confirm(actions.OwnerWindow.Handle, m.Title, L10n.T("Plugin.ClearDataConfirm") + "\n\n" + slot.Files.Data(m.Id)))
                        Work(() => slot.Host.ClearDataAsync(slot), slot);
                };
            btnX = clearBtn.Right + 6;
        }
        if (slot.State.SourceDirectory is { } source && !slot.Host.SafeMode)
        {
            var box = new UiRect(right - 44, row.Y, 44, row.Height);
            string label = L10n.T("Plugin.Watch");
            float avail = box.X - btnX - 10;
            if (avail >= 36)
                g.DrawText(label, new(btnX + 4, row.Y, avail, row.Height), t.TextSecondary, 12);
            Switch(g, t, hit, id + "watch", box, slot.State.WatchSource && !slot.State.VersionLocked, label, () =>
            {
                if (slot.State.WatchSource || NativeDialogs.Confirm(actions.OwnerWindow.Handle, m.Title, L10n.T("Plugin.WatchConfirm") + "\n" + source))
                    Work(() => slot.Host.ManageAsync(() => { slot.ToggleWatch(); return Task.CompletedTask; }), slot);
            }, available: !slot.State.VersionLocked);
        }
        row = row.Offset(0, 38);
        string pin = L10n.T("Plugin.Pin") + "  ·  " + m.Version;
        g.DrawText(pin, row.Deflate(0, 0, 56, 0), t.TextSecondary, 12);
        Switch(g, t, hit, id + "pin", new(row.Right - 42, row.Y, 42, 30), slot.State.VersionLocked, pin,
            () => Work(() => slot.Host.ManageAsync(() => { slot.ToggleLock(); return Task.CompletedTask; }), slot));
        row = row.Offset(0, 38);
        if (pages.Length > 0) row = NavigationSettings(g, t, hit, pages, row);
        if (m.SettingsSchema is { Length: > 0 } schema)
        {
            var settings = slot.Settings();
            foreach (var field in schema)
            {
                Field(g, t, hit, slot, field, settings[field.Key], id + "field/" + field.Key, row);
                row = row.Offset(0, 38);
            }
        }
        if (native)
        {
            for (int i = 0; i < (dsp?.Fields.Length ?? 0); i++)
            {
                var field = dsp!.Fields[i];
                Field(g, t, hit, slot, field, dsp.Display(i), id + "param/" + field.Key, row);
                row = row.Offset(0, 38);
            }
            if (preview != null)
            {
                var chart = row with { Height = 100 };
                if (chart.Bottom > _viewport.Y && chart.Y < _viewport.Bottom)
                    Curve(g, t, hit, id + "curve", chart, preview.Value);
                row = row.Offset(0, 110);
            }
            foreach (var instance in slot.State.Instances ?? [])
            {
                string instId = instance.Id;
                string tag = id + "instance/" + instId;
                var instTargetBox = row.Deflate(0, 0, 152, 0);
                string instTarget = FormatDspTarget(slot.Host, instance.Target, instance.Edge);
                UiPrimitives.DrawComboBox(g, t, hit, tag + "/target", instTargetBox, instId + "  ·  " + instTarget, fontSize: 11.5f, enabled: dsp != null && !_busy);
                if (dsp != null) _clicks[tag + "/target"] = () => PickDspTarget(slot, instTargetBox, existingInstanceId: instId);
                var instOrderBox = new UiRect(row.Right - 146, row.Y, 56, row.Height);
                UiPrimitives.DrawComboBox(g, t, hit, tag + "/order", instOrderBox, instance.Order.ToString(CultureInfo.InvariantCulture), fontSize: 11.5f, enabled: dsp != null && !_busy);
                if (dsp != null) _clicks[tag + "/order"] = () =>
                {
                    int currentOrder = instance.Order;
                    actions.ShowNumericCombo(instOrderBox, L10n.T("Plugin.DspOrder"),
                        new(-999, 999, 1, 1, "", [-999, 0, 999]), currentOrder, n =>
                        {
                            if (_busy) return currentOrder;
                            currentOrder = n;
                            Work(() => slot.Host.ManageAsync(() =>
                            {
                                var cur = slot.State.Instances?.FirstOrDefault(x => x.Id == instId);
                                if (cur != null) slot.UpdateInstance(instId, cur with { Order = n });
                                return Task.CompletedTask;
                            }), slot);
                            return currentOrder;
                        });
                };
                var instBypassBox = new UiRect(row.Right - 82, row.Y, 42, row.Height);
                Switch(g, t, hit, tag + "/bypass", instBypassBox, !instance.Bypass, L10n.T("Plugin.Effect") + " · " + instId, () =>
                    Work(() => slot.Host.ManageAsync(() =>
                    {
                        var cur = slot.State.Instances?.FirstOrDefault(x => x.Id == instId);
                        if (cur != null) slot.UpdateInstance(instId, cur with { Bypass = !cur.Bypass });
                        return Task.CompletedTask;
                    }), slot),
                    available: dsp != null);
                UiPrimitives.DrawGhostIconButton(g, t, hit, tag, new(row.Right - 32, row.Y, 32, 30), UiIcon.Delete,
                    enabled: dsp != null && !_busy, tooltip: L10n.T("Plugin.Remove"));
                if (dsp != null) _clicks[tag] = () => Work(() => slot.Host.ManageAsync(() =>
                    { slot.UpdateInstance(instId, null); return Task.CompletedTask; }), slot);
                row = row.Offset(0, 38);
            }
            var targetBox = row.Deflate(0, 0, 40, 0);
            UiPrimitives.DrawGhostIconButton(g, t, hit, id + "addDsp", new(row.Right - 32, row.Y, 32, 30), UiIcon.Plus,
                enabled: dsp != null && !_busy, tooltip: L10n.T("Plugin.AddInstance"));
            if (dsp != null) _clicks[id + "addDsp"] = () => PickDspTarget(slot, targetBox, add: true);
            var target = FormatDspTarget(slot.Host, slot.State.Target, slot.State.Edge);
            UiPrimitives.DrawComboBox(g, t, hit, id + "target", targetBox, L10n.T("Plugin.Target") + "  ·  " + target, enabled: !_busy);
            _clicks[id + "target"] = () => PickDspTarget(slot, targetBox);
            var order = row.Offset(0, 38);
            var number = order with { X = order.Right - 100, Width = 100 };
            string label = L10n.T("Plugin.DspOrder");
            if (dsp != null && slot.State.Target is { } key)
            {
                var chain = slot.Host.OrderedEffects().Where(s =>
                    string.Equals(s.State.Target, key, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.State.Edge, slot.State.Edge, StringComparison.OrdinalIgnoreCase));
                label += "  ·  " + string.Join(" → ", chain.Select(s => s.Manifest.Title));
            }
            g.DrawText(label, order.Deflate(0, 0, 110, 0), t.TextPrimary, 12.5f);
            UiPrimitives.DrawComboBox(g, t, hit, id + "order", number, slot.State.DspOrder.ToString(CultureInfo.InvariantCulture), enabled: !_busy);
            hit.DescribeControl(id + "order", number, label, UiAccessibleRole.ComboBox, null, !_busy);
            _clicks[id + "order"] = () =>
            {
                int currentOrder = slot.State.DspOrder;
                actions.ShowNumericCombo(number, L10n.T("Plugin.DspOrder"),
                    new(-999, 999, 1, 1, "", [-999, 0, 999]), currentOrder, n =>
                    {
                        if (_busy) return currentOrder;
                        currentOrder = n;
                        Work(() => slot.Host.ManageAsync(() => { slot.SetDspOrder(n); return Task.CompletedTask; }), slot);
                        return currentOrder;
                    });
            };
            row = row.Offset(0, 76);
        }
        if (!slot.Host.SafeMode && m.DriverInstaller is { } installer)
        {
            UiPrimitives.DrawSecondaryButton(g, t, hit, id + "driver", row, L10n.T("Plugin.Driver"), !_busy);
            _clicks[id + "driver"] = () =>
            {
                string prompt = L10n.T("Plugin.Driver") + "\n" + Path.Combine(slot.DirectoryPath, installer) + "\n\n" + L10n.T("Plugin.Trust");
                if (NativeDialogs.Confirm(actions.OwnerWindow.Handle, m.Title, prompt))
                    Work(() => slot.Host.ManageAsync(() => { slot.InstallDriver(); return Task.CompletedTask; }), slot);
            };
        }
        return bottom;
    }

    private void Curve(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect box, Task<float[]> task)
    {
        if (_preview != task)
        {
            _preview = task;
            if (!task.IsCompleted) task.GetAwaiter().OnCompleted(() => actions.Host.TryPost(() =>
            {
                if (_active && _preview == task) actions.Invalidate();
            }));
        }
        string label = L10n.T("Plugin.Curve");
        g.FillRoundedRect(box, 8, t.Inset(g));
        g.DrawText(label, box.Deflate(10, 4) with { Height = 18 }, t.TextSecondary, 12);
        hit.DescribeText(id, box, label);
        if (task.IsCompletedSuccessfully && task.Result is { Length: > 1 } points)
            PluginPainter.DrawCurve(g, box.Deflate(12, 26, 12, 10), points, t.Accent, handles: false);
    }

    private void Switch(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect, bool value, string label, Action click, bool available = true)
    {
        UiPrimitives.DrawSwitch(g, t, hit, id, rect, value, available && !_busy, tooltip: label);
        hit.DescribeControl(id, rect, label, UiAccessibleRole.CheckBox, value, available && !_busy);
        if (available) _clicks[id] = click;
    }

    private void Field(D2dTarget g, UiThemePalette t, UiHitMap hit, PluginSlot slot, PluginField field,
        string value, string id, UiRect row)
    {
        void Save(string next)
        {
            if (next == value || _busy) return;
            Work(() => slot.Host.ManageAsync(() =>
                slot.Configure(field, next) ? slot.SetAsync(true) : Task.CompletedTask), slot);
        }

        float width = field.Type == "bool" ? 42 : Math.Min(330, row.Width * .56f);
        var box = new UiRect(row.Right - width, row.Y, width, row.Height);
        string label = field.Label;
        g.DrawText(label, row with { Width = row.Width - width - 10 }, t.TextPrimary, 12.5f);
        if (field.Type == "bool")
        {
            Switch(g, t, hit, id, box, value == "true", label, () => Save(value == "true" ? "false" : "true"));
            return;
        }
        if (field.Type == "string")
        {
            UiPrimitives.DrawTextBox(g, t, hit, id, box, value, focused: actions.ActiveInlineEditTag == id,
                fontSize: 12, enabled: !_busy);
            hit.DescribeControl(id, box, label, UiAccessibleRole.TextBox, null, !_busy);
            _clicks[id] = () => actions.StartInlineEdit(id, box, value, null, (text, _) => Save(text),
                maxLength: field.MaxLength ?? 128);
            return;
        }
        string display = field.Type == "int" ? field.Range.Format(int.Parse(value, CultureInfo.InvariantCulture)) : value;
        UiPrimitives.DrawComboBox(g, t, hit, id, box, display, enabled: !_busy);
        hit.DescribeControl(id, box, label + " · " + display, UiAccessibleRole.ComboBox, null, !_busy);
        if (field.Type == "int")
        {
            _clicks[id] = () =>
            {
                int current = int.Parse(value, CultureInfo.InvariantCulture);
                actions.ShowNumericCombo(box, label, field.Range, current, n =>
                {
                    if (_busy) return current;
                    string next = n.ToString(CultureInfo.InvariantCulture);
                    // The numeric popup can stay open for multiple commits.
                    Save(next);
                    value = next;
                    return current = n;
                });
            };
        }
        else _clicks[id] = () => actions.ShowCombo(box, field.Choices.Select(v => new ComboChoice(v, v)).ToArray(),
            value, choice => Save(choice.Key));
    }

    public bool OnPointerMove(float x, float y, bool leftDown) =>
        leftDown && (_reorder.Pressed ? _reorder.Move(y, _scroll, _viewport) : _scroll.DragMove(y));

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        if (!_busy && targetId?.StartsWith(Grip, StringComparison.Ordinal) == true)
        {
            _reorder.Begin(targetId[Grip.Length..], e.Y);
            return true;
        }
        return targetId == "plugins.scroll" && _scroll.BeginDrag(e.Y);
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        if (_scroll.Dragging) { _scroll.EndDrag(); return true; }
        if (_reorder.Pressed)
        {
            if (_reorder.End(_viewport.Contains(e.X, e.Y)) is { } change && _host is { } host)
                EditChain(host, () => host.MoveEffect(change.Source, change.Anchor, change.After));
            return true;
        }
        if (_busy || clickId == null || !_clicks.TryGetValue(clickId, out var click)) return false;
        click();
        return true;
    }

    public void OnCaptureLost() { _scroll.EndDrag(); _reorder.End(false); }
    public bool OnMouseWheel(float x, float y, float delta, bool horizontal)
    {
        if (horizontal || !_viewport.Contains(x, y)) return false;
        _scroll.OnWheel(delta);
        return true;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt) => false;
    public void Dispose() { _disposed = true; OnDeactivated(); }

    private void PickDspTarget(PluginSlot slot, UiRect box, bool add = false, string? existingInstanceId = null)
    {
        Work(async () =>
        {
            var targets = await Task.Run(() => slot.Host.Targets(slot.Manifest.Grants.Contains("audio.capture"))).ConfigureAwait(false);
            actions.Host.TryPost(() =>
            {
                if (_disposed || !_active) return;
                actions.ShowCombo(box, targets.Select((item, i) => new ComboChoice(i.ToString(), item.Label)).ToArray(), "", c =>
                {
                    var item = targets[int.Parse(c.Key)];
                    Work(() => slot.Host.ManageAsync(() =>
                    {
                        if (existingInstanceId != null)
                        {
                            if (slot.Dsp == null) return Task.CompletedTask;
                            var cur = slot.State.Instances?.FirstOrDefault(x => x.Id == existingInstanceId);
                            if (cur != null) slot.UpdateInstance(existingInstanceId, cur with { Target = item.Key, Edge = item.Edge });
                        }
                        else if (add)
                        {
                            if (slot.Dsp == null || item.Key == null) return Task.CompletedTask;
                            string name = "fx-" + Guid.NewGuid().ToString("N")[..8];
                            slot.UpdateInstance(name, slot.Snapshot() with { Id = name, Target = item.Key, Edge = item.Edge });
                        }
                        else if (slot.Dsp != null)
                            slot.SetEffect(slot.Snapshot() with { Target = item.Key, Edge = item.Edge });
                        else
                        {
                            slot.State.Target = item.Key;
                            slot.State.Edge = item.Edge;
                            slot.Save();
                        }
                        return Task.CompletedTask;
                    }));
                });
            });
        });
    }
}

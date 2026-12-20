using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class MainWindowShell
{
    private const float GroupHeight = 20;
    private readonly record struct ExtensionRow(PluginView Page, float Offset, string Header);
    private ExtensionRow[] _extensions = [];
    private PluginView? _extension;
    private UiScrollState? _navScroll;
    private bool _revealSelection;
    private int _layoutBuiltins;

    internal void OpenExtension(PluginView page)
    {
        CheckExtension();
        if (ExtensionAt(page.NavigationId) != page) return;
        Navigate(MainNavTab.Plugins, page);
        ShowMain(0);
    }

    private int SelectedIndex => _extension == null ? (int)_currentTab :
        BuiltinCount + Array.FindIndex(_extensions, row => row.Page == _extension);

    internal void CheckExtension()
    {
        var pages = PluginUi.Active ? PluginUi.Sidebar() : [];
        if (_extensions.Length == 0 && pages.Length == 0) return;
        var rows = new ExtensionRow[pages.Length];
        float offset = 0;
        for (int i = 0; i < pages.Length; i++)
        {
            var page = pages[i];
            string header = i == 0 || page.Group != pages[i - 1].Group ? page.Group : "";
            if (header.Length != 0) offset += GroupHeight;
            rows[i] = new(page, offset, header);
            offset += ItemStep;
        }
        // Unrelated slot or theme updates must not move a scrolled list.
        if (rows.AsSpan().SequenceEqual(_extensions)) return;
        _extensions = rows;

        // A replacement of the same view keeps the active page. An offline
        // client or a hidden entry yields immediately to plugin management.
        bool removed = false;
        if (_extension is { } previous)
        {
            _extension = pages.FirstOrDefault(p => p.Client == previous.Client && p.Id == previous.Id);
            removed = _extension == null;
        }
        int capacity = NavigationItems.Length + pages.Length;
        if (_navigationMotion.Length != capacity)
        {
            _navigationMotion = new NavigationItemMotion[capacity];
            _navigationHighlights = new NavigationHighlight[capacity];
        }
        ResetNavigationMotion();
        if (removed) NavigateTo(MainNavTab.Plugins);
    }

    private PluginView? ExtensionAt(string? id)
    {
        if (id?.StartsWith("nav.plugin/", StringComparison.Ordinal) == true)
            foreach (var row in _extensions)
                if (row.Page.NavigationId == id && !row.Page.Disposed && row.Page.Client.Online && !row.Page.Hidden)
                    return row.Page;
        return null;
    }

    internal bool DropOnExtension(float x, float y, string kind, string value)
    {
        if (PluginInput?.Drop(x, y, kind, value) == true) return true;
        if (ExtensionAt(_hit.HitTest(x, y)?.Id) is not { } page) return false;
        var root = page.Tree.Root;
        string action = root.Data.Str("onDrop");
        if (action == "" || root.Data.Flag("disabled") ||
            page.Tree.State.GetValueOrDefault(root.Data.Str("disabled")) is "true" or "True" or "1") return false;
        page.Client.Send(new("ui.event", Id: page.Id, Node: root.Id, Verb: "onDrop",
            Value: kind + ":" + value, Args: ["0", "0", "0", "0", action]));
        _host.TryPost(() =>
        {
            if (ExtensionAt(page.NavigationId) == page) Navigate(MainNavTab.Plugins, page);
        });
        return true;
    }

    private void DrawGroup(D2dTarget g, UiRect row, string header, float expanded)
    {
        if (header.Length == 0) return;
        var box = row.Offset(0, -GroupHeight) with { Height = GroupHeight };
        if (expanded < 1)
            g.DrawLine(box.X + 8, box.CenterY, box.Right - 8, box.CenterY, _theme.Border.WithAlphaFraction(1 - expanded), 1);
        if (expanded > 0)
            g.DrawText(header, box.Deflate(8, 0), _theme.TextSecondary.WithAlphaFraction(expanded), 11, 600);
    }

    private float DrawNavBadge(D2dTarget g, UiRect row, UiRect icon, PluginNavigation nav, float expanded)
    {
        if (nav.Badge.Length == 0) return 0;
        var ink = _theme.HighContrastScrollInk ?? PluginSkin.Resolve(_theme, nav.BadgeColor, _theme.Accent);
        ink = ink.WithAlpha(255);
        if (expanded < .5f || nav.Badge == "•")
        {
            float x = expanded < .5f ? icon.Right + 2 : row.Right - 13;
            float y = expanded < .5f ? icon.Y - 1 : row.CenterY;
            g.FillEllipse(x, y, 4.8f, 4.8f, _theme.WindowBg);
            g.FillEllipse(x, y, 3.5f, 3.5f, ink);
            return 22;
        }
        float width = Math.Min(54, UiPrimitives.MeasureTextWidth(nav.Badge, 10, 600) + 12);
        var badge = new UiRect(row.Right - 8 - width, row.CenterY - 8, width, 16);
        g.FillRoundedRect(badge, UiMetrics.ControlRadius(8), ink);
        g.DrawText(nav.Badge, badge, UiThemePalette.Luminance(ink) > .179 ? UiColor.Black : UiColor.White,
            10, 600, UiTextAlign.Center);
        return width + 12;
    }
}

using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class MainWindowShell
{
    private PluginView? _extension;
    internal void CheckExtension()
    {
        if (_extension is not { } view || !view.Disposed && view.Client.Online) return;
        _extension = PluginUi.Pages().FirstOrDefault(v => v.Client == view.Client && v.Id == view.Id);
        if (_extension == null) NavigateTo(MainNavTab.Plugins);
    }

    private void OpenExtension(PluginView page)
    {
        if (page.Disposed || !page.Client.Online) return;
        CloseInlineEdit(commit: true);
        ClosePopups();
        _activePage?.OnDeactivated();
        _activePage = null;
        _extension = page;
        _currentTab = MainNavTab.Plugins;
        ResetNavigationMotion();
        Invalidate();
    }

    private void DrawExtensions(D2dTarget g, UiRect bounds)
    {
        float y = _navigationPatch.Bottom + 4;
        var pages = PluginUi.Pages().ToArray();
        for (int i = 0; i < pages.Length; i++, y += 34)
        {
            var page = pages[i];
            bool more = IsOverflow(i, pages.Length);
            var r = new UiRect(bounds.X + 10, y, bounds.Width - 20, 30);
            string id = "extension." + i;
            string label = more ? L10n.T("Auto.More") : page.PageLabel;
            UiPrimitives.DrawSecondaryButton(g, _theme, _hit, id, r, _config.MainSidebarCollapsed ? "" : label,
                icon: more ? UiIcon.More : UiIcon.Plugins, active: page == _extension, tooltip: label);
            _hit.DescribeControl(id, r, label, UiAccessibleRole.Button, null, true);
            if (more) break;
        }
    }

    internal bool DropOnExtension(float x, float y, string kind, string value)
    {
        if (PluginInput?.Drop(x, y, kind, value) == true) return true;
        if (_hit.HitTest(x, y)?.Id is not { } id || !id.StartsWith("extension.", StringComparison.Ordinal) ||
            !int.TryParse(id.AsSpan(10), out int index)) return false;
        var pages = PluginUi.Pages().ToArray();
        if ((uint)index >= (uint)pages.Length || IsOverflow(index, pages.Length)) return false;
        var page = pages[index];
        var root = page.Tree.Root;
        string action = root.Data.Str("onDrop");
        if (action == "" || root.Data.Flag("disabled") ||
            page.Tree.State.GetValueOrDefault(root.Data.Str("disabled")) is "true" or "True" or "1") return false;
        page.Client.Send(new("ui.event", Id: page.Id, Node: root.Id, Verb: "onDrop",
            Value: kind + ":" + value, Args: ["0", "0", "0", "0", action]));
        _host.TryPost(() => OpenExtension(page));
        return true;
    }

    private bool IsOverflow(int index, int count)
    {
        float bottom = _themeSwitchBounds.IsEmpty ? _navigationBounds.Bottom - 54 : _themeSwitchBounds.Y - 6;
        return _navigationPatch.Bottom + 4 + 34 * index + 68 > bottom && index + 1 < count;
    }

    private bool OpenExtensionAt(string id)
    {
        if (!int.TryParse(id.AsSpan(10), out int index)) return false;
        var pages = PluginUi.Pages().ToArray();
        if ((uint)index >= (uint)pages.Length) return false;
        if (IsOverflow(index, pages.Length))
            ShowMenuAtCursor(pages.Skip(index).Select(p => new UiMenuItem { Text = p.PageLabel, Click = () => OpenExtension(p) }).ToList());
        else OpenExtension(pages[index]);
        return true;
    }
}

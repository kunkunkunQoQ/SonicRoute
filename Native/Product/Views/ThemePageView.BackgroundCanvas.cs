using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class ThemePageView
{
    private const string EditBackground = "th.bg.edit";
    private BackgroundCropWindow? _cropWindow;

    private string? BackgroundImageId(bool shared) =>
        shared ? _actions.Config.SharedBackgroundImage : _actions.Config.MainBackgroundImage;

    private SharedPanelBackgroundLayout? GetPreviewLayout(bool shared)
    {
        if (shared) return _actions.Host.GetSharedBackgroundPreviewLayout();
        var owner = _actions.OwnerWindow;
        var main = new UiRect(0, 0, owner.WidthPx, owner.HeightPx);
        return new SharedPanelBackgroundLayout(main, main, default, default, default);
    }

    private void OpenBackgroundCrop()
    {
        if (_cropWindow is { IsVisible: true })
        {
            _cropWindow.RequestFocus();
            return;
        }
        bool shared = _previewShared;
        string? imageId = BackgroundImageId(shared);
        if (imageId == null || GetPreviewLayout(shared) is not { } layout) return;
        _cropWindow = BackgroundCropWindow.Open(_actions.OwnerWindow, _actions.Theme, layout.ForEditing(), shared,
            BackgroundCrops.From(_actions.Config),
            (width, height) => BackgroundImageId(shared) == imageId ? _actions.Host.Backgrounds.Get(shared, width, height) : null,
            positions => SaveBackgroundCrops(shared, imageId, positions),
            _actions.Config.MainSidebarCollapsed);
        if (_cropWindow == null) _actions.ShowNotice(L10n.T("Th.BgImportFailed"));
    }

    private void SaveBackgroundCrops(bool shared, string imageId, BackgroundCrops crops)
    {
        if (BackgroundImageId(shared) != imageId) return;
        var current = BackgroundCrops.From(_actions.Config);
        if (shared)
        {
            if (current.Shared == crops.Shared && current.Panels == crops.Panels) return;
            _actions.Config.SharedBackgroundPosition = crops.Shared;
            _actions.Config.SharedBackgroundPanelPositions = crops.Panels;
        }
        else
        {
            if (current.Main == crops.Main) return;
            _actions.Config.MainBackgroundPosition = crops.Main;
        }
        if (_actions.CommitSettings()) _actions.Host.RefreshBackgroundPosition(shared);
    }

    private void CloseEditorWindows()
    {
        if (_cropWindow is { IsVisible: true }) _cropWindow.CloseWindow();
        if (_pickerWindow is { IsVisible: true }) _pickerWindow.CloseWindow();
        _cropWindow = null;
        _pickerWindow = null;
    }
}

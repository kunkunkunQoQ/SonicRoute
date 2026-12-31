namespace SonicRoute.Native.Ui;

// Shared immutable colours. Select once per backdrop, including when Windows
// declines blur or an image could not be decoded. Never sample the desktop.
internal sealed class UiSurfaces
{
    internal static readonly UiSurfaces Dark = new(true, false);
    internal static readonly UiSurfaces Light = new(false, false);
    internal static readonly UiSurfaces DarkGlass = new(true, true);
    internal static readonly UiSurfaces LightGlass = new(false, true);
    internal static readonly UiSurfaces DarkImage = new(true, false, image: true);
    internal static readonly UiSurfaces LightImage = new(false, false, image: true);

    internal readonly UiColor CardTop, CardBottom, Field, Inset, Edge, Rule, Track, Caption, Rail, Highlight;
    internal readonly byte SelectionAlpha;
    internal readonly bool IsGlass;

    private UiSurfaces(bool dark, bool glass, bool image = false)
    {
        // Images need more contrast than the already blurred desktop. Leave the
        // original bitmap sharp and alter only the surfaces above it.
        IsGlass = glass;
        bool translucent = glass || image;
        UiColor Surface(UiColor solid, UiColor blurred, UiColor picture) => image ? picture : glass ? blurred : solid;
        byte Alpha(byte solid, byte blurred, byte picture) => image ? picture : glass ? blurred : solid;
        SelectionAlpha = Alpha(215, 153, 193);
        if (dark)
        {
            CardTop = Surface(new(43, 46, 53), new(42, 42, 42, 95), new(34, 42, 61, 170));
            CardBottom = Surface(new(36, 39, 46), new(18, 18, 18, 83), new(11, 18, 35, 158));
            Rail = Surface(new(36, 40, 48, 244), new(21, 21, 21, 78), new(11, 22, 41, 158));
            Field = Surface(new(4, 11, 30, 69), new(11, 11, 11, 54), new(4, 11, 30, 88));
            Inset = Surface(new(10, 17, 37, 69), new(17, 17, 17, 59), new(10, 17, 37, 95));
            Edge = UiColor.White.WithAlpha(Alpha(29, 47, 47));
            Rule = new(232, 240, 255, Alpha(27, 46, 42));
            Track = new(244, 248, 255, 69);
            Caption = Surface(new(186, 195, 209), new(235, 236, 238), new(224, 232, 246));
            Highlight = UiColor.White.WithAlpha(Alpha(17, 24, 24));
        }
        else
        {
            CardTop = UiColor.White.WithAlpha(Alpha(255, 135, 203));
            CardBottom = Surface(new(248, 250, 254), new(248, 248, 248, 104), new(241, 249, 255, 190));
            Rail = Surface(new(240, 248, 255, 246), new(247, 247, 247, 99), new(240, 248, 255, 191));
            Field = UiColor.White.WithAlpha(Alpha(218, 95, 139));
            Inset = Surface(new(227, 236, 248, 124), new(250, 250, 250, 94), new(245, 251, 255, 145));
            Edge = translucent ? UiColor.White.WithAlpha(148) : new(48, 74, 107, 35);
            Rule = new(24, 52, 78, Alpha(35, 42, 42));
            Track = new(33, 58, 88, 55);
            Caption = Surface(new(80, 95, 114), new(44, 46, 49), new(45, 63, 82));
            Highlight = UiColor.White.WithAlpha(Alpha(150, 110, 110));
        }
    }
}

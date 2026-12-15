namespace SonicRoute.Native.Ui.Holidays;

internal enum HolidayMotionKind : byte
{
    None = 0,
    LanternSway,
    SkyLanternRise,
    BambooRipple,
    MoonPetal,
    FireworkBloom,
    AuroraChampagne,
    HalloweenGhost,
    ChristmasSnow,
}

internal readonly record struct HolidaySpec(
    HolidayId Id,
    string Key,
    string NameKey,
    UiColor DarkAccent,
    UiColor LightAccent,
    UiColor SecondaryColor,
    UiColor TertiaryColor,
    string BadgePath,
    string ParticlePath,
    HolidayMotionKind Motion,
    bool HasSantaHat = false);

/// <summary>
/// Curated visual palettes and 24x24 vector emblems for 8 major Chinese and international holidays.
/// Zero external assets; all vector paths compile lazily into D2D path geometries only on holiday days.
/// </summary>
internal static class HolidayCatalog
{
    internal const string SantaHatRedPath = "M4,17.5 Q7.5,5.5 19.5,8.5 Q16,12.5 17.5,17.5 Z";
    internal const string SantaHatTrimPath = "M2.5,16.8 Q10.5,15.4 18.8,16.8 Q19.2,18.8 18.2,19.8 Q10.5,18.8 3,19.8 Q2,18.6 2.5,16.8 Z";
    internal const string GhostBodyPath = "M5,13 A7,7 0 0 1 19,13 L19,20.2 L16.7,18.2 L14.4,20.2 L12,18.2 L9.6,20.2 L7.3,18.2 L5,20.2 Z";
    internal const string GhostHeadbandPath = "M3.2,12.8 L3.2,11 A8.8,8.8 0 0 1 20.8,11 L20.8,12.8";
    internal const string BlossomPath = "M12,4 Q15,9 12,12 Q9,9 12,4 Z M20,12 Q15,15 12,12 Q15,9 20,12 Z M12,20 Q9,15 12,12 Q15,15 12,20 Z M4,12 Q9,9 12,12 Q9,15 4,12 Z";
    internal const string StarFourPath = "M12,2 L14.1,9.9 L22,12 L14.1,14.1 L12,22 L9.9,14.1 L2,12 L9.9,9.9 Z";
    internal const string SnowflakePath = "M12,2 L12,22 M3.3,7 L20.7,17 M20.7,7 L3.3,17 M9.5,4.8 L12,7.2 L14.5,4.8 M9.5,19.2 L12,16.8 L14.5,19.2 M5.4,10.2 L7.6,9.5 L7.2,7.2 M18.6,13.8 L16.4,14.5 L16.8,16.8 M16.8,7.2 L16.4,9.5 L18.6,10.2 M7.2,16.8 L7.6,14.5 L5.4,13.8";
    internal const string BambooLeafPath = "M3,20 Q9.5,8.5 21,3.5 Q16.5,15 3,20 Z";
    internal const string MusicNotePath = "M9,18 L9,6 L20,4 L20,15 M9,18 A2.6,2.2 0 1 1 6.4,15.8 A2.6,2.2 0 0 1 9,18 M20,15 A2.6,2.2 0 1 1 17.4,12.8 A2.6,2.2 0 0 1 20,15";
    internal const string BatPath = "M2,12 Q5,7 8,10 Q10,6 12,9 Q14,6 16,10 Q19,7 22,12 Q18,13 16,16 Q14,13 12,15 Q10,13 8,16 Q6,13 2,12 Z";
    internal const string BunnyPath = "M10,10 Q9,4 11,4 Q12.5,4 12,10 M13.5,10 Q14.5,4.5 16.5,5 Q17.5,6 15,10.5 M8,15 A4.5,3.8 0 1 0 17,15 A4.5,3.8 0 1 0 8,15 M17,16 A1.5,1.5 0 1 0 19.5,16 A1.5,1.5 0 1 0 17,16";
    internal const string PumpkinPath = "M12,6 Q13,3 15.5,2.5 M4,14 A8,6.5 0 1 0 20,14 A8,6.5 0 1 0 4,14";
    internal const string StarFivePath = "M12,2.5 L14.9,8.4 L21.4,9.3 L16.7,13.9 L17.8,20.4 L12,17.3 L6.2,20.4 L7.3,13.9 L2.6,9.3 L9.1,8.4 Z";
    internal const string SkyLanternPath = "M8,4 Q12,2 16,4 L19,12 Q18,17.5 15.5,19.5 L8.5,19.5 Q6,17.5 5,12 Z";
    internal const string PeaceDovePath = "M3,14 Q7,12 10,11 Q11,6 16,4 Q15,9 14,11 Q18,10 21,12 Q17,14 14,15 Q12,18 8,19 Q10,16 10,14 Q6,15 3,14 Z";
    internal const string ChineseKnotDiamondPath = "M12,4.5 L18.5,11 L12,17.5 L5.5,11 Z";
    internal const string ZongziBodyPath = "M12,2.2 Q16.8,6.6 21.0,16.4 Q21.8,19.4 18.8,20.4 Q12,21.8 5.2,20.4 Q2.2,19.4 3.0,16.4 Q7.2,6.6 12,2.2 Z";
    internal const string ZongziFoldPath = "M12,2.2 Q15.4,9.2 13.0,20.8 Q16.2,21.0 18.8,20.4 Q21.8,19.4 21.0,16.4 Q16.8,6.6 12,2.2 Z";
    internal const string ZongziVeinsPath = "M10.8,5.8 Q8.4,11.2 6.0,17.2 M12.2,6.8 Q10.6,12.8 9.2,18.8 M15.2,8.4 Q17.2,12.8 18.6,17.4";
    internal const string ZongziCordPath = "M7.0,10.2 Q12.2,12.6 17.8,14.8 M16.6,9.8 Q11.8,13.0 5.8,15.6 M4.2,17.4 Q12,18.9 19.8,17.4";
    internal const string CarrotNosePath = "M8,9.6 L20.5,12.2 L8,14.4 Q7,12 8,9.6 Z";
    internal const string IciclePath = "M8.5,1.5 L15.5,1.5 L12.8,22.2 Q12,23.2 11.2,22.2 Z";
    internal const string FluteCupPath = "M8.6,3.0 L15.4,3.0 L14.4,12.2 Q13.8,15.0 12.0,15.2 Q10.2,15.0 9.6,12.2 Z";
    internal const string FluteLiquidPath = "M9.1,6.4 L14.9,6.4 L14.3,12.0 Q13.7,14.6 12.0,14.8 Q10.3,14.6 9.7,12.0 Z";
    internal const string FuDiamondPath = "M12,2.2 L21.8,12 L12,21.8 L2.2,12 Z";
    internal const string IngotBowlPath = "M2.6,11.6 Q6.4,13.6 12,13.6 Q17.6,13.6 21.4,11.6 Q20.4,18.2 15.8,19.6 Q12,20.4 8.2,19.6 Q3.6,18.2 2.6,11.6 Z";
    internal const string PumpkinTriEyesPath = "M6.5,11.2 L9.4,9.6 L10.2,12.4 Z M17.5,11.2 L14.6,9.6 L13.8,12.4 Z M12,12.5 L12.9,14.2 L11.1,14.2 Z";
    internal const string PumpkinZigzagMouthPath = "M6.6,15.6 L8.6,17.2 L10.3,15.8 L12.0,17.4 L13.7,15.8 L15.4,17.2 L17.4,15.6";
    internal const string PumpkinStemPath = "M12,6.0 Q12.2,2.6 15.6,1.8";
    internal const string PumpkinVinePath = "M13.0,4.2 Q9.4,1.8 6.8,4.8 Q7.6,6.6 8.4,6.2";
    internal const string ZongziBowPath = "M12.1,13.1 Q8.4,10.8 8.4,13.2 Q8.4,15.0 12.1,13.5 Q15.8,10.8 15.8,13.2 Q15.8,15.0 12.1,13.5 M11.8,13.6 L9.9,16.7 M12.4,13.6 L14.5,16.5";
    internal const string CobwebRightPath = "M23,1 L1,1 M23,1 L3,9.8 M23,1 L7.4,16.6 M23,1 L14.2,21 M23,1 L23,23 M15.9,1 Q16.6,3.5 16.5,3.8 Q18.1,5.6 18.0,6.0 Q19.9,7.0 20.2,7.5 Q21.8,7.9 23,8.1 M8.8,1 Q10.1,5.8 10.1,6.7 Q13.2,10.2 13.0,11.0 Q16.9,13.1 17.3,13.9 Q20.7,14.8 23,15.2 M1.7,1 Q3.6,8.4 3.6,9.5 Q8.3,14.9 8.0,16.0 Q13.8,19.1 14.5,20.4 Q19.5,21.7 23,22.3";
    internal const string CobwebLeftPath = "M1,1 L23,1 M1,1 L21,9.8 M1,1 L16.6,16.6 M1,1 L9.8,21 M1,1 L1,23 M8.1,1 Q7.4,3.5 7.5,3.8 Q5.9,5.6 6.0,6.0 Q4.1,7.0 3.8,7.5 Q2.2,7.9 1,8.1 M15.2,1 Q13.9,5.8 13.9,6.7 Q10.8,10.2 11.0,11.0 Q7.1,13.1 6.7,13.9 Q3.3,14.8 1,15.2 M22.3,1 Q20.4,8.4 20.4,9.5 Q15.7,14.9 16.0,16.0 Q10.2,19.1 9.5,20.4 Q4.5,21.7 1,22.3";
    internal const string MoonRabbitFillPath = "M9.2,9.2 Q7.8,3.6 9.8,3.0 Q11.4,3.2 11.4,8.6 Q12.6,3.6 14.6,4.2 Q15.6,5.2 13.4,9.8 Q17.6,10.6 18.4,14.8 Q19.8,14.6 20.2,16.2 Q19.8,18.0 17.8,17.8 Q16.6,19.4 13.0,19.6 L7.6,19.6 Q6.4,19.2 6.8,18.0 Q7.6,17.4 9.0,17.4 Q6.4,15.6 6.8,12.8 Q7.2,10.4 9.2,9.2 Z";
    internal const string MooncakeScallopPath = "M20.7,14.3 Q21.9,17.7 18.4,18.4 Q17.7,21.9 14.3,20.7 Q12.0,23.4 9.7,20.7 Q6.3,21.9 5.6,18.4 Q2.1,17.7 3.3,14.3 Q0.6,12.0 3.3,9.7 Q2.1,6.3 5.6,5.6 Q6.3,2.1 9.7,3.3 Q12.0,0.6 14.3,3.3 Q17.7,2.1 18.4,5.6 Q21.9,6.3 20.7,9.7 Q23.4,12.0 20.7,14.3 Z";
    internal const string OsmanthusBranchPath = "M23.5,2.5 Q16.5,6.8 11.2,11.6 Q6.4,15.4 2.2,17.2 M14.8,8.4 Q11.4,6.4 8.2,6.2 M9.8,12.6 Q10.8,16.2 9.4,19.4";

    private static readonly HolidaySpec NoneSpec = new(
        HolidayId.None, "auto", "Hol.Auto",
        UiColor.FromRgb(0x00, 0xE5, 0xFF), UiColor.FromRgb(0x00, 0x9F, 0xB8),
        UiColor.FromRgb(0x00, 0xE5, 0xFF), UiColor.FromRgb(0x38, 0xBD, 0xF8),
        "", "", HolidayMotionKind.None);

    internal static readonly HolidaySpec[] All =
    [
        new(
            HolidayId.SpringFestival, "spring", "Hol.Spring",
            UiColor.FromRgb(0xE8, 0x35, 0x35), UiColor.FromRgb(0xDC, 0x26, 0x26),
            UiColor.FromRgb(0xFB, 0xBF, 0x24), UiColor.FromRgb(0xFF, 0x7A, 0x45),
            "M9,3 L15,3 M12,3 L12,5 M6,9 Q6,5 12,5 Q18,5 18,9 L18,13 Q18,17 12,17 Q6,17 6,13 Z M12,5 L12,17 M9,17 L15,17 M12,17 L12,22 M9.5,19.5 L9.5,21.5 M14.5,19.5 L14.5,21.5",
            StarFourPath, HolidayMotionKind.LanternSway),

        new(
            HolidayId.LanternFestival, "lantern", "Hol.Lantern",
            UiColor.FromRgb(0xFB, 0x92, 0x3C), UiColor.FromRgb(0xEA, 0x58, 0x0C),
            UiColor.FromRgb(0xFD, 0xE0, 0x47), UiColor.FromRgb(0xF9, 0x73, 0x16),
            "M12,2 L12,5 M7,5 L17,5 L20,11 L16,17 L8,17 L4,11 Z M12,5 L12,17 M12,17 L12,22 M9,20 L15,20",
            SkyLanternPath, HolidayMotionKind.SkyLanternRise),

        new(
            HolidayId.DragonBoat, "dragonboat", "Hol.DragonBoat",
            UiColor.FromRgb(0x10, 0xB9, 0x81), UiColor.FromRgb(0x05, 0x96, 0x69),
            UiColor.FromRgb(0xEA, 0xB3, 0x08), UiColor.FromRgb(0x34, 0xD3, 0x99),
            "M12,3 L20.5,17.5 Q21,19.5 18.8,20 L5.2,20 Q3,19.5 3.5,17.5 Z M8.5,11.5 L15.5,15.5 M15.5,11.5 L8.5,15.5",
            BambooLeafPath, HolidayMotionKind.BambooRipple),

        new(
            HolidayId.MidAutumn, "midautumn", "Hol.MidAutumn",
            UiColor.FromRgb(0xF5, 0x9E, 0x0B), UiColor.FromRgb(0xD9, 0x77, 0x06),
            UiColor.FromRgb(0x81, 0x8C, 0xF8), UiColor.FromRgb(0xFD, 0xE6, 0x8A),
            "M12,4 A8,8 0 1 0 12,20 A8,8 0 1 0 12,4 M6,15 Q12,12 18,15 M15,8.5 L15.2,8.5",
            BlossomPath, HolidayMotionKind.MoonPetal),

        new(
            HolidayId.NationalDay, "nationalday", "Hol.NationalDay",
            UiColor.FromRgb(0xDE, 0x29, 0x10), UiColor.FromRgb(0xC8, 0x1E, 0x1E),
            UiColor.FromRgb(0xFF, 0xDE, 0x00), UiColor.FromRgb(0xFB, 0xBF, 0x24),
            StarFivePath,
            StarFivePath, HolidayMotionKind.FireworkBloom),

        new(
            HolidayId.NewYear, "newyear", "Hol.NewYear",
            UiColor.FromRgb(0x38, 0xBD, 0xF8), UiColor.FromRgb(0x02, 0x84, 0xC7),
            UiColor.FromRgb(0xFB, 0xBF, 0x24), UiColor.FromRgb(0xA7, 0x8B, 0xFA),
            "M12,2 L12,6 M12,18 L12,22 M2,12 L6,12 M18,12 L22,12 M5,5 L8,8 M16,16 L19,19 M19,5 L16,8 M8,16 L5,19 M12,9.5 A2.5,2.5 0 1 0 12,14.5 A2.5,2.5 0 1 0 12,9.5",
            StarFourPath, HolidayMotionKind.AuroraChampagne),

        new(
            HolidayId.Halloween, "halloween", "Hol.Halloween",
            UiColor.FromRgb(0xF9, 0x73, 0x16), UiColor.FromRgb(0xEA, 0x58, 0x0C),
            UiColor.FromRgb(0xA8, 0x55, 0xF7), UiColor.FromRgb(0xFD, 0xBA, 0x74),
            "M12,6 Q13,3.5 15.5,3 M4,13.5 A8,6.5 0 1 0 20,13.5 A8,6.5 0 1 0 4,13.5 M8.2,11.5 L10.2,12.8 L8.2,14 M15.8,11.5 L13.8,12.8 L15.8,14 M8.5,16.8 Q12,18.2 15.5,16.8",
            MusicNotePath, HolidayMotionKind.HalloweenGhost),

        new(
            HolidayId.Christmas, "christmas", "Hol.Christmas",
            UiColor.FromRgb(0x10, 0xB9, 0x81), UiColor.FromRgb(0x05, 0x96, 0x69),
            UiColor.FromRgb(0xEF, 0x44, 0x44), UiColor.FromRgb(0xE0, 0xF2, 0xFE),
            SnowflakePath,
            SnowflakePath, HolidayMotionKind.ChristmasSnow, HasSantaHat: true),
    ];

    internal static HolidaySpec Get(HolidayId id)
    {
        for (int i = 0; i < All.Length; i++)
            if (All[i].Id == id) return All[i];
        return NoneSpec;
    }
}

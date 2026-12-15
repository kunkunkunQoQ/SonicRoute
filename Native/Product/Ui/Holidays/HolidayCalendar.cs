using System;
using System.Globalization;
using SonicRoute.Core;

namespace SonicRoute.Native.Ui.Holidays;

internal enum HolidayId : byte
{
    None = 0,
    SpringFestival,
    LanternFestival,
    DragonBoat,
    MidAutumn,
    NationalDay,
    NewYear,
    Halloween,
    Christmas,
}

/// <summary>
/// Lazy, day-cached holiday detector covering 8 major Chinese and international festivals.
/// Never touched during process startup; non-holiday days short-circuit via a single DayNumber integer compare.
/// </summary>
internal static class HolidayCalendar
{
    private static int _cachedDayNumber = -1;
    private static HolidayId _cachedToday = HolidayId.None;
    private static long _lastClockCheckMs = long.MinValue;

    internal static HolidayId Resolve(AppConfig cfg)
    {
        if (!cfg.HolidayEasterEggsEnabled) return HolidayId.None;
        if (TryParseKey(cfg.HolidayPreviewId, out var preview) && preview != HolidayId.None)
            return preview;
        return ResolveToday();
    }

    internal static bool IsPreviewActive(AppConfig cfg) =>
        cfg.HolidayEasterEggsEnabled && TryParseKey(cfg.HolidayPreviewId, out var preview) && preview != HolidayId.None;

    internal static HolidayId ResolveToday()
    {
        // Avoid querying DateTime.Now on every animation frame; re-check wall clock at most every 30s.
        long tickMs = Environment.TickCount64;
        if (_cachedDayNumber >= 0 && (tickMs - _lastClockCheckMs) < 30_000L)
            return _cachedToday;
        _lastClockCheckMs = tickMs;

        var today = DateOnly.FromDateTime(DateTime.Now);
        int dayNum = today.DayNumber;
        if (dayNum == _cachedDayNumber) return _cachedToday;

        HolidayId detected = DetectForDate(today);
        _cachedToday = detected;
        _cachedDayNumber = dayNum;
        return detected;
    }

    internal static bool TryParseKey(string? key, out HolidayId id)
    {
        id = HolidayId.None;
        if (string.IsNullOrWhiteSpace(key) || string.Equals(key, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        id = key.Trim().ToLowerInvariant() switch
        {
            "spring" => HolidayId.SpringFestival,
            "lantern" => HolidayId.LanternFestival,
            "dragonboat" => HolidayId.DragonBoat,
            "midautumn" => HolidayId.MidAutumn,
            "nationalday" => HolidayId.NationalDay,
            "newyear" => HolidayId.NewYear,
            "halloween" => HolidayId.Halloween,
            "christmas" => HolidayId.Christmas,
            _ => HolidayId.None,
        };
        return id != HolidayId.None;
    }

    internal static HolidayId DetectForDate(DateOnly date)
    {
        int m = date.Month;
        int d = date.Day;

        // 1. Check Chinese lunisolar major festivals only in plausible Gregorian months.
        if (m is 1 or 2 or 3 or 5 or 6 or 9 or 10)
        {
            HolidayId lunarHit = DetectLunarFestival(date);
            if (lunarHit != HolidayId.None) return lunarHit;
        }

        // 2. Major Gregorian festivals (Chinese National Day + International).
        if ((m == 12 && d == 31) || (m == 1 && d == 1)) return HolidayId.NewYear;
        if (m == 10 && d is >= 1 and <= 7) return HolidayId.NationalDay;
        if ((m == 10 && d >= 30) || (m == 11 && d == 1)) return HolidayId.Halloween;
        if (m == 12 && d is >= 21 and <= 27) return HolidayId.Christmas;

        return HolidayId.None;
    }

    private static HolidayId DetectLunarFestival(DateOnly date)
    {
        try
        {
            // Local instance runs at most once per calendar day and is immediately eligible for GC.
            var cal = new ChineseLunisolarCalendar();
            var dt = new DateTime(date.Year, date.Month, date.Day);
            if (dt < cal.MinSupportedDateTime || dt > cal.MaxSupportedDateTime) return HolidayId.None;

            int lunarYear = cal.GetYear(dt);
            int rawMonth = cal.GetMonth(dt);
            int lunarDay = cal.GetDayOfMonth(dt);
            int leapMonth = cal.GetLeapMonth(lunarYear);

            if (leapMonth > 0 && rawMonth == leapMonth) return HolidayId.None;
            int lunarMonth = leapMonth > 0 && rawMonth > leapMonth ? rawMonth - 1 : rawMonth;

            // Spring Festival: Lunar New Year's Eve (29th/30th of 12th lunar month) through 1st month day 7.
            if (lunarMonth == 12)
            {
                int daysInLastMonth = cal.GetDaysInMonth(lunarYear, rawMonth);
                if (lunarDay == daysInLastMonth) return HolidayId.SpringFestival;
            }
            if (lunarMonth == 1 && lunarDay is >= 1 and <= 7) return HolidayId.SpringFestival;

            // Lantern Festival: Lunar 1st month day 15.
            if (lunarMonth == 1 && lunarDay == 15) return HolidayId.LanternFestival;

            // Dragon Boat Festival: Lunar 5th month day 5.
            if (lunarMonth == 5 && lunarDay == 5) return HolidayId.DragonBoat;

            // Mid-Autumn Festival: Lunar 8th month day 14..16 (exact Aug 15 keeps priority over Oct 1..7).
            if (lunarMonth == 8 && lunarDay == 15) return HolidayId.MidAutumn;
            if (lunarMonth == 8 && lunarDay is 14 or 16 && !(date.Month == 10 && date.Day is >= 1 and <= 7))
                return HolidayId.MidAutumn;
        }
        catch
        {
            // Never allow calendar failure to impact UI rendering.
        }

        return HolidayId.None;
    }
}

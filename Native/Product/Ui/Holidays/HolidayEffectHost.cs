using System;
using System.Diagnostics;
using SonicRoute.Core;

namespace SonicRoute.Native.Ui.Holidays;

internal enum HolidaySurfaceKind : byte
{
    MainWindow,
    QuickPanel,
    Osd,
    Companion,
}

/// <summary>
/// Full-UI Direct2D holiday atmosphere host with interactive mascots (Halloween ghost &amp; Christmas snowman)
/// and slider sparkles. True on-demand lifecycle: 0 ms startup cost, 0 bytes/draw-calls on non-holiday days,
/// and full host + D2D custom geometry unload whenever windows hide/minimize, switch holidays, or turn off.
/// </summary>
internal sealed class HolidayEffectHost
{
    internal const string GhostHitId = "holiday.ghost";
    internal const string SnowmanHitId = "holiday.snowman";

    internal static bool IsMascotHit(string? hitId) => hitId is GhostHitId or SnowmanHitId;

    // Static refcount + geometry tag so D2D holiday COM geometries unload immediately when unused or switching holidays.
    private static int _liveHostCount;
    private static HolidayId _loadedGeometryHoliday;

    // Tiny value-type memory (0 heap allocations) preserving dragged mascot placement across hide/show of the same holiday.
    private static HolidayId _savedMascotHoliday;
    private static float _savedMainNormX = -1f;
    private static float _savedMainNormY = -1f;
    private static float _savedPanelNormX = -1f;
    private static float _savedPanelNormY = -1f;

    private const int MaxAmbient = 28;
    private const int MaxBurst = 44;

    private struct AmbientMote
    {
        public float X;
        public float Y;
        public float SpeedX;
        public float SpeedY;
        public float Size;
        public float Phase;
        public float RotDeg;
        public float RotSpeed;
        public byte ColorSlot;
        public byte Depth;       // 0 = back soft bokeh, 1 = mid, 2 = foreground crisp
        public float Alpha;
    }

    private struct BurstParticle
    {
        public float X;
        public float Y;
        public float Vx;
        public float Vy;
        public float Gravity;
        public float Drag;
        public float Size;
        public float Age;
        public float Life;
        public float RotDeg;
        public float RotSpeed;
        public byte Shape;       // 0=glowDot, 1=holidayPath, 5=musicNote, 6=snowball
        public byte ColorSlot;
    }

    private bool _registered;
    private HolidayId _holidayId;
    private HolidaySpec _spec;
    private bool _visible;
    private bool _animationsEnabled = true;
    private bool _ambientSeeded;
    private long _lastTick;
    private float _elapsedSec;
    private float _sliderSparkCooldown;
    private uint _rng = 0x5A17C3E1u;
    private string? _cachedYearText;

    // Cached static multi-swag garland geometry (rebuilt only on resize; released in Pause/Unload)
    private nint _garlandGeom;
    private HolidayId _garlandHoliday;
    private float _garlandX;
    private float _garlandY;
    private float _garlandW;
    private int _garlandSwags;

    // Interactive draggable mascot state (Halloween headphone ghost / Christmas earmuff snowman)
    private bool _mascotHasPos;
    private bool _mascotDragging;
    private float _mascotNormX = 0.88f;
    private float _mascotNormY = 0.86f;
    private float _mascotX;
    private float _mascotY;
    private float _mascotVx;
    private float _mascotVy;
    private float _mascotTiltDeg;
    private float _mascotGrabOffX;
    private float _mascotGrabOffY;
    private float _mascotDragDist;
    private float _mascotHopAge = -1f;
    private float _mascotTrailCooldown;
    private UiRect _mascotBounds;

    private readonly AmbientMote[] _ambient = new AmbientMote[MaxAmbient];
    private readonly BurstParticle[] _bursts = new BurstParticle[MaxBurst];
    private int _burstCount;

    internal HolidayId ActiveId => _holidayId;
    internal HolidaySpec Spec => _spec;
    internal bool IsActive => _holidayId != HolidayId.None;
    internal bool IsDraggingMascot => _mascotDragging;

    internal bool NeedsAnimation =>
        _visible && _holidayId != HolidayId.None && _animationsEnabled;

    internal bool NeedsFastAnimation =>
        _burstCount > 0 || _mascotDragging || _mascotHopAge >= 0f || MathF.Abs(_mascotVx) > 2f || MathF.Abs(_mascotVy) > 2f;

    internal static HolidayEffectHost? Sync(ref HolidayEffectHost? slot, AppConfig cfg, bool visible, bool animationsEnabled, bool highContrast)
    {
        HolidayId id = highContrast ? HolidayId.None : HolidayCalendar.Resolve(cfg);
        if (id == HolidayId.None)
        {
            ClearSavedMascotPos();
            Unload(ref slot);
            return null;
        }
        if (!visible)
        {
            Unload(ref slot);
            return null;
        }

        if (_loadedGeometryHoliday != HolidayId.None && _loadedGeometryHoliday != id)
        {
            D2dSharedContext.ReleaseCustomPathGeometriesIfLoaded("hol.");
            ClearSavedMascotPos();
        }
        _loadedGeometryHoliday = id;

        if (slot == null)
        {
            slot = new HolidayEffectHost { _registered = true };
            _liveHostCount++;
        }
        else if (!slot._registered)
        {
            slot._registered = true;
            _liveHostCount++;
        }

        slot.UpdateState(id, visible: true, animationsEnabled);
        return slot;
    }

    /// <summary>
    /// Unloads this window's holiday host and particle arrays immediately; when no window is actively rendering
    /// a holiday, releases all cached Direct2D holiday path geometries to return memory footprint to zero.
    /// </summary>
    internal static void Unload(ref HolidayEffectHost? slot)
    {
        if (slot != null)
        {
            slot.Pause();
            if (slot._registered)
            {
                slot._registered = false;
                _liveHostCount = Math.Max(0, _liveHostCount - 1);
            }
            slot = null;
        }

        if (_liveHostCount == 0)
        {
            D2dSharedContext.ReleaseCustomPathGeometriesIfLoaded("hol.");
            _loadedGeometryHoliday = HolidayId.None;
        }
    }

    /// <summary>
    /// Called by transient windows (OSD, popups, history) on hide/close to release any holiday D2D geometries
    /// they compiled if no primary window is currently displaying a holiday.
    /// </summary>
    internal static void ReleaseGeometriesIfIdle()
    {
        if (_liveHostCount == 0)
        {
            D2dSharedContext.ReleaseCustomPathGeometriesIfLoaded("hol.");
            _loadedGeometryHoliday = HolidayId.None;
        }
    }

    private static void ClearSavedMascotPos()
    {
        _savedMascotHoliday = HolidayId.None;
        _savedMainNormX = _savedMainNormY = -1f;
        _savedPanelNormX = _savedPanelNormY = -1f;
    }

    private void UpdateState(HolidayId id, bool visible, bool animationsEnabled)
    {
        bool idChanged = _holidayId != id;
        _holidayId = id;
        _spec = HolidayCatalog.Get(id);
        _animationsEnabled = animationsEnabled;

        if (idChanged)
        {
            _ambientSeeded = false;
            _burstCount = 0;
            _mascotHasPos = false;
            _mascotDragging = false;
            _mascotVx = _mascotVy = _mascotTiltDeg = 0f;
            _mascotHopAge = -1f;
            _cachedYearText = id == HolidayId.NewYear
                ? (DateTime.Now.Month == 12 ? DateTime.Now.Year + 1 : DateTime.Now.Year).ToString()
                : null;
            ReleaseCachedGarland();
        }

        if (visible && !_visible)
        {
            _visible = true;
            _lastTick = Stopwatch.GetTimestamp();
        }
        else if (!visible && _visible)
        {
            Pause();
        }
    }

    internal void Pause()
    {
        _visible = false;
        _lastTick = 0;
        _burstCount = 0;
        _mascotDragging = false;
        _mascotVx = _mascotVy = _mascotTiltDeg = 0f;
        _mascotHopAge = -1f;
        ReleaseCachedGarland();
    }

    private void ReleaseCachedGarland()
    {
        if (_garlandGeom != 0)
            D2dSharedContext.ReleaseGeometry(ref _garlandGeom);
        _garlandHoliday = HolidayId.None;
        _garlandW = 0f;
        _garlandSwags = 0;
    }

    private nint GetOrBuildGarlandGeometry(D2dTarget g, float x, float y, float width, int swags, float sag)
    {
        if (_garlandGeom != 0 && _garlandHoliday == _holidayId && _garlandSwags == swags
            && MathF.Abs(_garlandX - x) < 0.25f && MathF.Abs(_garlandY - y) < 0.25f && MathF.Abs(_garlandW - width) < 0.25f)
            return _garlandGeom;

        ReleaseCachedGarland();
        Span<UiCubicSegment> segs = stackalloc UiCubicSegment[Math.Min(swags, 8)];
        int count = segs.Length;
        float segW = width / count;
        for (int s = 0; s < count; s++)
        {
            float sx0 = x + s * segW;
            float sx1 = sx0 + segW;
            segs[s] = new UiCubicSegment(sx0, y, sx0 + segW * 0.30f, y + sag, sx0 + segW * 0.70f, y + sag, sx1, y);
        }
        _garlandGeom = g.Shared.CreateCubicBezierGeometry(0, 0, 0, 0, 0, 0, 0, 0, curves: segs);
        _garlandHoliday = _holidayId;
        _garlandX = x;
        _garlandY = y;
        _garlandW = width;
        _garlandSwags = count;
        return _garlandGeom;
    }

    // ==================== Interactive Draggable Mascots (Halloween Ghost & Christmas Snowman) ====================

    internal bool TryBeginMascotDrag(string? hitId, float x, float y)
    {
        bool match = (_holidayId == HolidayId.Halloween && hitId == GhostHitId)
            || (_holidayId == HolidayId.Christmas && hitId == SnowmanHitId);
        if (!match) return false;

        _mascotDragging = true;
        _mascotHasPos = true;
        _mascotDragDist = 0f;
        _mascotVx = _mascotVy = 0f;
        _mascotHopAge = -1f;
        _mascotGrabOffX = _mascotX - x;
        _mascotGrabOffY = _mascotY - y;
        _lastTick = Stopwatch.GetTimestamp();
        return true;
    }

    internal bool DragMascotTo(float x, float y, UiRect bounds, HolidaySurfaceKind kind = HolidaySurfaceKind.MainWindow)
    {
        if (!_mascotDragging || _holidayId is not (HolidayId.Halloween or HolidayId.Christmas)) return false;
        _mascotBounds = bounds;

        float minX = bounds.X + 26f;
        float maxX = MathF.Max(minX, bounds.Right - 26f);
        float minY = bounds.Y + 44f;
        float maxY = MathF.Max(minY, bounds.Bottom - 26f);

        float nx = Math.Clamp(x + _mascotGrabOffX, minX, maxX);
        float ny = Math.Clamp(y + _mascotGrabOffY, minY, maxY);
        float dx = nx - _mascotX;
        float dy = ny - _mascotY;
        _mascotDragDist += MathF.Sqrt(dx * dx + dy * dy);

        _mascotVx = _mascotVx * 0.55f + (dx * 42f) * 0.45f;
        _mascotVy = _mascotVy * 0.55f + (dy * 42f) * 0.45f;
        _mascotTiltDeg = Math.Clamp(_mascotVx * 0.055f, -24f, 24f);

        _mascotX = nx;
        _mascotY = ny;
        if (bounds.Width > 1f) _mascotNormX = Math.Clamp((nx - bounds.X) / bounds.Width, 0.04f, 0.96f);
        if (bounds.Height > 1f) _mascotNormY = Math.Clamp((ny - bounds.Y) / bounds.Height, 0.08f, 0.94f);
        SaveMascotNorm(kind, _mascotNormX, _mascotNormY);

        if (_animationsEnabled && _mascotTrailCooldown <= 0f && (MathF.Abs(dx) > 1.2f || MathF.Abs(dy) > 1.2f))
        {
            _mascotTrailCooldown = 0.045f;
            if (_holidayId == HolidayId.Christmas)
                SpawnSnowBurst(nx, ny + 6f, snowballs: 0, flakes: 2);
            else
                SpawnGhostNotes(nx, ny + 8f, count: 1);
        }
        return true;
    }

    internal bool EndMascotDrag(bool cancelled = false)
    {
        if (!_mascotDragging) return false;
        _mascotDragging = false;

        if (!cancelled && _mascotDragDist < 6f)
        {
            _mascotVx = _mascotVy = 0f;
            _mascotHopAge = 0f;
            if (_animationsEnabled)
            {
                if (_holidayId == HolidayId.Christmas)
                    SpawnSnowBurst(_mascotX, _mascotY - 10f, snowballs: 5, flakes: 11);
                else
                    SpawnGhostNotes(_mascotX, _mascotY - 6f, count: 10);
            }
        }
        else
        {
            _mascotVx = Math.Clamp(_mascotVx, -320f, 320f);
            _mascotVy = Math.Clamp(_mascotVy, -320f, 320f);
            if (_animationsEnabled)
            {
                if (_holidayId == HolidayId.Christmas)
                    SpawnSnowBurst(_mascotX, _mascotY - 4f, snowballs: 2, flakes: 6);
                else
                    SpawnGhostNotes(_mascotX, _mascotY, count: 4);
            }
        }
        return true;
    }

    private void SaveMascotNorm(HolidaySurfaceKind kind, float nx, float ny)
    {
        _savedMascotHoliday = _holidayId;
        if (kind == HolidaySurfaceKind.MainWindow)
        {
            _savedMainNormX = nx;
            _savedMainNormY = ny;
        }
        else if (kind == HolidaySurfaceKind.QuickPanel)
        {
            _savedPanelNormX = nx;
            _savedPanelNormY = ny;
        }
    }

    private bool TryLoadSavedMascotNorm(HolidaySurfaceKind kind, out float nx, out float ny)
    {
        if (_savedMascotHoliday == _holidayId)
        {
            if (kind == HolidaySurfaceKind.MainWindow && _savedMainNormX >= 0f && _savedMainNormY >= 0f)
            {
                nx = _savedMainNormX;
                ny = _savedMainNormY;
                return true;
            }
            if (kind == HolidaySurfaceKind.QuickPanel && _savedPanelNormX >= 0f && _savedPanelNormY >= 0f)
            {
                nx = _savedPanelNormX;
                ny = _savedPanelNormY;
                return true;
            }
        }
        nx = ny = -1f;
        return false;
    }

    private void SpawnGhostNotes(float x, float y, int count)
    {
        for (int i = 0; i < count && _burstCount < MaxBurst; i++)
        {
            float ang = NextRange(-MathF.PI, 0f);
            float spd = NextRange(32f, 115f);
            _bursts[_burstCount++] = new BurstParticle
            {
                X = x + NextRange(-8f, 8f),
                Y = y + NextRange(-6f, 6f),
                Vx = MathF.Cos(ang) * spd,
                Vy = MathF.Sin(ang) * spd - NextRange(12f, 40f),
                Gravity = 42f,
                Drag = 2.2f,
                Size = i % 2 == 0 ? NextRange(11f, 16f) : NextRange(3.5f, 5.5f),
                Age = 0f,
                Life = NextRange(0.55f, 1.05f),
                RotDeg = NextRange(-24f, 24f),
                RotSpeed = NextRange(-75f, 75f),
                Shape = i % 2 == 0 ? (byte)5 : (byte)0,
                ColorSlot = (byte)(i % 3),
            };
        }
    }

    private void SpawnSnowBurst(float x, float y, int snowballs, int flakes)
    {
        for (int i = 0; i < snowballs && _burstCount < MaxBurst; i++)
        {
            // Playful tossing arc up-and-outward like throwing mini snowballs
            float ang = NextRange(-MathF.PI * 0.88f, -MathF.PI * 0.12f);
            float spd = NextRange(85f, 175f);
            _bursts[_burstCount++] = new BurstParticle
            {
                X = x + NextRange(-6f, 6f),
                Y = y + NextRange(-4f, 4f),
                Vx = MathF.Cos(ang) * spd,
                Vy = MathF.Sin(ang) * spd - NextRange(25f, 55f),
                Gravity = 260f,
                Drag = 0.85f,
                Size = NextRange(5.4f, 8.2f),
                Age = 0f,
                Life = NextRange(0.65f, 1.05f),
                RotDeg = 0f,
                RotSpeed = 0f,
                Shape = 6,
                ColorSlot = 2,
            };
        }
        for (int i = 0; i < flakes && _burstCount < MaxBurst; i++)
        {
            float ang = NextRange(-MathF.PI, 0.25f);
            float spd = NextRange(28f, 105f);
            _bursts[_burstCount++] = new BurstParticle
            {
                X = x + NextRange(-10f, 10f),
                Y = y + NextRange(-8f, 8f),
                Vx = MathF.Cos(ang) * spd,
                Vy = MathF.Sin(ang) * spd - NextRange(10f, 34f),
                Gravity = 48f,
                Drag = 2.0f,
                Size = i % 3 == 0 ? NextRange(10f, 15f) : NextRange(3.2f, 5.2f),
                Age = 0f,
                Life = NextRange(0.60f, 1.15f),
                RotDeg = NextRange(0f, 360f),
                RotSpeed = NextRange(-150f, 150f),
                Shape = i % 3 == 0 ? (byte)1 : (byte)0,
                ColorSlot = 2,
            };
        }
    }

    /// <summary>
    /// Subtle sparkling festive trail emitted directly from volume sliders while dragging on holiday days.
    /// Zero background cost — only runs on real pointer drag events.
    /// </summary>
    internal void EmitSliderSpark(float x, float y)
    {
        if (_holidayId == HolidayId.None || !_animationsEnabled) return;
        if (_sliderSparkCooldown > 0f) return;
        _sliderSparkCooldown = 0.045f;
        _lastTick = Stopwatch.GetTimestamp();

        for (int i = 0; i < 2 && _burstCount < MaxBurst; i++)
        {
            bool rises = _spec.Motion is HolidayMotionKind.SkyLanternRise or HolidayMotionKind.LanternSway;
            byte shape = i == 0
                ? (_holidayId == HolidayId.Halloween ? (byte)5 : (byte)1)
                : (_holidayId == HolidayId.Christmas ? (byte)6 : (byte)0);
            _bursts[_burstCount++] = new BurstParticle
            {
                X = x + NextRange(-3f, 3f),
                Y = y + NextRange(-3f, 3f),
                Vx = NextRange(-42f, 42f),
                Vy = rises ? NextRange(-75f, -25f) : NextRange(-55f, 12f),
                Gravity = rises ? -20f : 95f,
                Drag = 2.4f,
                Size = i == 0 ? NextRange(8f, 12f) : (shape == 6 ? NextRange(4.0f, 5.6f) : NextRange(3.0f, 4.8f)),
                Age = 0f,
                Life = NextRange(0.42f, 0.72f),
                RotDeg = NextRange(0f, 360f),
                RotSpeed = NextRange(-180f, 180f),
                Shape = shape,
                ColorSlot = (byte)(NextUint() % 3u),
            };
        }
    }

    internal bool Advance(long now)
    {
        if (!NeedsAnimation) return false;
        if (_lastTick == 0)
        {
            _lastTick = now;
            return false;
        }

        float dt = (float)Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds;
        dt = Math.Clamp(dt, 0f, 0.10f);
        _lastTick = now;
        if (dt <= 0f) return false;

        if (_sliderSparkCooldown > 0f) _sliderSparkCooldown = MathF.Max(0f, _sliderSparkCooldown - dt);
        if (_mascotTrailCooldown > 0f) _mascotTrailCooldown = MathF.Max(0f, _mascotTrailCooldown - dt);

        _elapsedSec += dt;

        EnsureAmbientSeeded();
        StepAmbient(dt);
        StepMascotPhysics(dt);
        if (_burstCount > 0) StepBursts(dt);
        return true;
    }

    private void StepMascotPhysics(float dt)
    {
        if (_holidayId is not (HolidayId.Halloween or HolidayId.Christmas)) return;

        if (_mascotHopAge >= 0f)
        {
            _mascotHopAge += dt;
            if (_mascotHopAge > 0.92f) _mascotHopAge = -1f;
        }

        if (_mascotDragging) return;

        if ((MathF.Abs(_mascotVx) > 1.5f || MathF.Abs(_mascotVy) > 1.5f) && !_mascotBounds.IsEmpty)
        {
            float damp = MathF.Exp(-4.6f * dt);
            _mascotVx *= damp;
            _mascotVy *= damp;
            _mascotX += _mascotVx * dt;
            _mascotY += _mascotVy * dt;

            float minX = _mascotBounds.X + 26f;
            float maxX = MathF.Max(minX, _mascotBounds.Right - 26f);
            float minY = _mascotBounds.Y + 44f;
            float maxY = MathF.Max(minY, _mascotBounds.Bottom - 26f);

            if (_mascotX < minX) { _mascotX = minX; _mascotVx = -_mascotVx * 0.45f; }
            else if (_mascotX > maxX) { _mascotX = maxX; _mascotVx = -_mascotVx * 0.45f; }
            if (_mascotY < minY) { _mascotY = minY; _mascotVy = -_mascotVy * 0.45f; }
            else if (_mascotY > maxY) { _mascotY = maxY; _mascotVy = -_mascotVy * 0.45f; }

            if (_mascotBounds.Width > 1f) _mascotNormX = Math.Clamp((_mascotX - _mascotBounds.X) / _mascotBounds.Width, 0.04f, 0.96f);
            if (_mascotBounds.Height > 1f) _mascotNormY = Math.Clamp((_mascotY - _mascotBounds.Y) / _mascotBounds.Height, 0.08f, 0.94f);
        }
        else
        {
            _mascotVx = _mascotVy = 0f;
        }

        float targetTilt = Math.Clamp(_mascotVx * 0.05f, -20f, 20f);
        _mascotTiltDeg += (targetTilt - _mascotTiltDeg) * Math.Clamp(dt * 8f, 0f, 1f);
    }

    private void EnsureAmbientSeeded()
    {
        if (_ambientSeeded) return;
        _ambientSeeded = true;
        for (int i = 0; i < MaxAmbient; i++)
            _ambient[i] = CreateAmbientMote(i, randomY: true);
    }

    private AmbientMote CreateAmbientMote(int index, bool randomY)
    {
        bool rises = _spec.Motion is HolidayMotionKind.SkyLanternRise or HolidayMotionKind.LanternSway
            or HolidayMotionKind.FireworkBloom or HolidayMotionKind.AuroraChampagne;
        bool falls = _spec.Motion is HolidayMotionKind.ChristmasSnow or HolidayMotionKind.MoonPetal or HolidayMotionKind.BambooRipple;

        byte depth = (byte)(index % 3);
        // New Year confetti ribbons (even depth-2 motes) gently flutter downward while champagne bubbles & stars rise!
        bool newYearConfetti = _spec.Motion == HolidayMotionKind.AuroraChampagne && depth == 2 && (index & 1) == 0;
        if (newYearConfetti) { rises = false; falls = true; }

        float depthScale = depth == 2 ? 1.22f : (depth == 1 ? 0.92f : 0.72f);

        float y = randomY ? NextRange(0.04f, 0.96f) : (rises ? 1.07f : -0.07f);
        float speedY = falls ? NextRange(0.036f, 0.082f) * depthScale
            : rises ? -NextRange(0.026f, 0.064f) * depthScale
            : NextRange(-0.014f, 0.014f);

        float baseSize = _spec.Motion switch
        {
            HolidayMotionKind.ChristmasSnow => NextRange(9f, 16.5f),
            HolidayMotionKind.MoonPetal => NextRange(8f, 14f),
            HolidayMotionKind.SkyLanternRise => NextRange(13f, 22f),
            HolidayMotionKind.BambooRipple => NextRange(10f, 16f),
            HolidayMotionKind.HalloweenGhost => NextRange(10f, 15f),
            HolidayMotionKind.AuroraChampagne => newYearConfetti ? NextRange(7.5f, 11.5f) : NextRange(8.5f, 14f),
            _ => NextRange(7f, 13f),
        };

        return new AmbientMote
        {
            X = NextRange(0.02f, 0.98f),
            Y = y,
            SpeedX = NextRange(-0.014f, 0.017f),
            SpeedY = speedY,
            Size = baseSize * depthScale,
            Phase = NextRange(0f, MathF.PI * 2f),
            RotDeg = NextRange(0f, 360f),
            RotSpeed = newYearConfetti ? NextRange(-115f, 115f) : NextRange(-36f, 36f),
            ColorSlot = (byte)(index % 3),
            Depth = depth,
            Alpha = depth == 2 ? NextRange(0.58f, 0.90f) : (depth == 1 ? NextRange(0.45f, 0.76f) : NextRange(0.28f, 0.54f)),
        };
    }

    private void StepAmbient(float dt)
    {
        for (int i = 0; i < MaxAmbient; i++)
        {
            ref var m = ref _ambient[i];
            float sway = MathF.Sin(_elapsedSec * 1.25f + m.Phase) * 0.015f;
            m.X += (m.SpeedX + sway) * dt;
            m.Y += m.SpeedY * dt;
            m.RotDeg += m.RotSpeed * dt;

            if (m.X < -0.06f) m.X = 1.06f;
            else if (m.X > 1.06f) m.X = -0.06f;

            if (m.Y > 1.09f) m = CreateAmbientMote(i, randomY: false);
            else if (m.Y < -0.09f) m = CreateAmbientMote(i, randomY: false);
        }
    }

    private void StepBursts(float dt)
    {
        int write = 0;
        for (int i = 0; i < _burstCount; i++)
        {
            var p = _bursts[i];
            p.Age += dt;
            if (p.Age >= p.Life) continue;
            if (p.Age > 0f)
            {
                float damp = MathF.Exp(-p.Drag * dt);
                p.Vx *= damp;
                p.Vy = p.Vy * damp + p.Gravity * dt;
                p.X += p.Vx * dt;
                p.Y += p.Vy * dt;
                p.RotDeg += p.RotSpeed * dt;
            }
            _bursts[write++] = p;
        }
        _burstCount = write;
    }

    private UiColor PickPaletteColor(UiThemePalette t, byte slot)
    {
        UiColor primary = t.IsDark ? _spec.DarkAccent : _spec.LightAccent;
        return slot switch
        {
            1 => _spec.SecondaryColor,
            2 => _spec.TertiaryColor,
            _ => primary,
        };
    }

    // ==================== 1. Backdrop Layer (Silky Atmospheric Washes + Bokeh + Sky Scenes) ====================

    internal void RenderBackdrop(D2dTarget g, UiThemePalette t, UiRect bounds, HolidaySurfaceKind kind)
    {
        if (_holidayId == HolidayId.None || bounds.IsEmpty) return;
        EnsureAmbientSeeded();

        UiColor primary = t.IsDark ? _spec.DarkAccent : _spec.LightAccent;
        UiColor secondary = _spec.SecondaryColor;
        float wallScale = g.HasCustomBackdrop ? 0.86f : 1f;

        float washH = kind switch
        {
            HolidaySurfaceKind.MainWindow => MathF.Min(164f, bounds.Height * 0.28f),
            HolidaySurfaceKind.QuickPanel => MathF.Min(104f, bounds.Height * 0.26f),
            HolidaySurfaceKind.Osd => bounds.Height * 0.72f,
            _ => MathF.Min(72f, bounds.Height * 0.34f),
        };
        byte topAlpha = (byte)Math.Clamp((int)MathF.Round((t.IsDark ? 52f : 38f) * wallScale), 14, 72);
        g.FillLinearGradientRect(new UiRect(bounds.X, bounds.Y, bounds.Width, washH), 0f,
            primary.WithAlpha(topAlpha), primary.WithAlpha(0), horizontal: false);

        if (kind is HolidaySurfaceKind.MainWindow or HolidaySurfaceKind.QuickPanel or HolidaySurfaceKind.Companion)
        {
            byte sideAlpha = (byte)Math.Clamp((int)MathF.Round((t.IsDark ? 30f : 22f) * wallScale), 10, 44);
            float glowW = MathF.Min(300f, bounds.Width * 0.50f);
            g.FillLinearGradientRect(new UiRect(bounds.Right - glowW, bounds.Y, glowW, MathF.Min(210f, bounds.Height * 0.48f)), 0f,
                secondary.WithAlpha(0), secondary.WithAlpha(sideAlpha), horizontal: true);

            float botH = MathF.Min(100f, bounds.Height * 0.18f);
            g.FillLinearGradientRect(new UiRect(bounds.X, bounds.Bottom - botH, bounds.Width, botH), 0f,
                secondary.WithAlpha(0), secondary.WithAlpha((byte)(sideAlpha * 0.58f)), horizontal: false);
        }

        int backCount = kind switch
        {
            HolidaySurfaceKind.MainWindow => MaxAmbient,
            HolidaySurfaceKind.QuickPanel => 16,
            HolidaySurfaceKind.Companion => 12,
            HolidaySurfaceKind.Osd => 8,
            _ => 0,
        };
        if (backCount > 0)
            DrawAmbientMotes(g, t, bounds, backCount, foregroundPass: false, baseOpacity: (t.IsDark ? 0.62f : 0.52f) * wallScale);

        DrawBackdropScene(g, t, bounds, kind, primary, secondary, wallScale);
    }

    private void DrawBackdropScene(D2dTarget g, UiThemePalette t, UiRect bounds, HolidaySurfaceKind kind,
        UiColor primary, UiColor secondary, float scale)
    {
        if (kind == HolidaySurfaceKind.Osd) return;

        bool isMain = kind == HolidaySurfaceKind.MainWindow;
        float topY = isMain ? bounds.Y + UiMetrics.TitleBarHeight : bounds.Y + 6f;
        float sway = MathF.Sin(_elapsedSec * 1.30f);
        float sway2 = MathF.Sin(_elapsedSec * 1.02f + 1.5f);

        switch (_holidayId)
        {
            case HolidayId.MidAutumn:
            {
                DrawMidAutumnMoonSky(g, bounds, isMain, topY, primary, secondary, _spec.TertiaryColor, sway, sway2, scale, _elapsedSec);
                break;
            }

            case HolidayId.NewYear:
            {
                // Multi-band flowing midnight aurora + twinkling micro-starfield + 3 staggered rocket-to-crackle gala fireworks!
                DrawNewYearAuroraCanopy(g, bounds, isMain, primary, secondary, _spec.TertiaryColor, scale, _elapsedSec);
                UiColor roseChampagne = UiColor.FromRgb(0xFB, 0x71, 0x85);
                DrawGalaFirework(g, bounds.Right - (isMain ? 132f : 72f), topY + (isMain ? 74f : 56f),
                    _elapsedSec, 0.0f, primary, secondary, scale, maxR: isMain ? 60f : 38f);
                if (isMain)
                {
                    DrawGalaFirework(g, bounds.X + bounds.Width * 0.34f, topY + 64f,
                        _elapsedSec, 1.35f, _spec.TertiaryColor, secondary, scale * 0.94f, maxR: 54f);
                    DrawGalaFirework(g, bounds.X + bounds.Width * 0.63f, topY + 96f,
                        _elapsedSec, 2.55f, roseChampagne, UiColor.FromRgb(0xFE, 0xF3, 0xC7), scale * 0.88f, maxR: 48f);
                }
                else
                {
                    DrawGalaFirework(g, bounds.X + bounds.Width * 0.34f, topY + 72f,
                        _elapsedSec, 1.65f, _spec.TertiaryColor, secondary, scale * 0.86f, maxR: 32f);
                }
                break;
            }

            case HolidayId.SpringFestival:
            {
                DrawGrandFirework(g, bounds.Right - (isMain ? 148f : 74f), topY + 64f, _elapsedSec, 0.2f, secondary, primary, scale);
                if (isMain)
                    DrawGrandFirework(g, bounds.X + bounds.Width * 0.38f, topY + 54f, _elapsedSec, 1.75f, primary, secondary, scale);
                break;
            }

            case HolidayId.NationalDay:
            {
                DrawGrandFirework(g, bounds.Right - (isMain ? 156f : 78f), topY + 62f, _elapsedSec, 0.1f, secondary, primary, scale);
                if (isMain)
                {
                    DrawGrandFirework(g, bounds.X + bounds.Width * 0.36f, topY + 56f, _elapsedSec, 1.55f, primary, secondary, scale);
                    DrawGrandFirework(g, bounds.X + bounds.Width * 0.66f, topY + 78f, _elapsedSec, 2.35f, secondary, _spec.TertiaryColor, scale * 0.85f);
                }
                int doves = isMain ? 3 : 2;
                for (int d = 0; d < doves; d++)
                {
                    float span = MathF.Max(240f, bounds.Width * 0.78f);
                    float dx = bounds.X + 44f + ((_elapsedSec * (22f + d * 5f) + d * 115f) % span);
                    float dy = topY + 24f + d * 18f + MathF.Sin(_elapsedSec * 3.2f + d * 1.9f) * 5.5f;
                    float tilt = MathF.Sin(_elapsedSec * 5.5f + d) * 8f;
                    UiColor doveCol = UiColor.FromRgb(0xFE, 0xF3, 0xC7).WithAlpha((byte)(172 * scale));
                    g.FillRadialGlow(dx, dy, 16f, secondary.WithAlpha((byte)(48 * scale)));
                    g.DrawPath("hol.dove", HolidayCatalog.PeaceDovePath, new UiRect(dx - 11f, dy - 10f, 22f, 20f), doveCol, rotationDeg: tilt, filled: true);
                }
                break;
            }

            case HolidayId.Halloween:
            {
                float mx = bounds.Right - (isMain ? 106f : 64f), my = topY + 54f;
                g.FillRadialGlow(mx, my, isMain ? 92f : 58f, primary.WithAlpha((byte)(86 * scale)));
                g.FillEllipse(mx, my, isMain ? 24f : 16f, isMain ? 24f : 16f, _spec.TertiaryColor.WithAlpha((byte)(155 * scale)));
                int bats = isMain ? 3 : 2;
                for (int b = 0; b < bats; b++)
                {
                    float bx = bounds.Right - 42f - ((_elapsedSec * (24f + b * 7f) + b * 95f) % MathF.Max(220f, bounds.Width * 0.76f));
                    float by = topY + 24f + b * 22f + MathF.Sin(_elapsedSec * 4.5f + b * 2f) * 7f;
                    float flap = MathF.Sin(_elapsedSec * 10f + b) * 14f;
                    g.DrawPath("hol.bat", HolidayCatalog.BatPath, new UiRect(bx - 11f, by - 8f, 22f, 16f),
                        secondary.WithAlpha((byte)(165 * scale)), rotationDeg: flap, filled: true);
                }
                break;
            }
        }
    }

    // ==================== 2. Foreground Layer (Always Topmost + Interactive Mascot Hitboxes) ====================

    internal void RenderForeground(D2dTarget g, UiThemePalette t, UiRect bounds, float cornerRadius, HolidaySurfaceKind kind, UiHitMap? hit = null, bool avoidTopRightToolbar = false)
    {
        if (_holidayId == HolidayId.None || bounds.IsEmpty) return;

        UiColor primary = t.IsDark ? _spec.DarkAccent : _spec.LightAccent;
        UiColor secondary = _spec.SecondaryColor;

        DrawForegroundFestiveArt(g, t, bounds, kind, primary, secondary, hit, avoidTopRightToolbar);

        int fgCount = kind switch
        {
            HolidaySurfaceKind.MainWindow => MaxAmbient,
            HolidaySurfaceKind.QuickPanel => 16,
            HolidaySurfaceKind.Companion => 12,
            HolidaySurfaceKind.Osd => 8,
            _ => 0,
        };
        if (fgCount > 0)
            DrawAmbientMotes(g, t, bounds, fgCount, foregroundPass: true, baseOpacity: t.IsDark ? 0.84f : 0.76f);

        byte rimAlpha = kind == HolidaySurfaceKind.Osd ? (byte)112 : (byte)(t.IsDark ? 88 : 72);
        g.DrawRoundedRect(new UiRect(bounds.X + 1.5f, bounds.Y + 1.5f, bounds.Width - 3f, bounds.Height - 3f),
            MathF.Max(0f, cornerRadius - 1f), primary.WithAlpha(rimAlpha), 1.3f);

        if (_burstCount == 0) return;

        string pathKey = "hol.burst." + _spec.Key;
        bool fillPath = _spec.Motion != HolidayMotionKind.ChristmasSnow;

        for (int i = 0; i < _burstCount; i++)
        {
            ref readonly var p = ref _bursts[i];
            if (p.Age < 0f) continue;
            float norm = Math.Clamp(p.Age / p.Life, 0f, 1f);
            float fade = norm < 0.12f ? (norm / 0.12f) : MathF.Pow(1f - (norm - 0.12f) / 0.88f, 1.3f);
            byte a = (byte)Math.Clamp((int)MathF.Round(fade * 242f), 0, 242);
            if (a == 0) continue;

            UiColor col = _holidayId == HolidayId.Christmas
                ? UiColor.FromRgb(0xF0, 0xF9, 0xFF).WithAlpha(a)
                : PickPaletteColor(t, p.ColorSlot).WithAlpha(a);

            if (p.Shape == 6)
            {
                // Sparkling frosted snowball burst particle
                float r = p.Size * (0.75f + 0.30f * MathF.Sin(norm * MathF.PI));
                g.FillRadialGlow(p.X, p.Y, r * 2.1f, UiColor.FromRgb(0xBA, 0xE6, 0xFD).WithAlpha((byte)(a * 0.65f)));
                g.FillEllipse(p.X, p.Y, r, r, UiColor.FromRgb(0xF8, 0xFA, 0xFC).WithAlpha(a));
                g.FillEllipse(p.X + r * 0.18f, p.Y + r * 0.22f, r * 0.65f, r * 0.58f, UiColor.FromRgb(0xBA, 0xE6, 0xFD).WithAlpha((byte)(a * 0.52f)));
                g.FillEllipse(p.X - r * 0.30f, p.Y - r * 0.30f, r * 0.28f, r * 0.24f, UiColor.White.WithAlpha(a));
            }
            else if (p.Shape == 1)
            {
                float s = p.Size * (0.70f + 0.42f * MathF.Sin(norm * MathF.PI));
                g.DrawPath(pathKey, _spec.ParticlePath, new UiRect(p.X - s * 0.5f, p.Y - s * 0.5f, s, s),
                    col, strokeWidth: Math.Clamp(s * 0.085f, 1.1f, 1.65f), rotationDeg: p.RotDeg, filled: fillPath);
            }
            else if (p.Shape == 5)
            {
                float s = p.Size * (0.75f + 0.35f * MathF.Sin(norm * MathF.PI));
                g.DrawPath("hol.note", HolidayCatalog.MusicNotePath, new UiRect(p.X - s * 0.5f, p.Y - s * 0.5f, s, s),
                    col, strokeWidth: 1.8f, rotationDeg: p.RotDeg * 0.35f);
            }
            else
            {
                g.FillRadialGlow(p.X, p.Y, p.Size * 1.9f, col.WithAlpha((byte)(a * 0.72f)));
                g.FillEllipse(p.X, p.Y, p.Size * 0.42f, p.Size * 0.42f, UiColor.White.WithAlpha((byte)(a * 0.85f)));
            }
        }
    }

    private void DrawForegroundFestiveArt(D2dTarget g, UiThemePalette t, UiRect bounds, HolidaySurfaceKind kind,
        UiColor primary, UiColor secondary, UiHitMap? hit, bool avoidTopRightToolbar)
    {
        if (kind == HolidaySurfaceKind.Osd) return;

        bool isMain = kind == HolidaySurfaceKind.MainWindow;
        bool isCompanion = kind == HolidaySurfaceKind.Companion;
        float topY = isMain ? bounds.Y + UiMetrics.TitleBarHeight : bounds.Y + 2f;
        float sway = MathF.Sin(_elapsedSec * 1.45f);
        float sway2 = MathF.Sin(_elapsedSec * 1.12f + 1.6f);

        switch (_holidayId)
        {
            case HolidayId.Christmas:
            {
                int swags = isMain ? 4 : 2;
                DrawFrostIcicles(g, bounds.X + 10f, topY + 1f, bounds.Width - 20f, swags, _elapsedSec, t.IsDark);
                DrawChristmasFairyGarland(g, bounds.X + 8f, topY, bounds.Width - 16f, swags,
                    primary, secondary, drawOrnaments: !isCompanion, ornamentSwagIndex: avoidTopRightToolbar && swags >= 3 ? swags - 2 : swags - 1, sway, sway2);
                DrawSnowCornerDrift(g, bounds.X, bounds.Bottom, isMain ? 142f : 68f, rightSide: false, t.IsDark, _elapsedSec);
                DrawSnowCornerDrift(g, bounds.Right, bounds.Bottom, isMain ? 176f : 86f, rightSide: true, t.IsDark, _elapsedSec);

                // Interactive cute earmuff-wearing mini snowman (kept above QuickPanel footer buttons so footer stays 100% clickable!)
                if (!isCompanion)
                {
                    PositionInteractiveMascot(bounds, kind,
                        defaultX: bounds.Right - (isMain ? 56f : 36f),
                        defaultY: bounds.Bottom - (isMain ? 38f : 66f),
                        sway, sway2, out float drawX, out float drawY);
                    float baseSize = isMain ? 44f : 33f;
                    bool hot = hit?.IsHover(SnowmanHitId) == true;
                    float drawSize = baseSize * (_mascotDragging ? 1.12f : hot ? 1.06f : 1.0f);

                    if (hit != null)
                    {
                        var hitRect = new UiRect(drawX - drawSize * 0.56f, drawY - drawSize * 0.56f, drawSize * 1.12f, drawSize * 1.12f);
                        hit.Add(SnowmanHitId, hitRect, UiCursorKind.Hand, L10n.T("Hol.SnowmanTip"));
                    }

                    float idleWiggle = _mascotDragging ? _mascotTiltDeg : (_mascotTiltDeg + sway * 2.8f);
                    DrawFestiveSnowman(g, drawX, drawY, drawSize, primary, secondary,
                        tiltDeg: idleWiggle, excited: _mascotDragging || _mascotHopAge >= 0f, hovering: hot, sway: sway2, t.IsDark);
                }
                break;
            }

            case HolidayId.SpringFestival:
            {
                g.FillLinearGradientRect(new UiRect(bounds.X + 12f, topY, bounds.Width - 24f, 1.8f), 1f,
                    secondary.WithAlpha(24), secondary.WithAlpha(170), horizontal: true);
                if (isMain && avoidTopRightToolbar)
                {
                    // On Apps Canvas: keep Dock Search (left) and floating Canvas Toolbar (top-right) 100% unobstructed!
                    DrawGlowingLantern(g, bounds.Right - 256f, topY, 22f, sway * 4.5f, primary, secondary, 0.94f);
                    DrawGlowingLantern(g, bounds.Right - 298f, topY, 17f, sway2 * 3.8f, primary, secondary, 0.88f);
                }
                else
                {
                    DrawGlowingLantern(g, bounds.Right - (isMain ? 50f : 38f), topY, isMain ? 28f : (isCompanion ? 18f : 21f), sway * 5.8f, primary, secondary, 0.96f);
                    if (!isCompanion)
                        DrawGlowingLantern(g, bounds.Right - (isMain ? 102f : 76f), topY, isMain ? 21f : 15f, sway2 * 4.8f, primary, secondary, 0.90f);
                }
                if (!isCompanion)
                    DrawSpringFestivalCorner(g, bounds, isMain, primary, secondary, sway2, _elapsedSec);
                break;
            }

            case HolidayId.LanternFestival:
            {
                if (isMain && avoidTopRightToolbar)
                {
                    DrawGlowingLantern(g, bounds.Right - 256f, topY, 22f, sway * 4.4f, primary, secondary, 0.94f);
                    DrawGlowingLantern(g, bounds.Right - 298f, topY, 17f, sway2 * 3.8f, secondary, primary, 0.88f);
                }
                else
                {
                    DrawGlowingLantern(g, bounds.Right - (isMain ? 52f : 38f), topY, isMain ? 26f : 18f, sway * 5.2f, primary, secondary, 0.95f);
                    if (isMain)
                        DrawGlowingLantern(g, bounds.Right - 102f, topY, 19f, sway2 * 4.4f, secondary, primary, 0.88f);
                }
                break;
            }

            case HolidayId.DragonBoat:
            {
                float bx = bounds.Right - (isMain ? 24f : 16f);
                g.DrawCubicBezier(bx, topY + 2f, bx - 18f, topY + 18f, bx - 34f, topY + 26f, bx - 54f, topY + 34f,
                    primary.WithAlpha(155), 2.0f);
                g.DrawPath("hol.leaf", HolidayCatalog.BambooLeafPath, new UiRect(bx - 38f, topY + 4f, 38f, 38f),
                    primary.WithAlpha(182), rotationDeg: -10f + sway * 4f, filled: true);
                g.DrawPath("hol.leaf", HolidayCatalog.BambooLeafPath, new UiRect(bx - 72f, topY + 12f, 30f, 30f),
                    _spec.TertiaryColor.WithAlpha(156), rotationDeg: -38f + sway2 * 4.5f, filled: true);

                // Plump multi-size tilted reed-leaf zongzi nestled cleanly in the bottom-right corner
                if (!isCompanion)
                    DrawTiltedZongziCluster(g, bounds, isMain, sway, sway2);
                break;
            }

            case HolidayId.MidAutumn:
            {
                // Graceful swaying golden osmanthus branch + traditional amber palace lantern (auto-clears Apps Canvas toolbar!)
                float branchRight = (isMain && avoidTopRightToolbar) ? bounds.Right - 236f : bounds.Right - (isMain ? 12f : 8f);
                DrawMidAutumnOsmanthusBranch(g, branchRight, topY + 2f, isMain ? 74f : 48f, primary, _spec.TertiaryColor, sway, sway2);
                float lx = (isMain && avoidTopRightToolbar) ? bounds.Right - 266f : bounds.Right - (isMain ? 48f : 32f);
                DrawGlowingLantern(g, lx, topY, isMain ? 22f : 15f, sway * 4.4f, primary, _spec.TertiaryColor, 0.94f);

                // Bottom-right iconic Mid-Autumn composition: scalloped mooncakes + cute Jade Rabbit with twitching pink ears!
                if (!isCompanion)
                    DrawMidAutumnCorner(g, bounds, isMain, primary, _spec.TertiaryColor, sway, sway2, _elapsedSec);
                break;
            }

            case HolidayId.NationalDay:
            {
                g.FillLinearGradientRect(new UiRect(bounds.X + 12f, topY, bounds.Width - 24f, 2.2f), 1f,
                    primary.WithAlpha(32), secondary.WithAlpha(185), horizontal: true);

                float starAreaX = (isMain && avoidTopRightToolbar) ? bounds.Right - 316f : bounds.Right - (isMain ? 124f : 86f);
                float starAreaY = topY + (isMain ? 18f : 12f);
                DrawChineseFiveStarConstellation(g, starAreaX, starAreaY, isMain ? 1.0f : 0.72f, primary, secondary, _elapsedSec);
                float lanternX = (isMain && avoidTopRightToolbar) ? bounds.Right - 248f : bounds.Right - (isMain ? 36f : 26f);
                DrawGlowingLantern(g, lanternX, topY, isMain ? (avoidTopRightToolbar ? 20f : 24f) : 16f, sway * 4.5f, primary, secondary, 0.96f);

                if (!isCompanion)
                {
                    float knotX = bounds.Right - (isMain ? 48f : 34f);
                    float knotY = bounds.Bottom - (isMain ? 76f : 88f);
                    DrawChineseKnot(g, knotX, knotY, isMain ? 24f : 18f, sway2 * 3.2f, primary, secondary);
                }
                break;
            }

            case HolidayId.NewYear:
            {
                float pulse = 0.72f + 0.28f * MathF.Sin(_elapsedSec * 3.5f);

                // 1. Sleek champagne-gold & cyan gala starlight garland spanning top edge
                DrawNewYearStarGarland(g, bounds.X + 10f, topY, bounds.Width - 20f, isMain ? 4 : 2, primary, secondary, _spec.TertiaryColor, _elapsedSec);

                // 2. Illuminated year medallion framed by twin pulsing 4-point sparkles in the title bar right gap
                if (isMain)
                {
                    string yrText = _cachedYearText ??= (DateTime.Now.Month == 12 ? DateTime.Now.Year + 1 : DateTime.Now.Year).ToString();
                    var yrRect = new UiRect(bounds.Right - 230f, bounds.Y + (UiMetrics.TitleBarHeight - 23f) * 0.5f, 68f, 23f);
                    g.FillRadialGlow(yrRect.CenterX, yrRect.CenterY, 34f, secondary.WithAlpha((byte)(58 * pulse)));
                    g.FillLinearGradientRect(yrRect, 11.5f, primary.WithAlpha(44), secondary.WithAlpha(52), horizontal: true);
                    g.DrawRoundedRect(yrRect, 11.5f, secondary.WithAlpha(188), 1.1f);
                    g.DrawRoundedRect(yrRect.Deflate(1.5f), 10f, UiColor.White.WithAlpha((byte)(65 * pulse)), 0.75f);
                    g.DrawText(yrText, yrRect, UiColor.FromRgb(0xFE, 0xF3, 0xC7).WithAlpha(248),
                        11.8f, 700, UiTextAlign.Center, UiVertAlign.Center);

                    float spA = 0.65f + 0.35f * MathF.Sin(_elapsedSec * 4.2f);
                    float spB = 0.65f + 0.35f * MathF.Sin(_elapsedSec * 4.2f + 2.1f);
                    g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
                        new UiRect(yrRect.X - 6f, yrRect.Y - 2f, 10f, 10f), secondary.WithAlpha((byte)(235 * spA)),
                        rotationDeg: _elapsedSec * 20f, filled: true);
                    g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
                        new UiRect(yrRect.Right - 4f, yrRect.Bottom - 8f, 9f, 9f), primary.WithAlpha((byte)(235 * spB)),
                        rotationDeg: -_elapsedSec * 24f, filled: true);
                }

                // 3. Bottom-right festive clinking champagne flutes + curled metallic party streamers
                if (!isCompanion)
                    DrawNewYearGalaCorner(g, bounds, isMain, primary, secondary, _spec.TertiaryColor, _elapsedSec);
                break;
            }

            case HolidayId.Halloween:
            {
                DrawCobweb(g, bounds.Right - 3f, topY, isMain ? 82f : 52f, secondary.WithAlpha(132), mirrorLeft: false);
                if (isMain)
                {
                    DrawCobweb(g, bounds.X + 3f, topY, 46f, secondary.WithAlpha(110), mirrorLeft: true);
                    float spDrop = 28f + MathF.Sin(_elapsedSec * 1.9f) * 10f;
                    float spX = avoidTopRightToolbar ? bounds.Right - 246f : bounds.Right - 46f;
                    g.DrawLine(spX, topY, spX, topY + spDrop, secondary.WithAlpha(122), 1.0f);
                    DrawTinySpider(g, spX, topY + spDrop, primary);
                }

                if (!isCompanion)
                {
                    DrawTiltedPumpkinCluster(g, bounds, isMain, primary, _elapsedSec);

                    PositionInteractiveMascot(bounds, kind,
                        defaultX: bounds.Right - (isMain ? 124f : 78f),
                        defaultY: bounds.Bottom - (isMain ? 66f : 86f),
                        sway, sway2, out float drawX, out float drawY);
                    float baseSize = isMain ? 46f : 34f;
                    bool hot = hit?.IsHover(GhostHitId) == true;
                    float drawSize = baseSize * (_mascotDragging ? 1.13f : hot ? 1.06f : 1.0f);

                    if (hit != null)
                    {
                        var hitRect = new UiRect(drawX - drawSize * 0.56f, drawY - drawSize * 0.56f, drawSize * 1.12f, drawSize * 1.12f);
                        hit.Add(GhostHitId, hitRect, UiCursorKind.Hand, L10n.T("Hol.GhostDragTip"));
                    }

                    DrawHeadphoneGhost(g, drawX, drawY, drawSize, primary, secondary,
                        tiltDeg: _mascotTiltDeg, dragging: _mascotDragging, hovering: hot, vx: _mascotVx, alpha: 0.98f);
                }
                break;
            }
        }
    }

    private void PositionInteractiveMascot(UiRect bounds, HolidaySurfaceKind kind, float defaultX, float defaultY,
        float sway, float sway2, out float drawX, out float drawY)
    {
        _mascotBounds = bounds;
        if (!_mascotHasPos)
        {
            if (TryLoadSavedMascotNorm(kind, out float snx, out float sny))
            {
                _mascotHasPos = true;
                _mascotNormX = snx;
                _mascotNormY = sny;
                _mascotX = Math.Clamp(bounds.X + snx * bounds.Width, bounds.X + 26f, MathF.Max(bounds.X + 26f, bounds.Right - 26f));
                _mascotY = Math.Clamp(bounds.Y + sny * bounds.Height, bounds.Y + 44f, MathF.Max(bounds.Y + 44f, bounds.Bottom - 26f));
            }
            else
            {
                _mascotX = defaultX;
                _mascotY = defaultY;
                if (bounds.Width > 1f) _mascotNormX = (_mascotX - bounds.X) / bounds.Width;
                if (bounds.Height > 1f) _mascotNormY = (_mascotY - bounds.Y) / bounds.Height;
            }
        }
        else if (!_mascotDragging && MathF.Abs(_mascotVx) < 1f && MathF.Abs(_mascotVy) < 1f)
        {
            _mascotX = Math.Clamp(bounds.X + _mascotNormX * bounds.Width, bounds.X + 26f, MathF.Max(bounds.X + 26f, bounds.Right - 26f));
            _mascotY = Math.Clamp(bounds.Y + _mascotNormY * bounds.Height, bounds.Y + 44f, MathF.Max(bounds.Y + 44f, bounds.Bottom - 26f));
        }

        bool isGhost = _holidayId == HolidayId.Halloween;
        float idleBobX = _mascotDragging ? 0f : (isGhost ? sway * 5.5f : sway * 1.4f);
        float idleBobY = _mascotDragging ? 0f : (isGhost ? sway2 * 6.5f : MathF.Abs(sway2) * -1.8f);
        float hopY = 0f;
        if (_mascotHopAge >= 0f)
        {
            float hopT = Math.Clamp(_mascotHopAge / 0.88f, 0f, 1f);
            hopY = -MathF.Sin(hopT * MathF.PI) * (isGhost ? 30f : 22f);
        }

        drawX = _mascotX + idleBobX;
        drawY = _mascotY + idleBobY + hopY;
    }

    private void DrawAmbientMotes(D2dTarget g, UiThemePalette t, UiRect bounds, int count, bool foregroundPass, float baseOpacity)
    {
        string pathKey = "hol.mote." + _spec.Key;
        bool filled = _spec.Motion is HolidayMotionKind.MoonPetal or HolidayMotionKind.BambooRipple
            or HolidayMotionKind.LanternSway or HolidayMotionKind.FireworkBloom or HolidayMotionKind.AuroraChampagne;
        bool strokeOnly = _spec.Motion is HolidayMotionKind.ChristmasSnow or HolidayMotionKind.HalloweenGhost;

        for (int i = 0; i < count; i++)
        {
            ref readonly var m = ref _ambient[i];
            if (foregroundPass ? (m.Depth == 0) : (m.Depth != 0)) continue;

            float x = bounds.X + m.X * bounds.Width;
            float y = bounds.Y + m.Y * bounds.Height;
            float twinkle = 0.68f + 0.32f * MathF.Sin(_elapsedSec * 2.6f + m.Phase);
            byte a = (byte)Math.Clamp((int)MathF.Round(255f * baseOpacity * m.Alpha * twinkle), 18, 238);

            UiColor col = _spec.Motion == HolidayMotionKind.ChristmasSnow
                ? (m.ColorSlot == 0 ? UiColor.White : (m.ColorSlot == 1 ? UiColor.FromRgb(0xE0, 0xF2, 0xFE) : UiColor.FromRgb(0xBA, 0xE6, 0xFD))).WithAlpha(a)
                : PickPaletteColor(t, m.ColorSlot).WithAlpha(a);

            if (_spec.Motion == HolidayMotionKind.SkyLanternRise)
            {
                DrawSkyLantern(g, x, y, m.Size, PickPaletteColor(t, 0), PickPaletteColor(t, 1), baseOpacity * m.Alpha * twinkle);
                continue;
            }
            if (_spec.Motion == HolidayMotionKind.AuroraChampagne && m.Depth == 1)
            {
                // Glossy rising champagne bubble with luminous core & bright white crescent highlight
                float br = m.Size * 0.38f;
                g.FillRadialGlow(x, y, br * 2.1f, col.WithAlpha((byte)(a * 0.42f)));
                g.DrawEllipse(x, y, br, br, col.WithAlpha((byte)(a * 0.92f)), 1.15f);
                g.FillEllipse(x - br * 0.30f, y - br * 0.30f, br * 0.30f, br * 0.24f, UiColor.White.WithAlpha((byte)(a * 0.94f)));
                continue;
            }
            if (_spec.Motion == HolidayMotionKind.AuroraChampagne && m.Depth == 2 && (i & 1) == 0)
            {
                // Fluttering metallic New Year confetti ribbon sliver catching light as it tumbles!
                float flip = 0.25f + 0.75f * MathF.Abs(MathF.Cos(_elapsedSec * 3.8f + m.Phase));
                float rw = m.Size * 0.85f;
                float rh = MathF.Max(1.8f, m.Size * 0.32f * flip);
                g.PushTransform(D2dMatrix3x2.RotateAt(m.RotDeg * MathF.PI / 180f, x, y));
                g.FillRoundedRect(new UiRect(x - rw * 0.5f, y - rh * 0.5f, rw, rh), 1.0f, col);
                if (flip > 0.72f)
                    g.FillRoundedRect(new UiRect(x - rw * 0.35f, y - rh * 0.35f, rw * 0.5f, rh * 0.45f), 0.6f, UiColor.White.WithAlpha((byte)(a * 0.75f)));
                g.PopTransform();
                continue;
            }
            if (_spec.Motion == HolidayMotionKind.HalloweenGhost && i % 3 != 0)
            {
                g.FillRadialGlow(x, y, m.Size * 0.72f, col.WithAlpha((byte)(a * 0.68f)));
                g.FillEllipse(x, y, m.Size * 0.18f, m.Size * 0.18f, col);
                continue;
            }
            if (!foregroundPass)
            {
                g.FillRadialGlow(x, y, m.Size * 0.95f, col.WithAlpha((byte)(a * 0.62f)));
                continue;
            }
            if (_spec.Motion == HolidayMotionKind.ChristmasSnow && m.Depth == 1)
            {
                g.FillRadialGlow(x, y, m.Size * 0.44f, col.WithAlpha((byte)(a * 0.80f)));
                g.FillEllipse(x, y, 2.0f, 2.0f, UiColor.White.WithAlpha(a));
                continue;
            }

            if (_spec.Motion == HolidayMotionKind.ChristmasSnow)
            {
                g.FillRadialGlow(x, y, m.Size * 0.68f, col.WithAlpha((byte)(a * 0.36f)));
                if (i % 5 == 0)
                    g.FillEllipse(x, y, 1.7f, 1.7f, UiColor.White.WithAlpha((byte)(a * 0.92f)));
            }

            var box = new UiRect(x - m.Size * 0.5f, y - m.Size * 0.5f, m.Size, m.Size);
            float sw = strokeOnly ? Math.Clamp(m.Size * 0.082f, 1.0f, 1.35f) : 1.55f;
            g.DrawPath(pathKey, _spec.ParticlePath, box, col, strokeWidth: sw, rotationDeg: m.RotDeg, filled: filled && !strokeOnly);

            if (_spec.Motion == HolidayMotionKind.MoonPetal)
                g.FillEllipse(x, y, m.Size * 0.12f, m.Size * 0.12f, UiColor.FromRgb(0xB4, 0x53, 0x09).WithAlpha(a));
        }
    }

    // ==================== 3. Subtle Logo Ornament (Non-clickable, pure visual delight) ====================

    internal void DrawLogoOrnament(D2dTarget g, UiThemePalette t, UiRect logoRect)
    {
        if (_holidayId == HolidayId.None) return;

        if (_spec.HasSantaHat)
        {
            var hatBox = new UiRect(logoRect.X - 6f, logoRect.Y - 9.5f, 17f, 17f);
            g.DrawPath("hol.santahat.red", HolidayCatalog.SantaHatRedPath, hatBox, UiColor.FromRgb(0xEF, 0x44, 0x44), rotationDeg: -16f, filled: true);
            g.DrawPath("hol.santahat.trim", HolidayCatalog.SantaHatTrimPath, hatBox, UiColor.FromRgb(0xF8, 0xFA, 0xFC), rotationDeg: -16f, filled: true);
            g.FillRadialGlow(hatBox.Right - 1.5f, hatBox.Y + 4.5f, 5.5f, UiColor.White.WithAlpha(110));
            g.FillEllipse(hatBox.Right - 1.5f, hatBox.Y + 4.5f, 2.3f, 2.3f, UiColor.FromRgb(0xF8, 0xFA, 0xFC));
        }
        else if (_holidayId == HolidayId.NationalDay)
        {
            float pulse = 0.75f + 0.25f * MathF.Sin(_elapsedSec * 3.2f);
            var starBox = new UiRect(logoRect.X - 5f, logoRect.Y - 4f, 11f, 11f);
            g.FillRadialGlow(starBox.CenterX, starBox.CenterY, 9f, _spec.SecondaryColor.WithAlpha((byte)(120 * pulse)));
            g.DrawPath("hol.star5", HolidayCatalog.StarFivePath, starBox,
                _spec.SecondaryColor.WithAlpha((byte)(240 * pulse)), filled: true);
        }
        else if (_holidayId is HolidayId.NewYear or HolidayId.SpringFestival)
        {
            float pulse = 0.72f + 0.28f * MathF.Sin(_elapsedSec * 3.6f);
            var starBox = new UiRect(logoRect.X - 5f, logoRect.Y - 3f, 11f, 11f);
            g.FillRadialGlow(starBox.CenterX, starBox.CenterY, 9f, _spec.SecondaryColor.WithAlpha((byte)(110 * pulse)));
            g.DrawPath("hol.star4", HolidayCatalog.StarFourPath, starBox,
                _spec.SecondaryColor.WithAlpha((byte)(235 * pulse)), filled: true);
        }
    }

    // ==================== 4. Two-Pass Companion / Popup & OSD Helpers ====================

    internal static void RenderCompanionBackdrop(D2dTarget g, AppConfig cfg, UiThemePalette t, UiRect bounds, float cornerRadius)
    {
        if (t.HighContrastScrollInk != null || bounds.IsEmpty) return;
        HolidayId id = HolidayCalendar.Resolve(cfg);
        if (id == HolidayId.None) return;

        var spec = HolidayCatalog.Get(id);
        UiColor primary = t.IsDark ? spec.DarkAccent : spec.LightAccent;
        float washH = MathF.Min(64f, bounds.Height * 0.34f);
        byte topA = t.IsDark ? (byte)46 : (byte)32;
        g.FillLinearGradientRect(new UiRect(bounds.X, bounds.Y, bounds.Width, washH), cornerRadius,
            primary.WithAlpha(topA), primary.WithAlpha(0), horizontal: false);
    }

    internal static void RenderCompanionForeground(D2dTarget g, AppConfig cfg, UiThemePalette t, UiRect bounds, float cornerRadius, bool alreadyClipped = false)
    {
        if (t.HighContrastScrollInk != null || bounds.IsEmpty) return;
        HolidayId id = HolidayCalendar.Resolve(cfg);
        if (id == HolidayId.None) return;

        var spec = HolidayCatalog.Get(id);
        UiColor primary = t.IsDark ? spec.DarkAccent : spec.LightAccent;
        UiColor secondary = spec.SecondaryColor;

        nint clip = !alreadyClipped && cornerRadius > 0f ? g.PushRoundedLayer(bounds, cornerRadius) : 0;
        float cx = bounds.Right - 20f, cy = bounds.Y + 18f;
        g.FillRadialGlow(cx, cy, 22f, secondary.WithAlpha(64));
        g.DrawPath("hol.badge." + spec.Key, spec.BadgePath,
            new UiRect(cx - 9f, cy - 9f, 18f, 18f),
            primary.WithAlpha(t.IsDark ? (byte)205 : (byte)185), strokeWidth: 1.6f);

        g.DrawRoundedRect(new UiRect(bounds.X + 1.5f, bounds.Y + 1.5f, bounds.Width - 3f, bounds.Height - 3f),
            MathF.Max(0f, cornerRadius - 1f), primary.WithAlpha(t.IsDark ? (byte)86 : (byte)70), 1.25f);
        if (clip != 0) g.PopRoundedLayer(clip);
    }

    internal static void DrawOsdHolidayDecor(D2dTarget g, AppConfig cfg, UiThemePalette t, UiRect surface, float radius,
        float scale, float alphaFrac, UiRect titleRect, int volumePercent, bool hasVol)
    {
        if (t.HighContrastScrollInk != null || alphaFrac <= 0.01f) return;
        HolidayId id = HolidayCalendar.Resolve(cfg);
        if (id == HolidayId.None) return;

        var spec = HolidayCatalog.Get(id);
        UiColor primary = (t.IsDark ? spec.DarkAccent : spec.LightAccent).WithAlphaFraction(alphaFrac);
        UiColor secondary = spec.SecondaryColor.WithAlphaFraction(alphaFrac);

        g.FillLinearGradientRect(new UiRect(surface.X, surface.Y, surface.Width, surface.Height * 0.65f), radius,
            primary.WithAlphaFraction(t.IsDark ? 0.24f : 0.16f), primary.WithAlpha(0), horizontal: false);

        float iconSz = 14f * scale;
        var badgeBox = new UiRect(titleRect.Right - iconSz, titleRect.CenterY - iconSz * 0.5f, iconSz, iconSz);
        g.FillRadialGlow(badgeBox.CenterX, badgeBox.CenterY, iconSz * 1.15f, primary.WithAlphaFraction(0.55f));
        g.DrawPath("hol.badge." + spec.Key, spec.BadgePath, badgeBox, primary, strokeWidth: 1.65f);

        if (id is HolidayId.SpringFestival or HolidayId.NationalDay && hasVol && (volumePercent == 88 || volumePercent == 100))
        {
            var starBox = new UiRect(badgeBox.X - iconSz - 4f * scale, titleRect.CenterY - iconSz * 0.5f, iconSz, iconSz);
            g.FillRadialGlow(starBox.CenterX, starBox.CenterY, iconSz * 1.1f, secondary.WithAlphaFraction(0.65f));
            g.DrawPath("hol.star5", HolidayCatalog.StarFivePath, starBox, secondary, filled: true);
        }

        g.DrawRoundedRect(surface, radius, primary.WithAlphaFraction(0.52f), 1.25f);
    }

    // ==================== Procedural Studio-Grade Direct2D Festive Helpers ====================

    // ----- Dragon Boat: Multi-Size Tilted Layered Reed-Leaf Zongzi Corner Cluster -----

    private static void DrawTiltedZongziCluster(D2dTarget g, UiRect bounds, bool isMain, float sway, float sway2)
    {
        UiColor leafDeep = UiColor.FromRgb(0x05, 0x96, 0x69);
        UiColor leafBright = UiColor.FromRgb(0x10, 0xB9, 0x81);
        UiColor leafJade = UiColor.FromRgb(0x34, 0xD3, 0x99);
        UiColor foldDark = UiColor.FromRgb(0x04, 0x78, 0x57);
        UiColor foldDeepest = UiColor.FromRgb(0x06, 0x5F, 0x46);
        UiColor cordCream = UiColor.FromRgb(0xFD, 0xE6, 0x8A);
        UiColor cordGold = UiColor.FromRgb(0xFB, 0xBF, 0x24);

        if (isMain)
        {
            // Subtle tucked bamboo leaf accent peeking out from behind the corner pile
            g.FillRadialGlow(bounds.Right - 46f, bounds.Bottom - 26f, 58f, leafBright.WithAlpha(42));
            g.DrawPath("hol.leaf", HolidayCatalog.BambooLeafPath,
                new UiRect(bounds.Right - 104f, bounds.Bottom - 36f, 34f, 34f),
                leafJade.WithAlpha(138), rotationDeg: 132f + sway * 3.2f, filled: true);

            // 3 differently sized plump zongzi tilted at natural resting angles in the bottom-right corner
            DrawTiltedZongzi(g, bounds.Right - 72f, bounds.Bottom - 24f, 30f, -28f, leafDeep, foldDeepest, cordCream, 0.90f);
            DrawTiltedZongzi(g, bounds.Right - 21f, bounds.Bottom - 47f, 23f, 24f, leafJade, foldDark, cordCream, 0.92f);
            DrawTiltedZongzi(g, bounds.Right - 39f, bounds.Bottom - 25f, 40f, 11f + sway2 * 0.8f, leafBright, foldDark, cordGold, 0.98f);
        }
        else
        {
            // Petite 3-zongzi corner pile placed cleanly above QuickPanel's bottom footer bar
            float qBottom = bounds.Bottom - 44f;
            g.FillRadialGlow(bounds.Right - 32f, qBottom - 18f, 36f, leafBright.WithAlpha(34));
            DrawTiltedZongzi(g, bounds.Right - 50f, qBottom - 16f, 20f, -26f, leafDeep, foldDeepest, cordCream, 0.88f);
            DrawTiltedZongzi(g, bounds.Right - 16f, qBottom - 32f, 16f, 25f, leafJade, foldDark, cordCream, 0.90f);
            DrawTiltedZongzi(g, bounds.Right - 28f, qBottom - 17f, 27f, 10f + sway2 * 0.7f, leafBright, foldDark, cordGold, 0.97f);
        }
    }

    private static void DrawTiltedZongzi(D2dTarget g, float cx, float cy, float size, float rotDeg,
        UiColor leafMain, UiColor leafFold, UiColor cordCol, float alpha)
    {
        // Soft grounded shadow underneath each resting zongzi
        g.FillEllipse(cx + 1.5f, cy + size * 0.38f, size * 0.44f, size * 0.13f, UiColor.Black.WithAlpha((byte)(58 * alpha)));

        float s = size / 24f;
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);

        g.PushTransform(D2dMatrix3x2.RotateAt(rotDeg * MathF.PI / 180f, cx, cy));

        // 1. Plump bamboo-leaf triangular body + overlapping darker wrapped reed-leaf fold
        g.DrawPath("hol.zongzi.body", HolidayCatalog.ZongziBodyPath, box, leafMain.WithAlpha((byte)(232 * alpha)), filled: true);
        g.DrawPath("hol.zongzi.fold", HolidayCatalog.ZongziFoldPath, box, leafFold.WithAlpha((byte)(220 * alpha)), filled: true);

        // 2. Delicate reed-leaf veins & subtle glossy upper-left highlight
        g.DrawPath("hol.zongzi.veins", HolidayCatalog.ZongziVeinsPath, box,
            UiColor.FromRgb(0xA7, 0xF3, 0xD0).WithAlpha((byte)(96 * alpha)), strokeWidth: MathF.Max(0.75f, 0.78f * s));
        g.DrawCubicBezier(cx - 1.2f * s, cy - 7.4f * s, cx - 4.4f * s, cy - 2.0f * s, cx - 6.6f * s, cy + 2.4f * s, cx - 7.2f * s, cy + 5.6f * s,
            UiColor.FromRgb(0xD1, 0xFA, 0xE5).WithAlpha((byte)(118 * alpha)), MathF.Max(1.0f, 1.15f * s));

        // 3. Natural crisscrossing cotton hemp binding strings
        g.DrawPath("hol.zongzi.cord", HolidayCatalog.ZongziCordPath, box,
            cordCol.WithAlpha((byte)(238 * alpha)), strokeWidth: MathF.Max(1.15f, 1.35f * s));

        // 4. Cute little cotton bow knot at the crossing center (cached SVG geometry, 0 per-frame COM alloc!)
        float kx = cx + 0.1f * s, ky = cy + 1.1f * s;
        UiColor knotCol = UiColor.FromRgb(0xFE, 0xF3, 0xC7).WithAlpha((byte)(242 * alpha));
        g.DrawPath("hol.zongzi.bow", HolidayCatalog.ZongziBowPath, box, knotCol, strokeWidth: MathF.Max(1.0f, 1.15f * s));
        g.FillEllipse(kx, ky + 0.2f * s, 1.25f * s, 1.15f * s, knotCol);

        g.PopTransform();
    }

    // ----- Christmas: Frost Icicles, Shimmering Snowdrifts & Interactive Earmuff Snowman -----

    private static void DrawFrostIcicles(D2dTarget g, float x, float y, float width, int swags, float elapsed, bool dark)
    {
        if (width < 80f || swags <= 0) return;
        float segW = width / swags;
        UiColor iceBody = UiColor.FromRgb(0xE0, 0xF2, 0xFE);
        UiColor iceEdge = UiColor.FromRgb(0x7D, 0xD3, 0xFC);

        // Delicate asymmetric frost icicle clusters tucked cleanly under each garland swag junction
        ReadOnlySpan<(float offX, float len, float w)> cluster =
        [
            (-7f, 8.5f, 3.4f),
            (0f, 14.5f, 4.6f),
            (6.5f, 10.0f, 3.6f),
            (12.5f, 6.8f, 2.8f),
        ];

        byte bodyA = dark ? (byte)112 : (byte)145;
        byte glintA = dark ? (byte)185 : (byte)210;

        for (int s = 0; s <= swags; s++)
        {
            float baseX = x + s * segW;
            // Skip very edges so we stay neatly inside window rounded corners
            if (s == 0) baseX += 14f;
            else if (s == swags) baseX -= 18f;

            for (int c = 0; c < cluster.Length; c++)
            {
                if (s > 0 && s < swags && c == 3) continue;
                float ix = baseX + cluster[c].offX;
                float ilen = cluster[c].len * (s % 2 == 0 ? 1.0f : 0.84f);
                float iw = cluster[c].w;
                float shimmer = 0.65f + 0.35f * MathF.Sin(elapsed * 2.4f + s * 1.7f + c * 1.3f);

                g.DrawPath("hol.icicle", HolidayCatalog.IciclePath,
                    new UiRect(ix - iw * 0.5f, y, iw, ilen),
                    iceBody.WithAlpha((byte)(bodyA * shimmer)), filled: true);
                g.DrawLine(ix - iw * 0.12f, y + 1.5f, ix - iw * 0.04f, y + ilen * 0.72f,
                    UiColor.White.WithAlpha((byte)(glintA * shimmer)), 0.85f);
                if (c == 1)
                    g.FillRadialGlow(ix, y + ilen - 1.5f, 5.5f, iceEdge.WithAlpha((byte)(108 * shimmer)));
            }
        }
    }

    private static void DrawSnowCornerDrift(D2dTarget g, float edgeX, float bottomY, float width, bool rightSide, bool dark, float elapsed)
    {
        float dir = rightSide ? -1f : 1f;
        byte baseA = dark ? (byte)42 : (byte)96;
        byte crestA = dark ? (byte)58 : (byte)132;
        UiColor iceBase = UiColor.FromRgb(0xBA, 0xE6, 0xFD);
        UiColor snowCrest = UiColor.FromRgb(0xF0, 0xF9, 0xFF);

        // Cool frosted base bank
        g.FillEllipse(edgeX + dir * width * 0.22f, bottomY + 1f, width * 0.46f, 16f, iceBase.WithAlpha(baseA));
        g.FillEllipse(edgeX + dir * width * 0.58f, bottomY + 2f, width * 0.34f, 10.5f, iceBase.WithAlpha((byte)(baseA * 0.72f)));

        // Brighter fluffy upper snowdrift crest
        g.FillEllipse(edgeX + dir * width * 0.20f, bottomY + 3f, width * 0.38f, 11.5f, snowCrest.WithAlpha(crestA));
        g.FillEllipse(edgeX + dir * width * 0.52f, bottomY + 4f, width * 0.26f, 7.2f, snowCrest.WithAlpha((byte)(crestA * 0.82f)));

        // Subtle sparkling snow-crust crystals twinkling along the drift ridge
        for (int k = 0; k < 3; k++)
        {
            float sx = edgeX + dir * width * (0.14f + k * 0.20f);
            float sy = bottomY - (7.5f - k * 1.8f);
            float tw = 0.30f + 0.70f * MathF.Max(0f, MathF.Sin(elapsed * 3.1f + k * 2.1f + (rightSide ? 1.4f : 0f)));
            if (tw > 0.45f)
            {
                g.FillRadialGlow(sx, sy, 5.5f * tw, UiColor.White.WithAlpha((byte)(135 * tw)));
                g.FillEllipse(sx, sy, 1.3f, 1.3f, UiColor.White.WithAlpha((byte)(230 * tw)));
            }
        }
    }

    private static void DrawFestiveSnowman(D2dTarget g, float cx, float cy, float size, UiColor pineCol, UiColor crimsonCol,
        float tiltDeg, bool excited, bool hovering, float sway, bool dark)
    {
        float s = size / 24f;
        UiColor frostGlow = UiColor.FromRgb(0xBA, 0xE6, 0xFD);
        UiColor snowWhite = UiColor.FromRgb(0xF8, 0xFA, 0xFC);
        UiColor snowShade = UiColor.FromRgb(0xBA, 0xE6, 0xFD);
        UiColor coal = UiColor.FromRgb(0x1E, 0x29, 0x3B);
        UiColor gold = UiColor.FromRgb(0xFB, 0xBF, 0x24);
        UiColor twig = UiColor.FromRgb(0x92, 0x40, 0x0E);

        // Soft frost aura + grounded snow shadow
        g.FillRadialGlow(cx, cy, size * (excited ? 1.55f : 1.25f), frostGlow.WithAlpha(excited ? (byte)118 : (byte)80));
        g.FillEllipse(cx, cy + 10.6f * s, 7.4f * s, 2.1f * s, UiColor.FromRgb(0x0F, 0x17, 0x2A).WithAlpha(dark ? (byte)76 : (byte)42));

        bool rotated = MathF.Abs(tiltDeg) > 0.25f;
        if (rotated) g.PushTransform(D2dMatrix3x2.RotateAt(tiltDeg * MathF.PI / 180f, cx, cy));

        // 1. Playful little twig arms (raise cheerfully when hovered/clicked/dragged!)
        float armLift = excited ? -3.4f * s : (hovering ? -1.8f * s : sway * 0.9f * s);
        float armSw = MathF.Max(1.25f, 1.35f * s);
        // Left twig arm
        g.DrawLine(cx - 5.2f * s, cy + 3.2f * s, cx - 10.6f * s, cy + 0.6f * s + armLift, twig.WithAlpha(228), armSw);
        g.DrawLine(cx - 8.6f * s, cy + 1.5f * s + armLift * 0.6f, cx - 10.0f * s, cy - 1.2f * s + armLift, twig.WithAlpha(220), armSw * 0.78f);
        // Right twig arm
        g.DrawLine(cx + 5.2f * s, cy + 3.2f * s, cx + 10.6f * s, cy + 0.6f * s + armLift, twig.WithAlpha(228), armSw);
        g.DrawLine(cx + 8.6f * s, cy + 1.5f * s + armLift * 0.6f, cx + 10.0f * s, cy - 1.2f * s + armLift, twig.WithAlpha(220), armSw * 0.78f);

        // 2. Plump lower snow body + soft ice-blue lower shadow + crisp highlight
        g.FillEllipse(cx, cy + 5.2f * s, 6.8f * s, 6.0f * s, snowWhite);
        g.FillEllipse(cx + 1.2f * s, cy + 6.4f * s, 5.2f * s, 4.4f * s, snowShade.WithAlpha(74));
        g.FillEllipse(cx - 2.3f * s, cy + 2.8f * s, 1.8f * s, 1.4f * s, UiColor.White.WithAlpha(225));
        // Coal belly buttons
        g.FillEllipse(cx, cy + 4.4f * s, 0.95f * s, 0.95f * s, coal.WithAlpha(225));
        g.FillEllipse(cx, cy + 7.2f * s, 0.95f * s, 0.95f * s, coal.WithAlpha(225));

        // 3. Plump snow head + ice-blue shading + soft highlight
        g.FillEllipse(cx, cy - 3.6f * s, 5.0f * s, 4.7f * s, snowWhite);
        g.FillEllipse(cx + 0.9f * s, cy - 2.6f * s, 3.8f * s, 3.4f * s, snowShade.WithAlpha(68));
        g.FillEllipse(cx - 1.8f * s, cy - 5.6f * s, 1.4f * s, 1.1f * s, UiColor.White.WithAlpha(230));

        // 4. Cozy knitted crimson & gold scarf + fluttering winter tail
        var scarfNeck = new UiRect(cx - 4.8f * s, cy + 0.1f * s, 9.6f * s, 2.5f * s);
        g.FillRoundedRect(scarfNeck, 1.2f * s, crimsonCol.WithAlpha(244));
        g.FillRoundedRect(new UiRect(scarfNeck.X + 1.4f * s, scarfNeck.Y + 0.85f * s, scarfNeck.Width - 2.8f * s, 0.75f * s), 0.35f * s, gold.WithAlpha(230));
        // Swaying scarf tail on the right
        float tailSway = sway * 1.6f * s;
        g.DrawCubicBezier(cx + 2.8f * s, cy + 1.5f * s, cx + 4.6f * s + tailSway * 0.5f, cy + 3.6f * s,
            cx + 4.2f * s + tailSway, cy + 5.6f * s, cx + 5.4f * s + tailSway, cy + 7.2f * s,
            crimsonCol.WithAlpha(238), MathF.Max(2.2f, 2.5f * s));
        g.DrawLine(cx + 4.5f * s + tailSway * 0.8f, cy + 5.5f * s, cx + 5.3f * s + tailSway, cy + 6.9f * s,
            gold.WithAlpha(220), MathF.Max(1.0f, 1.0f * s));

        // 5. Sleek SonicRoute Over-Ear Headphones (clean arch floating above snow crown + sculpted solid earcups!)
        UiColor padDark = UiColor.FromRgb(0x1E, 0x29, 0x3B);
        UiColor cupSheen = UiColor.FromRgb(0xFE, 0xCA, 0xCA);
        // Outer metallic headband arch cleanly clearing the top of the snow head
        g.DrawCubicBezier(cx - 6.1f * s, cy - 4.9f * s, cx - 6.4f * s, cy - 12.2f * s,
            cx + 6.4f * s, cy - 12.2f * s, cx + 6.1f * s, cy - 4.9f * s,
            pineCol.WithAlpha(246), MathF.Max(1.6f, 1.65f * s));
        // Subtle metallic gold top-cushion accent hugging the crown of the headband
        g.DrawCubicBezier(cx - 3.4f * s, cy - 9.4f * s, cx - 1.5f * s, cy - 10.6f * s,
            cx + 1.5f * s, cy - 10.6f * s, cx + 3.4f * s, cy - 9.4f * s,
            gold.WithAlpha(225), MathF.Max(0.85f, 0.90f * s));
        // Sleek sculpted rounded-rect earcups with dark earpad cushions + gold hinge pins + specular highlight
        var leftCup = new UiRect(cx - 7.8f * s, cy - 5.6f * s, 2.9f * s, 4.5f * s);
        var rightCup = new UiRect(cx + 4.9f * s, cy - 5.6f * s, 2.9f * s, 4.5f * s);
        g.FillRoundedRect(leftCup, 1.35f * s, crimsonCol.WithAlpha(248));
        g.FillRoundedRect(rightCup, 1.35f * s, crimsonCol.WithAlpha(248));
        g.FillRoundedRect(new UiRect(leftCup.Right - 0.85f * s, leftCup.Y + 0.45f * s, 0.85f * s, leftCup.Height - 0.9f * s), 0.4f * s, padDark.WithAlpha(215));
        g.FillRoundedRect(new UiRect(rightCup.X, rightCup.Y + 0.45f * s, 0.85f * s, rightCup.Height - 0.9f * s), 0.4f * s, padDark.WithAlpha(215));
        g.FillRoundedRect(new UiRect(leftCup.X + 0.55f * s, leftCup.Y + 0.9f * s, 0.65f * s, 1.85f * s), 0.3f * s, cupSheen.WithAlpha(215));
        g.FillRoundedRect(new UiRect(rightCup.Right - 1.2f * s, rightCup.Y + 0.9f * s, 0.65f * s, 1.85f * s), 0.3f * s, cupSheen.WithAlpha(215));
        g.FillEllipse(cx - 6.1f * s, cy - 5.6f * s, 0.72f * s, 0.72f * s, gold);
        g.FillEllipse(cx + 6.1f * s, cy - 5.6f * s, 0.72f * s, 0.72f * s, gold);

        // 6. Rosy winter cheeks + expressive coal eyes + bright carrot nose + tiny smile
        UiColor cheek = UiColor.FromRgb(0xFB, 0x71, 0x85).WithAlpha(excited || hovering ? (byte)138 : (byte)86);
        g.FillEllipse(cx - 2.9f * s, cy - 2.4f * s, 1.15f * s, 0.72f * s, cheek);
        g.FillEllipse(cx + 2.9f * s, cy - 2.4f * s, 1.15f * s, 0.72f * s, cheek);

        if (excited)
        {
            float eyeSw = MathF.Max(1.25f, 1.2f * s);
            g.DrawCubicBezier(cx - 2.9f * s, cy - 4.1f * s, cx - 2.3f * s, cy - 5.6f * s, cx - 1.4f * s, cy - 5.6f * s, cx - 0.8f * s, cy - 4.1f * s, coal, eyeSw);
            g.DrawCubicBezier(cx + 0.8f * s, cy - 4.1f * s, cx + 1.4f * s, cy - 5.6f * s, cx + 2.3f * s, cy - 5.6f * s, cx + 2.9f * s, cy - 4.1f * s, coal, eyeSw);
        }
        else
        {
            g.FillEllipse(cx - 1.85f * s, cy - 4.4f * s, 0.92f * s, 1.02f * s, coal);
            g.FillEllipse(cx + 1.85f * s, cy - 4.4f * s, 0.92f * s, 1.02f * s, coal);
            g.FillEllipse(cx - 2.10f * s, cy - 4.75f * s, 0.34f * s, 0.34f * s, UiColor.White.WithAlpha(225));
            g.FillEllipse(cx + 1.60f * s, cy - 4.75f * s, 0.34f * s, 0.34f * s, UiColor.White.WithAlpha(225));
        }

        // Bright orange carrot nose pointing playfully right
        g.DrawPath("hol.carrot", HolidayCatalog.CarrotNosePath,
            new UiRect(cx - 1.5f * s, cy - 5.8f * s, 6.8f * s, 6.8f * s),
            UiColor.FromRgb(0xF9, 0x73, 0x16), filled: true);

        // Cute tiny coal-dot smile
        g.FillEllipse(cx - 1.3f * s, cy - 1.6f * s, 0.45f * s, 0.45f * s, coal.WithAlpha(215));
        g.FillEllipse(cx, cy - 1.25f * s, 0.45f * s, 0.45f * s, coal.WithAlpha(215));
        g.FillEllipse(cx + 1.3f * s, cy - 1.6f * s, 0.45f * s, 0.45f * s, coal.WithAlpha(215));

        if (rotated) g.PopTransform();
    }

    // ----- New Year / Countdown Gala: Aurora Canopy, Gala Fireworks, Starlight Garland & Clinking Flutes -----

    private static void DrawNewYearAuroraCanopy(D2dTarget g, UiRect bounds, bool isMain,
        UiColor cyan, UiColor gold, UiColor violet, float scale, float elapsed)
    {
        float canopyH = isMain ? 128f : 84f;
        // Soft layered diagonal aurora gradients
        g.FillLinearGradientRect(new UiRect(bounds.X, bounds.Y, bounds.Width * 0.72f, canopyH), 0f,
            violet.WithAlpha((byte)(52 * scale)), violet.WithAlpha(0), horizontal: false);
        g.FillLinearGradientRect(new UiRect(bounds.X + bounds.Width * 0.25f, bounds.Y, bounds.Width * 0.75f, canopyH * 0.85f), 0f,
            cyan.WithAlpha((byte)(44 * scale)), cyan.WithAlpha(0), horizontal: false);

        // Flowing translucent aurora curtains undulating horizontally
        float w1 = MathF.Sin(elapsed * 0.75f) * 26f;
        float w2 = MathF.Cos(elapsed * 0.62f + 1.2f) * 22f;
        float yBase = bounds.Y + (isMain ? 56f : 34f);

        g.DrawCubicBezier(bounds.X - 10f, yBase + 10f,
            bounds.X + bounds.Width * 0.28f + w1, yBase - 26f,
            bounds.X + bounds.Width * 0.68f - w2, yBase + 30f,
            bounds.Right + 10f, yBase - 6f,
            cyan.WithAlpha((byte)(46 * scale)), isMain ? 18f : 12f);
        g.DrawCubicBezier(bounds.X - 10f, yBase + 22f,
            bounds.X + bounds.Width * 0.34f - w2, yBase + 38f,
            bounds.X + bounds.Width * 0.72f + w1, yBase - 18f,
            bounds.Right + 10f, yBase + 16f,
            violet.WithAlpha((byte)(42 * scale)), isMain ? 16f : 10f);
        g.DrawCubicBezier(bounds.X + bounds.Width * 0.12f, yBase + 6f,
            bounds.X + bounds.Width * 0.44f + w1 * 0.7f, yBase - 14f,
            bounds.X + bounds.Width * 0.74f - w1 * 0.5f, yBase + 14f,
            bounds.Right - 14f, yBase - 4f,
            gold.WithAlpha((byte)(38 * scale)), isMain ? 5.5f : 3.5f);

        // Drifting radial aurora glow blooms
        g.FillRadialGlow(bounds.X + bounds.Width * 0.26f + w1, yBase, isMain ? 92f : 56f, violet.WithAlpha((byte)(44 * scale)));
        g.FillRadialGlow(bounds.X + bounds.Width * 0.72f - w2, yBase - 6f, isMain ? 104f : 60f, cyan.WithAlpha((byte)(48 * scale)));

        // Twinkling midnight sky micro-starfield across upper canopy
        int stars = isMain ? 18 : 10;
        for (int i = 0; i < stars; i++)
        {
            // Deterministic well-distributed star positions via golden-ratio hash
            float fx = ((i * 0.6180339f + 0.07f) % 0.94f) + 0.03f;
            float fy = ((i * 0.3819660f + 0.11f) % 0.82f) + 0.08f;
            float sx = bounds.X + bounds.Width * fx;
            float sy = bounds.Y + (isMain ? UiMetrics.TitleBarHeight : 6f) + fy * (isMain ? 112f : 72f);
            float tw = 0.22f + 0.78f * MathF.Pow(0.5f + 0.5f * MathF.Sin(elapsed * (2.2f + (i % 4) * 0.65f) + i * 1.9f), 2f);
            UiColor scol = (i % 3 == 0 ? gold : (i % 3 == 1 ? UiColor.White : cyan)).WithAlpha((byte)(215 * tw * scale));
            if (i % 4 == 0)
            {
                float ss = (5.2f + (i % 2) * 2.2f) * (0.75f + 0.25f * tw);
                g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
                    new UiRect(sx - ss * 0.5f, sy - ss * 0.5f, ss, ss), scol, filled: true);
            }
            else
            {
                g.FillEllipse(sx, sy, 1.15f + tw * 0.55f, 1.15f + tw * 0.55f, scol);
            }
        }
    }

    private static void DrawGalaFirework(D2dTarget g, float cx, float cy, float elapsedSec, float phaseOffset,
        UiColor col1, UiColor col2, float alphaScale, float maxR)
    {
        const float period = 3.6f;
        float t = ((elapsedSec + phaseOffset) % period) / period;

        // Phase 1: Graceful ascending rocket spark trail (0..0.14)
        if (t < 0.14f)
        {
            float up = t / 0.14f;
            float ease = 1f - (1f - up) * (1f - up);
            float startY = cy + maxR * 1.35f;
            float curY = startY + (cy - startY) * ease;
            float tailY = MathF.Min(startY, curY + 22f * (1f - up * 0.35f));
            byte a = (byte)Math.Clamp((int)MathF.Round((0.4f + 0.6f * up) * 200f * alphaScale), 0, 210);
            g.DrawLine(cx, tailY, cx, curY, col2.WithAlpha((byte)(a * 0.78f)), 1.5f);
            g.FillRadialGlow(cx, curY, 10f, col2.WithAlpha((byte)(a * 0.85f)));
            g.FillEllipse(cx, curY, 2.0f, 2.0f, UiColor.White.WithAlpha(a));
            return;
        }

        if (t > 0.80f) return;

        // Phase 2: Radiant ignition flash + curved drooping chrysanthemum trails + glittering crackle tips
        float p = (t - 0.14f) / 0.66f;
        float fade = p < 0.12f ? (p / 0.12f) : MathF.Pow(1f - (p - 0.12f) / 0.88f, 1.35f);
        byte alpha = (byte)Math.Clamp((int)MathF.Round(fade * 224f * alphaScale), 0, 236);
        if (alpha < 8) return;

        float rOuter = 6f + maxR * (1f - MathF.Pow(1f - p, 2.3f));
        float rInner = rOuter * 0.56f;

        // Soft sky bloom flash
        g.FillRadialGlow(cx, cy, maxR * 0.92f * (1f - p * 0.42f), col1.WithAlpha((byte)(alpha * 0.64f)));
        if (p < 0.26f)
        {
            float coreFade = 1f - p / 0.26f;
            g.FillRadialGlow(cx, cy, maxR * 0.42f, UiColor.White.WithAlpha((byte)(165 * coreFade * alphaScale)));
        }

        const int rays = 16;
        for (int i = 0; i < rays; i++)
        {
            float ang = (MathF.PI * 2f * i) / rays + (phaseOffset * 0.35f);
            float cos = MathF.Cos(ang), sin = MathF.Sin(ang);
            float r0 = MathF.Max(2f, rOuter - (maxR * 0.34f) * (1f - p * 0.52f));
            float drop0 = p * p * 5.5f;
            float drop1 = p * p * 16.5f;
            float x0 = cx + cos * r0, y0 = cy + sin * r0 + drop0;
            float x1 = cx + cos * rOuter, y1 = cy + sin * rOuter + drop1;
            float mx = (x0 + x1) * 0.5f, my = (y0 + y1) * 0.5f - p * 3.5f;

            UiColor c = (i % 2 == 0 ? col1 : col2).WithAlpha(alpha);
            // Two-segment curved droop using DrawLine: visually identical with 0 COM geometry allocations per frame!
            g.DrawLine(x0, y0, mx, my, c.WithAlpha((byte)(alpha * 0.72f)), 1.45f);
            g.DrawLine(mx, my, x1, y1, c, 1.75f);
            g.FillEllipse(x1, y1, 2.15f, 2.15f, UiColor.White.WithAlpha((byte)(alpha * 0.90f)));

            // Glittering crackle twinkle sparks near outer tips during late bloom
            if (p > 0.38f && i % 2 == 0)
            {
                float crackle = MathF.Sin(elapsedSec * 22f + i * 2.7f);
                if (crackle > 0.15f)
                {
                    float cr = 1.6f + crackle * 1.4f;
                    g.FillRadialGlow(x1, y1, cr * 3.2f, col2.WithAlpha((byte)(alpha * 0.72f * crackle)));
                    g.FillEllipse(x1, y1, cr, cr, UiColor.White.WithAlpha((byte)(alpha * crackle)));
                }
            }
        }

        // Inner sparkling star ring
        const int innerRays = 10;
        for (int i = 0; i < innerRays; i++)
        {
            float ang = (MathF.PI * 2f * i) / innerRays + 0.18f;
            float cos = MathF.Cos(ang), sin = MathF.Sin(ang);
            float drop = p * p * 9f;
            float ix = cx + cos * rInner, iy = cy + sin * rInner + drop;
            g.FillEllipse(ix, iy, 1.95f, 1.95f, col2.WithAlpha((byte)(alpha * 0.92f)));
        }
    }

    private void DrawNewYearStarGarland(D2dTarget g, float x, float y, float width, int swags,
        UiColor cyan, UiColor gold, UiColor violet, float elapsed)
    {
        if (width < 70f || swags <= 0) return;
        float segW = width / swags;
        float sag = MathF.Min(12f, segW * 0.068f);

        static float SwagY(float baseY, float sagAmt, float u) => baseY + 3f * u * (1f - u) * sagAmt;

        // Cached single multi-swag geometry (0 per-frame COM allocations!)
        nint geom = GetOrBuildGarlandGeometry(g, x, y + 1f, width, swags, sag);
        g.DrawGeometry(geom, gold.WithAlpha(155), 1.65f);
        g.PushTransform(D2dMatrix3x2.ScaleTranslate(1f, 0f, 1.2f));
        g.DrawGeometry(geom, cyan.WithAlpha(92), 0.95f, dashed: true);
        g.PopTransform();

        for (int s = 0; s < swags; s++)
        {
            float sx0 = x + s * segW;
            const int charms = 4;
            for (int c = 1; c <= charms; c++)
            {
                float u = c / (float)(charms + 1);
                float bx = sx0 + segW * u;
                float cy = SwagY(y + 1f, sag, u);
                int idx = s * charms + c;
                float tw = 0.55f + 0.45f * MathF.Sin(elapsed * 3.2f + idx * 1.35f);
                UiColor col = (idx % 3 == 0) ? gold : (idx % 3 == 1 ? cyan : violet);

                if (c % 2 == 0)
                {
                    float drop = 8.5f + (idx % 2) * 3.5f;
                    float starSz = 8.5f + tw * 1.8f;
                    g.DrawLine(bx, cy, bx, cy + drop - starSz * 0.35f, gold.WithAlpha(148), 0.9f);
                    g.FillRadialGlow(bx, cy + drop, starSz * 1.45f, col.WithAlpha((byte)(128 * tw)));
                    g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
                        new UiRect(bx - starSz * 0.5f, cy + drop - starSz * 0.5f, starSz, starSz),
                        col.WithAlpha((byte)(238 * (0.72f + 0.28f * tw))), filled: true);
                }
                else
                {
                    g.FillRadialGlow(bx, cy + 3.2f, 10f * tw, col.WithAlpha((byte)(118 * tw)));
                    g.FillEllipse(bx, cy + 3.2f, 2.2f, 2.2f, col.WithAlpha((byte)(232 * (0.75f + 0.25f * tw))));
                    g.FillEllipse(bx - 0.6f, cy + 2.6f, 0.75f, 0.75f, UiColor.White.WithAlpha((byte)(210 * tw)));
                }
            }
        }
    }

    private static void DrawNewYearGalaCorner(D2dTarget g, UiRect bounds, bool isMain,
        UiColor cyan, UiColor gold, UiColor violet, float elapsed)
    {
        float pulse = 0.72f + 0.28f * MathF.Sin(elapsed * 3.6f);
        float clink = MathF.Sin(elapsed * 2.2f) * 2.2f;

        if (isMain)
        {
            float cx = bounds.Right - 58f;
            float cy = bounds.Bottom - 44f;

            // Warm champagne-gold & icy-cyan festive corner aura
            g.FillRadialGlow(cx, cy + 4f, 66f, gold.WithAlpha(48));
            g.FillRadialGlow(cx - 18f, cy + 12f, 52f, cyan.WithAlpha(36));

            // Curled festive party streamers framing the bottom-right corner
            DrawCurledStreamer(g, cx - 54f, cy + 28f, cx - 22f, cy + 18f, gold.WithAlpha(182), 1.8f);
            DrawCurledStreamer(g, cx + 22f, cy - 28f, cx + 42f, cy - 2f, cyan.WithAlpha(168), 1.6f);
            DrawCurledStreamer(g, cx - 34f, cy - 18f, cx - 8f, cy - 34f, violet.WithAlpha(155), 1.5f);
            // Subtle balancing curled gold streamer in bottom-left corner
            DrawCurledStreamer(g, bounds.X + 18f, bounds.Bottom - 16f, bounds.X + 54f, bounds.Bottom - 26f, gold.WithAlpha(132), 1.5f);

            // Twin clinking sparkling champagne flutes!
            DrawChampagneFlute(g, cx - 11f, cy + 4f, 44f, 17f - clink * 0.6f, gold, cyan, 0.96f);
            DrawChampagneFlute(g, cx + 11f, cy + 4f, 44f, -17f + clink * 0.6f, gold, cyan, 0.96f);

            // Shimmering clink starburst + rising fizz bubbles right between the clinking glass rims
            float starX = cx, starY = cy - 19f;
            g.FillRadialGlow(starX, starY, 20f * pulse, gold.WithAlpha((byte)(138 * pulse)));
            float ss = 12f + 3f * pulse;
            g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
                new UiRect(starX - ss * 0.5f, starY - ss * 0.5f, ss, ss),
                UiColor.FromRgb(0xFE, 0xF3, 0xC7).WithAlpha((byte)(242 * pulse)), rotationDeg: elapsed * 24f, filled: true);

            for (int b = 0; b < 4; b++)
            {
                float bp = (elapsed * 0.55f + b * 0.25f) % 1f;
                float bx = starX + MathF.Sin(elapsed * 3f + b * 2.1f) * 8f + (b - 1.5f) * 4.5f;
                float by = starY - 4f - bp * 26f;
                byte ba = (byte)MathF.Round((1f - bp) * 215f);
                g.DrawEllipse(bx, by, 2.1f, 2.1f, (b % 2 == 0 ? gold : cyan).WithAlpha(ba), 1.0f);
                g.FillEllipse(bx - 0.6f, by - 0.6f, 0.65f, 0.65f, UiColor.White.WithAlpha(ba));
            }
        }
        else
        {
            // Petite clinking flutes + gold streamer vignette placed cleanly above QuickPanel's bottom footer bar
            float cx = bounds.Right - 36f;
            float cy = bounds.Bottom - 70f;
            g.FillRadialGlow(cx, cy, 38f, gold.WithAlpha(42));
            DrawCurledStreamer(g, cx - 32f, cy + 16f, cx - 10f, cy + 10f, gold.WithAlpha(168), 1.4f);
            DrawCurledStreamer(g, cx + 10f, cy - 18f, cx + 26f, cy - 2f, cyan.WithAlpha(150), 1.3f);

            DrawChampagneFlute(g, cx - 7.5f, cy + 2f, 30f, 16f - clink * 0.5f, gold, cyan, 0.94f);
            DrawChampagneFlute(g, cx + 7.5f, cy + 2f, 30f, -16f + clink * 0.5f, gold, cyan, 0.94f);

            float starX = cx, starY = cy - 13f;
            g.FillRadialGlow(starX, starY, 13f * pulse, gold.WithAlpha((byte)(128 * pulse)));
            float ss = 8.5f + 2f * pulse;
            g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
                new UiRect(starX - ss * 0.5f, starY - ss * 0.5f, ss, ss),
                UiColor.FromRgb(0xFE, 0xF3, 0xC7).WithAlpha((byte)(238 * pulse)), rotationDeg: elapsed * 24f, filled: true);
        }
    }

    private static void DrawChampagneFlute(D2dTarget g, float cx, float cy, float size, float rotDeg,
        UiColor gold, UiColor cyan, float alpha)
    {
        float s = size / 24f;
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);

        g.PushTransform(D2dMatrix3x2.RotateAt(rotDeg * MathF.PI / 180f, cx, cy));

        // Subtle crystal glass tint + sparkling golden champagne inside
        g.DrawPath("hol.flute.cup", HolidayCatalog.FluteCupPath, box, cyan.WithAlpha((byte)(58 * alpha)), filled: true);
        g.DrawPath("hol.flute.liq", HolidayCatalog.FluteLiquidPath, box, gold.WithAlpha((byte)(198 * alpha)), filled: true);

        // Bright sparkling foam meniscus & tiny effervescent bubbles inside the champagne
        g.DrawLine(cx - 2.6f * s, cy - 5.5f * s, cx + 2.6f * s, cy - 5.5f * s, UiColor.FromRgb(0xFE, 0xF9, 0xC3).WithAlpha((byte)(230 * alpha)), MathF.Max(1.0f, 1.05f * s));
        g.FillEllipse(cx - 0.8f * s, cy - 2.6f * s, 0.55f * s, 0.55f * s, UiColor.White.WithAlpha((byte)(220 * alpha)));
        g.FillEllipse(cx + 0.9f * s, cy - 3.9f * s, 0.45f * s, 0.45f * s, UiColor.White.WithAlpha((byte)(210 * alpha)));

        // Crisp crystal glass outline, delicate stem & footed base
        UiColor glassRim = UiColor.FromRgb(0xE0, 0xF2, 0xFE).WithAlpha((byte)(228 * alpha));
        g.DrawPath("hol.flute.cup", HolidayCatalog.FluteCupPath, box, glassRim, strokeWidth: MathF.Max(1.05f, 1.1f * s));
        g.DrawLine(cx, cy + 3.2f * s, cx, cy + 9.2f * s, glassRim, MathF.Max(1.1f, 1.15f * s));
        g.DrawLine(cx - 3.4f * s, cy + 9.4f * s, cx + 3.4f * s, cy + 9.4f * s, gold.WithAlpha((byte)(218 * alpha)), MathF.Max(1.25f, 1.3f * s));

        // Glass specular vertical highlight
        g.DrawLine(cx - 1.9f * s, cy - 7.8f * s, cx - 1.4f * s, cy - 1.5f * s, UiColor.White.WithAlpha((byte)(165 * alpha)), MathF.Max(0.75f, 0.8f * s));

        g.PopTransform();
    }

    private static void DrawCurledStreamer(D2dTarget g, float x0, float y0, float x1, float y1, UiColor col, float sw)
    {
        float mx = (x0 + x1) * 0.5f;
        float my = (y0 + y1) * 0.5f;
        float dx = x1 - x0, dy = y1 - y0;
        // Double-looping S-curl ribbon
        g.DrawCubicBezier(x0, y0,
            x0 + dx * 0.25f - dy * 0.45f, y0 + dy * 0.25f + dx * 0.45f,
            mx - dx * 0.12f + dy * 0.40f, my - dy * 0.12f - dx * 0.40f,
            mx, my, col, sw);
        g.DrawCubicBezier(mx, my,
            mx + dx * 0.25f - dy * 0.45f, my + dy * 0.25f + dx * 0.45f,
            x1 - dx * 0.12f + dy * 0.35f, y1 - dy * 0.12f - dx * 0.35f,
            x1, y1, col.WithAlpha((byte)(col.A * 0.82f)), sw * 0.88f);
    }

    // ----- National Day, Christmas Garland, Fireworks, Lanterns, Clouds & Halloween Helpers -----

    private static void DrawChineseFiveStarConstellation(D2dTarget g, float x, float y, float s, UiColor redCol, UiColor goldCol, float elapsed)
    {
        g.DrawCubicBezier(x - 42f * s, y + 26f * s, x - 4f * s, y - 4f * s, x + 38f * s, y + 6f * s, x + 84f * s, y - 10f * s,
            redCol.WithAlpha(130), 7.5f * s);
        g.DrawCubicBezier(x - 42f * s, y + 29f * s, x - 4f * s, y - 1f * s, x + 38f * s, y + 9f * s, x + 84f * s, y - 7f * s,
            goldCol.WithAlpha(155), 1.35f * s);

        float mx = x + 6f * s, my = y + 10f * s;
        float pulse = 0.78f + 0.22f * MathF.Sin(elapsed * 2.8f);
        g.FillRadialGlow(mx, my, 24f * s, goldCol.WithAlpha((byte)(96 * pulse)));
        float majorSz = 20f * s;
        g.DrawPath("hol.star5", HolidayCatalog.StarFivePath, new UiRect(mx - majorSz * 0.5f, my - majorSz * 0.5f, majorSz, majorSz),
            goldCol.WithAlpha((byte)(238 * pulse)), filled: true);

        ReadOnlySpan<(float dx, float dy, float rot)> satellites =
        [
            (22f, -4f, -22f),
            (28f, 6f, 12f),
            (26f, 17f, 24f),
            (18f, 25f, 38f),
        ];
        float smallSz = 8.2f * s;
        for (int i = 0; i < satellites.Length; i++)
        {
            float sx = mx + satellites[i].dx * s;
            float sy = my + satellites[i].dy * s;
            float tw = 0.76f + 0.24f * MathF.Sin(elapsed * 3.1f + i * 0.9f);
            g.FillRadialGlow(sx, sy, 9f * s, goldCol.WithAlpha((byte)(64 * tw)));
            g.DrawPath("hol.star5", HolidayCatalog.StarFivePath,
                new UiRect(sx - smallSz * 0.5f, sy - smallSz * 0.5f, smallSz, smallSz),
                goldCol.WithAlpha((byte)(228 * tw)), rotationDeg: satellites[i].rot, filled: true);
        }
    }

    private static void DrawChineseKnot(D2dTarget g, float cx, float cy, float size, float swayPx, UiColor redCol, UiColor goldCol)
    {
        float x = cx + swayPx;
        g.FillRadialGlow(x, cy, size * 1.45f, redCol.WithAlpha(72));
        g.DrawEllipse(x, cy - size * 0.62f, size * 0.14f, size * 0.20f, goldCol.WithAlpha(205), 1.5f);
        g.DrawEllipse(x - size * 0.44f, cy, size * 0.14f, size * 0.14f, redCol.WithAlpha(210), 1.7f);
        g.DrawEllipse(x + size * 0.44f, cy, size * 0.14f, size * 0.14f, redCol.WithAlpha(210), 1.7f);
        var box = new UiRect(x - size * 0.5f, cy - size * 0.5f, size, size);
        g.DrawPath("hol.knot.diamond", HolidayCatalog.ChineseKnotDiamondPath, box, redCol.WithAlpha(222), filled: true);
        g.DrawPath("hol.knot.diamond", HolidayCatalog.ChineseKnotDiamondPath, box.Deflate(size * 0.12f), goldCol.WithAlpha(210), strokeWidth: 1.3f);
        g.DrawLine(x - size * 0.18f, cy - size * 0.18f, x + size * 0.18f, cy + size * 0.18f, goldCol.WithAlpha(185), 1.15f);
        g.DrawLine(x + size * 0.18f, cy - size * 0.18f, x - size * 0.18f, cy + size * 0.18f, goldCol.WithAlpha(185), 1.15f);
        float beadY = cy + size * 0.48f;
        g.FillEllipse(x, beadY, 2.8f, 2.8f, goldCol.WithAlpha(235));
        float tipX = x + swayPx * 0.65f;
        g.DrawLine(x, beadY + 2f, tipX, beadY + size * 0.72f, redCol.WithAlpha(220), 2.1f);
        g.DrawLine(x - 2.2f, beadY + 2.5f, tipX - 3.2f, beadY + size * 0.60f, goldCol.WithAlpha(190), 1.2f);
        g.DrawLine(x + 2.2f, beadY + 2.5f, tipX + 3.2f, beadY + size * 0.60f, goldCol.WithAlpha(190), 1.2f);
    }

    private void DrawChristmasFairyGarland(D2dTarget g, float x, float y, float width, int swags,
        UiColor pineCol, UiColor berryCol, bool drawOrnaments, int ornamentSwagIndex, float sway, float sway2)
    {
        if (width < 60f || swags <= 0) return;
        float segW = width / swags;
        float sag = MathF.Min(15f, segW * 0.085f);
        UiColor deepPine = UiColor.FromRgb(0x04, 0x78, 0x57);
        UiColor spruce = UiColor.FromRgb(0x34, 0xD3, 0x99);
        UiColor goldTinsel = UiColor.FromRgb(0xFB, 0xBF, 0x24);

        ReadOnlySpan<UiColor> bulbPalette =
        [
            UiColor.FromRgb(0xF4, 0x3F, 0x5E),
            UiColor.FromRgb(0xFB, 0xBF, 0x24),
            UiColor.FromRgb(0x34, 0xD3, 0x99),
            UiColor.FromRgb(0x38, 0xBD, 0xF8),
            UiColor.FromRgb(0xFE, 0xF3, 0xC7),
        ];

        static float SwagY(float baseY, float sagAmt, float u) => baseY + 3f * u * (1f - u) * sagAmt;

        // Cached single multi-swag geometry drawn 4 times with cheap Y offsets (0 COM allocations per frame!)
        nint geom = GetOrBuildGarlandGeometry(g, x, y + 1f, width, swags, sag);
        g.DrawGeometry(geom, deepPine.WithAlpha(168), 4.2f);
        g.PushTransform(D2dMatrix3x2.ScaleTranslate(1f, 0f, -0.5f));
        g.DrawGeometry(geom, spruce.WithAlpha(155), 1.8f);
        g.PopTransform();
        g.PushTransform(D2dMatrix3x2.ScaleTranslate(1f, 0f, -1.6f));
        g.DrawGeometry(geom, UiColor.FromRgb(0xE0, 0xF2, 0xFE).WithAlpha(92), 1.0f, dashed: true);
        g.PopTransform();
        g.PushTransform(D2dMatrix3x2.ScaleTranslate(1f, 0f, 1.5f));
        g.DrawGeometry(geom, goldTinsel.WithAlpha(86), 1.0f, dashed: true);
        g.PopTransform();

        for (int s = 0; s < swags; s++)
        {
            float sx0 = x + s * segW;
            const int bulbsPerSwag = 4;
            for (int b = 1; b <= bulbsPerSwag; b++)
            {
                float u = b / (float)(bulbsPerSwag + 1);
                float bx = sx0 + segW * u;
                float cy = SwagY(y + 1f, sag, u);
                int idx = s * bulbsPerSwag + b;
                float twinkle = 0.52f + 0.48f * MathF.Sin(_elapsedSec * 2.9f + idx * 1.45f);
                UiColor bulb = bulbPalette[idx % bulbPalette.Length];

                g.DrawLine(bx, cy, bx, cy + 3.2f, deepPine.WithAlpha(180), 1.1f);
                g.FillRadialGlow(bx, cy + 5.2f, 15f * twinkle, bulb.WithAlpha((byte)(145 * twinkle)));
                g.FillEllipse(bx, cy + 5.2f, 2.6f, 3.4f, bulb.WithAlpha((byte)(238 * (0.76f + 0.24f * twinkle))));
                g.FillEllipse(bx - 0.7f, cy + 4.3f, 0.9f, 1.1f, UiColor.White.WithAlpha((byte)(190 * twinkle)));
            }

            if (drawOrnaments && s == ornamentSwagIndex)
            {
                float u1 = 0.24f, u2 = 0.52f, u3 = 0.78f;
                float ox1 = sx0 + segW * u1, oy1 = SwagY(y + 1f, sag, u1);
                float ox2 = sx0 + segW * u2, oy2 = SwagY(y + 1f, sag, u2);
                float ox3 = sx0 + segW * u3, oy3 = SwagY(y + 1f, sag, u3);
                DrawOrnament(g, ox1, oy1, 18f, 7.0f, berryCol, UiColor.White, sway * 3.6f, 0.96f);
                DrawOrnament(g, ox2, oy2, 26f, 8.2f, goldTinsel, UiColor.White, sway2 * 4.2f, 0.96f);
                DrawOrnament(g, ox3, oy3, 15f, 5.8f, pineCol, UiColor.White, -sway * 3.0f, 0.96f);
            }
        }
    }

    private static void DrawGrandFirework(D2dTarget g, float cx, float cy, float elapsedSec, float phaseOffset,
        UiColor col1, UiColor col2, float alphaScale)
    {
        const float period = 3.2f;
        float t = ((elapsedSec + phaseOffset) % period) / period;
        if (t > 0.66f) return;
        float p = t / 0.66f;
        float fade = p < 0.14f ? (p / 0.14f) : MathF.Pow(1f - (p - 0.14f) / 0.86f, 1.4f);
        byte a = (byte)Math.Clamp((int)MathF.Round(fade * 212f * alphaScale), 0, 232);
        if (a < 8) return;

        float maxR = 52f;
        float rOuter = 6f + maxR * (1f - MathF.Pow(1f - p, 2.2f));
        float rInner = rOuter * 0.54f;
        g.FillRadialGlow(cx, cy, 38f * (1f - p * 0.45f), col1.WithAlpha((byte)(a * 0.68f)));

        const int rays = 14;
        for (int i = 0; i < rays; i++)
        {
            float ang = (MathF.PI * 2f * i) / rays;
            float cos = MathF.Cos(ang), sin = MathF.Sin(ang);
            float r0 = MathF.Max(2f, rOuter - 16f * (1f - p * 0.55f));
            float drop = p * p * 12f;
            UiColor c = (i % 2 == 0 ? col1 : col2).WithAlpha(a);
            g.DrawLine(cx + cos * r0, cy + sin * r0 + drop * 0.4f, cx + cos * rOuter, cy + sin * rOuter + drop, c, 1.7f);
            g.FillEllipse(cx + cos * rOuter, cy + sin * rOuter + drop, 2.1f, 2.1f, UiColor.White.WithAlpha((byte)(a * 0.88f)));
        }

        const int innerRays = 8;
        for (int i = 0; i < innerRays; i++)
        {
            float ang = (MathF.PI * 2f * i) / innerRays + 0.25f;
            float cos = MathF.Cos(ang), sin = MathF.Sin(ang);
            float drop = p * p * 7f;
            g.FillEllipse(cx + cos * rInner, cy + sin * rInner + drop, 1.9f, 1.9f, col2.WithAlpha((byte)(a * 0.90f)));
        }
    }

    private static void DrawGlowingLantern(D2dTarget g, float anchorX, float anchorY, float size, float swayPx,
        UiColor bodyCol, UiColor goldCol, float alpha)
    {
        float cordLen = size * 0.48f;
        float cx = anchorX + swayPx;
        float cy = anchorY + cordLen + size * 0.50f;
        float rx = size * 0.58f;
        float ry = size * 0.45f;

        g.FillRadialGlow(cx, cy, size * 1.9f, bodyCol.WithAlpha((byte)(96 * alpha)));
        g.DrawLine(anchorX, anchorY, cx, cy - ry, goldCol.WithAlpha((byte)(200 * alpha)), 1.35f);

        g.FillEllipse(cx, cy, rx, ry, bodyCol.WithAlpha((byte)(216 * alpha)));
        g.FillRadialGlow(cx, cy, rx * 0.85f, goldCol.WithAlpha((byte)(155 * alpha)));
        g.DrawEllipse(cx, cy, rx * 0.52f, ry, goldCol.WithAlpha((byte)(185 * alpha)), 1.1f);
        g.DrawEllipse(cx, cy, rx, ry, goldCol.WithAlpha((byte)(155 * alpha)), 1.2f);

        g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
            new UiRect(cx - size * 0.20f, cy - size * 0.20f, size * 0.40f, size * 0.40f),
            UiColor.FromRgb(0xFE, 0xF3, 0xC7).WithAlpha((byte)(215 * alpha)), filled: true);

        g.FillRoundedRect(new UiRect(cx - rx * 0.46f, cy - ry - 2.2f, rx * 0.92f, 3.4f), 1.4f, goldCol.WithAlpha((byte)(228 * alpha)));
        g.FillRoundedRect(new UiRect(cx - rx * 0.46f, cy + ry - 1.0f, rx * 0.92f, 3.4f), 1.4f, goldCol.WithAlpha((byte)(228 * alpha)));

        float tasselTipX = cx + swayPx * 0.50f;
        float tasselY = cy + ry + 2.4f;
        g.FillEllipse(cx, tasselY + 1.5f, 2.2f, 2.2f, goldCol.WithAlpha((byte)(225 * alpha)));
        g.DrawLine(cx, tasselY + 2f, tasselTipX, tasselY + size * 0.52f, goldCol.WithAlpha((byte)(215 * alpha)), 1.5f);
        g.DrawLine(cx - 2.2f, tasselY + 2.5f, tasselTipX - 2.8f, tasselY + size * 0.42f, bodyCol.WithAlpha((byte)(185 * alpha)), 1.2f);
        g.DrawLine(cx + 2.2f, tasselY + 2.5f, tasselTipX + 2.8f, tasselY + size * 0.42f, bodyCol.WithAlpha((byte)(185 * alpha)), 1.2f);
    }

    private static void DrawSkyLantern(D2dTarget g, float cx, float cy, float size, UiColor warmCol, UiColor coreCol, float alpha)
    {
        g.FillRadialGlow(cx, cy + size * 0.1f, size * 1.45f, warmCol.WithAlpha((byte)(92 * alpha)));
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);
        g.DrawPath("hol.skylantern", HolidayCatalog.SkyLanternPath, box, warmCol.WithAlpha((byte)(178 * alpha)), filled: true);
        g.DrawLine(cx, cy - size * 0.34f, cx, cy + size * 0.24f, coreCol.WithAlpha((byte)(110 * alpha)), 0.9f);
        g.FillRadialGlow(cx, cy + size * 0.16f, size * 0.42f, coreCol.WithAlpha((byte)(235 * alpha)));
        g.FillEllipse(cx, cy + size * 0.22f, size * 0.12f, size * 0.11f, UiColor.White.WithAlpha((byte)(220 * alpha)));
    }

    private static void DrawSpringFestivalCorner(D2dTarget g, UiRect bounds, bool isMain,
        UiColor redCol, UiColor goldCol, float sway, float elapsed)
    {
        float pulse = 0.74f + 0.26f * MathF.Sin(elapsed * 3.0f);
        UiColor deepRed = UiColor.FromRgb(0xB9, 0x1C, 0x1C);
        UiColor brightRed = UiColor.FromRgb(0xDC, 0x26, 0x26);
        UiColor warmGold = UiColor.FromRgb(0xFB, 0xBF, 0x24);
        UiColor paleGold = UiColor.FromRgb(0xFE, 0xF0, 0x8A);

        if (isMain)
        {
            g.FillRadialGlow(bounds.Right - 58f, bounds.Bottom - 36f, 72f, goldCol.WithAlpha((byte)(58 * pulse)));

            // 1. Back-left tilted Crimson Red Packet (红包)
            DrawRedPacket(g, bounds.Right - 84f, bounds.Bottom - 30f, 26f, 34f, -18f, brightRed, warmGold, paleGold, 0.94f);

            // 2. Hero tilted Diamond '福' Plaque (金边福字春贴) with crisp calligraphy & tiny silk tassel
            DrawFuDiamondPlaque(g, bounds.Right - 38f, bounds.Bottom - 40f, 44f, 8f + sway * 1.4f, deepRed, brightRed, warmGold, paleGold, sway, 0.98f);

            // 3. Front-left plump gleaming Golden Sycee Ingot (金元宝)
            DrawGoldenIngot(g, bounds.Right - 66f, bounds.Bottom - 20f, 30f, -7f, warmGold, paleGold, pulse, 0.98f);
        }
        else
        {
            float qBottom = bounds.Bottom - 44f;
            g.FillRadialGlow(bounds.Right - 36f, qBottom - 24f, 42f, goldCol.WithAlpha((byte)(52 * pulse)));
            DrawRedPacket(g, bounds.Right - 56f, qBottom - 20f, 18f, 24f, -18f, brightRed, warmGold, paleGold, 0.92f);
            DrawFuDiamondPlaque(g, bounds.Right - 26f, qBottom - 27f, 30f, 8f + sway * 1.2f, deepRed, brightRed, warmGold, paleGold, sway * 0.7f, 0.97f);
            DrawGoldenIngot(g, bounds.Right - 44f, qBottom - 13f, 21f, -6f, warmGold, paleGold, pulse, 0.97f);
        }
    }

    private static void DrawRedPacket(D2dTarget g, float cx, float cy, float w, float h, float rotDeg,
        UiColor redCol, UiColor goldCol, UiColor paleGold, float alpha)
    {
        g.FillEllipse(cx + 1f, cy + h * 0.44f, w * 0.56f, h * 0.14f, UiColor.Black.WithAlpha((byte)(54 * alpha)));
        g.PushTransform(D2dMatrix3x2.RotateAt(rotDeg * MathF.PI / 180f, cx, cy));

        var rect = new UiRect(cx - w * 0.5f, cy - h * 0.5f, w, h);
        g.FillRoundedRect(rect, 3.5f, redCol.WithAlpha((byte)(236 * alpha)));
        g.DrawRoundedRect(rect, 3.5f, goldCol.WithAlpha((byte)(220 * alpha)), 1.1f);
        // Curved golden envelope top flap
        g.DrawCubicBezier(rect.X + 1.5f, rect.Y + h * 0.24f,
            cx - w * 0.18f, rect.Y + h * 0.44f,
            cx + w * 0.18f, rect.Y + h * 0.44f,
            rect.Right - 1.5f, rect.Y + h * 0.24f,
            goldCol.WithAlpha((byte)(230 * alpha)), 1.25f);
        // Golden copper-coin seal centered on the flap tip
        float coinY = rect.Y + h * 0.39f;
        float coinR = w * 0.17f;
        g.FillEllipse(cx, coinY, coinR, coinR, paleGold.WithAlpha((byte)(242 * alpha)));
        g.DrawEllipse(cx, coinY, coinR, coinR, goldCol.WithAlpha((byte)(235 * alpha)), 0.9f);
        g.FillRoundedRect(new UiRect(cx - coinR * 0.36f, coinY - coinR * 0.36f, coinR * 0.72f, coinR * 0.72f), 0.4f, redCol.WithAlpha((byte)(230 * alpha)));

        g.PopTransform();
    }

    private static void DrawFuDiamondPlaque(D2dTarget g, float cx, float cy, float size, float rotDeg,
        UiColor deepRed, UiColor brightRed, UiColor goldCol, UiColor paleGold, float sway, float alpha)
    {
        g.FillEllipse(cx + 1.5f, cy + size * 0.44f, size * 0.36f, size * 0.11f, UiColor.Black.WithAlpha((byte)(56 * alpha)));
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);

        g.PushTransform(D2dMatrix3x2.RotateAt(rotDeg * MathF.PI / 180f, cx, cy));

        // Layered crimson diamond + double golden decorative frame
        g.DrawPath("hol.fu.diamond", HolidayCatalog.FuDiamondPath, box, brightRed.WithAlpha((byte)(238 * alpha)), filled: true);
        g.DrawPath("hol.fu.diamond", HolidayCatalog.FuDiamondPath, box.Deflate(size * 0.06f), deepRed.WithAlpha((byte)(170 * alpha)), filled: true);
        g.DrawPath("hol.fu.diamond", HolidayCatalog.FuDiamondPath, box, goldCol.WithAlpha((byte)(236 * alpha)), strokeWidth: MathF.Max(1.25f, size * 0.042f));
        g.DrawPath("hol.fu.diamond", HolidayCatalog.FuDiamondPath, box.Deflate(size * 0.11f), paleGold.WithAlpha((byte)(178 * alpha)), strokeWidth: 0.9f);

        // Crisp golden calligraphy "福"
        float fontSz = MathF.Max(11.5f, size * 0.42f);
        g.DrawText("福", box, paleGold.WithAlpha((byte)(246 * alpha)), fontSz, 700, UiTextAlign.Center, UiVertAlign.Center);

        // Subtle golden bead + swaying crimson tassel below bottom tip
        float tipY = box.Bottom - size * 0.08f;
        g.FillEllipse(cx, tipY, 2.0f, 2.0f, goldCol.WithAlpha((byte)(235 * alpha)));
        g.DrawLine(cx, tipY + 1.5f, cx + sway * 1.6f, tipY + size * 0.24f, brightRed.WithAlpha((byte)(220 * alpha)), 1.6f);
        g.DrawLine(cx - 1.4f, tipY + 2f, cx - 2.0f + sway * 1.4f, tipY + size * 0.19f, goldCol.WithAlpha((byte)(195 * alpha)), 0.95f);

        g.PopTransform();
    }

    private static void DrawGoldenIngot(D2dTarget g, float cx, float cy, float size, float rotDeg,
        UiColor goldCol, UiColor paleGold, float pulse, float alpha)
    {
        g.FillEllipse(cx + 1f, cy + size * 0.30f, size * 0.40f, size * 0.11f, UiColor.Black.WithAlpha((byte)(58 * alpha)));
        float s = size / 24f;
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);

        g.PushTransform(D2dMatrix3x2.RotateAt(rotDeg * MathF.PI / 180f, cx, cy));

        // Central luminous golden dome
        g.FillEllipse(cx, cy - 0.8f * s, 5.2f * s, 3.6f * s, paleGold.WithAlpha((byte)(244 * alpha)));
        g.DrawEllipse(cx, cy - 0.8f * s, 5.2f * s, 3.6f * s, UiColor.FromRgb(0xD9, 0x77, 0x06).WithAlpha((byte)(180 * alpha)), MathF.Max(0.8f, 0.85f * s));
        // Golden boat bowl body
        g.DrawPath("hol.ingot.bowl", HolidayCatalog.IngotBowlPath, box, UiColor.FromRgb(0xF5, 0x9E, 0x0B).WithAlpha((byte)(244 * alpha)), filled: true);
        // Bright gleaming golden rim highlight
        g.DrawCubicBezier(cx - 9.0f * s, cy - 0.2f * s, cx - 4.5f * s, cy + 2.2f * s, cx + 4.5f * s, cy + 2.2f * s, cx + 9.0f * s, cy - 0.2f * s,
            paleGold.WithAlpha((byte)(232 * alpha)), MathF.Max(1.1f, 1.2f * s));
        g.DrawCubicBezier(cx - 6.6f * s, cy + 4.2f * s, cx - 2.0f * s, cy + 6.4f * s, cx + 2.0f * s, cy + 6.4f * s, cx + 6.6f * s, cy + 4.2f * s,
            UiColor.FromRgb(0xB4, 0x53, 0x09).WithAlpha((byte)(145 * alpha)), MathF.Max(0.9f, 0.95f * s));

        // Sparkling glint star on the ingot's right wing
        float gx = cx + 6.6f * s, gy = cy - 2.6f * s;
        float gs = 6.2f * s * (0.78f + 0.22f * pulse);
        g.DrawPath("hol.star4", HolidayCatalog.StarFourPath,
            new UiRect(gx - gs * 0.5f, gy - gs * 0.5f, gs, gs),
            UiColor.White.WithAlpha((byte)(232 * pulse * alpha)), filled: true);

        g.PopTransform();
    }

    private static void DrawCloudMotif(D2dTarget g, float x, float y, float w, UiColor col)
    {
        // Soft layered translucent multi-puff drifting cloud (replaces old crossing arcs)
        float h = w * 0.24f;
        byte baseA = (byte)(col.A * 0.55f);
        byte topA = (byte)(col.A * 0.72f);
        g.FillRoundedRect(new UiRect(x + w * 0.08f, y + h * 0.42f, w * 0.84f, h * 0.56f), h * 0.28f, col.WithAlpha(baseA));
        g.FillEllipse(x + w * 0.30f, y + h * 0.42f, w * 0.20f, h * 0.48f, col.WithAlpha(topA));
        g.FillEllipse(x + w * 0.54f, y + h * 0.28f, w * 0.24f, h * 0.58f, col.WithAlpha(topA));
        g.FillEllipse(x + w * 0.75f, y + h * 0.46f, w * 0.17f, h * 0.40f, col.WithAlpha(baseA));
    }

    // ----- Mid-Autumn Festival: Harvest Full Moon, Starry Night, Golden Osmanthus Branch, Mooncakes & Jade Rabbit -----

    private static void DrawMidAutumnMoonSky(D2dTarget g, UiRect bounds, bool isMain, float topY,
        UiColor amberGold, UiColor indigo, UiColor moonCream, float sway, float sway2, float scale, float elapsed)
    {
        // Deep autumn twilight indigo canopy blending smoothly into warm moonlit glow
        g.FillLinearGradientRect(new UiRect(bounds.X, bounds.Y, bounds.Width * 0.70f, isMain ? 124f : 78f), 0f,
            indigo.WithAlpha((byte)(48 * scale)), indigo.WithAlpha(0), horizontal: false);

        // Twinkling crisp autumn night micro-starfield across upper sky
        int stars = isMain ? 14 : 7;
        for (int i = 0; i < stars; i++)
        {
            float fx = ((i * 0.6180339f + 0.06f) % 0.76f) + 0.04f;
            float fy = ((i * 0.3819660f + 0.09f) % 0.78f) + 0.08f;
            float sx = bounds.X + bounds.Width * fx;
            float sy = topY + fy * (isMain ? 106f : 64f);
            float tw = 0.26f + 0.74f * MathF.Pow(0.5f + 0.5f * MathF.Sin(elapsed * (2.0f + (i % 3) * 0.7f) + i * 2.1f), 2f);
            UiColor scol = (i % 3 == 0 ? moonCream : (i % 3 == 1 ? UiColor.White : indigo)).WithAlpha((byte)(200 * tw * scale));
            if (i % 4 == 0)
            {
                float ss = (5.0f + (i % 2) * 1.8f) * (0.78f + 0.22f * tw);
                g.DrawPath("hol.star4", HolidayCatalog.StarFourPath, new UiRect(sx - ss * 0.5f, sy - ss * 0.5f, ss, ss), scol, filled: true);
            }
            else
            {
                g.FillEllipse(sx, sy, 1.15f + tw * 0.5f, 1.15f + tw * 0.5f, scol);
            }
        }

        // Luminous Harvest Full Moon with warm double corona, subtle lunar craters & filled Jade Rabbit silhouette
        float mx = bounds.Right - (isMain ? 116f : 64f);
        float my = topY + (isMain ? 66f : 44f);
        float mr = isMain ? 40f : 24f;
        float moonPulse = 0.88f + 0.12f * MathF.Sin(elapsed * 1.6f);

        g.FillRadialGlow(mx, my, mr * 3.4f, amberGold.WithAlpha((byte)(84 * moonPulse * scale)));
        g.FillRadialGlow(mx, my, mr * 1.65f, moonCream.WithAlpha((byte)(126 * moonPulse * scale)));
        g.FillEllipse(mx, my, mr, mr, UiColor.FromRgb(0xFE, 0xF3, 0xC7).WithAlpha((byte)(206 * scale)));
        g.FillEllipse(mx + mr * 0.10f, my + mr * 0.10f, mr * 0.86f, mr * 0.86f, moonCream.WithAlpha((byte)(125 * scale)));
        // Soft lunar mare shading + upper-left pearlescent gleam
        g.FillEllipse(mx - mr * 0.28f, my - mr * 0.22f, mr * 0.24f, mr * 0.18f, amberGold.WithAlpha((byte)(38 * scale)));
        g.FillEllipse(mx + mr * 0.26f, my + mr * 0.24f, mr * 0.18f, mr * 0.14f, amberGold.WithAlpha((byte)(34 * scale)));
        g.FillEllipse(mx - mr * 0.36f, my - mr * 0.36f, mr * 0.26f, mr * 0.16f, UiColor.White.WithAlpha((byte)(120 * scale)));

        // Poetic filled Jade Rabbit silhouette inside the full moon
        g.DrawPath("hol.moon.rabbit", HolidayCatalog.MoonRabbitFillPath,
            new UiRect(mx - mr * 0.56f, my - mr * 0.50f, mr * 1.12f, mr * 1.12f),
            UiColor.FromRgb(0xD9, 0x77, 0x06).WithAlpha((byte)(118 * scale)), filled: true);

        // Layered soft drifting twilight clouds gliding gently across the lower moon rim
        DrawCloudMotif(g, mx - mr * 1.85f + sway * 12f, my + mr * 0.38f, isMain ? 104f : 64f, indigo.WithAlpha((byte)(118 * scale)));
        DrawCloudMotif(g, mx + mr * 0.08f - sway2 * 9f, my + mr * 0.64f, isMain ? 74f : 48f, moonCream.WithAlpha((byte)(66 * scale)));
    }

    private static void DrawMidAutumnOsmanthusBranch(D2dTarget g, float rightX, float topY, float size,
        UiColor amberGold, UiColor paleGold, float sway, float sway2)
    {
        var box = new UiRect(rightX - size, topY, size, size * 0.78f);
        UiColor twigCol = UiColor.FromRgb(0x92, 0x40, 0x0E).WithAlpha(168);
        UiColor leafDeep = UiColor.FromRgb(0x04, 0x78, 0x57).WithAlpha(175);
        UiColor leafJade = UiColor.FromRgb(0x10, 0xB9, 0x81).WithAlpha(162);

        g.DrawPath("hol.osmanthus.branch", HolidayCatalog.OsmanthusBranchPath, box, twigCol, strokeWidth: 1.7f);

        // Swaying jade osmanthus leaves tucked along the twig
        g.DrawPath("hol.leaf", HolidayCatalog.BambooLeafPath,
            new UiRect(rightX - size * 0.42f, topY + size * 0.08f, size * 0.30f, size * 0.30f),
            leafDeep, rotationDeg: -16f + sway * 3.5f, filled: true);
        g.DrawPath("hol.leaf", HolidayCatalog.BambooLeafPath,
            new UiRect(rightX - size * 0.72f, topY + size * 0.20f, size * 0.26f, size * 0.26f),
            leafJade, rotationDeg: -42f + sway2 * 4.0f, filled: true);
        g.DrawPath("hol.leaf", HolidayCatalog.BambooLeafPath,
            new UiRect(rightX - size * 0.56f, topY + size * 0.42f, size * 0.24f, size * 0.24f),
            leafDeep, rotationDeg: 28f - sway * 3.2f, filled: true);

        // Luminous clusters of tiny 4-petal golden osmanthus blossoms (金桂花簇)
        ReadOnlySpan<(float fx, float fy, float sz)> blossoms =
        [
            (0.24f, 0.24f, 9.5f),
            (0.36f, 0.34f, 7.8f),
            (0.56f, 0.26f, 9.0f),
            (0.66f, 0.40f, 8.2f),
            (0.84f, 0.56f, 9.2f),
            (0.60f, 0.62f, 7.5f),
        ];
        float sc = size / 74f;
        for (int i = 0; i < blossoms.Length; i++)
        {
            float bx = rightX - size * blossoms[i].fx + sway * (1.2f + i * 0.35f);
            float by = topY + size * 0.78f * blossoms[i].fy + sway2 * 0.8f;
            float bs = blossoms[i].sz * sc;
            g.FillRadialGlow(bx, by, bs * 1.35f, amberGold.WithAlpha(86));
            g.DrawPath("hol.osmanthus.flw", HolidayCatalog.BlossomPath,
                new UiRect(bx - bs * 0.5f, by - bs * 0.5f, bs, bs),
                (i % 2 == 0 ? paleGold : amberGold).WithAlpha(232), rotationDeg: i * 18f, filled: true);
            g.FillEllipse(bx, by, bs * 0.14f, bs * 0.14f, UiColor.FromRgb(0xB4, 0x53, 0x09).WithAlpha(220));
        }
    }

    private static void DrawMidAutumnCorner(D2dTarget g, UiRect bounds, bool isMain,
        UiColor amberGold, UiColor paleGold, float sway, float sway2, float elapsed)
    {
        float pulse = 0.78f + 0.22f * MathF.Sin(elapsed * 2.6f);

        if (isMain)
        {
            g.FillRadialGlow(bounds.Right - 64f, bounds.Bottom - 34f, 76f, amberGold.WithAlpha((byte)(56 * pulse)));

            // 1. Back-left tilted companion Cantonese Mooncake (with embossed 4-petal osmanthus stamp)
            DrawMooncake(g, bounds.Right - 94f, bounds.Bottom - 25f, 28f, -18f, stampText: null, amberGold, paleGold, 0.92f);

            // 2. Front-center hero tilted Cantonese Scalloped Mooncake (with crisp embossed "月" stamp)
            DrawMooncake(g, bounds.Right - 64f, bounds.Bottom - 24f, 38f, 10f, stampText: "月", amberGold, paleGold, 0.98f);

            // 3. Cozy creamy-white Jade Rabbit sitting right beside the mooncakes with twitching pink ears!
            DrawJadeRabbit(g, bounds.Right - 27f, bounds.Bottom - 30f, 36f, sway, sway2, amberGold, paleGold, 0.98f);

            // 4. Scattered tiny golden osmanthus blossoms beside the mooncakes
            g.DrawPath("hol.osmanthus.flw", HolidayCatalog.BlossomPath,
                new UiRect(bounds.Right - 116f, bounds.Bottom - 20f, 9f, 9f), paleGold.WithAlpha(215), rotationDeg: 22f, filled: true);
            g.DrawPath("hol.osmanthus.flw", HolidayCatalog.BlossomPath,
                new UiRect(bounds.Right - 46f, bounds.Bottom - 50f, 8f, 8f), amberGold.WithAlpha(205), rotationDeg: -14f, filled: true);
        }
        else
        {
            // Cleanly elevated above QuickPanel's bottom footer buttons!
            float qBottom = bounds.Bottom - 44f;
            g.FillRadialGlow(bounds.Right - 44f, qBottom - 22f, 46f, amberGold.WithAlpha((byte)(48 * pulse)));
            DrawMooncake(g, bounds.Right - 66f, qBottom - 16f, 20f, -18f, stampText: null, amberGold, paleGold, 0.90f);
            DrawMooncake(g, bounds.Right - 45f, qBottom - 16f, 27f, 9f, stampText: "月", amberGold, paleGold, 0.97f);
            DrawJadeRabbit(g, bounds.Right - 20f, qBottom - 21f, 26f, sway, sway2, amberGold, paleGold, 0.97f);
        }
    }

    private static void DrawMooncake(D2dTarget g, float cx, float cy, float size, float rotDeg,
        string? stampText, UiColor amberGold, UiColor paleGold, float alpha)
    {
        g.FillEllipse(cx + 1.2f, cy + size * 0.36f, size * 0.44f, size * 0.13f, UiColor.Black.WithAlpha((byte)(58 * alpha)));
        float s = size / 24f;
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);

        g.PushTransform(D2dMatrix3x2.RotateAt(rotDeg * MathF.PI / 180f, cx, cy));

        // 1. Baked golden-brown 12-petal scalloped Cantonese mooncake crust
        UiColor crustDark = UiColor.FromRgb(0xB4, 0x53, 0x09).WithAlpha((byte)(242 * alpha));
        UiColor honeyFace = UiColor.FromRgb(0xD9, 0x77, 0x06).WithAlpha((byte)(242 * alpha));
        UiColor glazeLight = UiColor.FromRgb(0xFB, 0xBF, 0x24).WithAlpha((byte)(235 * alpha));

        g.DrawPath("hol.mooncake.scallop", HolidayCatalog.MooncakeScallopPath, box, crustDark, filled: true);
        g.FillEllipse(cx, cy, 8.6f * s, 8.6f * s, honeyFace);
        // Glossy egg-wash baked sheen & embossed inner filigree ring
        g.FillEllipse(cx - 2.2f * s, cy - 2.4f * s, 3.6f * s, 2.4f * s, paleGold.WithAlpha((byte)(76 * alpha)));
        g.DrawEllipse(cx, cy, 7.1f * s, 7.1f * s, glazeLight, MathF.Max(1.0f, 1.1f * s));
        g.DrawEllipse(cx, cy, 5.6f * s, 5.6f * s, paleGold.WithAlpha((byte)(155 * alpha)), MathF.Max(0.75f, 0.78f * s));

        // 2. Traditional embossed center stamp ("月" calligraphy or 4-petal osmanthus flower)
        if (!string.IsNullOrEmpty(stampText))
        {
            g.DrawText(stampText, box.Deflate(size * 0.16f), paleGold.WithAlpha((byte)(242 * alpha)),
                MathF.Max(9.5f, size * 0.34f), 700, UiTextAlign.Center, UiVertAlign.Center);
        }
        else
        {
            float fs = size * 0.44f;
            g.DrawPath("hol.osmanthus.flw", HolidayCatalog.BlossomPath,
                new UiRect(cx - fs * 0.5f, cy - fs * 0.5f, fs, fs),
                paleGold.WithAlpha((byte)(230 * alpha)), filled: true);
            g.FillEllipse(cx, cy, 1.2f * s, 1.2f * s, crustDark);
        }

        g.PopTransform();
    }

    private static void DrawJadeRabbit(D2dTarget g, float cx, float cy, float size, float sway, float sway2,
        UiColor amberGold, UiColor paleGold, float alpha)
    {
        float s = size / 24f;
        UiColor furWhite = UiColor.FromRgb(0xFE, 0xFC, 0xE8).WithAlpha((byte)(244 * alpha));
        UiColor furShade = UiColor.FromRgb(0xFD, 0xE6, 0x8A).WithAlpha((byte)(112 * alpha));
        UiColor pinkInner = UiColor.FromRgb(0xFD, 0xA4, 0xAF).WithAlpha((byte)(225 * alpha));
        UiColor rubyEye = UiColor.FromRgb(0x9F, 0x12, 0x39).WithAlpha((byte)(238 * alpha));

        g.FillRadialGlow(cx, cy, size * 1.15f, paleGold.WithAlpha((byte)(78 * alpha)));
        g.FillEllipse(cx + 0.5f * s, cy + 7.6f * s, 7.6f * s, 2.0f * s, UiColor.Black.WithAlpha((byte)(54 * alpha)));

        // Subtle breathing bob
        float bobY = sway2 * 0.7f * s;
        float y = cy + bobY;

        // 1. Fluffy round cotton tail peeking on the right
        g.FillEllipse(cx + 6.4f * s, y + 4.0f * s, 2.5f * s, 2.3f * s, UiColor.White.WithAlpha((byte)(240 * alpha)));

        // 2. Plump seated rabbit body (facing left toward the mooncakes!)
        g.FillEllipse(cx + 1.2f * s, y + 3.2f * s, 6.2f * s, 5.2f * s, furWhite);
        g.FillEllipse(cx + 2.4f * s, y + 4.4f * s, 4.4f * s, 3.4f * s, furShade);
        // Cute front paws tucked gently forward
        g.FillEllipse(cx - 4.2f * s, y + 6.4f * s, 2.0f * s, 1.3f * s, furWhite);

        // 3. Twin upright rabbit ears gently wiggling! (Back ear + front ear with blush-pink inner ear)
        float earWiggle1 = -12f + sway * 4.5f;
        float earWiggle2 = 10f - sway2 * 3.8f;

        // Back ear
        g.PushTransform(D2dMatrix3x2.RotateAt(earWiggle2 * MathF.PI / 180f, cx - 0.5f * s, y - 5.2f * s));
        g.FillEllipse(cx - 0.5f * s, y - 8.4f * s, 1.9f * s, 4.4f * s, furWhite);
        g.FillEllipse(cx - 0.5f * s, y - 8.2f * s, 0.95f * s, 2.9f * s, pinkInner);
        g.PopTransform();

        // Front ear
        g.PushTransform(D2dMatrix3x2.RotateAt(earWiggle1 * MathF.PI / 180f, cx - 3.2f * s, y - 5.0f * s));
        g.FillEllipse(cx - 3.2f * s, y - 8.4f * s, 2.0f * s, 4.7f * s, furWhite);
        g.FillEllipse(cx - 3.2f * s, y - 8.2f * s, 1.0f * s, 3.1f * s, pinkInner);
        g.PopTransform();

        // 4. Round rabbit head
        g.FillEllipse(cx - 2.6f * s, y - 1.4f * s, 4.8f * s, 4.4f * s, furWhite);
        g.FillEllipse(cx - 1.6f * s, y - 0.5f * s, 3.2f * s, 2.8f * s, furShade);

        // 5. Expressive ruby eye with sparkle, soft rosy cheek & cute pink nose
        g.FillEllipse(cx - 4.5f * s, y - 1.8f * s, 1.05f * s, 1.15f * s, rubyEye);
        g.FillEllipse(cx - 4.8f * s, y - 2.15f * s, 0.38f * s, 0.38f * s, UiColor.White.WithAlpha((byte)(235 * alpha)));
        g.FillEllipse(cx - 3.0f * s, y - 0.2f * s, 1.35f * s, 0.85f * s, UiColor.FromRgb(0xFB, 0x71, 0x85).WithAlpha((byte)(108 * alpha)));
        g.FillEllipse(cx - 7.1f * s, y - 0.8f * s, 0.72f * s, 0.58f * s, pinkInner);

        // 6. Tiny golden 4-petal osmanthus blossom tucked right behind her ear!
        float fx = cx - 1.4f * s, fy = y - 4.4f * s;
        float fs = 5.4f * s;
        g.DrawPath("hol.osmanthus.flw", HolidayCatalog.BlossomPath,
            new UiRect(fx - fs * 0.5f, fy - fs * 0.5f, fs, fs),
            amberGold.WithAlpha((byte)(240 * alpha)), rotationDeg: 15f, filled: true);
        g.FillEllipse(fx, fy, 0.65f * s, 0.65f * s, paleGold);
    }

    private static void DrawCobweb(D2dTarget g, float cornerX, float cornerY, float radius, UiColor col, bool mirrorLeft)
    {
        // Cached SVG cobweb geometry (1 DrawPath instead of 24 per-frame Bezier COM allocations!)
        var box = mirrorLeft
            ? new UiRect(cornerX, cornerY, radius, radius)
            : new UiRect(cornerX - radius, cornerY, radius, radius);
        g.DrawPath(mirrorLeft ? "hol.cobweb.l" : "hol.cobweb.r",
            mirrorLeft ? HolidayCatalog.CobwebLeftPath : HolidayCatalog.CobwebRightPath,
            box, col, strokeWidth: 0.95f);
    }

    private static void DrawTinySpider(D2dTarget g, float x, float y, UiColor accent)
    {
        UiColor body = UiColor.FromRgb(0x1E, 0x1B, 0x4B).WithAlpha(230);
        for (int side = -1; side <= 1; side += 2)
        {
            g.DrawLine(x, y, x + side * 7f, y - 3.5f, body, 1.0f);
            g.DrawLine(x, y + 1f, x + side * 7.5f, y + 1f, body, 1.0f);
            g.DrawLine(x, y + 2f, x + side * 6.5f, y + 5f, body, 1.0f);
        }
        g.FillEllipse(x, y, 3.8f, 3.3f, body);
        g.FillEllipse(x, y + 3.8f, 2.3f, 2.1f, accent.WithAlpha(235));
    }

    private static void DrawTiltedPumpkinCluster(D2dTarget g, UiRect bounds, bool isMain, UiColor orangeCol, float elapsed)
    {
        UiColor deepOrange = UiColor.FromRgb(0xEA, 0x58, 0x0C);
        UiColor brightOrange = UiColor.FromRgb(0xFB, 0x92, 0x3C);

        if (isMain)
        {
            // 3 differently sized glowing pumpkins resting tilted at varied angles, each with a distinct carved expression!
            DrawJackOLantern(g, bounds.Right - 76f, bounds.Bottom - 25f, 32f, -21f, deepOrange, faceStyle: 1, elapsed, phase: 1.3f, 0.93f);
            DrawJackOLantern(g, bounds.Right - 22f, bounds.Bottom - 47f, 24f, 22f, brightOrange, faceStyle: 2, elapsed, phase: 2.7f, 0.94f);
            DrawJackOLantern(g, bounds.Right - 43f, bounds.Bottom - 25f, 40f, 8f, orangeCol, faceStyle: 0, elapsed, phase: 0.0f, 0.99f);
        }
        else
        {
            float qBottom = bounds.Bottom - 44f;
            DrawJackOLantern(g, bounds.Right - 53f, qBottom - 17f, 22f, -21f, deepOrange, faceStyle: 1, elapsed, phase: 1.3f, 0.91f);
            DrawJackOLantern(g, bounds.Right - 17f, qBottom - 33f, 18f, 22f, brightOrange, faceStyle: 2, elapsed, phase: 2.7f, 0.92f);
            DrawJackOLantern(g, bounds.Right - 31f, qBottom - 17f, 28f, 8f, orangeCol, faceStyle: 0, elapsed, phase: 0.0f, 0.98f);
        }
    }

    private static void DrawJackOLantern(D2dTarget g, float cx, float cy, float size, float rotDeg,
        UiColor orangeCol, int faceStyle, float elapsed, float phase, float alpha)
    {
        float flicker = 0.78f + 0.22f * MathF.Sin(elapsed * 7.8f + phase) * MathF.Cos(elapsed * 3.4f + phase * 0.7f);
        // Grounded contact shadow + warm candlelit radial aura
        g.FillEllipse(cx + 1f, cy + size * 0.36f, size * 0.44f, size * 0.12f, UiColor.Black.WithAlpha((byte)(64 * alpha)));
        g.FillRadialGlow(cx, cy, size * 1.45f, orangeCol.WithAlpha((byte)(86 * flicker * alpha)));

        float s = size / 24f;
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);

        g.PushTransform(D2dMatrix3x2.RotateAt(rotDeg * MathF.PI / 180f, cx, cy));

        // 1. Curved pumpkin stalk + delicate curly vine (cached SVG geometries, 0 per-frame COM alloc!)
        UiColor stemCol = UiColor.FromRgb(0x4D, 0x7C, 0x0F).WithAlpha((byte)(236 * alpha));
        g.DrawPath("hol.pumpkin.stem", HolidayCatalog.PumpkinStemPath, box, stemCol, strokeWidth: MathF.Max(1.6f, 2.1f * s));
        g.DrawPath("hol.pumpkin.vine", HolidayCatalog.PumpkinVinePath, box,
            UiColor.FromRgb(0x65, 0xA3, 0x0D).WithAlpha((byte)(185 * alpha)), strokeWidth: MathF.Max(0.85f, 0.9f * s));

        // 2. Plump 3-lobe ribbed pumpkin body with warm depth shading & top-left highlight
        UiColor outerLobe = UiColor.Blend(orangeCol, UiColor.FromRgb(0x9A, 0x34, 0x12), 0.30).WithAlpha((byte)(236 * alpha));
        UiColor midLobe = orangeCol.WithAlpha((byte)(242 * alpha));
        g.FillEllipse(cx - 4.4f * s, cy + 1.4f * s, 5.1f * s, 6.4f * s, outerLobe);
        g.FillEllipse(cx + 4.4f * s, cy + 1.4f * s, 5.1f * s, 6.4f * s, outerLobe);
        g.FillEllipse(cx, cy + 1.5f * s, 5.8f * s, 7.0f * s, midLobe);
        // Subtle rib crease shading + glossy sheen
        g.DrawEllipse(cx, cy + 1.5f * s, 5.6f * s, 6.9f * s, UiColor.FromRgb(0x9A, 0x34, 0x12).WithAlpha((byte)(96 * alpha)), MathF.Max(0.75f, 0.85f * s));
        g.FillEllipse(cx - 2.6f * s, cy - 2.4f * s, 1.8f * s, 1.3f * s, UiColor.FromRgb(0xFE, 0xD7, 0xAA).WithAlpha((byte)(118 * alpha)));

        // 3. Candlelit carved expression (3 unique faces: classic toothy grin / cheeky wink / surprised O-face!)
        UiColor glow = UiColor.FromRgb(0xFE, 0xF0, 0x8A).WithAlpha((byte)(246 * flicker * alpha));
        UiColor glowCore = UiColor.White.WithAlpha((byte)(165 * flicker * alpha));

        if (faceStyle == 0)
        {
            // Classic mischievous triangular eyes + nose + toothy zigzag grin
            g.DrawPath("hol.pumpkin.trieyes", HolidayCatalog.PumpkinTriEyesPath, box, glow, filled: true);
            g.DrawPath("hol.pumpkin.zigzag", HolidayCatalog.PumpkinZigzagMouthPath, box, glow, strokeWidth: MathF.Max(1.45f, 1.65f * s));
        }
        else if (faceStyle == 1)
        {
            // Cheeky winking face (wide glowing left eye + happy squinting right wink + playful smirk)
            g.FillEllipse(cx - 3.3f * s, cy - 0.5f * s, 1.65f * s, 1.85f * s, glow);
            g.FillEllipse(cx - 3.5f * s, cy - 0.8f * s, 0.55f * s, 0.55f * s, glowCore);
            g.DrawCubicBezier(cx + 1.6f * s, cy - 0.2f * s, cx + 2.6f * s, cy - 2.1f * s,
                cx + 4.0f * s, cy - 2.1f * s, cx + 5.0f * s, cy - 0.2f * s, glow, MathF.Max(1.35f, 1.45f * s));
            g.DrawCubicBezier(cx - 3.8f * s, cy + 3.4f * s, cx - 1.2f * s, cy + 5.6f * s,
                cx + 2.4f * s, cy + 5.2f * s, cx + 4.4f * s, cy + 2.6f * s, glow, MathF.Max(1.45f, 1.55f * s));
        }
        else
        {
            // Cute surprised 'O' face (two wide amazed round eyes + round glowing 'O' mouth)
            g.FillEllipse(cx - 3.1f * s, cy - 0.6f * s, 1.65f * s, 1.85f * s, glow);
            g.FillEllipse(cx + 3.1f * s, cy - 0.6f * s, 1.65f * s, 1.85f * s, glow);
            g.FillEllipse(cx - 3.4f * s, cy - 1.0f * s, 0.52f * s, 0.52f * s, glowCore);
            g.FillEllipse(cx + 2.8f * s, cy - 1.0f * s, 0.52f * s, 0.52f * s, glowCore);
            g.FillEllipse(cx, cy + 3.8f * s, 1.95f * s, 2.35f * s, glow);
            g.FillEllipse(cx, cy + 3.8f * s, 0.78f * s, 0.95f * s, UiColor.FromRgb(0xF5, 0x9E, 0x0B).WithAlpha((byte)(215 * flicker * alpha)));
        }

        g.PopTransform();
    }

    private static void DrawHeadphoneGhost(D2dTarget g, float cx, float cy, float size, UiColor orangeCol, UiColor purpleCol,
        float tiltDeg, bool dragging, bool hovering, float vx, float alpha)
    {
        g.FillRadialGlow(cx, cy, size * (dragging ? 1.65f : 1.35f), purpleCol.WithAlpha((byte)((dragging ? 128 : 96) * alpha)));
        if (!dragging)
            g.FillEllipse(cx, cy + size * 0.44f, size * 0.28f, size * 0.08f, UiColor.FromRgb(0x1E, 0x1B, 0x4B).WithAlpha((byte)(68 * alpha)));

        float s = size / 24f;
        var box = new UiRect(cx - size * 0.5f, cy - size * 0.5f, size, size);

        bool rotated = MathF.Abs(tiltDeg) > 0.25f;
        if (rotated) g.PushTransform(D2dMatrix3x2.RotateAt(tiltDeg * MathF.PI / 180f, cx, cy));

        g.DrawPath("hol.ghost.body", HolidayCatalog.GhostBodyPath, box, UiColor.FromRgb(0xF8, 0xFA, 0xFC).WithAlpha((byte)(228 * alpha)), filled: true);
        g.DrawPath("hol.ghost.band", HolidayCatalog.GhostHeadbandPath, box, orangeCol.WithAlpha((byte)(245 * alpha)), strokeWidth: MathF.Max(2.2f, 2.5f * s));

        var leftCup = new UiRect(cx - 10.6f * s, cy - 1.2f * s, 4.1f * s, 6.2f * s);
        var rightCup = new UiRect(cx + 6.5f * s, cy - 1.2f * s, 4.1f * s, 6.2f * s);
        UiColor cupCol = orangeCol.WithAlpha((byte)(246 * alpha));
        UiColor cushionCol = UiColor.FromRgb(0x1E, 0x1B, 0x4B).WithAlpha((byte)(170 * alpha));
        UiColor sheenCol = UiColor.FromRgb(0xFE, 0xD7, 0xAA).WithAlpha((byte)(210 * alpha));
        g.FillRoundedRect(leftCup, 1.8f * s, cupCol);
        g.FillRoundedRect(rightCup, 1.8f * s, cupCol);
        g.FillRoundedRect(new UiRect(leftCup.Right - 1.1f * s, leftCup.Y + 0.8f * s, 1.1f * s, leftCup.Height - 1.6f * s), 0.5f * s, cushionCol);
        g.FillRoundedRect(new UiRect(rightCup.X, rightCup.Y + 0.8f * s, 1.1f * s, rightCup.Height - 1.6f * s), 0.5f * s, cushionCol);
        g.FillRoundedRect(new UiRect(leftCup.X + 0.7f * s, leftCup.Y + 1.2f * s, 0.9f * s, 2.2f * s), 0.45f * s, sheenCol);
        g.FillRoundedRect(new UiRect(rightCup.Right - 1.6f * s, rightCup.Y + 1.2f * s, 0.9f * s, 2.2f * s), 0.45f * s, sheenCol);

        UiColor cheekCol = UiColor.FromRgb(0xFB, 0x71, 0x85).WithAlpha((byte)((dragging || hovering ? 128 : 78) * alpha));
        g.FillEllipse(cx - 4.2f * s, cy + 1.4f * s, 1.5f * s, 0.95f * s, cheekCol);
        g.FillEllipse(cx + 4.2f * s, cy + 1.4f * s, 1.5f * s, 0.95f * s, cheekCol);

        UiColor eyeInk = UiColor.FromRgb(0x1E, 0x1B, 0x4B).WithAlpha((byte)(238 * alpha));
        if (dragging)
        {
            g.DrawCubicBezier(cx - 4.4f * s, cy - 0.1f * s, cx - 3.6f * s, cy - 2.2f * s, cx - 2.2f * s, cy - 2.2f * s, cx - 1.4f * s, cy - 0.1f * s, eyeInk, MathF.Max(1.5f, 1.45f * s));
            g.DrawCubicBezier(cx + 1.4f * s, cy - 0.1f * s, cx + 2.2f * s, cy - 2.2f * s, cx + 3.6f * s, cy - 2.2f * s, cx + 4.4f * s, cy - 0.1f * s, eyeInk, MathF.Max(1.5f, 1.45f * s));
        }
        else
        {
            float lookX = Math.Clamp(vx * 0.006f, -1.0f, 1.0f) * s;
            float eY = cy - 0.6f * s;
            g.FillEllipse(cx - 2.9f * s + lookX, eY, 1.45f * s, 1.75f * s, eyeInk);
            g.FillEllipse(cx + 2.9f * s + lookX, eY, 1.45f * s, 1.75f * s, eyeInk);
            g.FillEllipse(cx - 3.3f * s + lookX, eY - 0.55f * s, 0.48f * s, 0.48f * s, UiColor.White.WithAlpha((byte)(220 * alpha)));
            g.FillEllipse(cx + 2.5f * s + lookX, eY - 0.55f * s, 0.48f * s, 0.48f * s, UiColor.White.WithAlpha((byte)(220 * alpha)));
        }

        if (rotated) g.PopTransform();
    }

    private static void DrawOrnament(D2dTarget g, float attachX, float attachY, float drop, float r,
        UiColor ballCol, UiColor sheenCol, float sway, float alpha)
    {
        float bx = attachX + sway;
        float by = attachY + drop;
        g.DrawLine(attachX, attachY, bx, by - r - 1.5f, UiColor.FromRgb(0xFB, 0xBF, 0x24).WithAlpha((byte)(195 * alpha)), 1.15f);
        g.FillRadialGlow(bx, by, r * 2.6f, ballCol.WithAlpha((byte)(108 * alpha)));
        g.FillRoundedRect(new UiRect(bx - r * 0.32f, by - r - 2.0f, r * 0.64f, 2.8f), 1.0f, UiColor.FromRgb(0xFB, 0xBF, 0x24).WithAlpha((byte)(225 * alpha)));
        g.FillEllipse(bx, by, r, r, ballCol.WithAlpha((byte)(232 * alpha)));
        g.FillRadialGlow(bx - r * 0.28f, by - r * 0.28f, r * 0.62f, sheenCol.WithAlpha((byte)(175 * alpha)));
        g.FillEllipse(bx - r * 0.34f, by - r * 0.34f, r * 0.22f, r * 0.16f, sheenCol.WithAlpha((byte)(225 * alpha)));
    }

    private uint NextUint()
    {
        uint x = _rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rng = x;
        return x;
    }

    private float NextRange(float min, float max) =>
        min + (max - min) * ((NextUint() & 0x00FFFFFFu) / 16777215f);
}

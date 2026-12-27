using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Ui;

internal enum UiTextAlign { Leading = 0, Trailing = 1, Center = 2 }
internal enum UiVertAlign { Top = 0, Bottom = 1, Center = 2 }
internal enum UiWrapMode { NoWrap = 1, Wrap = 0 }

internal readonly record struct UiTextSize(float Width, float Height, int LineCount);

internal sealed unsafe class D2dSharedContext : IDisposable
{
    private static D2dSharedContext? _instance;
    public static D2dSharedContext Instance => _instance ??= new();

    internal static void ReleaseShared()
    {
        _instance?.Dispose();
        _instance = null;
    }

    private static readonly Guid IidFactory = new("06152247-6f50-465a-9245-118bfd3b6007");
    private static readonly Guid IidWriteFactory = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");

    private nint _d2d;
    private nint _write;
    private uint? _dcTargetType;
    private nint _roundStroke;
    private nint _flatStroke;
    private nint _dashedStroke;
    private readonly Dictionary<UiIcon, nint> _iconGeometries = new();
    private Dictionary<string, nint>? _customGeometries;
    internal static int CustomResourceGeneration { get; private set; }
    private readonly Dictionary<TextFormatKey, nint> _formats = new();
    private readonly Dictionary<nint, nint> _trimSigns = new();
    private readonly Queue<TextFormatKey> _formatOrder = new();
    private const int MaxFormats = 64;
    private readonly Dictionary<MeasureKey, UiTextSize> _measurements = new();
    private readonly Queue<MeasureKey> _measureOrder = new();
    private readonly record struct MeasureKey(string Text, string Family, string Language, float Size,
        int Weight, float Width, float Height, bool Wrap, bool Italic);

    private D2dSharedContext() { }

    public nint D2dFactory { get { EnsureInit(); return _d2d; } }
    public nint WriteFactory { get { EnsureInit(); return _write; } }
    public nint RoundStrokeStyle { get { EnsureInit(); return _roundStroke; } }
    public nint FlatStrokeStyle { get { EnsureInit(); return _flatStroke; } }
    public nint DashedStrokeStyle { get { EnsureInit(); return _dashedStroke; } }

    internal nint CreateDcRenderTarget(bool preferSoftware)
    {
        // Using two backends on one factory incurs a second device startup and
        // retains both sets of resources. Choose once until ReleaseShared.
        const uint defaultType = 0, softwareType = 1; // D2D1_RENDER_TARGET_TYPE
        nint factory = D2dFactory;
        var props = new D2dRenderTargetProps
        {
            Type = _dcTargetType ?? (preferSoftware ? softwareType : defaultType),
            Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
            Alpha = 1,   // D2D1_ALPHA_MODE_PREMULTIPLIED
            DpiX = 96f,
            DpiY = 96f,
            Usage = 0,
            MinLevel = 0,
        };
        nint target = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, D2dRenderTargetProps*, nint*, int>)Slot(factory, 16);
        int hr = create(factory, &props, &target);
        if (hr < 0 && props.Type == softwareType)
        {
            props.Type = defaultType;
            hr = create(factory, &props, &target);
        }
        Check(hr, "CreateDCRenderTarget");
        _dcTargetType = props.Type;
        return target;
    }

    public void EnsureInit()
    {
        if (_d2d != 0) return;
        Guid fId = IidFactory;
        Check(D2D1CreateFactory(0, ref fId, 0, out _d2d), "D2D1CreateFactory");
        Guid wId = IidWriteFactory;
        Check(DWriteCreateFactory(0, ref wId, out _write), "DWriteCreateFactory");

        var roundProps = new D2dStrokeStyleProps
        {
            StartCap = 2, // Round
            EndCap = 2,
            DashCap = 2,
            LineJoin = 2, // Round
            MiterLimit = 10f,
            DashStyle = 0, // Solid
            DashOffset = 0f,
        };
        nint rs = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, D2dStrokeStyleProps*, float*, uint, nint*, int>)Slot(_d2d, 11))(_d2d, &roundProps, null, 0, &rs), "CreateStrokeStyle(round)");
        _roundStroke = rs;

        var flatProps = new D2dStrokeStyleProps
        {
            StartCap = 0,
            EndCap = 0,
            DashCap = 0,
            LineJoin = 0,
            MiterLimit = 10f,
            DashStyle = 0,
            DashOffset = 0f,
        };
        nint fs = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, D2dStrokeStyleProps*, float*, uint, nint*, int>)Slot(_d2d, 11))(_d2d, &flatProps, null, 0, &fs), "CreateStrokeStyle(flat)");
        _flatStroke = fs;

        var dashProps = new D2dStrokeStyleProps
        {
            StartCap = 2, // Round
            EndCap = 2,
            DashCap = 2,
            LineJoin = 2,
            MiterLimit = 10f,
            DashStyle = 5, // Custom
            DashOffset = 0f,
        };
        float* dashes = stackalloc float[2] { 3.2f, 2.4f };
        nint ds = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, D2dStrokeStyleProps*, float*, uint, nint*, int>)Slot(_d2d, 11))(_d2d, &dashProps, dashes, 2, &ds), "CreateStrokeStyle(dashed)");
        _dashedStroke = ds;
    }

    public nint GetTextFormat(
        string fontFamily,
        float fontSize,
        int fontWeight,
        UiTextAlign hAlign,
        UiVertAlign vAlign,
        bool wrap,
        bool ellipsis,
        bool italic = false)
    {
        EnsureInit();
        float roundedSize = MathF.Round(fontSize * 4f) * 0.25f;
        string language = L10n.CurrentLanguage;
        // External translation identifiers can be arbitrary file names.
        string locale = language is "zh-CN" or "zh-TW" or "en-US" or "ja-JP" or "ko-KR" or
            "de-DE" or "fr-FR" or "es-ES" or "ru-RU" ? language : "zh-CN";
        if (fontFamily == UiMetrics.FontFamily && Product.PluginSkin.Current?.Font is { } family) fontFamily = family;
        else if (fontFamily == UiMetrics.MonoFontFamily && Product.PluginSkin.Current?.MonoFont is { } mono) fontFamily = mono;
        var key = new TextFormatKey(fontFamily, locale, roundedSize, fontWeight, hAlign, vAlign, wrap, ellipsis, italic);
        if (_formats.TryGetValue(key, out nint fmt)) return fmt;

        if (_formats.Count >= MaxFormats && _formatOrder.Count > 0)
        {
            var old = _formatOrder.Dequeue();
            if (_formats.Remove(old, out nint oldFmt))
            {
                if (_trimSigns.Remove(oldFmt, out nint oldSign)) Release(ref oldSign);
                Release(ref oldFmt);
            }
        }

        fixed (char* pFam = fontFamily)
        fixed (char* pLoc = locale)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, char*, nint, uint, uint, uint, float, char*, nint*, int>)Slot(_write, 15))
                (_write, pFam, 0, (uint)fontWeight, italic ? 2u : 0u, 5 /*NORMAL*/, roundedSize, pLoc, &fmt), "CreateTextFormat");
        }

        ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(fmt, 3))(fmt, (uint)hAlign);
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(fmt, 4))(fmt, (uint)vAlign);
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(fmt, 5))(fmt, wrap ? 0u : 1u);

        if (ellipsis)
        {
            nint sign = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Slot(_write, 20))(_write, fmt, &sign) == 0 && sign != 0)
            {
                var trim = new DWriteTrimming { Granularity = 1 /*CHARACTER*/, Delimiter = 0, DelimiterCount = 0 };
                ((delegate* unmanaged[Stdcall]<nint, DWriteTrimming*, nint, int>)Slot(fmt, 9))(fmt, &trim, sign);
                _trimSigns[fmt] = sign;
            }
        }

        _formats[key] = fmt;
        _formatOrder.Enqueue(key);
        return fmt;
    }

    public UiTextSize MeasureText(
        string text,
        string fontFamily,
        float fontSize,
        int fontWeight,
        float maxWidth,
        float maxHeight,
        bool wrap,
        bool italic = false)
    {
        if (string.IsNullOrEmpty(text)) return new UiTextSize(0f, fontSize * 1.3f, 1);
        if (fontFamily == UiMetrics.FontFamily && Product.PluginSkin.Current?.Font is { } family) fontFamily = family;
        else if (fontFamily == UiMetrics.MonoFontFamily && Product.PluginSkin.Current?.MonoFont is { } mono) fontFamily = mono;
        var key = new MeasureKey(text, fontFamily, L10n.CurrentLanguage, fontSize, fontWeight, maxWidth, maxHeight, wrap, italic);
        bool cache = text.Length <= 160;
        if (cache && _measurements.TryGetValue(key, out var measured)) return measured;
        nint fmt = GetTextFormat(fontFamily, fontSize, fontWeight, UiTextAlign.Leading, UiVertAlign.Top, wrap, false, italic);
        nint layout = CreateTextLayout(text, fmt, maxWidth, maxHeight);
        if (layout == 0) return new UiTextSize(0f, fontSize * 1.3f, 1);
        try
        {
            DWriteTextMetrics metrics = default;
            if (((delegate* unmanaged[Stdcall]<nint, DWriteTextMetrics*, int>)Slot(layout, 60))(layout, &metrics) == 0)
            {
                var size = new UiTextSize(metrics.WidthIncludingTrailingWhitespace, metrics.Height, (int)Math.Max(1u, metrics.LineCount));
                if (cache)
                {
                    if (_measureOrder.Count == 128) _measurements.Remove(_measureOrder.Dequeue());
                    _measurements.Add(key, size);
                    _measureOrder.Enqueue(key);
                }
                return size;
            }
            return new UiTextSize(0f, fontSize * 1.3f, 1);
        }
        finally
        {
            Release(ref layout);
        }
    }

    internal nint CreateTextLayout(string text, nint format, float width, float height)
    {
        nint layout = 0;
        fixed (char* pText = text)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, float, float, nint*, int>)Slot(_write, 18))
                (_write, pText, (uint)text.Length, format, MathF.Max(1f, width), MathF.Max(1f, height), &layout);
            return hr < 0 ? 0 : layout;
        }
    }

    public nint GetIconGeometry(UiIcon icon)
    {
        EnsureInit();
        if (_iconGeometries.TryGetValue(icon, out nint geom)) return geom;
        string data = UiIcons.GetPathData(icon);
        if (string.IsNullOrEmpty(data)) return 0;

        nint path = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(_d2d, 10))(_d2d, &path), "CreatePathGeometry");
        nint sink = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(path, 17))(path, &sink), "PathGeometry.Open");
        try
        {
            BuildPathGeometry(sink, data);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(sink, 9))(sink), "GeometrySink.Close");
        }
        finally
        {
            Release(ref sink);
        }

        _iconGeometries[icon] = path;
        return path;
    }

    public nint GetCustomPathGeometry(string key, string pathData)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(pathData)) return 0;
        EnsureInit();
        _customGeometries ??= new Dictionary<string, nint>(StringComparer.Ordinal);
        if (_customGeometries.TryGetValue(key, out nint geom)) return geom;

        return _customGeometries[key] = CreatePath(pathData);
    }

    internal nint CreatePath(string pathData)
    {
        EnsureInit();
        nint path = 0, sink = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(_d2d, 10))(_d2d, &path), "CreatePathGeometry");
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(path, 17))(path, &sink), "PathGeometry.Open");
            BuildPathGeometry(sink, pathData);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(sink, 9))(sink), "GeometrySink.Close");
        }
        catch { Release(ref path); throw; }
        finally { Release(ref sink); }
        return path;
    }

    internal static void ReleaseCustomPathGeometriesIfLoaded(string? keyPrefix = null)
    {
        if (_instance?._customGeometries is not { Count: > 0 } map) return;

        if (string.IsNullOrEmpty(keyPrefix))
        {
            foreach (nint g in map.Values)
            {
                nint tmp = g;
                Release(ref tmp);
            }
            map.Clear();
            _instance._customGeometries = null;
            return;
        }

        List<string>? removeKeys = null;
        foreach (var pair in map)
        {
            if (pair.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
            {
                nint tmp = pair.Value;
                Release(ref tmp);
                (removeKeys ??= new List<string>()).Add(pair.Key);
            }
        }
        if (removeKeys != null)
        {
            for (int i = 0; i < removeKeys.Count; i++)
                map.Remove(removeKeys[i]);
        }
        if (map.Count == 0) _instance._customGeometries = null;
        CustomResourceGeneration++;
    }

    public nint CreateCubicBezierGeometry(
        float x0, float y0, float cx1, float cy1, float cx2, float cy2, float x1, float y1,
        ReadOnlySpan<UiPoint> route = default,
        ReadOnlySpan<UiCubicSegment> curves = default,
        float cornerRadius = 16f)
    {
        EnsureInit();
        nint path = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(_d2d, 10))(_d2d, &path), "CreatePathGeometry");
        nint sink = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(path, 17))(path, &sink), "PathGeometry.Open");
            if (!curves.IsEmpty)
            {
                ((delegate* unmanaged[Stdcall]<nint, D2dPoint, uint, void>)Slot(sink, 5))(sink, new D2dPoint(curves[0].X0, curves[0].Y0), 1 /*HOLLOW*/);
                for (int i = 0; i < curves.Length; i++)
                {
                    var c = curves[i];
                    var seg = new D2dCubicBezier
                    {
                        Point1 = new D2dPoint(c.Cx1, c.Cy1),
                        Point2 = new D2dPoint(c.Cx2, c.Cy2),
                        Point3 = new D2dPoint(c.X1, c.Y1),
                    };
                    ((delegate* unmanaged[Stdcall]<nint, D2dCubicBezier*, void>)Slot(sink, 11))(sink, &seg);
                }
            }
            else if (route.IsEmpty)
            {
                ((delegate* unmanaged[Stdcall]<nint, D2dPoint, uint, void>)Slot(sink, 5))(sink, new D2dPoint(x0, y0), 1 /*HOLLOW*/);
                var seg = new D2dCubicBezier
                {
                    Point1 = new D2dPoint(cx1, cy1),
                    Point2 = new D2dPoint(cx2, cy2),
                    Point3 = new D2dPoint(x1, y1),
                };
                ((delegate* unmanaged[Stdcall]<nint, D2dCubicBezier*, void>)Slot(sink, 11))(sink, &seg);
            }
            else
            {
                // Round orthogonal bends with adaptive circular-arc cubics in one continuous path so dash phase stays unbroken.
                const float kappa = 0.56f;
                float maxR = MathF.Max(2f, cornerRadius);
                ((delegate* unmanaged[Stdcall]<nint, D2dPoint, uint, void>)Slot(sink, 5))(sink, new D2dPoint(route[0].X, route[0].Y), 1 /*HOLLOW*/);
                for (int i = 1; i < route.Length - 1; i++)
                {
                    var prev = route[i - 1];
                    var corner = route[i];
                    var next = route[i + 1];
                    float dpx = prev.X - corner.X, dpy = prev.Y - corner.Y;
                    float dnx = next.X - corner.X, dny = next.Y - corner.Y;
                    float lenPrev = MathF.Sqrt(dpx * dpx + dpy * dpy);
                    float lenNext = MathF.Sqrt(dnx * dnx + dny * dny);
                    float r = MathF.Min(maxR, MathF.Min(lenPrev, lenNext) * 0.46f);
                    if (r < 0.75f || lenPrev < 0.001f || lenNext < 0.001f)
                    {
                        ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)Slot(sink, 10))(sink, new D2dPoint(corner.X, corner.Y));
                        continue;
                    }
                    float inX = corner.X + dpx * (r / lenPrev);
                    float inY = corner.Y + dpy * (r / lenPrev);
                    float outX = corner.X + dnx * (r / lenNext);
                    float outY = corner.Y + dny * (r / lenNext);
                    ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)Slot(sink, 10))(sink, new D2dPoint(inX, inY));
                    var seg = new D2dCubicBezier
                    {
                        Point1 = new D2dPoint(inX + (corner.X - inX) * kappa, inY + (corner.Y - inY) * kappa),
                        Point2 = new D2dPoint(outX + (corner.X - outX) * kappa, outY + (corner.Y - outY) * kappa),
                        Point3 = new D2dPoint(outX, outY),
                    };
                    ((delegate* unmanaged[Stdcall]<nint, D2dCubicBezier*, void>)Slot(sink, 11))(sink, &seg);
                }
                var last = route[^1];
                ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)Slot(sink, 10))(sink, new D2dPoint(last.X, last.Y));
            }
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(sink, 8))(sink, 0 /*OPEN*/);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(sink, 9))(sink), "GeometrySink.Close");
            return path;
        }
        catch
        {
            Release(ref path);
            throw;
        }
        finally
        {
            Release(ref sink);
        }
    }

    public static void ReleaseGeometry(ref nint geom) => Release(ref geom);

    private static void BuildPathGeometry(nint sink, string data)
    {
        var p = new SvgPathParser(data);
        D2dPoint cur = default;
        D2dPoint figStart = default;
        bool inFigure = false;
        char lastCmd = '\0';
        D2dPoint lastQuadCtrl = default;

        D2dPoint* points = stackalloc D2dPoint[3];
        while (p.TryReadCommand(out char cmd))
        {
            bool rel = char.IsLower(cmd);
            char u = char.ToUpperInvariant(cmd);
            if (u == 'Z')
            {
                if (inFigure)
                {
                    ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(sink, 8))(sink, 1 /*CLOSED*/);
                    inFigure = false;
                    cur = figStart;
                }
                lastCmd = u;
                continue;
            }

            if (u == 'M')
            {
                float x = p.ReadFloat();
                float y = p.ReadFloat();
                if (rel && inFigure) { x += cur.X; y += cur.Y; }
                else if (rel) { x += cur.X; y += cur.Y; }
                if (inFigure)
                    ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(sink, 8))(sink, 0 /*OPEN*/);
                cur = new D2dPoint(x, y);
                figStart = cur;
                ((delegate* unmanaged[Stdcall]<nint, D2dPoint, uint, void>)Slot(sink, 5))(sink, cur, 0 /*FILLED*/);
                inFigure = true;
                lastCmd = u;
                while (p.HasMoreNumbers())
                {
                    float lx = p.ReadFloat(), ly = p.ReadFloat();
                    if (rel) { lx += cur.X; ly += cur.Y; }
                    cur = new D2dPoint(lx, ly);
                    ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)Slot(sink, 10))(sink, cur);
                }
                continue;
            }

            do
            {
                switch (u)
                {
                    case 'L':
                    {
                        float x = p.ReadFloat(), y = p.ReadFloat();
                        if (rel) { x += cur.X; y += cur.Y; }
                        cur = new D2dPoint(x, y);
                        ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)Slot(sink, 10))(sink, cur);
                        break;
                    }
                    case 'H':
                    {
                        float x = p.ReadFloat();
                        if (rel) x += cur.X;
                        cur = new D2dPoint(x, cur.Y);
                        ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)Slot(sink, 10))(sink, cur);
                        break;
                    }
                    case 'V':
                    {
                        float y = p.ReadFloat();
                        if (rel) y += cur.Y;
                        cur = new D2dPoint(cur.X, y);
                        ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)Slot(sink, 10))(sink, cur);
                        break;
                    }
                    case 'C':
                    {
                        var c1 = new D2dPoint(p.ReadFloat(), p.ReadFloat());
                        var c2 = new D2dPoint(p.ReadFloat(), p.ReadFloat());
                        var end = new D2dPoint(p.ReadFloat(), p.ReadFloat());
                        if (rel)
                        {
                            c1 = new(c1.X + cur.X, c1.Y + cur.Y);
                            c2 = new(c2.X + cur.X, c2.Y + cur.Y);
                            end = new(end.X + cur.X, end.Y + cur.Y);
                        }
                        points[0] = c1; points[1] = c2; points[2] = end;
                        ((delegate* unmanaged[Stdcall]<nint, D2dPoint*, void>)Slot(sink, 11))(sink, points);
                        cur = end;
                        break;
                    }
                    case 'Q':
                    {
                        float cx = p.ReadFloat(), cy = p.ReadFloat();
                        float x = p.ReadFloat(), y = p.ReadFloat();
                        if (rel) { cx += cur.X; cy += cur.Y; x += cur.X; y += cur.Y; }
                        lastQuadCtrl = new D2dPoint(cx, cy);
                        cur = new D2dPoint(x, y);
                        var seg = new D2dQuadBezier { Point1 = lastQuadCtrl, Point2 = cur };
                        ((delegate* unmanaged[Stdcall]<nint, D2dQuadBezier*, void>)Slot(sink, 12))(sink, &seg);
                        break;
                    }
                    case 'T':
                    {
                        D2dPoint ctrl = (lastCmd == 'Q' || lastCmd == 'T')
                            ? new D2dPoint(2f * cur.X - lastQuadCtrl.X, 2f * cur.Y - lastQuadCtrl.Y)
                            : cur;
                        float x = p.ReadFloat(), y = p.ReadFloat();
                        if (rel) { x += cur.X; y += cur.Y; }
                        lastQuadCtrl = ctrl;
                        cur = new D2dPoint(x, y);
                        var seg = new D2dQuadBezier { Point1 = ctrl, Point2 = cur };
                        ((delegate* unmanaged[Stdcall]<nint, D2dQuadBezier*, void>)Slot(sink, 12))(sink, &seg);
                        break;
                    }
                    case 'A':
                    {
                        float rx = MathF.Abs(p.ReadFloat());
                        float ry = MathF.Abs(p.ReadFloat());
                        float angle = p.ReadFloat();
                        bool large = p.ReadFlag();
                        bool sweep = p.ReadFlag();
                        float x = p.ReadFloat(), y = p.ReadFloat();
                        if (rel) { x += cur.X; y += cur.Y; }
                        cur = new D2dPoint(x, y);
                        var arc = new D2dArcSegment
                        {
                            Point = cur,
                            Size = new D2dSizeF(rx, ry),
                            RotationAngle = angle,
                            SweepDirection = sweep ? 1u : 0u,
                            ArcSize = large ? 1u : 0u,
                        };
                        ((delegate* unmanaged[Stdcall]<nint, D2dArcSegment*, void>)Slot(sink, 14))(sink, &arc);
                        break;
                    }
                }
                lastCmd = u;
            } while (p.HasMoreNumbers());
        }

        if (inFigure)
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(sink, 8))(sink, 0 /*OPEN*/);
    }

    public void Dispose()
    {
        _measurements.Clear();
        _measureOrder.Clear();
        foreach (nint g in _iconGeometries.Values) { nint tmp = g; Release(ref tmp); }
        _iconGeometries.Clear();
        if (_customGeometries != null)
        {
            foreach (nint g in _customGeometries.Values) { nint tmp = g; Release(ref tmp); }
            _customGeometries.Clear();
            _customGeometries = null;
        }
        foreach (nint s in _trimSigns.Values) { nint tmp = s; Release(ref tmp); }
        _trimSigns.Clear();
        foreach (nint f in _formats.Values) { nint tmp = f; Release(ref tmp); }
        _formats.Clear();
        _formatOrder.Clear();
        Release(ref _roundStroke);
        Release(ref _flatStroke);
        Release(ref _dashedStroke);
        Release(ref _write);
        Release(ref _d2d);
    }

    internal static void* Slot(nint com, int index) => (*((void***)com))[index];

    internal static void Release(ref nint com)
    {
        nint p = com;
        com = 0;
        if (p != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(p, 2))(p);
    }

    internal static void Check(int hr, string api)
    {
        if (hr < 0) throw new COMException($"{api} failed: 0x{hr:X8}", hr);
    }

    [StructLayout(LayoutKind.Sequential)] private struct D2dRenderTargetProps { public uint Type, Format, Alpha; public float DpiX, DpiY; public uint Usage, MinLevel; }
    [DllImport("d2d1.dll")] private static extern int D2D1CreateFactory(int type, ref Guid iid, nint options, out nint factory);
    [DllImport("dwrite.dll")] private static extern int DWriteCreateFactory(int type, ref Guid iid, out nint factory);

    private readonly record struct TextFormatKey(string Family, string Locale, float Size, int Weight, UiTextAlign H, UiVertAlign V, bool Wrap, bool Ellipsis, bool Italic);

    private ref struct SvgPathParser
    {
        private readonly string _s;
        private int _i;
        private char _currentCmd;

        public SvgPathParser(string s) { _s = s; _i = 0; _currentCmd = '\0'; }

        private void SkipWsAndCommas()
        {
            while (_i < _s.Length && (char.IsWhiteSpace(_s[_i]) || _s[_i] == ',')) _i++;
        }

        public bool TryReadCommand(out char cmd)
        {
            SkipWsAndCommas();
            if (_i >= _s.Length) { cmd = '\0'; return false; }
            char c = _s[_i];
            if (char.IsLetter(c))
            {
                _currentCmd = c;
                _i++;
                cmd = c;
                return true;
            }
            cmd = _currentCmd == 'M' ? 'L' : (_currentCmd == 'm' ? 'l' : _currentCmd);
            return cmd != '\0';
        }

        public bool HasMoreNumbers()
        {
            SkipWsAndCommas();
            if (_i >= _s.Length) return false;
            char c = _s[_i];
            return char.IsDigit(c) || c == '-' || c == '+' || c == '.';
        }

        public float ReadFloat()
        {
            SkipWsAndCommas();
            int start = _i;
            if (_i < _s.Length && (_s[_i] == '-' || _s[_i] == '+')) _i++;
            bool seenDot = false;
            while (_i < _s.Length)
            {
                char c = _s[_i];
                if (char.IsDigit(c)) _i++;
                else if (c == '.' && !seenDot) { seenDot = true; _i++; }
                else if ((c == 'e' || c == 'E') && _i > start)
                {
                    _i++;
                    if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                }
                else break;
            }
            if (_i == start) return 0f;
            return float.TryParse(_s.AsSpan(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
        }

        public bool ReadFlag()
        {
            SkipWsAndCommas();
            if (_i < _s.Length && (_s[_i] == '0' || _s[_i] == '1'))
                return _s[_i++] == '1';
            return ReadFloat() != 0f;
        }
    }
}

internal sealed unsafe class D2dTarget : IDisposable
{
    internal InlineEditHost? Editor { get; set; }
    private const int RecreateTarget = unchecked((int)0x8899000C);
    private const int MaxCachedBitmaps = 96;
    private const int RadialGlowTexSize = 32;
    private const int MaxRadialGlowBitmaps = 24;
    private static byte[]? s_radialGlowAlphaLut;

    private readonly D2dSharedContext _shared;
    private readonly bool _preferSoftware;
    private nint _target;
    private nint _brush;
    private nint _textEffectBrush;
    private Dictionary<uint, nint>? _radialGlowBitmaps;
    private Dictionary<(uint StartRgba, uint EndRgba), nint>? _linearGradBrushes;
    private int _gradBrushGen;
    private nint _noiseBitmap;
    private nint _noiseBrush;
    private bool _noiseBrushDark;
    private static byte[]? s_darkNoisePixels;
    private static byte[]? s_lightNoisePixels;
    private nint _layer;
    private nint _roundMask;
    private (UiRect Bounds, float Radius) _roundMaskShape;
    private readonly Dictionary<object, BitmapEntry> _bitmaps = new();
    private Dictionary<WicBackgroundImage, (nint Bitmap, UiRect Source)>? _backgrounds;
    private UiColor _secondaryInk, _backdropSecondaryInk;
    internal bool HasCustomBackdrop { get; private set; }

    internal void SetCustomBackdrop(bool active, UiThemePalette theme)
    {
        HasCustomBackdrop = active;
        if (!active) return;
        _secondaryInk = theme.TextSecondary;
        _backdropSecondaryInk = theme.BackdropSecondaryText;
    }
    private readonly Queue<object> _bitmapOrder = new();
    private readonly Stack<D2dMatrix3x2> _transformStack = new();
    private D2dMatrix3x2 _currentTransform = D2dMatrix3x2.Identity;
    private D2dTarget? _snapshotTarget;
    private nint _snapshotBitmap;
    private D2dSizeU _snapshotSize;
    private D2dSizeF _snapshotDipSize;
    private D2dTarget? _uiCacheTarget;
    private nint _uiCacheBitmap;
    private D2dSizeU _uiCacheSize;
    private D2dSizeF _uiCacheDipSize;
    private bool _uiCacheValid;

    public D2dTarget(D2dSharedContext shared, bool preferSoftware = false)
    {
        _shared = shared;
        _preferSoftware = preferSoftware;
    }

    public D2dSharedContext Shared => _shared;

    public void BeginDraw(nint hdc, int widthPx, int heightPx, uint dpi, int leftPx = 0, int topPx = 0)
    {
        EnsureTarget();
        float fDpi = dpi;
        ((delegate* unmanaged[Stdcall]<nint, float, float, void>)D2dSharedContext.Slot(_target, 51))(_target, fDpi, fDpi);
        var rc = new D2dWinRect(leftPx, topPx, leftPx + widthPx, topPx + heightPx);
        D2dSharedContext.Check(((delegate* unmanaged[Stdcall]<nint, nint, D2dWinRect*, int>)D2dSharedContext.Slot(_target, 57))(_target, hdc, &rc), "BindDC");
        BeginTransparentDraw();
    }

    private void BeginTransparentDraw()
    {
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)D2dSharedContext.Slot(_target, 32))(_target, 0 /*PER_PRIMITIVE*/);
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)D2dSharedContext.Slot(_target, 34))(_target, 2 /*GRAYSCALE AA for layered surfaces*/);
        _currentTransform = D2dMatrix3x2.Identity;
        SetTransformDirect(_currentTransform);
        ((delegate* unmanaged[Stdcall]<nint, void>)D2dSharedContext.Slot(_target, 48))(_target);
        var clear = new D2dColorF(UiColor.Transparent);
        ((delegate* unmanaged[Stdcall]<nint, D2dColorF*, void>)D2dSharedContext.Slot(_target, 47))(_target, &clear);
    }

    public bool EndDraw()
    {
        if (_target == 0) return false;
        ulong t1 = 0, t2 = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)D2dSharedContext.Slot(_target, 49))(_target, &t1, &t2);
        if (hr == RecreateTarget)
        {
            ReleaseTargetObjects();
        }
        return hr >= 0;
    }

    private void EnsureTarget()
    {
        if (_target != 0) return;
        _target = _shared.CreateDcRenderTarget(_preferSoftware);
        CreateBrushAndLayer();
    }

    private void CreateBrushAndLayer()
    {
        nint brush = 0, layer = 0;
        var color = new D2dColorF(UiColor.White);
        D2dSharedContext.Check(((delegate* unmanaged[Stdcall]<nint, D2dColorF*, nint, nint*, int>)D2dSharedContext.Slot(_target, 8))(_target, &color, 0, &brush), "CreateSolidColorBrush");
        _brush = brush;
        D2dSharedContext.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)D2dSharedContext.Slot(_target, 13))(_target, 0, &layer), "CreateLayer");
        _layer = layer;
    }

    private nint SetBrushColor(UiColor c)
    {
        var dc = new D2dColorF(c);
        ((delegate* unmanaged[Stdcall]<nint, D2dColorF*, void>)D2dSharedContext.Slot(_brush, 8))(_brush, &dc);
        return _brush;
    }

    public void FillRect(UiRect rect, UiColor color)
    {
        if (color.A == 0 || rect.IsEmpty) return;
        var r = new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom);
        ((delegate* unmanaged[Stdcall]<nint, D2dRectF*, nint, void>)D2dSharedContext.Slot(_target, 17))(_target, &r, SetBrushColor(color));
    }

    public void DrawRect(UiRect rect, UiColor color, float strokeWidth = 1f)
    {
        if (color.A == 0 || rect.IsEmpty) return;
        float half = strokeWidth * 0.5f;
        var r = new D2dRectF(rect.X + half, rect.Y + half, rect.Right - half, rect.Bottom - half);
        ((delegate* unmanaged[Stdcall]<nint, D2dRectF*, nint, float, nint, void>)D2dSharedContext.Slot(_target, 16))(_target, &r, SetBrushColor(color), strokeWidth, 0);
    }

    public void FillRoundedRect(UiRect rect, float radius, UiColor color)
    {
        if (color.A == 0 || rect.IsEmpty) return;
        if (radius <= 0.1f) { FillRect(rect, color); return; }
        float rClamp = MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f);
        var rr = new D2dRoundedRect(new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom), rClamp, rClamp);
        ((delegate* unmanaged[Stdcall]<nint, D2dRoundedRect*, nint, void>)D2dSharedContext.Slot(_target, 19))(_target, &rr, SetBrushColor(color));
    }

    internal void FillAcrylicNoise(UiRect rect, float radius, bool dark)
    {
        if (rect.IsEmpty || _target == 0) return;
        nint brush = EnsureNoiseBrush(dark);
        if (brush == 0) return;
        if (radius <= 0.1f)
        {
            var r = new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom);
            ((delegate* unmanaged[Stdcall]<nint, D2dRectF*, nint, void>)D2dSharedContext.Slot(_target, 17))(_target, &r, brush);
            return;
        }
        float rClamp = MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f);
        var rr = new D2dRoundedRect(new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom), rClamp, rClamp);
        ((delegate* unmanaged[Stdcall]<nint, D2dRoundedRect*, nint, void>)D2dSharedContext.Slot(_target, 19))(_target, &rr, brush);
    }

    private nint EnsureNoiseBrush(bool dark)
    {
        if (_noiseBrush != 0 && _noiseBrushDark == dark) return _noiseBrush;
        ReleaseNoiseBrush();
        const int size = 64;
        byte[] pixels = dark ? (s_darkNoisePixels ??= CreateNoisePixels(dark: true, size))
            : (s_lightNoisePixels ??= CreateNoisePixels(dark: false, size));
        nint bmp;
        fixed (byte* p = pixels) bmp = CreateBgraBitmap((nint)p, size, size, size * 4);
        if (bmp == 0) return 0;
        var props = new D2dBitmapBrushProps { ExtendModeX = 1, ExtendModeY = 1, InterpolationMode = 0 };
        nint brush = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, D2dBitmapBrushProps*, nint, nint*, int>)D2dSharedContext.Slot(_target, 7))
            (_target, bmp, &props, 0, &brush);
        if (hr < 0 || brush == 0)
        {
            D2dSharedContext.Release(ref bmp);
            return 0;
        }
        _noiseBitmap = bmp;
        _noiseBrush = brush;
        _noiseBrushDark = dark;
        return _noiseBrush;
    }

    private void ReleaseNoiseBrush()
    {
        D2dSharedContext.Release(ref _noiseBrush);
        D2dSharedContext.Release(ref _noiseBitmap);
    }

    private static byte[] CreateNoisePixels(bool dark, int size)
    {
        var pixels = new byte[size * size * 4];
        uint state = dark ? 0x6A09E667u : 0xBB67AE85u;
        for (int i = 0; i < size * size; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            byte a = (byte)(state % (dark ? 7u : 6u));
            if (a == 0) continue;
            // Subtle monochrome grain: premultiplied bright specks on dark glass, soft dark/light specks on light glass.
            byte v = dark ? ((state & 0x100u) != 0 ? a : (byte)(a >> 1)) : ((state & 0x100u) != 0 ? a : (byte)0);
            int o = i * 4;
            pixels[o] = v;
            pixels[o + 1] = v;
            pixels[o + 2] = v;
            pixels[o + 3] = a;
        }
        return pixels;
    }

    public void DrawRoundedRect(UiRect rect, float radius, UiColor color, float strokeWidth = 1f)
    {
        if (color.A == 0 || rect.IsEmpty) return;
        if (radius <= 0.1f) { DrawRect(rect, color, strokeWidth); return; }
        float half = strokeWidth * 0.5f;
        float rClamp = MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f);
        var rr = new D2dRoundedRect(new D2dRectF(rect.X + half, rect.Y + half, rect.Right - half, rect.Bottom - half), rClamp, rClamp);
        ((delegate* unmanaged[Stdcall]<nint, D2dRoundedRect*, nint, float, nint, void>)D2dSharedContext.Slot(_target, 18))(_target, &rr, SetBrushColor(color), strokeWidth, 0);
    }

    public void FillEllipse(float cx, float cy, float rx, float ry, UiColor color)
    {
        if (color.A == 0 || rx <= 0f || ry <= 0f) return;
        var e = new D2dEllipse(new D2dPoint(cx, cy), rx, ry);
        ((delegate* unmanaged[Stdcall]<nint, D2dEllipse*, nint, void>)D2dSharedContext.Slot(_target, 21))(_target, &e, SetBrushColor(color));
    }

    public void DrawEllipse(float cx, float cy, float rx, float ry, UiColor color, float strokeWidth = 1f)
    {
        if (color.A == 0 || rx <= 0f || ry <= 0f) return;
        var e = new D2dEllipse(new D2dPoint(cx, cy), rx, ry);
        ((delegate* unmanaged[Stdcall]<nint, D2dEllipse*, nint, float, nint, void>)D2dSharedContext.Slot(_target, 20))(_target, &e, SetBrushColor(color), strokeWidth, _shared.RoundStrokeStyle);
    }

    public void DrawLine(float x1, float y1, float x2, float y2, UiColor color, float strokeWidth = 1f, bool roundCaps = true)
    {
        if (color.A == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, D2dPoint, D2dPoint, nint, float, nint, void>)D2dSharedContext.Slot(_target, 15))
            (_target, new D2dPoint(x1, y1), new D2dPoint(x2, y2), SetBrushColor(color), strokeWidth, roundCaps ? _shared.RoundStrokeStyle : _shared.FlatStrokeStyle);
    }

    internal void DrawVector(string path, UiRect r, UiColor color, float stroke, bool fill, bool dashed)
    {
        if (r.IsEmpty) return;
        nint geometry = _shared.CreatePath(path);
        float sx = r.Width / 24, sy = r.Height / 24;
        PushTransform(new(sx, 0, 0, sy, r.X, r.Y));
        try
        {
            if (fill) ((delegate* unmanaged[Stdcall]<nint,nint,nint,nint,void>)D2dSharedContext.Slot(_target,23))
                (_target, geometry, SetBrushColor(color), 0);
            else DrawGeometry(geometry, color, stroke / Math.Max(.001f, Math.Min(sx,sy)), dashed);
        }
        finally { PopTransform(); D2dSharedContext.ReleaseGeometry(ref geometry); }
    }

    public void DrawGeometry(nint geometry, UiColor color, float strokeWidth = 2f, bool dashed = false)
    {
        if (geometry == 0 || color.A == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, float, nint, void>)D2dSharedContext.Slot(_target, 22))
            (_target, geometry, SetBrushColor(color), strokeWidth, dashed ? _shared.DashedStrokeStyle : _shared.RoundStrokeStyle);
    }

    public void DrawCubicBezier(float x0, float y0, float cx1, float cy1, float cx2, float cy2, float x1, float y1, UiColor color, float strokeWidth = 2f, bool dashed = false)
    {
        if (color.A == 0) return;
        nint geom = _shared.CreateCubicBezierGeometry(x0, y0, cx1, cy1, cx2, cy2, x1, y1);
        try { DrawGeometry(geom, color, strokeWidth, dashed); }
        finally { D2dSharedContext.ReleaseGeometry(ref geom); }
    }

    public void DrawIcon(UiIcon icon, UiRect box, UiColor color, float strokeWidth = 1.8f, float rotationDeg = 0f, bool filled = false)
    {
        if (color.A == 0 || box.IsEmpty) return;
        nint geom = _shared.GetIconGeometry(icon);
        if (geom == 0) return;

        float scale = MathF.Min(box.Width, box.Height) / 24f;
        float ox = box.X + (box.Width - 24f * scale) * 0.5f;
        float oy = box.Y + (box.Height - 24f * scale) * 0.5f;

        D2dMatrix3x2 mat = rotationDeg == 0f
            ? new D2dMatrix3x2(scale, 0f, 0f, scale, ox, oy)
            : ComposeRotationScaleTranslate(scale, rotationDeg, box.CenterX, box.CenterY);

        PushTransform(mat);
        if (filled)
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)D2dSharedContext.Slot(_target, 23))(_target, geom, SetBrushColor(color), 0);
        else
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, float, nint, void>)D2dSharedContext.Slot(_target, 22))
                (_target, geom, SetBrushColor(color), strokeWidth, _shared.RoundStrokeStyle);
        PopTransform();
    }

    public void DrawPath(string key, string pathData, UiRect box, UiColor color, float strokeWidth = 1.8f, float rotationDeg = 0f, bool filled = false, float viewBox = 24f)
    {
        if (color.A == 0 || box.IsEmpty || viewBox <= 0f) return;
        nint geom = _shared.GetCustomPathGeometry(key, pathData);
        if (geom == 0) return;

        float scale = MathF.Min(box.Width, box.Height) / viewBox;
        float ox = box.X + (box.Width - viewBox * scale) * 0.5f;
        float oy = box.Y + (box.Height - viewBox * scale) * 0.5f;

        D2dMatrix3x2 mat = rotationDeg == 0f
            ? new D2dMatrix3x2(scale, 0f, 0f, scale, ox, oy)
            : ComposeRotationScaleTranslate(scale, rotationDeg, box.CenterX, box.CenterY, viewBox * 0.5f);

        PushTransform(mat);
        if (filled)
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)D2dSharedContext.Slot(_target, 23))(_target, geom, SetBrushColor(color), 0);
        else
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, float, nint, void>)D2dSharedContext.Slot(_target, 22))
                (_target, geom, SetBrushColor(color), strokeWidth, _shared.RoundStrokeStyle);
        PopTransform();
    }

    public void FillLinearGradientRect(UiRect rect, float radius, UiColor startColor, UiColor endColor, bool horizontal)
    {
        if (rect.IsEmpty) return;
        SyncGradientCacheGeneration();
        uint startKey = PackRgba(startColor);
        uint endKey = PackRgba(endColor);
        var key = (startKey, endKey);

        _linearGradBrushes ??= new Dictionary<(uint, uint), nint>();
        if (!_linearGradBrushes.TryGetValue(key, out nint gradBrush) || gradBrush == 0)
        {
            if (_linearGradBrushes.Count >= 16) ReleaseLinearGradientBrushes();
            _linearGradBrushes ??= new Dictionary<(uint, uint), nint>();

            D2dGradientStop* stops = stackalloc D2dGradientStop[2];
            stops[0] = new D2dGradientStop { Position = 0f, Color = new D2dColorF(startColor) };
            stops[1] = new D2dGradientStop { Position = 1f, Color = new D2dColorF(endColor) };

            nint stopColl = 0;
            if (((delegate* unmanaged[Stdcall]<nint, D2dGradientStop*, uint, uint, uint, nint*, int>)D2dSharedContext.Slot(_target, 9))(_target, stops, 2, 0 /*GAMMA_2_2*/, 0 /*CLAMP*/, &stopColl) != 0 || stopColl == 0)
                return;

            var lgProps = new D2dLinearGradProps
            {
                Start = new D2dPoint(rect.X, rect.Y),
                End = horizontal ? new D2dPoint(rect.Right, rect.Y) : new D2dPoint(rect.X, rect.Bottom),
            };
            try
            {
                if (((delegate* unmanaged[Stdcall]<nint, D2dLinearGradProps*, nint, nint, nint*, int>)D2dSharedContext.Slot(_target, 10))(_target, &lgProps, 0, stopColl, &gradBrush) != 0 || gradBrush == 0)
                    return;
            }
            finally
            {
                D2dSharedContext.Release(ref stopColl);
            }
            _linearGradBrushes[key] = gradBrush;
        }
        else
        {
            var start = new D2dPoint(rect.X, rect.Y);
            var end = horizontal ? new D2dPoint(rect.Right, rect.Y) : new D2dPoint(rect.X, rect.Bottom);
            ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)D2dSharedContext.Slot(gradBrush, 8))(gradBrush, start);
            ((delegate* unmanaged[Stdcall]<nint, D2dPoint, void>)D2dSharedContext.Slot(gradBrush, 9))(gradBrush, end);
        }

        if (radius > 0.1f)
        {
            float rClamp = MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f);
            var rr = new D2dRoundedRect(new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom), rClamp, rClamp);
            ((delegate* unmanaged[Stdcall]<nint, D2dRoundedRect*, nint, void>)D2dSharedContext.Slot(_target, 19))(_target, &rr, gradBrush);
        }
        else
        {
            var r = new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom);
            ((delegate* unmanaged[Stdcall]<nint, D2dRectF*, nint, void>)D2dSharedContext.Slot(_target, 17))(_target, &r, gradBrush);
        }
    }

    private static byte[] GetRadialGlowAlphaLut()
    {
        if (s_radialGlowAlphaLut is { } lut) return lut;
        lut = new byte[RadialGlowTexSize * RadialGlowTexSize];
        // Center directly on pixel (15, 15) center (15.5, 15.5) with usable radius 14.5 so:
        // - center reaches exact 255 peak under bilinear filtering
        // - border pixels (0 and 30..31) are strictly alpha=0 (zero edge bleed)
        const float center = 15.5f;
        const float maxR = 14.5f;
        for (int y = 0; y < RadialGlowTexSize; y++)
        {
            float dy = (y + 0.5f) - center;
            for (int x = 0; x < RadialGlowTexSize; x++)
            {
                float dx = (x + 0.5f) - center;
                float d = MathF.Sqrt(dx * dx + dy * dy) / maxR;
                float a;
                if (d >= 1f) a = 0f;
                else if (d <= 0.45f) a = 1f + (87f / 255f - 1f) * (d / 0.45f);
                else a = (87f / 255f) * (1f - (d - 0.45f) / 0.55f);
                lut[y * RadialGlowTexSize + x] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            }
        }
        s_radialGlowAlphaLut = lut;
        return lut;
    }

    public void FillRadialGlow(float cx, float cy, float radius, UiColor centerColor)
    {
        if (centerColor.A == 0 || radius <= 0.5f || _target == 0) return;
        SyncGradientCacheGeneration();
        uint rgb = ((uint)centerColor.R << 16) | ((uint)centerColor.G << 8) | centerColor.B;

        _radialGlowBitmaps ??= new Dictionary<uint, nint>();
        if (!_radialGlowBitmaps.TryGetValue(rgb, out nint bmp) || bmp == 0)
        {
            if (_radialGlowBitmaps.Count >= MaxRadialGlowBitmaps) ReleaseRadialGlowBitmaps();
            _radialGlowBitmaps ??= new Dictionary<uint, nint>();

            byte[] lut = GetRadialGlowAlphaLut();
            byte* pixels = stackalloc byte[RadialGlowTexSize * RadialGlowTexSize * 4];
            byte r = centerColor.R, gCol = centerColor.G, b = centerColor.B;
            for (int i = 0; i < lut.Length; i++)
            {
                int o = i * 4;
                byte a = lut[i];
                pixels[o + 0] = (byte)((b * a + 127) / 255);
                pixels[o + 1] = (byte)((gCol * a + 127) / 255);
                pixels[o + 2] = (byte)((r * a + 127) / 255);
                pixels[o + 3] = a;
            }
            bmp = CreateBgraBitmap((nint)pixels, RadialGlowTexSize, RadialGlowTexSize, RadialGlowTexSize * 4);
            if (bmp == 0) return;
            _radialGlowBitmaps[rgb] = bmp;
        }

        // Source (1..30) maps exact center (15.5, 15.5) and radius 14.5 onto destination (cx +/- radius).
        var dst = new D2dRectF(cx - radius, cy - radius, cx + radius, cy + radius);
        var src = new D2dRectF(1f, 1f, 30f, 30f);
        ((delegate* unmanaged[Stdcall]<nint, nint, D2dRectF*, float, uint, D2dRectF*, void>)D2dSharedContext.Slot(_target, 26))
            (_target, bmp, &dst, centerColor.A / 255f, 1u /*D2D1_BITMAP_INTERPOLATION_MODE_LINEAR*/, &src);
    }

    private static uint PackRgba(UiColor c) =>
        ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;

    private void SyncGradientCacheGeneration()
    {
        int gen = D2dSharedContext.CustomResourceGeneration;
        if (_gradBrushGen == gen) return;
        _gradBrushGen = gen;
        ReleaseRadialGlowBitmaps();
        ReleaseLinearGradientBrushes();
        ReleaseNoiseBrush();
    }

    private void ReleaseRadialGlowBitmaps()
    {
        if (_radialGlowBitmaps == null) return;
        foreach (nint b in _radialGlowBitmaps.Values) { nint tmp = b; D2dSharedContext.Release(ref tmp); }
        _radialGlowBitmaps.Clear();
        _radialGlowBitmaps = null;
    }

    private void ReleaseLinearGradientBrushes()
    {
        if (_linearGradBrushes == null) return;
        foreach (nint b in _linearGradBrushes.Values) { nint tmp = b; D2dSharedContext.Release(ref tmp); }
        _linearGradBrushes.Clear();
        _linearGradBrushes = null;
    }

    public void DrawText(
        string text,
        UiRect rect,
        UiColor color,
        float fontSize = 13f,
        int fontWeight = 400,
        UiTextAlign hAlign = UiTextAlign.Leading,
        UiVertAlign vAlign = UiVertAlign.Center,
        bool wrap = false,
        bool ellipsis = true,
        string fontFamily = UiMetrics.FontFamily,
        bool italic = false)
    {
        if (string.IsNullOrEmpty(text) || color.A == 0 || rect.IsEmpty) return;
        if (HasCustomBackdrop && color == _secondaryInk) color = _backdropSecondaryInk;
        nint fmt = _shared.GetTextFormat(fontFamily, fontSize, fontWeight, hAlign, vAlign, wrap, ellipsis, italic);
        var box = new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom);
        const uint options = 2u; // D2D1_DRAW_TEXT_OPTIONS_CLIP also bounds wrapped text.
        fixed (char* pText = text)
        {
            ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, D2dRectF*, nint, uint, uint, void>)D2dSharedContext.Slot(_target, 27))
                (_target, pText, (uint)text.Length, fmt, &box, SetBrushColor(color), options, 0);
        }
    }

    internal void DrawTextLayout(UiTextLayout layout, float x, float y, UiColor color,
        ReadOnlySpan<UiTextRange> accentRanges, UiColor accent)
    {
        if (!accentRanges.IsEmpty)
        {
            var ink = new D2dColorF(accent);
            if (_textEffectBrush == 0)
            {
                nint brush = 0;
                D2dSharedContext.Check(((delegate* unmanaged[Stdcall]<nint, D2dColorF*, nint, nint*, int>)D2dSharedContext.Slot(_target, 8))
                    (_target, &ink, 0, &brush), "Create text effect brush");
                _textEffectBrush = brush;
            }
            else
                ((delegate* unmanaged[Stdcall]<nint, D2dColorF*, void>)D2dSharedContext.Slot(_textEffectBrush, 8))(_textEffectBrush, &ink);

            foreach (var range in accentRanges) layout.SetDrawingEffect(range, _textEffectBrush);
        }

        ((delegate* unmanaged[Stdcall]<nint, D2dPoint, nint, nint, uint, void>)D2dSharedContext.Slot(_target, 28))
            (_target, new D2dPoint(x, y), layout.Handle, SetBrushColor(color), 0);

        // Layouts survive theme changes and render target recreation.
        foreach (var range in accentRanges) layout.SetDrawingEffect(range, 0);
    }

    internal void DropPluginBitmap(object key)
    {
        if (!_bitmaps.Remove(key,out var entry)) return;
        nint bitmap=entry.Bitmap;
        D2dSharedContext.Release(ref bitmap);
        for (int i=_bitmapOrder.Count;i>0;i--)
        {
            var current=_bitmapOrder.Dequeue();
            if (!ReferenceEquals(current,key)) _bitmapOrder.Enqueue(current);
        }
    }

    public void DrawBgraBitmap(object cacheKey, byte[] bgraPixels, int widthPx, int heightPx, UiRect dstRect, float opacity = 1f, int version = 0, bool nearestNeighbor = false, UiRect dirty = default, UiRect srcRect = default)
    {
        if (widthPx <= 0 || heightPx <= 0 || bgraPixels.Length < widthPx * heightPx * 4 || dstRect.IsEmpty) return;
        if (!dirty.IsEmpty && _bitmaps.TryGetValue(cacheKey, out var oldEntry) && oldEntry.W == widthPx &&
            oldEntry.H == heightPx && oldEntry.Version == version - 1 && dirty.X >= 0 && dirty.Y >= 0 &&
            dirty.Right <= widthPx && dirty.Bottom <= heightPx)
        {
            uint* region = stackalloc uint[4] { (uint)dirty.X, (uint)dirty.Y, (uint)dirty.Right, (uint)dirty.Bottom };
            fixed (byte* pixels = bgraPixels)
            {
                // ID2D1Bitmap::CopyFromMemory, source pitch remains the entire scanline.
                var copy = (delegate* unmanaged[Stdcall]<nint,uint*,byte*,uint,int>)D2dSharedContext.Slot(oldEntry.Bitmap,10);
                if (copy(oldEntry.Bitmap, region, pixels + ((int)dirty.Y * widthPx + (int)dirty.X)*4, (uint)widthPx*4) >= 0)
                    _bitmaps[cacheKey] = new BitmapEntry(oldEntry.Bitmap,widthPx,heightPx,version);
            }
        }
        if (!_bitmaps.TryGetValue(cacheKey, out var entry) || entry.W != widthPx || entry.H != heightPx || entry.Version != version)
        {
            nint bmp;
            fixed (byte* pData = bgraPixels)
                bmp = CreateBgraBitmap((nint)pData, widthPx, heightPx, widthPx * 4);
            if (bmp == 0) return;
            if (entry.Bitmap != 0)
            {
                // Replacing a version keeps its one existing eviction entry.
                nint old = entry.Bitmap;
                D2dSharedContext.Release(ref old);
            }
            else
            {
                if (_bitmaps.Count == MaxCachedBitmaps)
                {
                    _bitmaps.Remove(_bitmapOrder.Dequeue(), out var evicted);
                    nint old = evicted.Bitmap;
                    D2dSharedContext.Release(ref old);
                }
                _bitmapOrder.Enqueue(cacheKey);
            }
            entry = new BitmapEntry(bmp, widthPx, heightPx, version);
            _bitmaps[cacheKey] = entry;
        }

        DrawBitmap(entry.Bitmap, widthPx, heightPx, dstRect, opacity, nearestNeighbor, srcRect);
    }

    internal bool DrawBackgroundImage(WicBackgroundImage image, UiRect destination, UiRect viewport)
    {
        float sx = destination.Width / image.Width, sy = destination.Height / image.Height;
        var needed = new UiRect((viewport.X - destination.X) / sx, (viewport.Y - destination.Y) / sy,
            viewport.Width / sx, viewport.Height / sy);
        var bitmaps = _backgrounds ??= new();
        if (!bitmaps.TryGetValue(image, out var entry) || (entry.Source != new UiRect(0, 0, image.Width, image.Height) &&
            !ContainsSource(entry.Source, needed, image)))
        {
            nint bitmap = 0;
            var source = new UiRect(0, 0, image.Width, image.Height);
            if (entry.Bitmap == 0)
            {
                var iid = WicBackgroundImage.BitmapLockInterface;
                var props = new D2dBitmapProps
                {
                    Format = new D2dPixelFormat { Format = 87, AlphaMode = 1 },
                    DpiX = 96f, DpiY = 96f,
                };
                ((delegate* unmanaged[Stdcall]<nint, Guid*, nint, D2dBitmapProps*, nint*, int>)
                    D2dSharedContext.Slot(_target, 6))(_target, &iid, image.Lock, &props, &bitmap);
            }
            if (bitmap == 0)
            {
                // A target in a different resource domain needs its own bitmap. Upload only
                // the visible source region, with spare pixels for the filter and small resizes.
                const int bucket = 128;
                int x = Math.Clamp((int)MathF.Floor((needed.X - 2f) / bucket) * bucket, 0, image.Width - 1);
                int y = Math.Clamp((int)MathF.Floor((needed.Y - 2f) / bucket) * bucket, 0, image.Height - 1);
                int right = Math.Clamp((int)MathF.Ceiling((needed.Right + 2f) / bucket) * bucket, x + 1, image.Width);
                int bottom = Math.Clamp((int)MathF.Ceiling((needed.Bottom + 2f) / bucket) * bucket, y + 1, image.Height);
                source = new UiRect(x, y, right - x, bottom - y);
                bitmap = CreateBgraBitmap(image.Pixels + (nint)y * image.Stride + x * 4, right - x, bottom - y, image.Stride);
                if (bitmap == 0) return false;
            }
            if (entry.Bitmap == 0) image.Disposing += ReleaseBackgroundImage;
            else D2dSharedContext.Release(ref entry.Bitmap);
            entry = (bitmap, source);
            bitmaps[image] = entry;
        }

        var region = entry.Source;
        DrawBitmap(entry.Bitmap, (int)region.Width, (int)region.Height,
            new UiRect(destination.X + region.X * sx, destination.Y + region.Y * sy, region.Width * sx, region.Height * sy));
        return true;
    }

    private static bool ContainsSource(UiRect source, UiRect needed, WicBackgroundImage image) =>
        source.X <= Math.Max(0, needed.X - 1) && source.Y <= Math.Max(0, needed.Y - 1) &&
        source.Right >= Math.Min(image.Width, needed.Right + 1) && source.Bottom >= Math.Min(image.Height, needed.Bottom + 1);

    private void ReleaseBackgroundImage(WicBackgroundImage image)
    {
        image.Disposing -= ReleaseBackgroundImage;
        if (_backgrounds?.Remove(image, out var entry) == true)
            D2dSharedContext.Release(ref entry.Bitmap);
    }

    internal nint CreateBgraBitmap(nint pixels, int widthPx, int heightPx, int pitch)
    {
        if (_target == 0) return 0;
        nint bitmap = 0;
        var props = new D2dBitmapProps
        {
            Format = new D2dPixelFormat { Format = 87, AlphaMode = 1 },
            DpiX = 96f,
            DpiY = 96f,
        };
        int hr = ((delegate* unmanaged[Stdcall]<nint, D2dSizeU, nint, uint, D2dBitmapProps*, nint*, int>)D2dSharedContext.Slot(_target, 4))
            (_target, new D2dSizeU((uint)widthPx, (uint)heightPx), pixels, (uint)pitch, &props, &bitmap);
        return hr < 0 ? 0 : bitmap;
    }

    internal void DrawBitmap(nint bitmap, int widthPx, int heightPx, UiRect dstRect, float opacity = 1f, bool nearestNeighbor = false, UiRect srcRect = default)
        => DrawBitmap(bitmap, new D2dSizeF(widthPx, heightPx), dstRect, opacity, nearestNeighbor, srcRect);

    private void DrawBitmap(nint bitmap, D2dSizeF size, UiRect dstRect, float opacity, bool nearestNeighbor, UiRect srcRect = default)
    {
        var dst = new D2dRectF(dstRect.X, dstRect.Y, dstRect.Right, dstRect.Bottom);
        var src = srcRect.IsEmpty ? new D2dRectF(0f, 0f, size.W, size.H) : new D2dRectF(srcRect.X, srcRect.Y, srcRect.Right, srcRect.Bottom);
        ((delegate* unmanaged[Stdcall]<nint, nint, D2dRectF*, float, uint, D2dRectF*, void>)D2dSharedContext.Slot(_target, 26))
            (_target, bitmap, &dst, opacity, nearestNeighbor ? 0u : 1u, &src);
    }

    internal D2dTarget? BeginSnapshot(UiRect bounds, float dpiScale)
    {
        var size = new D2dSizeU((uint)MathF.Round(bounds.Width * dpiScale), (uint)MathF.Round(bounds.Height * dpiScale));
        if (size.W == 0 || size.H == 0) return null;
        if (_snapshotBitmap == 0 || size.W != _snapshotSize.W || size.H != _snapshotSize.H ||
            bounds.Width != _snapshotDipSize.W || bounds.Height != _snapshotDipSize.H)
        {
            ReleaseSnapshot();
            var desired = new D2dSizeF(bounds.Width, bounds.Height);
            var format = new D2dPixelFormat { Format = 87, AlphaMode = 1 };
            nint target = 0, bitmap = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, D2dSizeF*, D2dSizeU*, D2dPixelFormat*, uint, nint*, int>)
                D2dSharedContext.Slot(_target, 12))(_target, &desired, &size, &format, 0, &target);
            if (hr < 0) return null;
            _snapshotTarget = new D2dTarget(_shared) { _target = target };
            hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)D2dSharedContext.Slot(target, 57))(target, &bitmap);
            if (hr < 0)
            {
                ReleaseSnapshot();
                return null;
            }
            _snapshotBitmap = bitmap;
            _snapshotSize = size;
            _snapshotDipSize = desired;
            _snapshotTarget.CreateBrushAndLayer();
        }

        var snapshot = _snapshotTarget!;
        snapshot.HasCustomBackdrop = HasCustomBackdrop;
        snapshot._secondaryInk = _secondaryInk;
        snapshot._backdropSecondaryInk = _backdropSecondaryInk;
        snapshot.BeginTransparentDraw();
        snapshot.PushTransform(D2dMatrix3x2.ScaleTranslate(1f, -bounds.X, -bounds.Y));
        return snapshot;
    }

    internal bool EndSnapshot()
    {
        var snapshot = _snapshotTarget!;
        snapshot.PopTransform();
        if (snapshot.EndDraw()) return true;
        ReleaseSnapshot();
        return false;
    }

    internal bool DrawSnapshot(UiRect bounds, float opacity)
    {
        if (_snapshotBitmap == 0) return false;
        DrawBitmap(_snapshotBitmap, _snapshotDipSize, bounds, opacity, nearestNeighbor: false);
        return true;
    }

    internal void ReleaseSnapshot()
    {
        D2dSharedContext.Release(ref _snapshotBitmap);
        _snapshotTarget?.Dispose();
        _snapshotTarget = null;
    }

    internal bool HasValidUiCache(float widthDip, float heightDip, float dpiScale)
    {
        if (!_uiCacheValid || _uiCacheBitmap == 0) return false;
        uint wPx = (uint)MathF.Round(widthDip * dpiScale);
        uint hPx = (uint)MathF.Round(heightDip * dpiScale);
        return wPx != 0 && hPx != 0 && _uiCacheSize.W == wPx && _uiCacheSize.H == hPx &&
               MathF.Abs(_uiCacheDipSize.W - widthDip) < 0.01f && MathF.Abs(_uiCacheDipSize.H - heightDip) < 0.01f;
    }

    internal D2dTarget? BeginUiCache(float widthDip, float heightDip, float dpiScale)
    {
        _uiCacheValid = false;
        if (_target == 0) return null;
        var size = new D2dSizeU((uint)MathF.Round(widthDip * dpiScale), (uint)MathF.Round(heightDip * dpiScale));
        if (size.W == 0 || size.H == 0) return null;
        if (_uiCacheBitmap == 0 || size.W != _uiCacheSize.W || size.H != _uiCacheSize.H ||
            MathF.Abs(widthDip - _uiCacheDipSize.W) >= 0.01f || MathF.Abs(heightDip - _uiCacheDipSize.H) >= 0.01f)
        {
            ReleaseUiCache();
            var desired = new D2dSizeF(widthDip, heightDip);
            var format = new D2dPixelFormat { Format = 87, AlphaMode = 1 };
            nint target = 0, bitmap = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, D2dSizeF*, D2dSizeU*, D2dPixelFormat*, uint, nint*, int>)
                D2dSharedContext.Slot(_target, 12))(_target, &desired, &size, &format, 0, &target);
            if (hr < 0) return null;
            _uiCacheTarget = new D2dTarget(_shared) { _target = target };
            hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)D2dSharedContext.Slot(target, 57))(target, &bitmap);
            if (hr < 0)
            {
                ReleaseUiCache();
                return null;
            }
            _uiCacheBitmap = bitmap;
            _uiCacheSize = size;
            _uiCacheDipSize = desired;
            _uiCacheTarget.CreateBrushAndLayer();
        }

        var cache = _uiCacheTarget!;
        cache.HasCustomBackdrop = HasCustomBackdrop;
        cache._secondaryInk = _secondaryInk;
        cache._backdropSecondaryInk = _backdropSecondaryInk;
        cache.BeginTransparentDraw();
        return cache;
    }

    internal bool EndUiCache()
    {
        if (_uiCacheTarget == null) return false;
        if (_uiCacheTarget.EndDraw())
        {
            _uiCacheValid = true;
            return true;
        }
        ReleaseUiCache();
        return false;
    }

    internal bool DrawUiCache(UiRect bounds)
    {
        if (!_uiCacheValid || _uiCacheBitmap == 0) return false;
        DrawBitmap(_uiCacheBitmap, _uiCacheDipSize, bounds, opacity: 1f, nearestNeighbor: true);
        return true;
    }

    internal void InvalidateUiCache() => _uiCacheValid = false;

    internal void ReleaseUiCache()
    {
        _uiCacheValid = false;
        D2dSharedContext.Release(ref _uiCacheBitmap);
        _uiCacheTarget?.Dispose();
        _uiCacheTarget = null;
        _uiCacheSize = default;
        _uiCacheDipSize = default;
    }

    internal void PushOpacityLayer(UiRect bounds, float opacity)
    {
        var layer = new D2dLayerParams
        {
            ContentBounds = new D2dRectF(bounds.X, bounds.Y, bounds.Right, bounds.Bottom),
            MaskTransform = D2dMatrix3x2.Identity,
            Opacity = opacity,
        };
        ((delegate* unmanaged[Stdcall]<nint, D2dLayerParams*, nint, void>)D2dSharedContext.Slot(_target, 40))(_target, &layer, 0);
    }

    internal void PopOpacityLayer() => ((delegate* unmanaged[Stdcall]<nint, void>)D2dSharedContext.Slot(_target, 41))(_target);

    public void PushClip(UiRect rect)
    {
        var r = new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom);
        ((delegate* unmanaged[Stdcall]<nint, D2dRectF*, uint, void>)D2dSharedContext.Slot(_target, 45))(_target, &r, 0 /*PER_PRIMITIVE*/);
    }

    public void PopClip()
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)D2dSharedContext.Slot(_target, 46))(_target);
    }

    public nint PushRoundedLayer(UiRect rect, float radius, float opacity = 1f, bool allocateLayer = false)
    {
        if (_roundMask == 0 || _roundMaskShape != (rect, radius))
        {
            D2dSharedContext.Release(ref _roundMask);
            float r = MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f);
            var rr = new D2dRoundedRect(new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom), r, r);
            nint geometry = 0;
            ((delegate* unmanaged[Stdcall]<nint, D2dRoundedRect*, nint*, int>)D2dSharedContext.Slot(_shared.D2dFactory, 6))(_shared.D2dFactory, &rr, &geometry);
            if (geometry == 0) return 0;
            _roundMask = geometry;
            _roundMaskShape = (rect, radius);
        }

        var lp = new D2dLayerParams
        {
            ContentBounds = new D2dRectF(rect.X, rect.Y, rect.Right, rect.Bottom),
            GeometricMask = _roundMask,
            MaskAntialiasMode = 0,
            MaskTransform = D2dMatrix3x2.Identity,
            Opacity = opacity,
            OpacityBrush = 0,
            LayerOptions = 0,
        };
        ((delegate* unmanaged[Stdcall]<nint, D2dLayerParams*, nint, void>)D2dSharedContext.Slot(_target, 40))(_target, &lp, allocateLayer ? 0 : _layer);
        return _roundMask;
    }

    public void PopRoundedLayer(nint geom)
    {
        if (geom == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, void>)D2dSharedContext.Slot(_target, 41))(_target);
    }

    internal D2dMatrix3x2 Transform => _currentTransform;

    public void PushTransform(D2dMatrix3x2 m)
    {
        _transformStack.Push(_currentTransform);
        _currentTransform = D2dMatrix3x2.Multiply(m, _currentTransform);
        SetTransformDirect(_currentTransform);
    }

    public void PopTransform()
    {
        _currentTransform = _transformStack.Count > 0 ? _transformStack.Pop() : D2dMatrix3x2.Identity;
        SetTransformDirect(_currentTransform);
    }

    private void SetTransformDirect(D2dMatrix3x2 m)
    {
        ((delegate* unmanaged[Stdcall]<nint, D2dMatrix3x2*, void>)D2dSharedContext.Slot(_target, 30))(_target, &m);
    }

    private static D2dMatrix3x2 ComposeRotationScaleTranslate(float scale, float deg, float cx, float cy, float pivot = 12f)
    {
        float rad = deg * MathF.PI / 180f;
        float cos = MathF.Cos(rad);
        float sin = MathF.Sin(rad);
        float sCos = scale * cos;
        float sSin = scale * sin;
        float tx = cx - (pivot * sCos - pivot * sSin);
        float ty = cy - (pivot * sSin + pivot * sCos);
        return new D2dMatrix3x2(sCos, sSin, -sSin, sCos, tx, ty);
    }

    internal void ReleaseBackgroundBindings()
    {
        if (_backgrounds == null) return;
        foreach (var image in _backgrounds.Keys) image.Disposing -= ReleaseBackgroundImage;
        foreach (var entry in _backgrounds.Values)
        {
            nint bitmap = entry.Bitmap;
            D2dSharedContext.Release(ref bitmap);
        }
        _backgrounds = null;
    }

    private void ReleaseTargetObjects()
    {
        ReleaseBackgroundBindings();
        ReleaseSnapshot();
        ReleaseUiCache();
        ReleaseRadialGlowBitmaps();
        ReleaseLinearGradientBrushes();
        ReleaseNoiseBrush();
        foreach (var e in _bitmaps.Values) { nint tmp = e.Bitmap; D2dSharedContext.Release(ref tmp); }
        _bitmaps.Clear();
        _bitmapOrder.Clear();
        D2dSharedContext.Release(ref _roundMask);
        D2dSharedContext.Release(ref _layer);
        D2dSharedContext.Release(ref _textEffectBrush);
        D2dSharedContext.Release(ref _brush);
        D2dSharedContext.Release(ref _target);
    }

    public void Dispose() => ReleaseTargetObjects();

    private readonly record struct BitmapEntry(nint Bitmap, int W, int H, int Version);

    [StructLayout(LayoutKind.Sequential)] private struct D2dWinRect(int l, int t, int r, int b) { public int L = l, T = t, R = r, B = b; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dRectF(float l, float t, float r, float b) { public float L = l, T = t, R = r, B = b; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dRoundedRect(D2dRectF r, float rx, float ry) { public D2dRectF Rect = r; public float Rx = rx, Ry = ry; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dEllipse(D2dPoint c, float rx, float ry) { public D2dPoint Center = c; public float Rx = rx, Ry = ry; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dSizeU(uint w, uint h) { public uint W = w, H = h; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dPixelFormat { public uint Format, AlphaMode; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dBitmapProps { public D2dPixelFormat Format; public float DpiX, DpiY; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dBitmapBrushProps { public uint ExtendModeX, ExtendModeY, InterpolationMode; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dGradientStop { public float Position; public D2dColorF Color; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dLinearGradProps { public D2dPoint Start, End; }
    [StructLayout(LayoutKind.Sequential)] private struct D2dRadialGradProps { public D2dPoint Center, GradientOriginOffset; public float RadiusX, RadiusY; }
    [StructLayout(LayoutKind.Sequential)]
    private struct D2dLayerParams
    {
        public D2dRectF ContentBounds;
        public nint GeometricMask;
        public uint MaskAntialiasMode;
        public D2dMatrix3x2 MaskTransform;
        public float Opacity;
        public nint OpacityBrush;
        public uint LayerOptions;
    }
}

[StructLayout(LayoutKind.Sequential)] internal readonly struct D2dPoint(float x, float y) { public readonly float X = x, Y = y; }
[StructLayout(LayoutKind.Sequential)] internal readonly struct D2dSizeF(float w, float h) { public readonly float W = w, H = h; }
[StructLayout(LayoutKind.Sequential)] internal struct D2dQuadBezier { public D2dPoint Point1, Point2; }
[StructLayout(LayoutKind.Sequential)] internal struct D2dCubicBezier { public D2dPoint Point1, Point2, Point3; }
[StructLayout(LayoutKind.Sequential)] internal struct D2dArcSegment { public D2dPoint Point; public D2dSizeF Size; public float RotationAngle; public uint SweepDirection; public uint ArcSize; }
[StructLayout(LayoutKind.Sequential)] internal struct D2dStrokeStyleProps { public uint StartCap, EndCap, DashCap, LineJoin; public float MiterLimit; public uint DashStyle; public float DashOffset; }
[StructLayout(LayoutKind.Sequential)] internal readonly struct D2dMatrix3x2(float m11, float m12, float m21, float m22, float dx, float dy)
{
    public readonly float M11 = m11, M12 = m12, M21 = m21, M22 = m22, Dx = dx, Dy = dy;
    public static D2dMatrix3x2 Identity => new(1f, 0f, 0f, 1f, 0f, 0f);
    public static D2dMatrix3x2 ScaleTranslate(float scale, float tx, float ty) => new(scale, 0f, 0f, scale, tx, ty);
    public static D2dMatrix3x2 RotateAt(float radians, float x, float y)
    {
        (float sin, float cos) = MathF.SinCos(radians);
        return new(cos, sin, -sin, cos, x - x * cos + y * sin, y - x * sin - y * cos);
    }
    public static D2dMatrix3x2 Multiply(D2dMatrix3x2 a, D2dMatrix3x2 b) => new(
        a.M11 * b.M11 + a.M12 * b.M21,
        a.M11 * b.M12 + a.M12 * b.M22,
        a.M21 * b.M11 + a.M22 * b.M21,
        a.M21 * b.M12 + a.M22 * b.M22,
        a.Dx * b.M11 + a.Dy * b.M21 + b.Dx,
        a.Dx * b.M12 + a.Dy * b.M22 + b.Dy);
}
[StructLayout(LayoutKind.Sequential)] internal struct DWriteTrimming { public uint Granularity, Delimiter, DelimiterCount; }
[StructLayout(LayoutKind.Sequential)] internal struct DWriteTextMetrics
{
    public float Left, Top, Width, WidthIncludingTrailingWhitespace, Height, LayoutWidth, LayoutHeight;
    public uint MaxBidiReorderingDepth, LineCount;
}

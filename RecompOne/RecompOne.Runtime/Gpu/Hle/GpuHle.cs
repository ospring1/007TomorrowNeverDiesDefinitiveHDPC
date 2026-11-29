namespace RecompOne.Runtime.Hle;

public static class GpuHle
{
    // ---- present warp (frame generation by reprojection) ----
    // When set, the presented picture is reprojected: each output pixel (x, y in the drawn frame's 1x
    // coordinates) samples the frame at PresentWarp * (x, y, 1) (row-major 3x3 homography). The
    // interpolation backend sets it for frames between two game frames: the newest game frame, turned to
    // the camera of that moment.
    public static volatile bool PresentWarpOn;
    public static readonly float[] PresentWarp = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    public static bool Active { get; set; }
    public static IGpuBackend? Backend { get; set; }

    public static float WideAspect { get; set; }
    public static float OutputAspect { get; set; } = 4f / 3f;

    public static float SourceAspect { get; set; } = 4f / 3f;
    public static int LastDisplayW { get; set; }
    public static int LastDisplayH { get; set; }
    public static float TargetAspect { get; set; } = 4f / 3f;
    public const float BaseAspect = 4f / 3f;

    // widescreen "wide space": the game itself draws a wider screen (its projection centre moved right by
    // the margin and its screen width raised to width + 2 * margin), so its x = 0 is the left edge of the
    // widescreen picture instead of the left edge of the 4:3 part
    private static bool _wideSpace;

    // changing the screen space invalidates the cached render target choice (targets are remade in it)
    public static bool WideSpace
    {
        get => _wideSpace;
        set
        {
            if (_wideSpace == value) return;
            _wideSpace = value;
            RectVersion++;
            _frozenVersion++;
        }
    }

    // widescreen: screens without 3D (menus, loading, title, full-frame movies) are stretched to fill it
    public static bool Stretch2D { get; set; }

    // widescreen: untextured 2D boxes spanning the whole 4:3 width (cutscene bars, fades) reach the margins
    public static bool WidenFullWidthBoxes { get; set; }

    // diagnostics: log wide boxes and fills near the top of the screen (widescreen bar debugging)
    public static bool LogBars { get; set; }

    // diagnostics: log every polygon touching this screen rectangle (game coordinates)
    public static (int X0, int Y0, int X1, int Y1)? LogRegion { get; set; }
    private static int _barLogs;

    public static void LogBar(string what)
    {
        if ((!LogBars && LogRegion == null) || _barLogs > 600) return;
        _barLogs++;
        Console.WriteLine($"[bars] {what}");
    }

    private static long _last3DTicks;
    private const double Recent3DMs = 300.0;

    // a vertex with native 3D data was drawn
    public static void Mark3D()
    {
        _last3DTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _holdBlackTicks = 0;
    }

    // present black until the next 3D drawing (at most a few seconds): set when a mission starts
    private static long _holdBlackTicks;
    private const double HoldBlackMaxMs = 4000.0;

    public static void HoldBlackUntil3D() => _holdBlackTicks = System.Diagnostics.Stopwatch.GetTimestamp();

    public static bool HoldBlack =>
        _holdBlackTicks != 0 && (System.Diagnostics.Stopwatch.GetTimestamp() - _holdBlackTicks) * 1000.0 /
        System.Diagnostics.Stopwatch.Frequency < HoldBlackMaxMs;

    public static bool Recent3D =>
        _last3DTicks != 0 && (System.Diagnostics.Stopwatch.GetTimestamp() - _last3DTicks) * 1000.0 /
        System.Diagnostics.Stopwatch.Frequency < Recent3DMs;

    public struct DispRect
    {
        public int X, Y, W, H;
        public long Stamp;
        public bool Valid;
    }

    private static readonly DispRect[] _rects = new DispRect[2];
    private static readonly DispRect[] _frozen = new DispRect[2];
    private static long _stamp;
    private static long _frozenVersion;
    private static bool _holding;
    
    public static void Hold()
    {
        Array.Copy(_rects, _frozen, _rects.Length);
        _frozenVersion = RectVersion;
        _holding = true;
    }
    
    public static void Release()
    {
        _holding = false;
    }

    public static void NotifyDisplay(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        var slot = -1;
        for (var i = 0; i < _rects.Length; i++)
            if (_rects[i].Valid && _rects[i].X == x && _rects[i].Y == y)
            {
                slot = i;
                break;
            }

        if (slot < 0)
        {
            slot = 0;
            for (var i = 1; i < _rects.Length; i++)
                if (!_rects[i].Valid || _rects[i].Stamp < _rects[slot].Stamp)
                    slot = i;
        }

        _rects[slot] = new DispRect { X = x, Y = y, W = w, H = h, Stamp = ++_stamp, Valid = true };
        RectVersion++;
    }

    public static long RectVersion { get; private set; }
    
    public static long ViewVersion => _holding ? _frozenVersion : RectVersion;

    public static int RectCount => _rects.Length;

    public static DispRect GetRect(int i)
    {
        return _holding ? _frozen[i] : _rects[i];
    }

    public static int WideMargin(int w)
    {
        if (WideAspect <= 0f) return 0;
        var source = SourceAspect > 0f ? SourceAspect : BaseAspect;
        var wide = (int)MathF.Ceiling(w * WideAspect / source);
        return Math.Max(0, (wide - w + 1) / 2);
    }
}
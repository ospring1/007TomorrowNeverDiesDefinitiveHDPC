namespace RecompOne.Runtime.Hle;

// tracks the playing STR movie size so the presenter can crop the letterbox (medievil: 320x176 in 320x240)
// size comes from the frame header StGetNext hands out (+0x10 w, +0x12 h), vram uploads flickered too much
public static class FmvDisplay
{
    private const long ActiveMs = 500;
    private static long _lastFrameMs = long.MinValue / 2;
    private static int _frameW, _frameH;

    private static long Now => Environment.TickCount64;

    // from StGetNext
    public static void NoteFrame(int width, int height)
    {
        if (width is < 64 or > 1024 || height is < 32 or > 512) return;
        _frameW = width;
        _frameH = height;
        _lastFrameMs = Now;
    }

    public static bool Playing => Now - _lastFrameMs <= ActiveMs;

    // set by the game (e.g. from its movie table), null / negative = centred
    public static Func<int>? RowOffset { get; set; }

    public static bool TryGetVideoRows(int dispY, int h, out int vy, out int vh, out int frameW)
    {
        vy = vh = frameW = 0;
        if (!Playing) return false;
        int fh = _frameH, fw = _frameW;
        if (fh <= 0 || fh >= h) return false;
        vh = fh;
        var offset = -1;
        try { offset = RowOffset?.Invoke() ?? -1; } catch { offset = -1; }
        vy = dispY + (offset >= 0 && offset + fh <= h ? offset : (h - fh) / 2);
        frameW = fw;
        return true;
    }
}

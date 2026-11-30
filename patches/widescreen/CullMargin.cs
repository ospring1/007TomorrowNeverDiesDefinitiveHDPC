using RecompOne.Runtime.Hle;

namespace TomorrowNeverDies;

// The span, beyond the game's own 0..width screen, in which the culling patches keep geometry:
//  - plain widescreen (margins around the 4:3 picture): the margin on each side;
//  - wide space (WideSpace: the game's x = 0 is already the left edge of the picture): nothing on the left,
//    the whole extra width (2 * margin) on the right;
//  - plus an overscan when frames are interpolated: the game decides what to draw 20 times a second while
//    the camera keeps turning on the frames in between, so the leading edge of a turn would show geometry
//    culled on the previous logic frame. Geometry a little past the edge is kept and the GPU clips it.
public static class CullMargin
{
    // a fast turn moves the view ~150 px (of 512) per logic frame: a third of the width covers it
    // (the reprojection keeps half the width: a fast mouse whip with the sight open turns further than a third)
    public static int OverscanDivisor = int.TryParse(Environment.GetEnvironmentVariable("TND_OVERSCAN_DIV"), out var od) ? od :
        Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT") == "1" ? 2 : 3;

    private static int Overscan(int width) =>
        RecompOne.Runtime.Interp.Interp.Enabled && OverscanDivisor > 0 ? width / OverscanDivisor : 0;

    public static int Left(int width)
    {
        var o = Overscan(width);
        if (GpuHle.WideSpace) return o;
        return (GpuHle.WideAspect > 0f ? GpuHle.WideMargin(width) : 0) + o;
    }

    public static int Right(int width)
    {
        var o = Overscan(width);
        if (GpuHle.WideSpace) return 2 * GpuHle.WideMargin(width) + o;
        return (GpuHle.WideAspect > 0f ? GpuHle.WideMargin(width) : 0) + o;
    }

    public static int For(int width) => Math.Max(Left(width), Right(width));

    // the same overscan above and below the game's y limits (the ground near the camera at the bottom edge and
    // the sky at the top swing in on the frames between logic frames)
    public static int Vertical(int yMin, int yMax) =>
        RecompOne.Runtime.Interp.Interp.Enabled && OverscanDivisor > 0 ? Math.Max(0, yMax - yMin) / OverscanDivisor : 0;
}

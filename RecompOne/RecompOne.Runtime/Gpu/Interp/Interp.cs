using RecompOne.Runtime.Config;

namespace RecompOne.Runtime.Interp;

public static class InterpOptions
{
    public static readonly Option<int> TargetFps = Options.Int("display.fps", Interp.Native)
        .Normalized(static fps => Array.IndexOf(Interp.Steps, fps) >= 0 ? fps : Interp.Native);

    // 0 smooth (old: p90 frame interval + 0.35 vblank)
    // 1 low latency (p95 of frame ready lateness + 0.15 vblank)
    public static readonly Option<int> Latency = Options.Int("display.interp_latency", 1)
        .Normalized(static v => Math.Clamp(v, 0, 1));
}

public static class Interp
{
    public const int Native = 0;

    public static readonly int[] Steps =
    [
        Native, 5, 10, 15, 20, 24, 25, 30, 48, 50, 60, 72, 75, 90, 100, 120, 144, 165, 180, 200, 240 //roughly based on https://en.wikipedia.org/wiki/Refresh_rate with some extra ones
    ];

    private static bool _loaded;

    public static InterpBackend? Backend { get; internal set; }

    public static double PresentAt { get; set; } = double.NaN;

    // decoupled rendering: the game draws the in-between frames itself; they are shown as they are (no
    // interpolation or reprojection), each at its time
    public static bool Replay { get; set; }
    public static long SidesQueued, SidesShown, RealShown;

    public static int TargetFps { get; private set; }

    // set by a game: rates up to this are its own frame rate (no interpolation)
    public static int NativeCeiling { get; set; }

    // set by a game that chooses its rendering mode when it starts: whether it started interpolated. A change
    // in the menu across that line needs a restart.
    public static bool? StartedInterpolated { get; set; }

    public static bool NeedsRestart(int fps) => StartedInterpolated is { } s && s != (fps > NativeCeiling);

    public static bool Requested => TargetFps != Native;

    public static bool Available => Hle.NativeGeometry.Enabled;

    public static bool Enabled => Requested && Available;

    public static int RefreshRate { get; set; }

    public static bool VSync { get; set; }

    public static int Resolve(int target, int refreshRate, bool vsync)
    {
        if (target <= 0) return 0;

        return vsync && refreshRate > 0 ? Math.Min(target, refreshRate) : target;
    }

    public static int EffectiveTarget => Available ? Resolve(TargetFps, RefreshRate, VSync) : Native;

    public static void Load()
    {
        if (!_loaded)
        {
            _loaded = true;
            InterpOptions.TargetFps.Changed += _ => Load();
        }

        TargetFps = Features.FrameInterpolation ? InterpOptions.TargetFps.Value : Native;
        // a rate up to the game's own leaves nothing to draw in between: the game as it is
        if (TargetFps <= NativeCeiling) TargetFps = Native;
        // a game that picks its rendering mode at start: started in its original mode, it stays there
        if (StartedInterpolated == false) TargetFps = Native;
        // RECOMPONE_FPS=n (launchers): overrides the setting for this run
        if (int.TryParse(Environment.GetEnvironmentVariable("RECOMPONE_FPS"), out var fps) && fps >= 0) TargetFps = fps;
    }

    public static void EnsureLoaded()
    {
        if (!_loaded) Load();
    }
}

using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Sdk;

public static class LibEtc
{
    internal static double LastWaitMs = double.NegativeInfinity;
    
    private static int _vcount;
    private static readonly VSyncEvent _vsyncEvent = new();

    private static double HblankHz => LibGpu.Pal ? 15625.0 : 15734.0; //correct?

    private static int _lastVSyncCount;
    private static double _lastVSyncMs;

    // Minimum vblanks a VSync(0)/VSync(n) wait spans. Games that advance their logic by a fixed step per
    // frame were paced by the PS1 being too slow to reach 60 fps; with native code they would run at
    // 60 and play too fast. 1 = no limit, 2 = 30 fps, 3 = 20 fps.
    public static int MinVBlanksPerFrame = 1;

    // call counters for frame pacing diagnostics: [0] VSync(<0), [1] VSync(0), [2] VSync(1), [3] VSync(>1)
    public static readonly int[] Calls = new int[4];

    public static void VSync(CpuContext c, IMemory m)
    {
        var mode = (int)c.A0;
        Calls[mode < 0 ? 0 : mode > 1 ? 3 : mode + 1]++;
        if (Log.VSyncOn) Log.Sdk($"VSync({mode})");
        if (mode < 0)
        {
            c.V0 = (uint)Interrupts.VBlankCount;
            return;
        }

        if (mode == 1)
        {
            c.V0 = Elapsed();
            return;
        }

        LastWaitMs = Interrupts.ClockMs;
        var wait = Math.Max(mode == 0 ? 1 : mode, MinVBlanksPerFrame);
        Interp.Interp.PresentAt = Math.Max(_lastVSyncCount + wait, Interrupts.VBlankCount);
        Runtime.PresentFrame();
        WaitVBlanks(c, m, wait);
        var elapsed = Elapsed();
        _lastVSyncCount = Interrupts.VBlankCount;
        _lastVSyncMs = Interrupts.ClockMs;
        _vcount++;

        if (Event.HasAnyListeners<VSyncEvent>())
        {
            var e = _vsyncEvent;
            e.Context = c;
            e.Memory = m;
            e.Frame = _vcount;
            Event.Dispatch(e);
        }

        c.V0 = elapsed;
    }

    private static int _lastFlipVBlank;

    // Some games never call VSync(0) and just flip the display buffer when a frame is done, which
    // native code does every vblank. Hold each flip until MinVBlanksPerFrame vblanks have passed since the
    // previous one, delivering interrupts meanwhile like a real VSync wait.
    public static void HoldFlip()
    {
        var target = _lastFlipVBlank + MinVBlanksPerFrame;
        if (MinVBlanksPerFrame > 1 && !Interrupts.Turbo && Runtime.Cpu is { } c && Runtime.Mem is { } m &&
            Interrupts.VBlankCount < target && target - Interrupts.VBlankCount <= MinVBlanksPerFrame)
            while (Interrupts.VBlankCount < target)
            {
                var remaining = Interrupts.MsToNextVBlank;
                if (remaining > SleepMarginMs) Thread.Sleep((int)(remaining - SleepMarginMs));
                else Thread.SpinWait(64);
                Interrupts.PollNow(c, m);
            }

        _lastFlipVBlank = Interrupts.VBlankCount;
        // the frame belongs to this vblank on the interpolation timeline
        if (MinVBlanksPerFrame > 1) Interp.Interp.PresentAt = _lastFlipVBlank;
    }

    private static uint Elapsed()
    {
        return (uint)((Interrupts.ClockMs - _lastVSyncMs) * HblankHz / 1000.0) & 0xFFFF;
    }

    private const double SleepMarginMs = 2.0;

    private static void WaitVBlanks(CpuContext c, IMemory m, int count)
    {
        var target = _lastVSyncCount + count;

        var began = Interrupts.ClockMs;

        while (Interrupts.VBlankCount < target)
        {
            if (Interrupts.Turbo)
            {
                Interrupts.ForceVBlank(c, m);
                continue;
            }

            var remaining = Interrupts.MsToNextVBlank;
            if (remaining > SleepMarginMs)
            {
                var ms = (int)(remaining - SleepMarginMs);
                if (ms > 0) Thread.Sleep(ms);
            }
            else
            {
                Thread.SpinWait(64);
            }

            Interrupts.PollNow(c, m);
        }

        var waited = Interrupts.ClockMs - began;

        var extra = Interrupts.VBlankCount - target;
    }
}
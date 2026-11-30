using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;

namespace TomorrowNeverDies;

// Particle sprites (barrel fire, smoke, sparks) on the right of the widescreen picture.
// Each mission's particle routine drops a sprite whose left edge is past x = 512 with a constant, not the screen
// struct width the wide space widens: on a 16:9 screen the fire vanished once it crossed 3/4 of the width.
// A copy of the routine with the limit at 512 + 2m (WideParticles.g.cs, tools/make_wide_particles.py) runs in its
// place in the missions. TND_NO_WIDE_PARTICLES=1 keeps the game's own.
public static partial class WideParticles
{
    // the test is "left edge < Right" (the game's 513, i.e. up to 512 inclusive)
    public static int Right => WideSpace.Active ? 513 + 2 * WideSpace.Margin : 513;

    public static void Register()
    {
        if (Environment.GetEnvironmentVariable("TND_NO_WIDE_PARTICLES") == "1") return;
        foreach (var group in Copies.GroupBy(e => e.Address))
        {
            var byOverlay = group.ToDictionary(e => e.Overlay, e => e.Run, StringComparer.OrdinalIgnoreCase);
            Dispatcher.Arounds.TryGetValue(group.Key, out var earlier);
            Dispatcher.Arounds[group.Key] = (c, m, original) =>
            {
                if (!WideSpace.Active || !byOverlay.TryGetValue(Dispatcher.LastOverlayName, out var run))
                {
                    if (earlier != null) earlier(c, m, original);
                    else original(c, m);
                    return;
                }
                // as the hooked original: the screen struct widened around it
                if (!PreHook.Run(WideSpace.Enter, c, m)) return;
                run(c, m);
                WideSpace.Exit(c, m);
            };
        }
    }
}

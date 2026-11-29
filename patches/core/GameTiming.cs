using RecompOne.Runtime.Events;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Sdk;

namespace TomorrowNeverDies;

// Tomorrow Never Dies advances its mission logic by a fixed step per rendered frame and never waits for
// vblank during a mission: on a PS1 the frame rate was set by how long the frame took to draw. Native
// code finishes every frame at once and the missions play too fast, so inside the mission executables
// (LEVELxx.EXE) each frame is held to a fixed number of vblanks. The menus (SHELL.EXE) are left alone.
public static class GameTiming
{
    // vblanks per mission frame (2 = 30 fps, 3 = 20, 4 = 15, 5 = 12). 3 (20 fps) matched the PS1 speed in
    // play testing. TND_LOGIC_VBLANKS=n overrides it; F7 cycles it in game.
    public static int MissionVBlanks = 3;

    private static readonly int[] Steps = [2, 3, 4, 5];
    private static bool _inMission;
    private static string _baseTitle = "";

    public static void Register()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("TND_LOGIC_VBLANKS"), out var v) && v is >= 1 and <= 6)
            MissionVBlanks = v;

        Event.AddListener<OverlayLoadedEvent>(e =>
        {
            _inMission = e.Name.StartsWith("level", StringComparison.OrdinalIgnoreCase);
            Apply();
            Console.WriteLine($"[timing] {e.Name}: {LibEtc.MinVBlanksPerFrame} vblank(s) per frame");
        });

        Event.AddListener<KeyboardEvent>(e =>
        {
            if (!e.Pressed || e.Repeat || e.Key != (int)Silk.NET.Input.Key.F7) return;
            var i = Array.IndexOf(Steps, MissionVBlanks);
            MissionVBlanks = Steps[(i + 1) % Steps.Length];
            Apply();
            if (_baseTitle.Length == 0) _baseTitle = HostWindow.Title;
            HostWindow.SetTitle($"{_baseTitle}  |  ritmo da missão: {60 / MissionVBlanks} fps (F7)");
            Console.WriteLine($"[timing] F7: mission pace {60 / MissionVBlanks} fps ({MissionVBlanks} vblanks)");
        });
    }

    private static void Apply()
    {
        LibEtc.MinVBlanksPerFrame = _inMission ? MissionVBlanks : 1;
    }
}

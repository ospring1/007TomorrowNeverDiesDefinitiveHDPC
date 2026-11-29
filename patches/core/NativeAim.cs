using System.Globalization;
using RecompOne.Runtime.Host;

namespace TomorrowNeverDies;

// Native mouse aiming: instead of d-pad presses (fixed steps of the game's aim speed, 204 units per 0.4 s),
// mouse motion is added straight to the sight's own state once per game frame, in fine steps.
//
// The sight's state (level05): yaw at 0x80115CB8 and pitch at 0x80115CC4, int32 in 4096 units per turn.
// Opening the sight (0x8005BEF4) starts them from the body's facing and -23; every frame the game turns
// the d-pad into steps on them and copies them to the camera's target (0x800EA658), which the camera
// follows like a spring (0x8005A358). Writing these, not the camera angles, keeps everything the game
// derives from them (camera, body, sky) consistent: writing the camera itself left a black band in the
// sky when looking up behind the body.
public static class NativeAim
{
    // the sight's state (int32) and the camera's rotation vectors it drives (int16 pitch, yaw): target and anchor
    private readonly record struct Sight(uint Yaw, uint Pitch, uint Target, uint Anchor, uint CameraMode);

    // the camera mode while any sight is open (the aim button's or an item's, e.g. the laser designator)
    private const int SightMode = 7;

    // per mission executable
    private static readonly Dictionary<string, Sight> SightByLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        ["level05"] = new Sight(0x80115CB8u, 0x80115CC4u, 0x800EA658u, 0x800EA6C8u, 0x800EB690u),
        ["level05_ptbr"] = new Sight(0x80115CB8u, 0x80115CC4u, 0x800EA658u, 0x800EA6C8u, 0x800EB690u),
    };

    // angle units (1/4096 of a turn) per scaled mouse pixel, times the "aim sensitivity" setting
    private static readonly float BaseUnitsPerPixel = EnvFloat("TND_YAW_SCALE", 0.75f);
    private static float UnitsPerPixel => BaseUnitsPerPixel * MouseLook.AimSensitivity.Value;
    private static readonly bool NativePitch = Environment.GetEnvironmentVariable("TND_NATIVE_PITCH") != "0";
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("TND_NATIVE_YAW") == "0";
    // the game's own W/S range (S reaches +700)
    private static readonly int PitchMin = (int)EnvFloat("TND_PITCH_MIN", -700f);
    private static readonly int PitchMax = (int)EnvFloat("TND_PITCH_MAX", 700f);
    private static float _yawRest, _pitchRest;
    private static readonly bool Log = Environment.GetEnvironmentVariable("TND_AIM_LOG") == "1";
    private static int _logs;

    public static void Register()
    {
        RecompOne.Runtime.Runtime.FrameStart += Apply;
    }

    private static void Apply()
    {
        var overlay = RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayName;
        var on = !Disabled && MouseLook.Settings.Active && SightByLevel.ContainsKey(overlay);
        // a sight is open: every sight counts as aiming (also for the original controls' key fixes)
        MouseLook.SightActive = SightByLevel.TryGetValue(overlay, out var current) && RecompOne.Runtime.Runtime.Mem is { } m0 &&
                                (int)m0.ReadU32(current.CameraMode) == SightMode;
        MouseLook.NativeYaw = on;
        MouseLook.NativePitch = on && NativePitch;
        // collected only while the aim button is held (InputManager)
        var yawPixels = MouseLook.TakeYaw();
        var pitchPixels = MouseLook.TakePitch();
        if (!on || RecompOne.Runtime.Runtime.Mem is not { } mem) return;
        var sight = SightByLevel[overlay];

        if (Log && _logs < 300)
        {
            _logs++;
            Console.WriteLine($"[aim] px={yawPixels:F1},{pitchPixels:F1} yaw={(int)mem.ReadU32(sight.Yaw)} pitch={(int)mem.ReadU32(sight.Pitch)} active={MouseLook.Settings.Active}");
        }
        var yawSteps = Steps(yawPixels * UnitsPerPixel, ref _yawRest);
        if (yawSteps != 0)
        {
            var yaw = (int)mem.ReadU32(sight.Yaw);
            mem.WriteU32(sight.Yaw, (uint)((yaw + yawSteps) & 0xFFF));
            // the game moves the camera's target and anchor by the same step (the sky follows the state,
            // the view follows the anchor: moving only one of them left a black band in the sky)
            Add16(mem, sight.Target + 2u, yawSteps, true);
            Add16(mem, sight.Anchor + 2u, yawSteps, true);
        }

        // mouse down (positive) looks down: the pitch decreases
        var pitchSteps = Steps(-pitchPixels * UnitsPerPixel, ref _pitchRest);
        if (pitchSteps != 0)
        {
            var pitch = (int)mem.ReadU32(sight.Pitch);
            var next = Math.Clamp(pitch + pitchSteps, PitchMin, PitchMax);
            mem.WriteU32(sight.Pitch, (uint)next);
            Add16(mem, sight.Target, next - pitch, false);
            Add16(mem, sight.Anchor, next - pitch, false);
        }
    }

    private static void Add16(RecompOne.Runtime.Memory.IMemory mem, uint address, int delta, bool wrap)
    {
        if (delta == 0) return;
        var v = (short)mem.ReadU16(address) + delta;
        mem.WriteU16(address, (ushort)(wrap ? v & 0xFFF : v));
    }

    private static int Steps(float units, ref float rest)
    {
        units += rest;
        var whole = (int)MathF.Truncate(units);
        rest = units - whole;
        return whole;
    }

    private static float EnvFloat(string name, float fallback) =>
        float.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v : fallback;
}

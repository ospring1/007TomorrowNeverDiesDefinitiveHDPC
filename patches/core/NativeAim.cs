using System.Globalization;
using RecompOne.Runtime.Host;

namespace TomorrowNeverDies;

// Native mouse turning and aiming: instead of d-pad presses (fixed steps of the game's turn speed, 204 units
// per 0.4 s), horizontal mouse motion is added straight to the player's facing angle once per game frame,
// in fine steps. The facing is the rotation vector of the player's camera anchor: pitch, yaw, roll as int16
// in 4096 units per turn (level05: 0x800EA6C8; the camera routine at 0x8002FFD0 builds the view from it).
// While aiming, vertical mouse motion tilts the sight the same way (the pitch just before the yaw; the
// game's W/S move it like a flight stick: W lowers it).
public static class NativeAim
{
    // per mission executable: address of the facing yaw (int16, 0..4095)
    private static readonly Dictionary<string, uint> YawByLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        ["level05"] = 0x800EA6CAu,
        ["level05_ptbr"] = 0x800EA6CAu,
    };

    // angle units (1/4096 of a turn) per scaled mouse pixel
    // (times the "aim sensitivity" setting)
    private static readonly float BaseUnitsPerPixel = EnvFloat("TND_YAW_SCALE", 0.75f);
    private static float UnitsPerPixel => BaseUnitsPerPixel * MouseLook.AimSensitivity.Value;
    private static readonly bool NativePitch = Environment.GetEnvironmentVariable("TND_NATIVE_PITCH") != "0";
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("TND_NATIVE_YAW") == "0";
    private static float _rest, _pitchRest;
    // the sight's tilt limits (the game's own W/S reach the floor at about -450)
    private static readonly int PitchMin = (int)EnvFloat("TND_PITCH_MIN", -700f);
    // looking higher than the game itself allows leaves a black band: the sky is built for its own range
    private static readonly int PitchMax = (int)EnvFloat("TND_PITCH_MAX", 400f);

    public static void Register()
    {
        RecompOne.Runtime.Runtime.FrameStart += Apply;
    }

    private static void Apply()
    {
        var overlay = RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayName;
        var on = !Disabled && MouseLook.Settings.Active && YawByLevel.TryGetValue(overlay, out var address);
        MouseLook.NativeYaw = on;
        MouseLook.NativePitch = on && NativePitch;
        var pixels = MouseLook.TakeYaw();
        if (!on || RecompOne.Runtime.Runtime.Mem is not { } mem) return;
        address = YawByLevel[overlay];

        var pitchPixels = MouseLook.TakePitch();
        ApplyPitch(mem, address - 2u, pitchPixels);

        var units = pixels * UnitsPerPixel + _rest;
        var whole = (int)MathF.Truncate(units);
        _rest = units - whole;
        if (whole == 0) return;
        var yaw = mem.ReadU16(address) & 0xFFF;
        mem.WriteU16(address, (ushort)((yaw + whole) & 0xFFF));
    }

    private static void ApplyPitch(RecompOne.Runtime.Memory.IMemory mem, uint address, float pixels)
    {
        // mouse down (positive) looks down: the pitch decreases
        var units = -pixels * UnitsPerPixel + _pitchRest;
        var whole = (int)MathF.Truncate(units);
        _pitchRest = units - whole;
        if (whole == 0) return;
        var pitch = (short)mem.ReadU16(address);
        mem.WriteU16(address, (ushort)(short)Math.Clamp(pitch + whole, PitchMin, PitchMax));
    }

    private static float EnvFloat(string name, float fallback) =>
        float.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v : fallback;
}

using RecompOne.Runtime.Hardware;

namespace RecompOne.Runtime.Host;

// RECOMPONE_PAD_SCRIPT (diagnostics/tests): scripted pad input, no window focus needed.
//   menu:START          press START for 0.15 s every 2 s (from 6 s after start) until a mission loads
//   a-b:UP+R2+RIGHT     hold these buttons from a to b seconds after the mission loaded
// entries separated by ';'. Buttons: UP DOWN LEFT RIGHT START SELECT CROSS CIRCLE SQUARE TRIANGLE L1 L2 R1 R2
internal static class PadScript
{
    private static readonly List<(double From, double To, ushort Mask)> Holds = [];
    private static readonly ushort MenuMask;
    public static readonly bool Active;
    private static long _start;

    static PadScript()
    {
        var v = Environment.GetEnvironmentVariable("RECOMPONE_PAD_SCRIPT");
        if (string.IsNullOrWhiteSpace(v)) return;
        Active = true;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var part in v.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0) continue;
            var when = part[..colon];
            var mask = Buttons(part[(colon + 1)..]);
            if (when == "menu")
            {
                MenuMask = mask;
                continue;
            }
            var dash = when.IndexOf('-');
            if (dash <= 0) continue;
            if (double.TryParse(when[..dash], System.Globalization.NumberStyles.Float, inv, out var a) &&
                double.TryParse(when[(dash + 1)..], System.Globalization.NumberStyles.Float, inv, out var b))
                Holds.Add((a, b, mask));
        }
    }

    private static ushort Buttons(string s)
    {
        ushort m = 0;
        foreach (var b in s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            m |= b.ToUpperInvariant() switch
            {
                "UP" => Controller.Up, "DOWN" => Controller.Down, "LEFT" => Controller.Left, "RIGHT" => Controller.Right,
                "START" => Controller.Start, "SELECT" => Controller.Select, "CROSS" or "X" => Controller.Cross,
                "CIRCLE" => Controller.Circle, "SQUARE" => Controller.Square, "TRIANGLE" => Controller.Triangle,
                "L1" => Controller.L1, "L2" => Controller.L2, "R1" => Controller.R1, "R2" => Controller.R2,
                _ => (ushort)0
            };
        return m;
    }

    public static ushort State()
    {
        var now = Environment.TickCount64;
        if (_start == 0) _start = now;
        ushort pressed = 0;
        var inMission = Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.OrdinalIgnoreCase);
        if (!inMission)
        {
            var t = (now - _start) / 1000.0;
            if (MenuMask != 0 && t > 6 && (t - 6) % 2.0 < 0.15) pressed |= MenuMask;
        }
        else
        {
            var t = (now - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0;
            foreach (var (from, to, mask) in Holds)
                if (t >= from && t < to) pressed |= mask;
        }
        return (ushort)~pressed;
    }
}

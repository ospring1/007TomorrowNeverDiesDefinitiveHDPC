using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;

namespace TomorrowNeverDies;

// Decoupled rendering (work in progress). The mission's frame function (level05: 0x8002DA2C) runs the game
// logic, waits for the vertical blank, then draws everything in one call (level05: 0x8002E5C0). The plan is to
// run that drawing call again for every displayed frame between two logic frames, with the camera interpolated,
// on a copy of the memory, so the game itself draws the in-between views (nothing guessed).
//
// TND_CAM_TEST=dx (diagnostics): moves the camera view (0x80115C4C: view point and reference point) dx units
// to the side right before the drawing call: tells whether the drawing reads the camera from there.
public static class RenderReplay
{
    private const uint RenderLevel05 = 0x8002E5C0u;
    private const uint ViewLevel05 = 0x80115C4Cu;

    private static readonly int CamTest = int.TryParse(Environment.GetEnvironmentVariable("TND_CAM_TEST"), out var d) ? d : 0;
    private static readonly bool CamLog = Environment.GetEnvironmentVariable("TND_CAM_LOG") == "1";
    private static int _logs;

    public static void Register()
    {
        if (CamTest == 0 && !CamLog) return;
        Dispatcher.AroundAddr = RenderLevel05;
        Dispatcher.Around = Draw;
    }

    private static void Draw(CpuContext c, IMemory m, Action<CpuContext, IMemory> render)
    {
        if (Dispatcher.LastOverlayName != "level05")
        {
            render(c, m);
            return;
        }
        if (CamLog)
        {
            var sb = new System.Text.StringBuilder("[camlog]");
            for (var a = 0x800EA640u; a < 0x800EA700u; a += 2) sb.Append(a % 16 == 0 ? $" |{a & 0xFFF:X3} " : " ").Append((short)m.ReadU16(a));
            Console.WriteLine(sb.ToString());
            render(c, m);
            return;
        }
        var w = new int[8];
        for (var i = 0; i < 8; i++) w[i] = (int)m.ReadU32(ViewLevel05 + (uint)i * 4u);
        if (_logs++ % 40 == 0) Console.WriteLine($"[camtest] view=({string.Join(",", w)})");
        m.WriteU32(ViewLevel05, (uint)(w[0] + CamTest));
        m.WriteU32(ViewLevel05 + 12u, (uint)(w[3] + CamTest));
        render(c, m);
    }
}

using RecompOne.Runtime.Context;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Memory;

namespace TomorrowNeverDies;

// Object culling for widescreen.
//
// Every mission executable has the same culling routine (level05: 0x8003B618, the other levels are found
// by tools/find_function.py and listed in config/widescreen.json). For each object it projects the 8
// corners of the object's bounding box into its stack frame (SP+0x60, one SXY word every 8 bytes), keeps the
// object when a corner or a box edge lands inside the 512x240 screen and otherwise sets bit 0x02 of
// object+0xC6, which hides it. In widescreen the screen is wider than the game knows, so pieces of ground,
// trees and walls that are only in the side margins were hidden: the hook runs after the routine and shows
// a hidden object again when its projected box reaches into the widened screen.
public static class WideCull
{
    private const uint FrameSize = 0xF8u;
    private const uint CornersOffset = 0x60u;
    private const int Corners = 8;
    private const uint FlagsOffset = 0xC6u;
    private const byte Hidden = 0x02;
    private const uint Sentinel = 0x7FFF7FFFu;
    // the object culling compares against 512 (constants and +0xF8)
    private const int ScreenWidth = 512;

    private static uint _object;
    private static uint _frame;

    public static long Restored;

    // diagnostics: objects the game hid, and why the hook left them hidden
    public static long SeenHidden, SkipUnprojected, SkipFar, SkipInside;

    public static void Before(CpuContext c, IMemory m)
    {
        _object = c.A0;
        _frame = c.SP - FrameSize;
        if (!Active) return;
        // corners the routine does not project this time (early exits) must not be read as stale data
        for (var i = 0u; i < Corners; i++)
            m.WriteU32(_frame + CornersOffset + i * 8u, Sentinel);
    }

    public static void After(CpuContext c, IMemory m)
    {
        if (!Active || _object == 0) return;
        var flags = m.ReadU8(_object + FlagsOffset);
        if ((flags & Hidden) == 0) return;
        SeenHidden++;

        int minX = int.MaxValue, maxX = int.MinValue;
        for (var i = 0u; i < Corners; i++)
        {
            var word = m.ReadU32(_frame + CornersOffset + i * 8u);
            if (word == Sentinel)
            {
                if (RestoreByCenter(m, flags)) return;
                SkipUnprojected++;
                Trace(m, "unprojected", 0, 0);
                LogChain(m);
                return;
            }
            var x = (short)word;
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
        }

        int left = CullMargin.Left(ScreenWidth), right = CullMargin.Right(ScreenWidth);
        // hidden because it is left or right of the game screen, but it reaches into the widened view
        if (maxX < -left || minX > ScreenWidth + right)
        {
            SkipFar++;
            Trace(m, "far", minX, maxX);
            return;
        }
        if (minX >= 0 && maxX <= ScreenWidth) // inside the 4:3 width: hidden for another reason
        {
            SkipInside++;
            Trace(m, "inside", minX, maxX);
            return;
        }
        m.WriteU8(_object + FlagsOffset, (byte)(flags & ~Hidden));
        Restored++;
    }

    // Before the corners, the routine projects the object's centre (screen xy at +0x10/+0x12, depth at
    // +0x18) and hides the object straight away when that centre is more than 100 pixels (20 in some
    // modes) left or right of the 512-wide screen, or 50 above/below it; the corners are then never
    // projected. Objects whose centre lies in the widened screen (plus the same slack) are shown again.
    private const int CenterSlackX = 100, CenterSlackY = 50, ScreenHeight = 240;
    public static long CenterRestored;
    private static readonly bool CenterAll = Environment.GetEnvironmentVariable("TND_CENTER_ALL") == "1";

    private static bool RestoreByCenter(IMemory m, byte flags)
    {
        int sx = (short)m.ReadU16(_object + 0x10u), sy = (short)m.ReadU16(_object + 0x12u);
        var depth = (int)m.ReadU32(_object + 0x18u);
        if (depth <= 0) return false;
        if (sy < -CenterSlackY || sy > ScreenHeight + CenterSlackY) return false;
        if (!CenterAll && sx >= -CenterSlackX && sx <= ScreenWidth + CenterSlackX) return false; // hidden for another reason
        int left = CullMargin.Left(ScreenWidth) + CenterSlackX, right = CullMargin.Right(ScreenWidth) + CenterSlackX;
        if (!CenterAll && (sx < -left || sx > ScreenWidth + right)) return false;
        m.WriteU8(_object + FlagsOffset, (byte)(flags & ~Hidden));
        CenterRestored++;
        return true;
    }

    // TND_CULL_LOG=1: every object left hidden, with its projected centre, depth and corner span
    private static readonly bool CullLog = Environment.GetEnvironmentVariable("TND_CULL_LOG") == "1";
    private static int _traceCount;

    private static void Trace(IMemory m, string why, int minX, int maxX)
    {
        if (!CullLog || _traceCount > 3000) return;
        _traceCount++;
        Console.WriteLine($"[cullhide] t={Environment.TickCount64} obj=0x{_object:X8} type={m.ReadU8(_object + 5u)} why={why} " +
                          $"c=({(short)m.ReadU16(_object + 0x10u)},{(short)m.ReadU16(_object + 0x12u)}) z={(int)m.ReadU32(_object + 0x18u)} " +
                          $"x=[{minX},{maxX}] box=({(short)m.ReadU16(_object + 0x2Cu)},{(short)m.ReadU16(_object + 0x2Eu)},{(short)m.ReadU16(_object + 0x30u)})");
    }

    // TND_CLOCK_PROBE diagnostics: which hidden objects are decided without a projection (parent chain)
    private static long _lastChainLog;
    private static readonly HashSet<uint> _logged = [];

    private static void LogChain(IMemory m)
    {
        if (Environment.GetEnvironmentVariable("TND_CLOCK_PROBE") != "1") return;
        var now = Environment.TickCount64;
        if (now - _lastChainLog < 1000 && _logged.Contains(_object)) return;
        _lastChainLog = now;
        _logged.Add(_object);
        var sb = new System.Text.StringBuilder($"[cull] hidden without projection: obj=0x{_object:X8}");
        var o = _object;
        for (var depth = 0; depth < 4 && o != 0 && (o & 0x1FFFFFFFu) < 0x00200000u; depth++)
        {
            sb.Append($" | 0x{o:X8} type={m.ReadU8(o + 5u)} c4=0x{m.ReadU8(o + 0xC4u):X2} c6=0x{m.ReadU8(o + 0xC6u):X2} " +
                      $"a8=0x{m.ReadU32(o + 0xA8u):X8} box=({(short)m.ReadU16(o + 0x2Cu)},{(short)m.ReadU16(o + 0x2Eu)},{(short)m.ReadU16(o + 0x30u)})");
            o = m.ReadU32(o + 0xA4u);
        }

        Console.WriteLine(sb.ToString());
    }

    private static bool Active => CullMargin.For(ScreenWidth) > 0;
}

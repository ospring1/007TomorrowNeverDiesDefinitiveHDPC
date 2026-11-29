using RecompOne.Runtime.Context;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Memory;

namespace TomorrowNeverDies;

// Frame interpolation needs to know which polygon of the previous frame is the same polygon now. The game
// builds its primitives in two packet buffers used on alternate frames (graphics library GsSetWorkBase,
// level05: 0x800B2738, base = 0x800EB694 + buffer * 0x14FF0) and fills them in the same order every
// frame, so a primitive at offset X of one buffer is the primitive at offset X of the other. The hook
// remembers the two bases the game passes and tells the renderer they alias each other; polygons without
// 3D data are then paired and their screen positions interpolated.
public static class PacketIdentity
{
    private static uint _first, _second;

    // off by default: the screen-space matcher of the interpolator pairs these polygons by their look and
    // handles the two halves of video memory; the older tracker this feeds interpolated across them
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("TND_PACKET_ALIAS") == "1";

    public static void SetWorkBase(CpuContext c, IMemory m)
    {
        if (!Enabled) return;
        var area = c.A0 & 0x1FFFFFFFu;
        if (area == 0 || area >= 0x00200000u) return;

        if (_first == 0 || area == _first) _first = area;
        else if (area != _second) _second = area;

        if (_first == 0 || _second == 0) return;
        var low = Math.Min(_first, _second);
        var high = Math.Max(_first, _second);
        PrimIdentity.Alias(low, high, high - low);
    }
}

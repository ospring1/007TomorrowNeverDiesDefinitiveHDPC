using RecompOne.Runtime.Context;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Dispatch;

public interface IOverlay
{
    string Name { get; }
    int LbaStart => -1;
    uint Base => 0;
    uint Size => 0;

    // FNV-1a 64 of the overlay bytes as read from the disc (0 = unknown). Lets several builds of the same
    // file (e.g. a USA disc and a fan translation with patched code) share one LBA: the one matching the
    // inserted disc wins.
    ulong ContentHash => 0;

    IReadOnlyDictionary<uint, Action<CpuContext, IMemory>> Functions { get; }
}
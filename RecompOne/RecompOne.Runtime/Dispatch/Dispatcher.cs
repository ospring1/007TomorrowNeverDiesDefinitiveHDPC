using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Memory;
using BiosKernel = RecompOne.Runtime.Bios.Bios;

namespace RecompOne.Runtime.Dispatch;

public static class Dispatcher
{
    private static readonly OverlayLoadedEvent _overlayEvent = new();
    private static readonly Dictionary<string, IOverlay> _registry = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, List<string>> _lbaToNames = [];
    private static readonly Dictionary<int, string> _lbaResolved = [];
    private static object? _resolvedFor;
    private static readonly List<string> _active = [];
    private static readonly Dictionary<uint, Action<CpuContext, IMemory>> _funcMap = [];
    private static IOverlay? _pending;

    public static void Register(string name, IOverlay overlay)
    {
        _registry[name] = overlay;
        if (overlay.LbaStart < 0) return;
        if (!_lbaToNames.TryGetValue(overlay.LbaStart, out var names))
            _lbaToNames[overlay.LbaStart] = names = [];
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
    }

    public static ulong Fnv1a64(ReadOnlySpan<byte> data)
    {
        var h = 0xCBF29CE484222325UL;
        foreach (var b in data)
        {
            h ^= b;
            h *= 0x100000001B3UL;
        }

        return h;
    }

    // several overlays can be registered at the same LBA (one per disc variant); pick the one whose
    // bytes match the inserted disc. The result is cached per disc.
    private static string? NameForLba(int lba)
    {
        if (!_lbaToNames.TryGetValue(lba, out var names) || names.Count == 0) return null;
        if (names.Count == 1) return names[0];

        var cd = Runtime.Cd;
        if (!ReferenceEquals(_resolvedFor, cd))
        {
            _lbaResolved.Clear();
            _resolvedFor = cd;
        }

        if (_lbaResolved.TryGetValue(lba, out var cachedName)) return cachedName;

        string? pick = null;
        if (cd != null)
        {
            var hashes = new Dictionary<uint, ulong>();
            foreach (var n in names)
            {
                var ovl = _registry[n];
                if (ovl.ContentHash == 0 || ovl.Size == 0) continue;
                if (!hashes.TryGetValue(ovl.Size, out var h))
                {
                    try
                    {
                        h = Fnv1a64(cd.Fs.ReadSectors(lba, (int)ovl.Size));
                    }
                    catch
                    {
                        h = 0;
                    }

                    hashes[ovl.Size] = h;
                }

                if (h != ovl.ContentHash) continue;
                pick = n;
                break;
            }
        }

        if (pick == null)
        {
            pick = names[0];
            Console.WriteLine($"[Dispatcher] no overlay variant matched the disc at lba {lba}, using {pick}");
        }
        else
        {
            Console.WriteLine($"[Dispatcher] lba {lba}: disc matches overlay {pick}");
        }

        _lbaResolved[lba] = pick;
        return pick;
    }

    public static string[] ActiveNames
    {
        get
        {
            lock (_active)
            {
                return _active.ToArray();
            }
        }
    }

    public static IReadOnlyDictionary<string, IOverlay> Overlays => _registry;

    public static void LoadByLba(int lba)
    {
        var name = NameForLba(lba);
        if (name == null) return;
        var overlay = _registry[name];
        if (overlay.Base == 0)
        {
            Load(name);
            return;
        }

        _pending = overlay;
    }

    // diagnostics: a RAM offset whose writes are reported (who builds a given GPU packet)
    public static uint WatchOffset = uint.MaxValue;
    public static string LastOverlayName = "";
    public static long LastOverlayTicks;
    public static Action<uint>? WatchHit;

    public static void NotifyWrite(uint phys)
    {
        if (phys == WatchOffset) WatchHit?.Invoke(phys);
        if (FrameProfile.Enabled) FrameProfile.Write(phys);
        var p = _pending;
        if (p == null) return;

        PromoteWrite(p, phys);
    }

    private static void PromoteWrite(IOverlay p, uint phys)
    {
        var start = p.Base & 0x1FFFFFFFu;
        if (phys < start || phys >= start + 0x800u) return;
        _pending = null;
        Load(p.Name);
    }

    public static void ClearPending()
    {
        _pending = null;
    }

    public static void Reset()
    {
        _pending = null;
        lock (_active)
        {
            _active.Clear();
        }

        _funcMap.Clear();
    }

    public static void Load(string name)
    {
        if (!_registry.TryGetValue(name, out var overlay))
            throw new KeyNotFoundException($"overlay not registered: {name}");

        bool already;
        lock (_active)
        {
            already = _active.Remove(name);
        }

        if (!already) HandleRegionOverwrites(overlay);

        lock (_active)
        {
            _active.Add(name);
        }

        foreach (var (addr, fn) in overlay.Functions)
            _funcMap[addr] = fn;

        if (already) return;
        Runtime.OverlayLog.Record(name, OverlayEventKind.Loaded);
        Console.WriteLine($"[Dispatcher] loaded overlay: {name}");
        LastOverlayName = name;
        LastOverlayTicks = Environment.TickCount64;

        if (Event.HasAnyListeners<OverlayLoadedEvent>())
        {
            var e = _overlayEvent;
            e.Context = Runtime.Cpu!;
            e.Memory = Runtime.Mem!;
            e.Name = name;
            Event.Dispatch(e);
        }
    }

    private static void HandleRegionOverwrites(IOverlay overlay)
    {
        var newStart = overlay.Base & 0x1FFFFFFFu;
        var newEnd = newStart + overlay.Size;
        var hasRegion = overlay.Base != 0 && overlay.Size != 0;

        List<string>? overwritten = null;
        List<(string Name, int Funcs)>? vramCollisions = null;

        lock (_active)
        {
            foreach (var activeName in _active)
            {
                var other = _registry[activeName];
                var otherHasRegion = other.Base != 0 && other.Size != 0;

                if (hasRegion && otherHasRegion)
                {
                    var s = other.Base & 0x1FFFFFFFu;
                    var e = s + other.Size;

                    if (s < newEnd && e > newStart)
                    {
                        if (s >= newStart && e <= newEnd)
                        {
                            overwritten ??= [];
                            overwritten.Add(activeName);
                        }

                        continue;
                    }
                }

                var shared = CountSharedFunctions(overlay, other);
                if (shared > 0)
                {
                    vramCollisions ??= [];
                    vramCollisions.Add((activeName, shared));
                }
            }

            if (overwritten != null)
                foreach (var d in overwritten)
                    _active.Remove(d);
        }

        if (overwritten != null)
        {
            Rebuild();
            foreach (var d in overwritten)
            {
                Runtime.OverlayLog.Record(d, OverlayEventKind.Overwritten, overlay.Name);
                Console.WriteLine($"[Dispatcher] overlay {d} overwritten by {overlay.Name}");
            }
        }

        if (vramCollisions != null)
            foreach (var (otherName, n) in vramCollisions)
            {
                Runtime.OverlayLog.Record(overlay.Name, OverlayEventKind.VramCollision, $"{otherName} ({n} funcs)");
                Console.WriteLine(
                    $"[Dispatcher] overlay {overlay.Name} vvram colision with {otherName}: {n} functions");
            }
    }

    private static int CountSharedFunctions(IOverlay a, IOverlay b)
    {
        var smaller = a.Functions.Count <= b.Functions.Count ? a : b;
        var larger = ReferenceEquals(smaller, a) ? b : a;

        var n = 0;
        foreach (var addr in smaller.Functions.Keys)
            if (larger.Functions.ContainsKey(addr))
                n++;
        return n;
    }

    public static void TryLoad(string name)
    {
        if (_registry.ContainsKey(name))
            Load(name);
    }

    public static void Unload(string name)
    {
        bool removed;
        lock (_active)
        {
            removed = _active.Remove(name);
        }

        if (!removed) return;
        Rebuild();
        Runtime.OverlayLog.Record(name, OverlayEventKind.Unloaded);
    }

    public static bool CanCall(uint addr)
    {
        return addr switch
        {
            0xA0u or 0xB0u or 0xC0u => true,
            _ => (addr & 0xFF000000u) == 0xBFC00000u || _funcMap.ContainsKey(addr) ||
                 _funcMap.ContainsKey(Cached(addr))
        };
    }

    private static uint Cached(uint addr)
    {
        var phys = addr & 0x1FFFFFFFu;
        return phys < 0x00800000u ? 0x80000000u | phys : addr;
    }

    public static bool Tolerant;

    private static readonly HashSet<uint> _reported = [];

    private static bool IsReturnSite(IMemory m, uint addr)
    {
        if (addr < 0x80000008u || (addr & 3u) != 0) return false;

        var w = m.ReadU32(addr - 8);
        var op = w >> 26;
        if (op == 3) return true;
        if (op == 0 && (w & 0x3Fu) == 9) return true;
        return op == 1 && ((w >> 16) & 0x1Fu) is 0x10 or 0x11;
    }

    // one function wrapped by a game patch: Around(context, memory, the function itself)
    public static readonly Dictionary<uint, Action<CpuContext, IMemory, Action<CpuContext, IMemory>>> Arounds = new();

    public static void Call(CpuContext c, IMemory m, uint addr)
    {
        if (BiosKernel.TryDispatch(c, m, addr)) return;

        if (_funcMap.TryGetValue(addr, out var fn))
        {
            // a game patch that runs instead of one function (and calls it itself, maybe more than once)
            if (Arounds.Count > 0 && Arounds.TryGetValue(addr, out var around))
            {
                around(c, m, fn);
                return;
            }
            if (FrameProfile.Enabled)
            {
                FrameProfile.Enter(addr);
                try { fn(c, m); }
                finally { FrameProfile.Exit(addr); }
                return;
            }
            fn(c, m);
            return;
        }

        var cached = Cached(addr);
        if (cached != addr && _funcMap.TryGetValue(cached, out fn))
        {
            fn(c, m);
            return;
        }
        
        if (IsReturnSite(m, addr)) return;

        if (!Tolerant) throw new InvalidOperationException($"unmapped call: 0x{addr:X8}");

        lock (_reported)
            if (_reported.Add(addr))
                Console.WriteLine($"[Dispatcher] skipped an unmapped call to 0x{addr:X8}");

        c.V0 = 0u;
    }

    private static void Rebuild()
    {
        _funcMap.Clear();
        lock (_active)
        {
            foreach (var name in _active)
            foreach (var (addr, fn) in _registry[name].Functions)
                _funcMap[addr] = fn;
        }
    }
}
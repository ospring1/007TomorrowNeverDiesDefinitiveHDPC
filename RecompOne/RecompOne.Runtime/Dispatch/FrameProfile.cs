namespace RecompOne.Runtime.Dispatch;

// RECOMPONE_FRAME_PROFILE=hexaddr (diagnostics; default the level05 frame function 0x8002DA2C): for every
// direct call the game's frame function makes (keyed by address and by which occurrence in the frame it is),
// counts GTE operations and RAM writes, splitting the writes between pages the GPU later reads as primitives
// (drawing) and every other page (game state). Printed after 120 frames: the map of which steps of a frame
// only draw and which change the game.
internal static class FrameProfile
{
    public static readonly bool Enabled;
    private static readonly uint Main = 0x8002DA2Cu;

    static FrameProfile()
    {
        var v = Environment.GetEnvironmentVariable("RECOMPONE_FRAME_PROFILE");
        if (string.IsNullOrEmpty(v)) return;
        Enabled = true;
        if (v.Length > 2 && uint.TryParse(v.StartsWith("0x") ? v[2..] : v, System.Globalization.NumberStyles.HexNumber, null, out var a))
            Main = a;
    }

    private sealed class Step
    {
        public uint Addr;
        public int Nth;
        public long Calls, Gte, Writes, Ticks;
        public readonly HashSet<uint> Pages = [];
        public int FirstOrder = int.MaxValue;
    }

    private static int _depth;
    private static int _mainDepth = -1;
    private static Step? _cur;
    private static int _order;
    private static readonly Dictionary<uint, int> _nth = [];
    private static readonly Dictionary<(uint, int), Step> _steps = [];
    private static readonly HashSet<uint> _gpuPages = [];
    private static int _frames;
    private static bool _done;

    private static long _lastFrame = -1;
    private static long _curStart;
    private static bool _sawMain;

    public static void Enter(uint addr)
    {
        if (_done) return;
        var gf = Hardware.Controller.GameFrame;
        if (gf != _lastFrame)
        {
            // a new game frame: occurrences counted again
            _lastFrame = gf;
            _nth.Clear();
            _order = 0;
            var saw = _sawMain;
            _sawMain = false;
            if ((_mainDepth >= 0 || saw) && Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal))
            {
                // the opening first (not measured), then 120 frames of play
                if (++_frames == 250) { _steps.Clear(); _gpuPages.Clear(); }
                if (_frames == 370) { _frames = 120; Dump(); }
            }
        }
        if (addr == Main && _mainDepth < 0)
        {
            _mainDepth = _depth;
            _sawMain = true;
            _order = 0;
            _nth.Clear();
        }
        else if (_mainDepth >= 0 && _depth == _mainDepth + 1)
        {
            _nth.TryGetValue(addr, out var n);
            _nth[addr] = n + 1;
            if (!_steps.TryGetValue((addr, n), out var s)) _steps[(addr, n)] = s = new Step { Addr = addr, Nth = n };
            s.Calls++;
            s.FirstOrder = Math.Min(s.FirstOrder, _order++);
            _cur = s;
            _curStart = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        _depth++;
    }

    public static void Exit(uint addr)
    {
        if (_done) return;
        _depth--;
        if (_mainDepth >= 0 && _depth == _mainDepth + 1 && _cur != null)
        {
            _cur.Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - _curStart;
            _cur = null;
        }
        if (addr == Main && _depth == _mainDepth)
        {
            _mainDepth = -1;
            _cur = null;
        }
    }

    public static void Write(uint phys)
    {
        var s = _cur;
        if (s == null) return;
        s.Writes++;
        s.Pages.Add(phys >> 10);
    }

    public static void GteOp()
    {
        if (_cur != null) _cur.Gte++;
    }

    public static void GpuRead(uint addr, int words)
    {
        if (!Enabled || _done) return;
        var a = (addr & 0x1FFFFFu) >> 10;
        var b = ((addr & 0x1FFFFFu) + (uint)words * 4u) >> 10;
        for (var p = a; p <= b; p++) _gpuPages.Add(p);
    }

    private static void Dump()
    {
        _done = true;
        Console.WriteLine($"[profile] frame function 0x{Main:X8}, {_frames} frames; per step: calls/frame, GTE/frame, writes/frame, pages (gpu/state)");
        foreach (var s in _steps.Values.OrderBy(s => s.FirstOrder))
        {
            var gpu = s.Pages.Count(p => _gpuPages.Contains(p));
            var state = s.Pages.Where(p => !_gpuPages.Contains(p)).OrderBy(p => p).Take(6).Select(p => $"{0x80000000u | (p << 10):X8}");
            Console.WriteLine($"[profile] 0x{s.Addr:X8}#{s.Nth} calls={s.Calls / (double)_frames:F2} ms={s.Ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _frames:F2} gte={s.Gte / (double)_frames:F0} " +
                              $"writes={s.Writes / (double)_frames:F0} pages gpu={gpu} state={s.Pages.Count - gpu} [{string.Join(" ", state)}]");
        }
    }
}

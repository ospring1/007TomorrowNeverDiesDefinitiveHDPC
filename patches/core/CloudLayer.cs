using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;
using Geometry = RecompOne.Runtime.Hle.NativeGeometry;
using NativeVertex = RecompOne.Runtime.Hle.NativeVertex;

namespace TomorrowNeverDies;

// The cloud layer with the decoupled rendering (TND_RENDER_REPLAY=1): exact corners and a smooth drift.
// The clouds are a 9x9 grid of points laid out around the camera (level05: projected by 0x80080CB8, records of
// 0x10 bytes from [0x8012D1A4], screen word at +8; x of the first column = [0x800C6EBC] + [0x800C7138] + the
// camera's x, columns 2040 apart) and drawn as one textured quad per cell (0x80080FF8, packets of 0x28 bytes
// copied from the records' screen words; u = [0x800C7132] .. +63 across a cell, along x).
//
// Exact corners (TND_SKY_ANCHORS=0 turns it off): the projector stores each screen word through the stack, so no
// 3D point stays with the record and the renderer could only find it by the screen word: in the in-between views
// ~13% of the corners missed it (another point on the same word, or the exact point just over a pixel from the
// rounded word), in the game's own frames ~80%, so the sky moved in whole console pixels while turning and jumped
// at every game frame. Each record's 3D point is taken as it is projected and given to the packets' corners by
// their address.
//
// Smooth drift (TND_CLOUD_DRIFT=0 turns it off): the clouds drift by one whole texel (u + 1) when the drawing finds
// the vertical-blank count [[0x800E2158]+0x34] at 4 or more (then cleared): one texel every 6 vertical blanks,
// a ~4-pixel step every 1/10 s at 240 Hz. And the count is raised by the interrupt, so a view (drawn from the
// copy of the memory) could see another count than the game's frame: a texel forward and back. Here the drift is
// a continuous phase: the game's frames keep their own u and count (the next step is foreseen), the views take the
// phase between the two game frames; the whole texels go to u and the fraction moves the grid along x by that much
// of a texel (2040/63 units).
public static class CloudLayer
{
    private sealed class Layout(uint project, uint draw, uint gridPtr, uint colsAddr, uint rowsAddr, uint bufFlag, uint bufA,
        uint bufB, uint countAddr, uint u, uint gridX, uint game)
    {
        public readonly uint Project = project, Draw = draw, GridPtr = gridPtr, ColsAddr = colsAddr, RowsAddr = rowsAddr;
        public readonly uint BufFlag = bufFlag, BufA = bufA, BufB = bufB, CountAddr = countAddr;
        public readonly uint U = u, GridX = gridX, Game = game;
    }

    // the packet buffer: [BufA] while [BufFlag] != 0, else [BufB]; the number of cells drawn ends up in CountAddr
    private static readonly Layout Level05 = new(0x80080CB8u, 0x80080FF8u, 0x8012D1A4u, 0x8012D0B0u, 0x8012D0B4u,
        0x800EA5D0u, 0x8012BE90u, 0x8012B874u, 0x800C712Cu, 0x800C7132u, 0x800C6EBCu, 0x800E2158u);

    private static readonly Dictionary<string, Layout> Levels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["level05"] = Level05,
        ["level05_ptbr"] = Level05,
    };

    private static readonly bool Anchors = Environment.GetEnvironmentVariable("TND_SKY_ANCHORS") != "0";
    private static readonly bool Drift = Environment.GetEnvironmentVariable("TND_CLOUD_DRIFT") != "0";
    private static readonly float DriftSign = Environment.GetEnvironmentVariable("TND_CLOUD_DRIFT_SIGN") == "-1" ? -1f : 1f;
    private const float UnitsPerTexel = 2040f / 63f;
    private static readonly bool Log = Environment.GetEnvironmentVariable("TND_CLOUD_LOG") == "1";
    private static int _logs;
    private const int CountAt = 4; // the drawing steps the drift once the count reaches this

    private static readonly List<NativeVertex> Projected = [];
    private static readonly Dictionary<uint, NativeVertex> ByWord = new();
    private static readonly HashSet<uint> Twice = [];
    public static long Given, Missed;

    // the drift phase (texels, unwrapped) at the last two game frames, and what the current drawing uses
    private static double _phase, _phasePrev, _texel, _rate;
    private static bool _hasPhase;
    private static int _drawU = -1;
    private static bool _gameSteps;

    public static void Register()
    {
        if (Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") != "1" || (!Anchors && !Drift)) return;
        SaveState.Loaded += () => _hasPhase = false;
        foreach (var l in Levels.Values.Distinct())
        {
            Chain(l.Project, (c, m, original) =>
            {
                if (!Levels.TryGetValue(Dispatcher.LastOverlayName, out var lv) || lv != l) { original(c, m); return; }
                Project(c, m, original, l);
            });
            Chain(l.Draw, (c, m, original) =>
            {
                if (!Levels.TryGetValue(Dispatcher.LastOverlayName, out var lv) || lv != l) { original(c, m); return; }
                Draw(c, m, original, l);
            });
        }
    }

    private static void Chain(uint address, Action<CpuContext, IMemory, Action<CpuContext, IMemory>> hook)
    {
        Dispatcher.Arounds.TryGetValue(address, out var earlier);
        Dispatcher.Arounds[address] = earlier == null
            ? hook
            : (c, m, original) => hook(c, m, (c2, m2) => earlier(c2, m2, original));
    }

    private static uint CountAddress(IMemory m, Layout l)
    {
        var game = m.ReadU32(l.Game);
        return (game & 0x1FFFFFFFu) < 0x00200000u ? game + 0x34u : 0u;
    }

    // the phase this drawing shows; sets the u the cells get (_drawU) and returns the fraction of a texel
    private static float Phase(IMemory m, Layout l)
    {
        var countAt = CountAddress(m, l);
        if (countAt == 0) { _drawU = -1; return 0f; }
        if (!RenderReplay.InView)
        {
            // the game's frame: what its drawing will do with the count and u it finds
            // (the count rises unevenly, 1 to 3 a frame: the phase runs at the drift's mean speed instead, measured
            // from the game's own steps, and is only kept within the whole texel the game shows)
            int u = m.ReadU8(l.U), count = m.ReadU16(countAt);
            _gameSteps = count >= CountAt;
            var shown = _gameSteps ? u + 1 : u;
            if (!_hasPhase)
            {
                _texel = shown;
                _phase = _phasePrev = shown;
                _rate = 1.0 / 3.0;
                _hasPhase = true;
            }
            else
            {
                var d = shown - (_texel - 64 * Math.Floor(_texel / 64.0));
                d -= 64 * Math.Round(d / 64.0); // u wraps at 64
                _texel += d;
                _rate += ((d > 0 ? d : 0) - _rate) * 0.05; // texels per game frame, averaged
                _phasePrev = _phase;
                var next = _phase + _rate;
                if (next < _texel) next = _texel;                 // the game stepped first
                if (next > _texel + 0.98) next = _texel + 0.98;   // ahead of the game's step: wait for it
                if (Math.Abs(next - _phase) > 2) _phasePrev = next; // (a jump: no sliding across it)
                _phase = next;
            }
            _drawU = -1; // (its own u and count stay)
            return (float)(_phase - Math.Floor(_phase));
        }
        if (!_hasPhase) { _drawU = -1; return 0f; }
        var p = _phasePrev + (_phase - _phasePrev) * RenderReplay.ViewT;
        var whole = Math.Floor(p);
        _drawU = (int)(((long)whole % 64 + 64) % 64);
        return (float)(p - whole);
    }

    private static void Project(CpuContext c, IMemory m, Action<CpuContext, IMemory> original, Layout l)
    {
        // the drift's fraction of a texel: the grid moves along x by as much
        var shift = 0;
        if (Drift)
        {
            var frac = Phase(m, l);
            shift = (int)MathF.Round(-DriftSign * frac * UnitsPerTexel);
        }
        var gx = m.ReadU16(l.GridX);
        if (shift != 0) m.WriteU16(l.GridX, (ushort)(gx + shift));
        if (Log && _logs < 400 && Environment.TickCount64 - Dispatcher.LastOverlayTicks > 15000)
        {
            _logs++;
            var countAt = CountAddress(m, l);
            Console.WriteLine($"[cloud] {(RenderReplay.InView ? $"view t={RenderReplay.ViewT:F2}" : "GAME      ")} u={m.ReadU8(l.U)} count={(countAt != 0 ? m.ReadU16(countAt) : -1)} " +
                              $"phase {_phasePrev:F2}->{_phase:F2} drawU={_drawU} steps={_gameSteps} shift={shift} camx={(int)m.ReadU32(0x800EA234u)} gridx={(short)gx}");
        }

        Projected.Clear();
        var before = Geometry.StoreHook;
        if (Anchors)
            Geometry.StoreHook = a =>
            {
                before?.Invoke(a);
                if (Geometry.TryPeek(a, m.ReadU32(a), out var v)) Projected.Add(v);
                else Projected.Add(new NativeVertex(new(float.NaN), default, 0));
            };
        try { original(c, m); }
        finally
        {
            Geometry.StoreHook = before;
            if (shift != 0) m.WriteU16(l.GridX, gx);
        }

        ByWord.Clear();
        Twice.Clear();
        if (!Anchors) return;
        var grid = m.ReadU32(l.GridPtr);
        int cols = (int)m.ReadU32(l.ColsAddr) + 1, rows = (int)m.ReadU32(l.RowsAddr) + 1;
        if ((grid & 0x1FFFFFFFu) >= 0x00200000u || cols <= 0 || rows <= 0 || cols * rows != Projected.Count) return;
        for (var i = 0; i < Projected.Count; i++)
        {
            var v = Projected[i];
            if (!float.IsFinite(v.Camera.Z) || v.Camera.Z <= 0f) continue;
            var word = m.ReadU32(grid + (uint)i * 0x10u + 8u);
            // (two points on one word: neither is given)
            if (!Twice.Contains(word) && !ByWord.TryAdd(word, v))
            {
                ByWord.Remove(word);
                Twice.Add(word);
            }
        }
    }

    private static void Draw(CpuContext c, IMemory m, Action<CpuContext, IMemory> original, Layout l)
    {
        if (Drift && CountAddress(m, l) is var countAt and not 0)
        {
            if (_drawU >= 0)
            {
                // a view: the phase's u, and no step of its own
                m.WriteU8(l.U, (byte)_drawU);
                m.WriteU16(countAt, 0);
            }
            else if (!RenderReplay.InView)
            {
                // the game's frame: the step foreseen when the grid was laid out (the count may have moved since)
                var count = m.ReadU16(countAt);
                if (_gameSteps && count < CountAt) m.WriteU16(countAt, CountAt);
                else if (!_gameSteps && count >= CountAt) m.WriteU16(countAt, CountAt - 1);
            }
        }

        var packets = m.ReadU32(m.ReadU32(l.BufFlag) != 0 ? l.BufA : l.BufB);
        original(c, m);
        if (ByWord.Count == 0 || (packets & 0x1FFFFFFFu) >= 0x00200000u) return;
        var count2 = (int)m.ReadU32(l.CountAddr);
        if (count2 <= 0 || count2 > 256) return;
        for (var k = 0; k < count2; k++)
        {
            var p = packets + (uint)k * 0x28u;
            for (var corner = 0u; corner < 4u; corner++)
            {
                var a = p + 8u + corner * 8u;
                var word = m.ReadU32(a);
                if (ByWord.TryGetValue(word, out var v))
                {
                    Geometry.Store(a, word, in v);
                    Given++;
                }
                else Missed++;
            }
        }
        ByWord.Clear();
    }
}

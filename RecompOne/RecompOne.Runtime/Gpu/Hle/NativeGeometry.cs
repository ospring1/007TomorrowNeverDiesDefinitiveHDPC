using System.Numerics;

namespace RecompOne.Runtime.Hle;

//servers for sending float data for the gpu for the game patches

public readonly record struct NativeVertex(Vector3 Camera, Vector2 Screen, int Transform)
{
    public bool IgnoreDepth { get; init; }
}

public readonly record struct SceneLight(Vector3 Position, Vector3 Color, float Radius);

public static class NativeGeometry
{
    private static readonly Lock LightGate = new();
    private static List<SceneLight> _lights = [];
    private static List<SceneLight> _finishedLights = [];

    internal readonly record struct Entry(uint Word, NativeVertex Vertex);
    private static readonly Dictionary<uint, Entry> Vertices = new();
    private static Dictionary<uint, NativeVertex> _anchors = new();
    private static Dictionary<uint, NativeVertex> _staleAnchors = new();
    private static Dictionary<uint, NativeVertex> _olderAnchors = new();
    public static long OlderHits;
    private static HashSet<uint> _conflicts = [];
    private static HashSet<uint> _staleConflicts = [];
    private static HashSet<uint> _olderConflicts = [];
    private const float AnchorTolerance = 0.01f;
    private static bool _enabled;
    public static bool DepthBuffer { get; set; }
    
    public static bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (value) return;
            Vertices.Clear();
            _anchors.Clear();
            _staleAnchors.Clear();
            _conflicts.Clear();
            _staleConflicts.Clear();
            _olderAnchors.Clear();
            _olderConflicts.Clear();
            lock (LightGate)
            {
                _lights.Clear();
                _finishedLights.Clear();
            }
        }
    }

    public static void Light(in SceneLight light)
    {
        if (Enabled) _lights.Add(light);
    }

    public static void SnapshotLights(List<SceneLight> into)
    {
        into.Clear();
        lock (LightGate) into.AddRange(_finishedLights);
    }

    public static bool HasAnchors => _anchors.Count > 0 || _staleAnchors.Count > 0;

    // Games that project a model's vertices into a table and then copy the screen words into the
    // primitives lose the address link; with this on, every projection is also indexed by its screen
    // word and a primitive vertex without an address match is resolved through it (ambiguous words,
    // two different points on the same pixel, are skipped).
    public static bool AnchorFallback { get; set; }

    // diagnostics
    public static long AnchorHits, AnchorMisses, AnchorConflicts, AddressHits, Stores;
    public static int AnchorCount => _anchors.Count + _staleAnchors.Count;

    // Games that draw each frame into its own part of video memory with a zero drawing offset add the
    // area's top to the projected words when building primitives (007: 240 for the lower half): a missed
    // word is looked up again that much higher (rowShift), and the primitive vertex keeps the difference.
    public static long AnchorShiftHits;

    public static bool TryAnchorWord(uint word, out NativeVertex vertex) => TryAnchorWord(word, 0, out vertex, out _);

    public static bool TryAnchorWord(uint word, int rowShift, out NativeVertex vertex, out int shiftY)
    {
        shiftY = 0;
        if (!AnchorFallback || !Enabled)
        {
            vertex = default;
            return false;
        }

        if (MissLog)
        {
            if (_anchors.ContainsKey(word)) _genCur++;
            if (_staleAnchors.ContainsKey(word)) _genStale++;
            if (_olderAnchors.TryGetValue(word, out var o)) { _genOlder++; if (_staleAnchors.TryGetValue(word, out var st)) { if (Same(in o, in st)) _genBothSame++; else _genBothDiff++; } }
            _genTotal++;
        }
        // primitives can be drawn after the flip that moved this frame's anchors to the stale set
        var found = TryAnchor((short)word, (short)(word >> 16), out vertex);
        if (!found && rowShift > 0 && (short)(word >> 16) >= rowShift / 2 &&
            TryAnchor((short)word, (short)(word >> 16) - rowShift, out vertex))
        {
            found = true;
            shiftY = rowShift;
            AnchorShiftHits++;
        }
        if (!found)
        {
            if (_conflicts.Contains(word) || _staleConflicts.Contains(word)) AnchorConflicts++;
            else
            {
                AnchorMisses++;
                if (MissLog && (_olderAnchors.ContainsKey(word) || (rowShift > 0 && _olderAnchors.ContainsKey(word - ((uint)rowShift << 16))))) OlderHits++;
                if (MissLog && _missLogs < 400 && AnchorMisses % 50 == 0) LogMiss(word);
            }
            return false;
        }

        // the projected point must be where the word puts it (or beyond it, when the GTE saturated it)
        if (!Fits(vertex.Screen.X, (short)word) || !Fits(vertex.Screen.Y + shiftY, (short)(word >> 16)))
        {
            AnchorConflicts++;
            shiftY = 0;
            return false;
        }

        AnchorHits++;
        return float.IsFinite(vertex.Camera.Z) && vertex.Camera.Z > 0f;
    }

    // diagnostics: why a screen word finds no 3D point
    public static string Explain(uint word)
    {
        int x = (short)word, y = (short)(word >> 16);
        var s = $"({x},{y})";
        if (_conflicts.Contains(word)) s += " conflict";
        if (_staleConflicts.Contains(word)) s += " staleConflict";
        if (_anchors.TryGetValue(word, out var a)) s += $" cur=({a.Screen.X:F1},{a.Screen.Y:F1} z{a.Camera.Z:F0})";
        if (_staleAnchors.TryGetValue(word, out var b)) s += $" stale=({b.Screen.X:F1},{b.Screen.Y:F1} z{b.Camera.Z:F0})";
        if (_olderAnchors.TryGetValue(word, out var o)) s += $" older=({o.Screen.X:F1},{o.Screen.Y:F1} z{o.Camera.Z:F0})";
        var best = int.MaxValue;
        foreach (var key in _anchors.Keys)
        {
            var d = Math.Abs((short)key - x) + Math.Abs((short)(key >> 16) - y);
            if (d < best) best = d;
        }
        return s + $" nearestCur={best} n={_anchors.Count}";
    }

    // how far the exact point may lie from its rounded screen word (the GTE's division is off by a little more
    // than a pixel at times: the sky's points at the screen's sides); RECOMPONE_ANCHOR_FIT overrides it
    private static readonly float FitTolerance = float.TryParse(Environment.GetEnvironmentVariable("RECOMPONE_ANCHOR_FIT"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ft) ? ft
        // (1.5 measured with the decoupled rendering; the stable 20 fps mode keeps whole-pixel corners: 1)
        : Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") == "1" ? 1.5f : 1f;

    private static bool Fits(float projected, int word) =>
        MathF.Abs(projected - word) <= FitTolerance ||(word <= -1024 && projected <= -1023f) || (word >= 1023 && projected >= 1022f);

    // RECOMPONE_ANCHOR_LOG=1 (diagnostics): for a missed screen word, the nearest projected point
    private static readonly bool MissLog = Environment.GetEnvironmentVariable("RECOMPONE_ANCHOR_LOG") == "1";
    private static int _missLogs, _frameLogs;

    private static void LogMiss(uint word)
    {
        if (!RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) ||
            Environment.TickCount64 - RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayTicks < 15000) return;
        _missLogs++;
        int x = (short)word, y = (short)(word >> 16);
        var best = int.MaxValue;
        var found = "";
        foreach (var (set, name) in new[] { (_anchors, "cur"), (_staleAnchors, "stale") })
        foreach (var key in set.Keys)
        {
            int dx = (short)key - x, dy = (short)(key >> 16) - y;
            var d = Math.Abs(dx) + Math.Abs(dy);
            if (d >= best) continue;
            best = d;
            found = $"{name} d=({dx},{dy})";
        }
        var up = TryAnchor(x, y + 240, out _);
        var down = TryAnchor(x, y - 240, out _);
        Console.WriteLine($"[anchormiss] ({x},{y}) +240={up} -240={down} n={_anchors.Count}/{_staleAnchors.Count} nearest {found} conflicts={_conflicts.Count}/{_staleConflicts.Count}");
    }

    // ---- depth near a screen point, from the projected points of the last frames ----
    // 1/z weighted by inverse distance over the points within EstimateReach pixels (16 px cells)
    private const int EstimateCell = 16;
    private const float EstimateReach = 40f;
    private static readonly Dictionary<int, List<Vector3>> DepthGrid = new();
    private static bool _gridDirty = true;

    public static bool EstimateDepth(int x, int y, out float z)
    {
        z = 0f;
        if (!Enabled) return false;
        if (_gridDirty) BuildDepthGrid();
        int cx = Floor(x), cy = Floor(y);
        float sum = 0f, weights = 0f;
        for (var gy = cy - 3; gy <= cy + 3; gy++)
        for (var gx = cx - 3; gx <= cx + 3; gx++)
        {
            if (!DepthGrid.TryGetValue(GridKey(gx, gy), out var list)) continue;
            foreach (var p in list)
            {
                var d = MathF.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y));
                if (d > EstimateReach) continue;
                var w = 1f / (d + 1f);
                sum += w * p.Z;
                weights += w;
            }
        }
        if (weights <= 0f || sum <= 0f) return false;
        z = weights / sum;
        return float.IsFinite(z) && z > 0f;

        static int Floor(int v) => (int)MathF.Floor(v / (float)EstimateCell);
    }

    private static int GridKey(int gx, int gy) => (gx & 0xFFFF) | (gy << 16);

    private static void BuildDepthGrid()
    {
        _gridDirty = false;
        foreach (var list in DepthGrid.Values) list.Clear();
        foreach (var set in new[] { _anchors, _staleAnchors, _olderAnchors })
        foreach (var (word, vertex) in set)
        {
            if (!(vertex.Camera.Z > 0f) || vertex.IgnoreDepth) continue;
            int x = (short)word, y = (short)(word >> 16);
            if (x <= -1024 || x >= 1023 || y <= -1024 || y >= 1023) continue;
            var key = GridKey((int)MathF.Floor(x / (float)EstimateCell), (int)MathF.Floor(y / (float)EstimateCell));
            if (!DepthGrid.TryGetValue(key, out var list)) DepthGrid[key] = list = [];
            list.Add(new Vector3(x, y, 1f / vertex.Camera.Z));
        }
    }

    public static void Anchor(uint word, in NativeVertex vertex)
    {
        if (!Enabled) return;
        _gridDirty = true;
        if (_anchors.TryGetValue(word, out var existing) && !Same(in existing, in vertex))
        {
            if (_conflicts.Add(word)) AddCandidate(_multi, word, in existing);
            AddCandidate(_multi, word, in vertex);
        }
        else if (_conflicts.Contains(word)) AddCandidate(_multi, word, in vertex);
        _anchors[word] = vertex;
    }

    // ---- ambiguous words: every point projected onto them, resolved by the polygon's other corners ----
    // A corner far off the screen is clamped by the GTE to the edge of its range (+-1023/-1024), so many points of
    // the ground share that word: a conflict, the corner had no 3D point and the whole (large, near) ground quad
    // was drawn another way while its corner went in and out of the clamp (the opening's ground "zooming"). The
    // points of such a word are kept; the one next to the polygon's own exact corners is taken, when no other is
    // nearly as close.
    private static Dictionary<uint, List<NativeVertex>> _multi = new(), _staleMulti = new(), _olderMulti = new();
    public static long Resolved;

    private static void AddCandidate(Dictionary<uint, List<NativeVertex>> into, uint word, in NativeVertex v)
    {
        if (!into.TryGetValue(word, out var list)) into[word] = list = [];
        if (list.Count < 32) list.Add(v);
    }

    // (only with the decoupled rendering, where it was measured: the stable 20 fps mode keeps the console's
    // whole-pixel corners, and some corners given a sub-pixel point there opened cracks between polygons)
    public static readonly bool ResolveEnabled = Environment.GetEnvironmentVariable("RECOMPONE_NO_RESOLVE") != "1" &&
                                                 Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") == "1";

    // the point on this word nearest to `near` (camera space), if it lies within `reach` and is the only one there
    public static bool TryResolve(uint word, ReadOnlySpan<Vector3> near, float reach, int transform, out NativeVertex vertex)
    {
        vertex = default;
        if (!Enabled || !ResolveEnabled) return false;
        int x = (short)word, y = (short)(word >> 16);
        var cands = Candidates;
        cands.Clear();
        for (var g = 0; g < 3; g++)
        {
            if (g == 2 && (Legacy || !OlderAnchors)) continue;
            var (single, multi) = g switch { 0 => (_anchors, _multi), 1 => (_staleAnchors, _staleMulti), _ => (_olderAnchors, _olderMulti) };
            if (multi.TryGetValue(word, out var list))
                foreach (var c in list)
                    if (c.Camera.Z > 0f && FitsWord(in c, x, y)) cands.Add(c);
            if (single.TryGetValue(word, out var s) && s.Camera.Z > 0f && FitsWord(in s, x, y)) cands.Add(s);
        }
        if (cands.Count == 0) { Why(word, "none"); return false; }
        // the polygon's own transform first (an enemy's foot on the ground's corner is projected with its own)
        if (transform != int.MinValue && cands.Exists(c => c.Transform == transform)) cands.RemoveAll(c => c.Transform != transform);
        var best = float.MaxValue;
        var pick = -1;
        for (var i = 0; i < cands.Count; i++)
        {
            var d = Sum(cands[i].Camera, near);
            if (d < best) { best = d; pick = i; }
        }
        if (best > reach) { Why(word, $"far best={best:F0} reach={reach:F0} n={cands.Count}"); return false; }
        // no other point nearly as close (the same point seen in several generations counts once)
        var chosen = cands[pick];
        for (var i = 0; i < cands.Count; i++)
        {
            var c = cands[i];
            // (the same point a frame apart counts as the same)
            if (Vector3.Distance(c.Camera, chosen.Camera) < 0.1f * best / near.Length) continue;
            if (Sum(c.Camera, near) < best * 1.25f) { Why(word, $"rival best={best:F0} other={Sum(c.Camera, near):F0} n={cands.Count}"); return false; }
        }
        vertex = chosen;
        Resolved++;
        return true;
    }

    private static readonly List<NativeVertex> Candidates = [];
    private static readonly bool WhyLog = Environment.GetEnvironmentVariable("RECOMPONE_RESOLVE_LOG") == "1";
    private static int _whyLogs;
    private static void Why(uint word, string reason)
    {
        if (WhyLog && _whyLogs++ < 80 && Explain(word) is var e && !e.Contains(" z-")) Console.WriteLine($"[resolve] {reason} {e}");
    }

    private static float Sum(Vector3 p, ReadOnlySpan<Vector3> near)
    {
        var s = 0f;
        foreach (var q in near) s += Vector3.Distance(p, q);
        return s;
    }

    private static bool FitsWord(in NativeVertex v, int x, int y)
    {
        // (with one axis clamped the GTE's other one is off by a little more)
        var clamped = x <= -1024 || x >= 1023 || y <= -1024 || y >= 1023;
        // (and the further off the screen, the more: up to ~2 pixels at 900)
        var tol = clamped ? 4f : FitTolerance + Math.Max(0, Math.Max(Math.Abs(x), Math.Abs(y)) - 512) / 150f;
        bool Axis(float p, int w) => MathF.Abs(p - w) <= tol || (w <= -1024 && p <= -1023f) || (w >= 1023 && p >= 1022f);
        return Axis(v.Screen.X, x) && Axis(v.Screen.Y, y);
    }

    public static bool TryAnchor(int x, int y, out NativeVertex vertex)
    {
        var word = (uint)(ushort)x | (uint)(ushort)y << 16;
        if (_conflicts.Contains(word) || _staleConflicts.Contains(word))
        {
            vertex = default;
            return false;
        }

        // TND_LEGACY_ANCHORS=1: this frame and the previous one only (no third generation)
        var current = _anchors.TryGetValue(word, out vertex);
        var found = current;
        if (_staleAnchors.TryGetValue(word, out var stale))
        {
            if (!found) vertex = stale;
            else if (!Same(in vertex, in stale)) return false;
            found = true;
        }
        if (Legacy) return found;

        // a third generation: games that project part of a frame (the ground) before the flip of the
        // previous frame is reported draw it two flips later
        if (!OlderAnchors || _olderConflicts.Contains(word) || !_olderAnchors.TryGetValue(word, out var older)) return found;
        if (!found)
        {
            vertex = older;
            return true;
        }

        return Same(in vertex, in older);
    }

    // (the reprojection needs every scenery corner's 3D point: with the legacy anchors the terrain, sky and
    // far forest had none and were only turned with the camera, stepping back at every logic frame)
    // With the decoupled rendering the game's own frames (shown during the opening's iris) draw the ground two
    // flips after projecting it: cut off from that generation, ~96% of their corners were whole pixels and the
    // ground and mountains trembled in the opening. So they look there too; the in-between views do not (the
    // older generation is an earlier view there: the still picture trembled with it).
    private static readonly bool LegacyBase = Environment.GetEnvironmentVariable("TND_LEGACY_ANCHORS") == "1" &&
                                              Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT") != "1";
    private static readonly bool ReplayMode = Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") == "1";
    public static bool Legacy => LegacyBase && !(ReplayMode && RecompOne.Runtime.Gpu.Parity == 2);

    // the stable mode's whole-pixel corners on the lower-half frames (the iris "V" and the scenery tremble):
    // kept with the reprojection too, which only needs the 3D points the anchors above give
    // (not with the decoupled rendering: every view has its own fresh 3D points; whole pixels on every other
    // game frame made the sky jump between precise and rounded each 1/20 s)
    public static readonly bool LegacyRaster = Environment.GetEnvironmentVariable("TND_LEGACY_ANCHORS") == "1" &&
                                               Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") != "1";
    // ---- which frame's scenery is being drawn: votes since the last flip ----
    private static readonly Dictionary<int, int> SceneryVotes = new();
    private static int _leader, _leaderVotes;

    private static int SceneryLeader() => _leaderVotes >= 12 ? _leader : 0;

    private static void VoteScenery(int serial)
    {
        var votes = SceneryVotes.GetValueOrDefault(serial) + 1;
        SceneryVotes[serial] = votes;
        if (votes > _leaderVotes)
        {
            _leader = serial;
            _leaderVotes = votes;
        }
    }
    public static bool OlderAnchors { get; set; }

    private static bool Same(in NativeVertex a, in NativeVertex b)
    {
        return Vector3.Distance(a.Camera, b.Camera) <= MathF.Max(a.Camera.Z, b.Camera.Z) * AnchorTolerance;
    }

    private static long _frameHits, _frameMisses, _frameOlder, _frameShift;
    private static int _genCur, _genStale, _genOlder, _genTotal, _genBothSame, _genBothDiff;

    public static void EndFrame()
    {
        SceneryVotes.Clear();
        _leader = _leaderVotes = 0;
        _gridDirty = true;
        if (MissLog && RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) && Environment.TickCount64 - RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayTicks > 13000 && _frameLogs++ < 60)
            Console.WriteLine($"[anchorframe] cur={_anchors.Count} stale={_staleAnchors.Count} hits={AnchorHits - _frameHits} misses={AnchorMisses - _frameMisses} older={OlderHits - _frameOlder} shift={AnchorShiftHits - _frameShift} exact cur/stale/older={_genCur}/{_genStale}/{_genOlder} of {_genTotal} both same/diff={_genBothSame}/{_genBothDiff}");
        _genBothSame = _genBothDiff = 0;
        _genCur = _genStale = _genOlder = _genTotal = 0;
        _frameOlder = OlderHits;
        _frameShift = AnchorShiftHits;
        _frameHits = AnchorHits;
        _frameMisses = AnchorMisses;
        (_olderAnchors, _staleAnchors, _anchors) = (_staleAnchors, _anchors, _olderAnchors);
        _anchors.Clear();
        (_olderConflicts, _staleConflicts, _conflicts) = (_staleConflicts, _conflicts, _olderConflicts);
        _conflicts.Clear();
        (_olderMulti, _staleMulti, _multi) = (_staleMulti, _multi, _olderMulti);
        _multi.Clear();
        lock (LightGate)
        {
            (_lights, _finishedLights) = (_finishedLights, _lights);
            _lights.Clear();
        }
    }
    
    // the 3D points the GPU will look up for the frame being drawn, saved and put back around a frame drawn
    // again in between (decoupled rendering), so the game's own frame keeps its points
    public sealed class State
    {
        internal readonly Dictionary<uint, Entry> Vertices = new();
        internal readonly Dictionary<uint, NativeVertex> Anchors = new();
        internal readonly HashSet<uint> Conflicts = [];
        internal readonly Dictionary<uint, List<NativeVertex>> Multi = new();
    }

    public static void Save(State into)
    {
        into.Vertices.Clear();
        foreach (var kv in Vertices) into.Vertices[kv.Key] = kv.Value;
        into.Anchors.Clear();
        foreach (var kv in _anchors) into.Anchors[kv.Key] = kv.Value;
        into.Conflicts.Clear();
        into.Conflicts.UnionWith(_conflicts);
        into.Multi.Clear();
        foreach (var kv in _multi) into.Multi[kv.Key] = [.. kv.Value];
    }

    public static void Load(State from)
    {
        Vertices.Clear();
        foreach (var kv in from.Vertices) Vertices[kv.Key] = kv.Value;
        _anchors.Clear();
        foreach (var kv in from.Anchors) _anchors[kv.Key] = kv.Value;
        _conflicts.Clear();
        _conflicts.UnionWith(from.Conflicts);
        _multi.Clear();
        foreach (var kv in from.Multi) _multi[kv.Key] = [.. kv.Value];
    }

    // decoupled rendering: told the address of every projected point stored (to move a layer afterwards)
    public static Action<uint>? StoreHook;

    // a stored point moved on screen by (dx, dy) game pixels: the word in memory and its precise position
    public static void ShiftStored(uint address, float dx, float dy, Memory.IMemory m)
    {
        var key = address & 0x1FFFFFFFu;
        var word = m.ReadU32(address);
        int x = (short)(word & 0xFFFF), y = (short)(word >> 16);
        var nx = (int)MathF.Round(x + dx);
        var ny = (int)MathF.Round(y + dy);
        var nword = (uint)(ushort)nx | ((uint)(ushort)ny << 16);
        m.WriteU32(address, nword);
        if (Vertices.TryGetValue(key, out var e) && e.Word == word)
        {
            var v = e.Vertex;
            Vertices[key] = new Entry(nword, new NativeVertex(v.Camera, v.Screen + new System.Numerics.Vector2(dx, dy), v.Transform));
        }
    }

    public static void Store(uint address, uint word, in NativeVertex vertex)
    {
        if (!Enabled) return;
        Stores++;
        Vertices[address & 0x1FFFFFFFu] = new Entry(word, vertex);
        StoreHook?.Invoke(address); // (after: the hook can peek at the point)
    }
    
    public static void Store(uint address, uint word, Vector3 camera, Vector2 screen, int transform)
    {
        var vertex = new NativeVertex(camera, screen, transform);
        Store(address, word, in vertex);
    }
    
    // the 3D point stored at an address, left in place, also behind the camera (patches that fix projections)
    public static bool TryPeek(uint address, uint word, out NativeVertex vertex)
    {
        vertex = default;
        if (!Enabled || !Vertices.TryGetValue(address & 0x1FFFFFFFu, out var entry) || entry.Word != word) return false;
        vertex = entry.Vertex;
        return float.IsFinite(vertex.Camera.X) && float.IsFinite(vertex.Camera.Y) && float.IsFinite(vertex.Camera.Z);
    }

    public static bool TryTake(uint address, uint word, out NativeVertex vertex)
    {
        vertex = default;
        var key = address & 0x1FFFFFFFu;
        if (!Enabled || !Vertices.TryGetValue(key, out var entry) || entry.Word != word)
            return false;
        Vertices.Remove(key);
        AddressHits++;
        vertex = entry.Vertex;
        return float.IsFinite(vertex.Camera.X) && float.IsFinite(vertex.Camera.Y) &&
            float.IsFinite(vertex.Camera.Z) && vertex.Camera.Z > 0f &&
            float.IsFinite(vertex.Screen.X) && float.IsFinite(vertex.Screen.Y);
    }
}

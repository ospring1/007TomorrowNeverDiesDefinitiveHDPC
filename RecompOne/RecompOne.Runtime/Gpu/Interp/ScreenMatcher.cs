using System.Numerics;
using System.Runtime.InteropServices;
using RecompOne.Runtime.Hle;

namespace RecompOne.Runtime.Interp;

// Pairs triangles that have no usable 3D pose with the same triangle of the previous frame, so their
// screen positions can be interpolated. A triangle is recognised by what it looks like (texture page,
// palette and the texture coordinates of its three corners, or its colours when untextured), which does
// not change from frame to frame, and by being close to where it was: the scene's overall motion is
// measured first from triangles that are unique in both frames, then every other triangle is paired with
// the nearest look-alike around its predicted place, one to one.
internal sealed class ScreenMatcher
{
    private const float BaseReach = 24f;
    private const float SizeReach = 0.75f;
    private const float MaxReach = 160f;

    private readonly Dictionary<ulong, List<int>> _byLook = new();
    private readonly Stack<List<int>> _spare = new();
    private int[] _source = [];
    private bool[] _taken = [];
    private readonly List<float> _flowX = [];
    private readonly List<float> _flowY = [];
    private FrameGraph? _current, _previous;
    private int _currentTris = -1, _previousTris = -1;
    private Vector2 _shift;
    private bool[] _fixedTri = [];

    public int Paired { get; private set; }
    public int Candidates { get; private set; }


    public void Build(FrameGraph current, FrameGraph previous)
    {
        if (current == _current && previous == _previous && current.Tris.Count == _currentTris &&
            previous.Tris.Count == _previousTris) return;
        _current = current;
        _previous = previous;
        _currentTris = current.Tris.Count;
        _previousTris = previous.Tris.Count;
        Paired = Candidates = 0;
        // the two frames may be drawn into different halves of video memory (absolute coordinates)
        _shift = current.HasTarget && previous.HasTarget
            ? new Vector2(current.TargetX - previous.TargetX, current.TargetY - previous.TargetY)
            : Vector2.Zero;

        _origin = current.HasTarget ? new Vector2(current.TargetX, current.TargetY) : Vector2.Zero;
        PrepareRotation(current, previous);
        PrepareWorld(current, previous);
        if (_worldReady) UseWorldCamera(current, previous);

        var now = CollectionsMarshal.AsSpan(current.Tris);
        var before = CollectionsMarshal.AsSpan(previous.Tris);
        if (_source.Length < now.Length) _source = new int[now.Length];
        Array.Fill(_source, -1, 0, now.Length);
        if (_taken.Length < before.Length) _taken = new bool[before.Length];
        Array.Clear(_taken, 0, before.Length);

        foreach (var list in _byLook.Values)
        {
            list.Clear();
            _spare.Push(list);
        }
        _byLook.Clear();
        for (var j = 0; j < before.Length; j++)
        {
            var look = Look(in before[j]);
            if (!_byLook.TryGetValue(look, out var list))
            {
                list = _spare.Count > 0 ? _spare.Pop() : [];
                _byLook[look] = list;
            }
            list.Add(j);
        }

        // overall motion from triangles whose look is unique in the previous frame
        _flowX.Clear();
        _flowY.Clear();
        for (var i = 0; i < now.Length; i++)
        {
            if (!_byLook.TryGetValue(Look(in now[i]), out var list) || list.Count != 1) continue;
            var motion = Center(in now[i]) - MapPrevious(Center(in before[list[0]]));
            if (motion.Length() > MaxReach) continue;
            _flowX.Add(motion.X);
            _flowY.Add(motion.Y);
        }
        var flow = Vector2.Zero;
        if (_flowX.Count > 0)
        {
            _flowX.Sort();
            _flowY.Sort();
            flow = new Vector2(_flowX[_flowX.Count / 2], _flowY[_flowY.Count / 2]);
        }
        InterpDiag.FlowX = flow.X;
        InterpDiag.FlowY = flow.Y;
        InterpDiag.FlowSamples = _flowX.Count;

        for (var i = 0; i < now.Length; i++)
        {
            if (!_byLook.TryGetValue(Look(in now[i]), out var list)) continue;
            Candidates++;
            var center = Center(in now[i]);
            var size = Size(in now[i]);
            var reach = MathF.Min(BaseReach + size * SizeReach, MaxReach);
            var best = -1;
            float bestDistance = float.MaxValue, second = float.MaxValue;
            foreach (var j in list)
            {
                if (_taken[j]) continue;
                var predicted = MapPrevious(Center(in before[j])) + flow;
                var distance = Vector2.Distance(center, predicted);
                if (distance < bestDistance)
                {
                    second = bestDistance;
                    bestDistance = distance;
                    best = j;
                }
                else if (distance < second) second = distance;
            }

            if (best < 0) { InterpDiag.NoBest++; continue; }
            if (bestDistance > reach) { InterpDiag.TooFar++; continue; }
            // two look-alikes almost equally close: ambiguous, leave it alone
            if (second < float.MaxValue && second - bestDistance < MathF.Max(2f, bestDistance * 0.5f)) { InterpDiag.Ambiguous++; continue; }
            if (MathF.Abs(Size(in before[best]) - size) > MathF.Max(4f, size * 0.6f)) { InterpDiag.SizeOff++; continue; }

            _taken[best] = true;
            _source[i] = best;
            Paired++;
        }

        // a triangle with a look-alike at exactly the same place last frame did not move (HUD, icons held by
        // the camera): whatever it was paired with, it stays as the game drew it
        if (_fixedTri.Length < now.Length) _fixedTri = new bool[now.Length];
        Array.Clear(_fixedTri, 0, now.Length);
        for (var i = 0; i < now.Length; i++)
        {
            if (_source[i] >= 0 && Still(in before[_source[i]], in now[i])) { _fixedTri[i] = true; continue; }
            if (!_byLook.TryGetValue(Look(in now[i]), out var list) || list.Count > 64) continue;
            foreach (var j in list)
                if (Still(in before[j], in now[i])) { _fixedTri[i] = true; break; }
        }
        // too few pairs: the camera cut to another shot, nothing is interpolated across it
        _cut = Candidates > 50 && Paired * 4 < Candidates;
        IndexSlots(now, current.Transforms.Count + 1);
        CollectWorldMotion(now, before, current.Transforms.Count + 1);
        MatchPoses(now, before, current, current.Transforms.Count + 1);
        CollectCentres(now, current.Transforms.Count + 1);
        GroupModels(current, current.Transforms.Count + 1);
        BuildRigid(now, before, current);
        if (WorldLog && _worldReady && Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks > 13000 && _worldChecks++ < 60) CheckWorld(now, before);
        if (TriDump != null && _rot) DumpTris(now, current);
        if (TurnLog && current.HasView && previous.HasView && _turnLogs < 40) LogTurn(now, before, current, previous);
        BuildFlowGrid(now, before, current, flow);
    }

    // ---- motion field ----
    // Pairs only measure how the scene moves: the screen is split into cells, each cell's motion is the
    // median motion of the pairs in it (neighbouring cells', then the whole screen's when it has too few),
    // and every vertex is moved by the field sampled smoothly at its own place. Vertices shared by
    // neighbouring triangles therefore move exactly alike: no slits between ground tiles or sky pieces,
    // whether a triangle found its partner or not. A paired triangle that clearly moves on its own (a
    // character walking) keeps its own motion.
    private const int GridCols = 16, GridRows = 8;
    private const float CellW = 44f, CellH = 30f;
    private readonly List<float>[] _cellX = CreateCells();
    private readonly List<float>[] _cellY = CreateCells();
    private readonly Vector2[] _cellFlow = new Vector2[GridCols * GridRows];
    private Vector2 _origin;
    private bool _cut;

    private static List<float>[] CreateCells()
    {
        var cells = new List<float>[GridCols * GridRows];
        for (var i = 0; i < cells.Length; i++) cells[i] = [];
        return cells;
    }

    private int Cell(Vector2 center)
    {
        var col = Math.Clamp((int)MathF.Floor((center.X - _origin.X) / CellW), 0, GridCols - 1);
        var row = Math.Clamp((int)MathF.Floor((center.Y - _origin.Y) / CellH), 0, GridRows - 1);
        return row * GridCols + col;
    }

    private void BuildFlowGrid(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before, FrameGraph current, Vector2 global)
    {
        _origin = current.HasTarget ? new Vector2(current.TargetX, current.TargetY) : Vector2.Zero;
        foreach (var list in _cellX) list.Clear();
        foreach (var list in _cellY) list.Clear();
        _flowX.Clear();
        _flowY.Clear();
        if (_independent.Length < now.Length) _independent = new bool[now.Length];
        Array.Clear(_independent, 0, now.Length);
        Array.Clear(_held);
        CollectObjects(now, before, current);
        LearnStillAreas(now, before);
        // with 3D scenery, the field comes from its exactly re-projected corners (no look-alike pairs, no
        // noise: a still camera gives a still field); flat scenery then moves like the 3D around it
        var exact = _worldReady && ExactField(now);
        for (var i = 0; i < now.Length && !exact; i++)
        {
            if (_source[i] < 0) continue;
            // whole 3D objects are handled as one piece (below); the field is for the ground and the rest
            if (ObjectOf(in now[i]) is { } obj && obj.Valid) continue;
            var center = Center(in now[i]);
            var motion = center - MapPrevious(Center(in before[_source[i]]));
            // with the camera turn known, what it does not explain is the object's own motion (a character
            // walking, the player model the camera follows): such triangles keep their own motion and stay
            // out of the field the scenery follows
            if (Independents && _rot && motion.Length() > MathF.Max(IndependentMotion, Size(in now[i]) * 0.2f))
            {
                // only what stays (almost) put on screen while the camera turns is trusted to move on its own:
                // the player model, the held weapon, the HUD's 3D icons. Anything else is a look-alike paired
                // wrongly and follows the scenery.
                var own = center - (Center(in before[_source[i]]) + _shift);
                if (own.Length() < OnScreenMotion)
                {
                    _independent[i] = true;
                    MarkHeld(center);
                }
                continue;
            }
            var cell = Cell(center);
            _cellX[cell].Add(motion.X);
            _cellY[cell].Add(motion.Y);
            _flowX.Add(motion.X);
            _flowY.Add(motion.Y);
        }

        if (_flowX.Count > 0)
        {
            _flowX.Sort();
            _flowY.Sort();
            global = new Vector2(_flowX[_flowX.Count / 2], _flowY[_flowY.Count / 2]);
            InterpDiag.Residual = global.Length();
            // what a plain translation would have left: the motion of the same pairs without the turn
            if (_rot)
            {
                InterpDiag.TurnFrames++;
                var sum = 0f;
                var n = 0;
                for (var i = 0; i < now.Length && n < 200; i++)
                {
                    if (_source[i] < 0) continue;
                    sum += (Center(in now[i]) - (Center(in before[_source[i]]) + _shift)).Length();
                    n++;
                }
                InterpDiag.RawMotion = n > 0 ? sum / n : 0f;
            }
        }

        for (var cell = 0; cell < _cellFlow.Length; cell++)
        {
            var xs = _cellX[cell];
            var ys = _cellY[cell];
            _known[cell] = xs.Count >= 3;
            if (!_known[cell]) continue;
            xs.Sort();
            ys.Sort();
            _cellFlow[cell] = new Vector2(xs[xs.Count / 2], ys[ys.Count / 2]);
        }

        // empty cells take the average of known neighbours, spreading outwards; whatever stays unknown
        // follows the whole screen
        for (var pass = 0; pass < 4; pass++)
        {
            var changed = false;
            Array.Copy(_known, _knownNext, _known.Length);
            for (var row = 0; row < GridRows; row++)
            for (var col = 0; col < GridCols; col++)
            {
                var cell = row * GridCols + col;
                if (_known[cell]) continue;
                var sum = Vector2.Zero;
                var count = 0;
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    int r = row + dy, c = col + dx;
                    if (r < 0 || r >= GridRows || c < 0 || c >= GridCols || !_known[r * GridCols + c]) continue;
                    sum += _cellFlow[r * GridCols + c];
                    count++;
                }
                if (count == 0) continue;
                _cellFlow[cell] = sum / count;
                _knownNext[cell] = true;
                changed = true;
            }
            Array.Copy(_knownNext, _known, _known.Length);
            if (!changed) break;
        }
        for (var cell = 0; cell < _cellFlow.Length; cell++)
            if (!_known[cell]) _cellFlow[cell] = global;
    }

    // fills the cells (and the global lists) with the motion of 3D scenery corners not explained by the
    // camera turn; false when there are too few of them
    private bool ExactField(ReadOnlySpan<TriRecord> now)
    {
        var count = 0;
        foreach (ref readonly var t in now)
        {
            Add(in t.A, t.Transform);
            Add(in t.B, t.TransformB);
            Add(in t.C, t.TransformC);
        }
        _wWeight = float.NaN;
        return count >= 30;

        void Add(in HleVertex v, int slot)
        {
            if (!v.Native) return;
            if (slot <= 0) _slotOfSerial.TryGetValue(v.Transform, out slot);
            if (!World(in v) && !WorldSlot(slot)) return;
            if (FarOff(in v.Camera)) return;
            var back = v;
            if (!Reproject(ref back, 0f, _sceneryMotion)) return;
            var here = new Vector2(v.X, v.Y);
            // where the turn alone takes last frame's position (MapPrevious adds the buffer shift itself)
            var motion = here - MapPrevious(new Vector2(back.X, back.Y) - _shift);
            if (!float.IsFinite(motion.X) || motion.Length() > MaxReach) return;
            var cell = Cell(here);
            _cellX[cell].Add(motion.X);
            _cellY[cell].Add(motion.Y);
            _flowX.Add(motion.X);
            _flowY.Add(motion.Y);
            count++;
        }
    }

    // paired triangles keeping their own motion: off, look-alikes paired wrongly tore into shards
    private static readonly bool OwnMotion = Environment.GetEnvironmentVariable("RECOMPONE_SCREEN_OWN") == "1";
    private readonly bool[] _known = new bool[GridCols * GridRows];
    private bool[] _independent = [];
    private const float IndependentMotion = 16f;
    private const float OnScreenMotion = 24f;
    // per-triangle "moves on its own" split: off, it tore the ground around the player (the camera orbits
    // the player, so nearby ground also stays almost put); the continuous field handles both
    private static readonly bool Independents = Environment.GetEnvironmentVariable("RECOMPONE_SCREEN_INDEPENDENT") == "1";

    // cells holding things that stay on screen while the camera turns: a triangle without a partner there
    // (a pose change of the player model, a turning HUD icon) is left at its place rather than turned
    private readonly int[] _held = new int[GridCols * GridRows];

    private void MarkHeld(Vector2 center) => _held[Cell(center)]++;

    private bool Held(in TriRecord tri) => _held[Cell(Center(in tri))] >= 3;
    private readonly bool[] _knownNext = new bool[GridCols * GridRows];

    // the field at a point: bilinear between the centres of the four nearest cells
    private Vector2 Sample(float x, float y)
    {
        var fx = Math.Clamp((x - _origin.X) / CellW - 0.5f, 0f, GridCols - 1f);
        var fy = Math.Clamp((y - _origin.Y) / CellH - 0.5f, 0f, GridRows - 1f);
        int c0 = (int)fx, r0 = (int)fy;
        int c1 = Math.Min(c0 + 1, GridCols - 1), r1 = Math.Min(r0 + 1, GridRows - 1);
        float tx = fx - c0, ty = fy - r0;
        var top = Vector2.Lerp(_cellFlow[r0 * GridCols + c0], _cellFlow[r0 * GridCols + c1], tx);
        var bottom = Vector2.Lerp(_cellFlow[r1 * GridCols + c0], _cellFlow[r1 * GridCols + c1], tx);
        return Vector2.Lerp(top, bottom, ty);
    }

    // ---- single-frame reprojection (RECOMPONE_REPROJECT=1) ----
    // Only the newest game frame is drawn; its triangles are moved to the camera of this moment. 3D corners
    // are taken to the world and projected again through the in-between camera (turn and position, with
    // depth), as fixed in the world: textures and poses are exactly the game's, nothing from the previous
    // frame is mixed in (the previous frame only gives the camera to start from and the world's shift).
    // Flat corners of 3D triangles move like the triangle's 3D corners; flat triangles are the interface
    // (kept) or distant scenery (turned with the camera).
    public bool TryReproject(int index, in TriRecord tri, FrameGraph previous, float weight, out TriRecord moved)
    {
        moved = tri;
        if (index == 0 && ReprojectLog) LogReproject(previous);
        if (_cut || previous != _previous || index >= _currentTris || !_rigid.Valid) return false;
        // held by the camera (HUD icons, unmoved shapes): as the game drew them
        if (FixedSlot(tri.Transform) || FixedSlot(tri.TransformB) || FixedSlot(tri.TransformC)) return true;

        if (!tri.A.Native && !tri.B.Native && !tri.C.Native)
        {
            if (_fixedTri[index] || Sprite(in tri)) return true;
        }

        // every corner moves by the displacement of its screen position, computed once per frame and weight:
        // corners shared by neighbouring triangles (same position) always move alike, so no slits open
        if (_vertexFrame != _current || _vertexWeight != weight)
        {
            if (ReprojectLog && _dN > 0) Console.WriteLine($"[shift] w={_vertexWeight:F3} rigidDx={_dSum / _dN:F2} n={_dN} new={_vertexFrame != _current}");
            _dSum = 0; _dN = 0;
            _vertexShift.Clear();
            _vertexFrame = _current;
            _vertexWeight = weight;
        }
        // the object a triangle belongs to (its first 3D corner's piece): its flat corners move with it
        var owner = 0;
        if (tri.A.Native) owner = OwnerOf(in tri.A, tri.Transform);
        if (owner == 0 && tri.B.Native) owner = OwnerOf(in tri.B, tri.TransformB);
        if (owner == 0 && tri.C.Native) owner = OwnerOf(in tri.C, tri.TransformC);
        if (moved.A.Native && moved.B.Native && moved.C.Native) FixStrayDepth(ref moved);
        // 3D corners first; a flat corner of the same triangle moves like them (turned with the camera on its
        // own while Bond's 3D corners stayed put, it stretched his triangles into spikes)
        float ax = moved.A.X, ay = moved.A.Y, bx = moved.B.X, by = moved.B.Y, cx0 = moved.C.X, cy0 = moved.C.Y;
        var sum = Vector2.Zero;
        var natives = 0;
        if (moved.A.Native) { Move(ref moved.A, moved.Transform, owner, weight); sum += new Vector2(moved.A.X - ax, moved.A.Y - ay); natives++; }
        if (moved.B.Native) { Move(ref moved.B, moved.TransformB, owner, weight); sum += new Vector2(moved.B.X - bx, moved.B.Y - by); natives++; }
        if (moved.C.Native) { Move(ref moved.C, moved.TransformC, owner, weight); sum += new Vector2(moved.C.X - cx0, moved.C.Y - cy0); natives++; }
        var piece = owner > 0 && (InModel(owner) || IsObject(owner) || IsHeld(owner) ||
                                  owner < _slotTurnOn.Length && _slotTurnOn[owner]);
        bool liftA = false, liftB = false, liftC = false;
        if (!piece && natives > 0 && _h0 > 0f)
        {
            // scenery: a flat corner is put on its pixel at the depth of the triangle's 3D corners and moved
            // with the camera like them (turned only, it lacked the parallax of nearby trunks and stretched)
            var zsum = 0f;
            if (tri.A.Native) zsum += moved.A.Camera.Z;
            if (tri.B.Native) zsum += moved.B.Camera.Z;
            if (tri.C.Native) zsum += moved.C.Camera.Z;
            var z = zsum / natives;
            var slot3d = tri.A.Native ? moved.Transform : tri.B.Native ? moved.TransformB : moved.TransformC;
            var serial = tri.A.Native ? tri.A.Transform : tri.B.Native ? tri.B.Transform : tri.C.Transform;
            if (z > 16f)
            {
                if (!moved.A.Native) { Lift(ref moved.A); liftA = true; }
                if (!moved.B.Native) { Lift(ref moved.B); liftB = true; }
                if (!moved.C.Native) { Lift(ref moved.C); liftC = true; }
            }

            void Lift(ref HleVertex v)
            {
                var lifted = v;
                lifted.Native = true;
                lifted.Transform = serial;
                lifted.Camera = new Vector3((v.X - _cx) / _h0 * z, (v.Y - _cy) / _h0 * z, z);
                Move(ref lifted, slot3d, owner, weight);
                v.X = lifted.X;
                v.Y = lifted.Y;
            }
        }
        if (natives == 0 && owner == 0 && index < _orderCount && _h0 > 0f)
        {
            // a triangle with no 3D corner at all: at the depth of what is drawn next to it, moved with the
            // camera (turned only, a near trunk lost its parallax and came apart from its 3D half)
            // its corners on 3D points' pixels give its depth (the near half of a trunk the game split, next to
            // its 3D half); otherwise what is drawn next to it
            float pa = PixelDepth(moved.A), pb = PixelDepth(moved.B), pc = PixelDepth(moved.C);
            var hits = (pa > 0f ? 1 : 0) + (pb > 0f ? 1 : 0) + (pc > 0f ? 1 : 0);
            // nothing ties it to a 3D point (the opening's iris mask, 2D overlays): drawn as the game drew it
            // (moved, the mask's triangles parted into the "V" slits)
            var z = hits > 0 ? (pa + pb + pc) / hits : 0f;
            if (z > 16f)
            {
                AtDepth(ref moved.A, z);
                AtDepth(ref moved.B, z);
                AtDepth(ref moved.C, z);
            }
            liftA = liftB = liftC = true;

            void AtDepth(ref HleVertex v, float depth)
            {
                var key = (BitConverter.SingleToInt32Bits(v.X), BitConverter.SingleToInt32Bits(v.Y), -1);
                if (!_vertexShift.TryGetValue(key, out var sh))
                {
                    var lifted = v;
                    lifted.Native = true;
                    lifted.Transform = 0;
                    lifted.Camera = new Vector3((v.X - _cx) / _h0 * depth, (v.Y - _cy) / _h0 * depth, depth);
                    sh = ShiftOf(lifted, 0, 0, weight);
                    _vertexShift[key] = sh;
                }
                v.X += sh.X;
                v.Y += sh.Y;
            }
        }
        if (!piece) natives = 0; // (flat corners left: their own path)
        var follow = natives > 0 ? sum / natives : Vector2.Zero;
        if (!moved.A.Native && !liftA) { if (natives > 0) { moved.A.X += follow.X; moved.A.Y += follow.Y; } else Move(ref moved.A, moved.Transform, owner, weight); }
        if (!moved.B.Native && !liftB) { if (natives > 0) { moved.B.X += follow.X; moved.B.Y += follow.Y; } else Move(ref moved.B, moved.TransformB, owner, weight); }
        if (!moved.C.Native && !liftC) { if (natives > 0) { moved.C.X += follow.X; moved.C.Y += follow.Y; } else Move(ref moved.C, moved.TransformC, owner, weight); }
        if (ReprojectLog && _stretchLogs < 400)
        {
            static float Longest(in HleVertex a, in HleVertex b, in HleVertex c) => MathF.Max(MathF.Max(
                MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)),
                MathF.Sqrt((b.X - c.X) * (b.X - c.X) + (b.Y - c.Y) * (b.Y - c.Y))),
                MathF.Sqrt((c.X - a.X) * (c.X - a.X) + (c.Y - a.Y) * (c.Y - a.Y)));
            var before = Longest(tri.A, tri.B, tri.C);
            var after = Longest(moved.A, moved.B, moved.C);
            if (after > before * 3f && after - before > 20f)
            {
                _stretchLogs++;
                string Corner(in HleVertex o, in HleVertex m, int s)
                {
                    if (o.Native && s <= 0) _slotOfSerial.TryGetValue(o.Transform, out s);
                    var cls = !o.Native ? $"flat(owner {owner})" : FixedSlot(s) ? "fixed" : IsHeld(s) ? "held" :
                        s > 0 && s < _slotTurnOn.Length && _slotTurnOn[s] ? "turned" : IsObject(s) ? "object" : IsSky(s) ? "sky" : "rigid";
                    return $"[{cls} s={s} model={(InModel(s) ? Root(s) : -1)} cam=({o.Camera.X:F0},{o.Camera.Y:F0},{o.Camera.Z:F0}) d=({m.X - o.X:F1},{m.Y - o.Y:F1})]";
                }
                Console.WriteLine($"[stretch] w={weight:F2} {before:F0}->{after:F0} {Corner(tri.A, moved.A, tri.Transform)} {Corner(tri.B, moved.B, tri.TransformB)} {Corner(tri.C, moved.C, tri.TransformC)}");
            }
        }
        InterpDiag.WorldTris++;
        return true;
    }

    private static readonly bool ReprojectLog = Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT_LOG") == "1";
    private FrameGraph? _loggedFrame;

    private void LogReproject(FrameGraph previous)
    {
        if (_current == _loggedFrame) return;
        _loggedFrame = _current;
        if (_exactOk + _exactBad > 0) Console.WriteLine($"[exact] ok={_exactOk} bad={_exactBad} target={_current?.TargetY}");
        _exactOk = _exactBad = 0;
        if (_anchorOk + _anchorNoPair + _anchorFar > 0) Console.WriteLine($"[anchor] ok={_anchorOk} avg={_anchorSum / Math.Max(1, _anchorOk):F1} nopair={_anchorNoPair} far={_anchorFar}");
        _anchorOk = _anchorNoPair = _anchorFar = 0; _anchorSum = 0;
        if (_spp > 0) Console.WriteLine($"[scale] x={_sxp / _spp:F3} y={_syp / Math.Max(_sqq, 1e-9):F3} h0={_h0} cx={_cx} cy={_cy}");
        _sxp = _spp = _syp = _sqq = 0;
        var reason = _cut ? "cut" : previous != _previous ? "prevmismatch" : !_rigid.Valid ? "norigid" : "ok";
        Console.WriteLine($"[reproj] {reason} paired={Paired}/{Candidates} rigidPairs={_rigid.Count} camNow={(_current != null ? CameraOf(_current) : -9)} camPrev={(_previous != null ? CameraOf(_previous) : -9)} motion=({_sceneryMotion.X:F0},{_sceneryMotion.Y:F0},{_sceneryMotion.Z:F0}) camMove={Vector3.Distance(_wPosNow, _wPosPrev):F1} tNow={_wtNow} tPrev={_wtPrev}");
    }

    private readonly Dictionary<(int, int, int), Vector2> _vertexShift = new();
    private FrameGraph? _vertexFrame;
    private float _vertexWeight = float.NaN;
    private const float MaxShift = 3000f;
    // RECOMPONE_REPROJECT_MODE (diagnostics): 0 full, 1 scenery without the world shift, 2 camera turn only
    private static readonly int ReprojectMode = int.TryParse(Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT_MODE"), out var rm) ? rm : 0;

    // a small triangle (on screen) whose corner lies far deeper or nearer than the other two got another
    // point's 3D position (a far tree's point on the same pixel as Bond's hand): reprojected by that depth it
    // shot out as a spike. The corner is put back on its own pixel at the depth of the other two.
    // each compact piece's (a limb, a crate: its corners within 20% of one depth) median corner depth this frame
    private float[] _slotZ = [];
    private readonly Dictionary<(int, int), float> _pixelZ = new();

    // depth of a flat corner from a 3D point drawn on (or next to) the same pixel
    private float PixelDepth(in HleVertex v)
    {
        int x = (int)MathF.Round(v.X), y = (int)MathF.Round(v.Y);
        var best = 0f;
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
            if (_pixelZ.TryGetValue((x + dx, y + dy), out var z) && (best == 0f || z < best)) best = z;
        return best;
    }

    private float[] _orderZ = [];
    private int _orderCount;

    // the median depth of the 3D triangles drawn nearest (in order) to triangle i; 0 if none close
    private float DepthByOrder(int i)
    {
        Span<float> found = stackalloc float[8];
        var n = 0;
        for (var k = 1; k <= 24 && n < 8; k++)
        {
            if (i - k >= 0 && _orderZ[i - k] > 1f) found[n++] = _orderZ[i - k];
            if (n < 8 && i + k < _orderCount && _orderZ[i + k] > 1f) found[n++] = _orderZ[i + k];
        }
        if (n < 2) return 0f;
        var f = found[..n];
        f.Sort();
        return f[n / 2];
    }
    private readonly List<float>[] _slotZs = new List<float>[0];
    private List<float>?[] _zLists = [];

    private void SlotDepths(ReadOnlySpan<TriRecord> now, int slots)
    {
        if (_slotZ.Length < slots) _slotZ = new float[slots];
        Array.Clear(_slotZ, 0, slots);
        if (_zLists.Length < slots) Array.Resize(ref _zLists, slots);
        for (var s = 0; s < slots; s++) _zLists[s]?.Clear();
        // depth by drawing order: the console draws back to front (sorted by depth), so a flat triangle (no 3D
        // point: near polygons the game splits itself) lies about as deep as the 3D triangles drawn next to it
        if (_orderZ.Length < now.Length) _orderZ = new float[Math.Max(now.Length, 256)];
        for (var i = 0; i < now.Length; i++)
        {
            ref readonly var t = ref now[i];
            Add(t.A, t.Transform);
            Add(t.B, t.TransformB);
            Add(t.C, t.TransformC);
            _orderZ[i] = t.A.Native && t.B.Native && t.C.Native && t.A.Camera.Z > 1f && t.B.Camera.Z > 1f && t.C.Camera.Z > 1f
                ? MathF.Max(MathF.Min(t.A.Camera.Z, t.B.Camera.Z), MathF.Min(MathF.Max(t.A.Camera.Z, t.B.Camera.Z), t.C.Camera.Z))
                : 0f;
        }
        _orderCount = now.Length;
        // 3D points by pixel (the nearest one on each): flat corners on the same pixel share their depth
        _pixelZ.Clear();
        foreach (ref readonly var t in now)
        {
            PixelPoint(t.A); PixelPoint(t.B); PixelPoint(t.C);
        }

        void PixelPoint(in HleVertex v)
        {
            if (!v.Native || !(v.Camera.Z > 1f)) return;
            var k = ((int)MathF.Round(v.X), (int)MathF.Round(v.Y));
            if (!_pixelZ.TryGetValue(k, out var z) || v.Camera.Z < z) _pixelZ[k] = v.Camera.Z;
        }
        for (var s = 1; s < slots; s++)
        {
            if (_zLists[s] is not { Count: >= 6 } l) continue;
            l.Sort();
            var med = l[l.Count / 2];
            var lo = l[l.Count / 10];
            var hi = l[l.Count * 9 / 10];
            if (hi - lo <= 0.2f * med) _slotZ[s] = med;
        }

        void Add(in HleVertex v, int s)
        {
            if (!v.Native || !(v.Camera.Z > 1f)) return;
            if (s <= 0) _slotOfSerial.TryGetValue(v.Transform, out s);
            if (s <= 0 || s >= slots) return;
            (_zLists[s] ??= []).Add(v.Camera.Z);
        }
    }

    private void FixStrayDepth(ref TriRecord t)
    {
        // a corner of a compact piece far off that piece's depth: back on its pixel at the piece's depth
        FixPiece(ref t.A, t.Transform);
        FixPiece(ref t.B, t.TransformB);
        FixPiece(ref t.C, t.TransformC);
        float za = t.A.Camera.Z, zb = t.B.Camera.Z, zc = t.C.Camera.Z;
        if (!(za > 1f && zb > 1f && zc > 1f) || !(_h0 > 0f)) return;
        var size = MathF.Max(MathF.Max(MathF.Abs(t.A.X - t.B.X), MathF.Abs(t.B.X - t.C.X)), MathF.Abs(t.C.X - t.A.X)) +
                   MathF.Max(MathF.Max(MathF.Abs(t.A.Y - t.B.Y), MathF.Abs(t.B.Y - t.C.Y)), MathF.Abs(t.C.Y - t.A.Y));
        if (size > 60f) return;
        int sa = SlotOf(t.A, t.Transform), sb = SlotOf(t.B, t.TransformB), sc = SlotOf(t.C, t.TransformC);
        // the piece most corners belong to, and the depth of its corners that agree
        var major = sa == sb || sa == sc ? sa : sb == sc ? sb : 0;
        if (major <= 0)
        {
            // three pieces: the two corners that agree in depth
            if (MathF.Abs(za - zb) <= 0.1f * MathF.Max(za, zb)) major = sa;
            else if (MathF.Abs(zb - zc) <= 0.1f * MathF.Max(zb, zc)) major = sb;
            else if (MathF.Abs(za - zc) <= 0.1f * MathF.Max(za, zc)) major = sa;
            else return;
        }
        Span<float> zs = stackalloc float[3];
        var n = 0;
        if (sa == major) zs[n++] = za;
        if (sb == major) zs[n++] = zb;
        if (sc == major) zs[n++] = zc;
        float z;
        if (n == 3)
        {
            // the median: the corner off the other two is the stray one
            z = MathF.Max(MathF.Min(za, zb), MathF.Min(MathF.Max(za, zb), zc));
        }
        else if (n == 2)
        {
            if (MathF.Abs(zs[0] - zs[1]) > 0.12f * MathF.Max(zs[0], zs[1])) return;
            z = (zs[0] + zs[1]) * 0.5f;
        }
        else return;
        Fix(ref t.A, ref t.Transform, sa);
        Fix(ref t.B, ref t.TransformB, sb);
        Fix(ref t.C, ref t.TransformC, sc);

        void Fix(ref HleVertex v, ref int slotField, int s)
        {
            if (s == major && MathF.Abs(v.Camera.Z - z) <= 0.25f * z) return;
            if (s != major && MathF.Abs(v.Camera.Z - z) <= 0.25f * z && s > 0) return; // another piece, same place
            v.Camera = new Vector3((v.X - _cx) / _h0 * z, (v.Y - _cy) / _h0 * z, z);
            slotField = major;
            _strayFixed++;
        }

        int SlotOf(in HleVertex v, int s)
        {
            if (s <= 0) _slotOfSerial.TryGetValue(v.Transform, out s);
            return s;
        }

        void FixPiece(ref HleVertex v, int s)
        {
            if (s <= 0) _slotOfSerial.TryGetValue(v.Transform, out s);
            if (s <= 0 || s >= _slotZ.Length || !(_slotZ[s] > 1f)) return;
            var pz = _slotZ[s];
            if (MathF.Abs(v.Camera.Z - pz) <= 0.25f * pz) return;
            v.Camera = new Vector3((v.X - _cx) / _h0 * pz, (v.Y - _cy) / _h0 * pz, pz);
            _strayFixed++;
        }
    }

    private long _strayFixed;

    private int OwnerOf(in HleVertex v, int slot)
    {
        if (slot <= 0) _slotOfSerial.TryGetValue(v.Transform, out slot);
        return slot > 0 ? slot : 0;
    }

    private void Move(ref HleVertex v, int slot, int owner, float weight)
    {
        // shared by the corners that are the same point: a 3D corner by its 3D point (two points of different
        // depth on the same pixel - Bond's hand over a tree - move differently: one moved like the other made
        // spikes), a flat corner by its pixel and its object
        var key = v.Native && v.Camera.Z > 1f
            ? (BitConverter.SingleToInt32Bits(v.Camera.X), BitConverter.SingleToInt32Bits(v.Camera.Y), BitConverter.SingleToInt32Bits(v.Camera.Z))
            : (BitConverter.SingleToInt32Bits(v.X), BitConverter.SingleToInt32Bits(v.Y), -1 - owner);
        if (!_vertexShift.TryGetValue(key, out var shift))
        {
            shift = ShiftOf(v, slot, owner, weight);
            _vertexShift[key] = shift;
        }
        v.X += shift.X;
        v.Y += shift.Y;
        if (ClassVis)
        {
            var s = slot;
            if (v.Native && s <= 0) _slotOfSerial.TryGetValue(v.Transform, out s);
            if (!v.Native) s = owner;
            (v.R, v.G, v.B) = !v.Native && owner <= 0 ? ((byte)255, (byte)0, (byte)255)
                : FixedSlot(s) ? ((byte)255, (byte)255, (byte)255)
                : IsHeld(s) ? ((byte)255, (byte)255, (byte)0)
                : IsObject(s) ? ((byte)255, (byte)30, (byte)30)
                : s > 0 && s < _slotTurnOn.Length && _slotTurnOn[s] ? ((byte)0, (byte)255, (byte)255)
                : IsSky(s) ? ((byte)40, (byte)80, (byte)255)
                : ((byte)30, (byte)255, (byte)30);
        }
    }

    // RECOMPONE_REPROJECT_CLASSVIS=1 (diagnostics): corners tinted by how they are moved
    private static readonly bool ClassVis = Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT_CLASSVIS") == "1";

    // a corner's displacement: scenery reprojected through the in-between camera; an object's piece by its
    // centre's path relative to the camera; flat corners and anything that cannot be reprojected follow the
    // camera turn and the scenery's measured motion
    private Vector2 ShiftOf(HleVertex v, int slot, int owner, float weight)
    {
        float x = v.X, y = v.Y;
        if (v.Native)
        {
            if (slot <= 0) _slotOfSerial.TryGetValue(v.Transform, out slot);
            if (FixedSlot(slot) || IsHeld(slot)) return Vector2.Zero;
            if (slot > 0 && slot < _slotTurnOn.Length && _slotTurnOn[slot])
            {
                var tr = _current!.Transforms[slot - 1];
                var o = new Vector3(tr.TX, tr.TY, tr.TZ);
                var cc = v.Camera;
                var aw = Vector3.Transform(cc - o, Quaternion.Slerp(_slotTurn[slot], Quaternion.Identity, weight)) + o;
                if (aw.Z < cc.Z * 0.5f) aw.Z = cc.Z * 0.5f;
                if (aw.Z > 16f && cc.Z > 1f)
                {
                    var dd = new Vector2(_h0 * (aw.X / aw.Z - cc.X / cc.Z), _h0 * (aw.Y / aw.Z - cc.Y / cc.Z));
                    if (dd.Length() <= MaxShift && float.IsFinite(dd.X)) return dd;
                }
            }
            // a piece moving on its own (character, object): along its own pose, as one piece
            if (IsObject(slot) && _slotMeasured[slot] && ObjectShift(slot, weight, out var piece)) return piece;
            var c = v.Camera;
            Vector3 at;
            if (IsObject(slot)) at = c - _slotDisp[slot] * (1f - weight);
            else
            {
                var sky = IsSky(slot);
                at = sky ? _rigid.DirectionAtWeight(c, weight) : _rigid.AtWeight(c, weight);
                // anchored: the measured camera motion never matches the game's exactly (the view stepped
                // back at every logic frame: "pulled and returned"); the corner's own position last frame
                // (through its piece's partner transform) corrects the path so it starts exactly there
                if (!Anchored || weight >= 1f) { }
                else if (!PreviousCamera(slot, c, out var was)) _anchorNoPair++;
                else
                {
                    var start = sky ? _rigid.DirectionAtWeight(c, 0f) : _rigid.AtWeight(c, 0f);
                    if (sky && start.Length() > 1f) was *= start.Length() / MathF.Max(was.Length(), 1f);
                    var fix = was - start;
                    if (fix.Length() <= MathF.Max(120f, start.Z * 0.08f)) { at += fix * (1f - weight); _anchorOk++; _anchorSum += fix.Length(); }
                    else _anchorFar++;
                }
            }
            // a corner that would come up to the camera (half its depth or closer): turned only
            // a corner coming up to (or behind) the camera keeps at least half its depth: continuous, so
            // neighbouring corners never part (switching to a turn-only move for some of them tore the ground)
            if (at.Z < c.Z * 0.5f) at.Z = c.Z * 0.5f;
            if (at.Z > 16f && c.Z > 1f)
            {
                var d = new Vector2(_h0 * (at.X / at.Z - c.X / c.Z), _h0 * (at.Y / at.Z - c.Y / c.Z));
                // the console draws corners at whole pixels (each frame rounded its own way: the scene stepped
                // by up to half a pixel every game frame); where the exact projection is known, the corner is
                // placed exactly instead
                var exactX = _cx + _h0 * c.X / c.Z;
                { var px = _h0 * c.X / c.Z; var py = _h0 * c.Y / c.Z; _sxp += (x - _cx) * px; _spp += px * px; _syp += (y - _cy) * py; _sqq += py * py; }
                var exactY = _cy + _h0 * c.Y / c.Z;
                if (ExactPlacement && MathF.Abs(exactX - x) <= 1.5f && MathF.Abs(exactY - y) <= 1.5f)
                {
                    d += new Vector2(exactX - x, exactY - y);
                    _exactOk++;
                }
                else _exactBad++;
                if (_exactBad == 1 && ReprojectLog) Console.WriteLine($"[exact] off x={x} exact={exactX} y={y} exactY={exactY} cx={_cx} cy={_cy}");
                if (!IsObject(slot) && !IsSky(slot) && d.Length() <= MaxShift) { _dSum += d.X; _dN++; }
                if (d.Length() <= MaxShift && float.IsFinite(d.X)) return d;
            }
        }
        // a flat corner of an object's triangle: with its object
        if (!v.Native && owner > 0)
        {
            if (FixedSlot(owner) || IsHeld(owner)) return Vector2.Zero;
            if (IsObject(owner) && ObjectShift(owner, weight, out var withObject)) return withObject;
            if (IsObject(owner) && _slotCentre.Length > owner && _slotCentre[owner].Z > 1f)
            {
                var c = _slotCentre[owner];
                var at = c - _slotDisp[owner] * (1f - weight);
                if (at.Z > 1f) return new Vector2(_h0 * (at.X / at.Z - c.X / c.Z), _h0 * (at.Y / at.Z - c.Y / c.Z));
            }
        }
        // anything else (flat scenery, a corner at the camera): the camera's turn, as a direction
        var ray = new Vector3((x - _cx) / _h0, (y - _cy) / _h0, 1f);
        var turned = _rigid.DirectionAtWeight(ray, weight);
        if (!(turned.Z > 0.05f)) return Vector2.Zero;
        return new Vector2(_cx + _h0 * turned.X / turned.Z - x, _cy + _h0 * turned.Y / turned.Z - y);
    }

    // ---- camera motion measured from the scenery (RigidMotion) and per-piece own motion ----
    private readonly RigidMotion _rigid = new();
    private Vector3[] _slotDisp = [];
    private bool[] _slotObject = [];
    private float _cx, _cy;
    private readonly List<float> _dx = [], _dy = [], _dz = [];

    private readonly HashSet<(short, short, short, short, short, short, short, short, short)> _sceneryRotations = [];

    private static (short, short, short, short, short, short, short, short, short) RotationKey(in TransformRecord t) =>
        (t.R0, t.R1, t.R2, t.R3, t.R4, t.R5, t.R6, t.R7, t.R8);

    private bool IsSceneryRotation(in TransformRecord t) => _sceneryRotations.Contains(RotationKey(t));

    private bool[] _slotSky = [];

    private bool[] _slotHeld = [];

    private int _stretchLogs;
    private int _exactOk, _exactBad, _anchorOk, _anchorNoPair, _anchorFar;
    private float _anchorSum;
    private double _sxp, _spp, _syp, _sqq, _dSum;
    private int _dN;

    // RECOMPONE_REPROJECT_EXACT=1: corners placed at their exact (sub-pixel) projection (experimental; off)
    // RECOMPONE_REPROJECT_ANCHOR=0 turns the per-corner anchoring of the scenery path off
    private static readonly bool Anchored = Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT_ANCHOR") != "0";
    private static readonly bool ExactPlacement = Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT_EXACT") == "1";

    private bool IsHeld(int slot) => slot > 0 && slot < _slotHeld.Length && _slotHeld[slot];

    private bool IsSky(int slot) => slot > 0 && slot < _slotSky.Length && _slotSky[slot];

    // pieces held by the camera and only turned with it (the sky dome): their own translation is the same in
    // both frames, so last frame's camera-space point is the current one turned about that translation by the
    // exact rotation between the two game transforms (prev = Q (c - T) + T)
    // RECOMPONE_REPROJECT_FITCAM=1: the camera motion fitted from the pairs only (no game transforms)
    private static readonly bool ExactCamera = Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT_FITCAM") != "1";

    // the scenery is drawn with the camera's own rotation: a scenery piece and its partner last frame give the
    // camera motion exactly (R = Rn Rp^T, t = Tn - R Tp), one motion for all of them (no slits between pieces);
    // kept only when it explains the pairs about as well as the fit
    private void UseGameCamera(FrameGraph current, ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before)
    {
        var best = -1;
        var most = 0;
        for (var slot = 1; slot < _slotTris.Length && slot <= current.Transforms.Count; slot++)
        {
            if (_slotTris[slot] is not { Count: > 0 } list || slot >= _slotPartner.Length || _slotPartner[slot] <= 0) continue;
            if (!ScreenView.IsScenery(current.Transforms[slot - 1].Serial)) continue;
            if (list.Count > most) { most = list.Count; best = slot; }
        }
        if (best < 0)
        {
            if (ReprojectLog) Console.WriteLine("[gamecam] no scenery piece with a partner");
            return;
        }
        var tn = current.Transforms[best - 1];
        var tp = _previous!.Transforms[_slotPartner[best] - 1];
        if (!TurnBetween(tn, tp, out var q)) return;
        var rot = Quaternion.Conjugate(q);
        var trans = new Vector3(tn.TX, tn.TY, tn.TZ) - Vector3.Transform(new Vector3(tp.TX, tp.TY, tp.TZ), rot);
        int fitOk = 0, gameOk = 0;
        for (var i = 0; i < now.Length; i++)
        {
            var s = _source[i];
            if (s < 0) continue;
            for (var k = 0; k < 3; k++)
            {
                var a = k == 0 ? now[i].A : k == 1 ? now[i].B : now[i].C;
                var b = k == 0 ? before[s].A : k == 1 ? before[s].B : before[s].C;
                if (!a.Native || !b.Native || a.Camera.Z < 1f || b.Camera.Z < 1f) continue;
                var tol = MathF.Max(6f, a.Camera.Z * 0.015f);
                if (_rigid.Valid && _rigid.Explains(b.Camera, a.Camera)) fitOk++;
                if (Vector3.Distance(Vector3.Transform(b.Camera, rot) + trans, a.Camera) <= tol) gameOk++;
            }
        }
        if (ReprojectLog) Console.WriteLine($"[gamecam] slot={best} fitOk={fitOk} gameOk={gameOk}");
        if (gameOk < 12 || gameOk * 10 < fitOk * 9) return;
        _rigid.SetExact(rot, trans);
    }

    private bool[] _slotMeasured = [];

    private bool InModel(int slot) => _model.Length > slot && _modelParts.Length > Root(slot) && _modelParts[Root(slot)] >= 2;

    private Quaternion[] _slotTurn = [];
    private bool[] _slotTurnOn = [];

    private bool CameraTurned(int slot, out Quaternion q)
    {
        q = Quaternion.Identity;
        if (slot <= 0 || slot >= _slotPartner.Length || _slotPartner[slot] <= 0) return false;
        var t = _current!.Transforms[slot - 1];
        var p = _previous!.Transforms[_slotPartner[slot] - 1];
        if (MathF.Abs(t.TX - p.TX) > 4 || MathF.Abs(t.TY - p.TY) > 4 || MathF.Abs(t.TZ - p.TZ) > 4) return false;
        return TurnBetween(t, p, out q);
    }

    // Q = Rp * Rn^T: turns a current camera-space offset into last frame's
    private static bool TurnBetween(in TransformRecord t, in TransformRecord p, out Quaternion q)
    {
        q = Quaternion.Identity;
        var rn = Rows(t);
        var rp = Rows(p);
        if (rn == null || rp == null) return false;
        // Q = Rp * Rn^T (column-vector form); System.Numerics uses row vectors: its matrix is Q^T
        var qm = new Matrix4x4();
        for (var i = 0; i < 3; i++)
        for (var j = 0; j < 3; j++)
        {
            var v = rp[i, 0] * rn[j, 0] + rp[i, 1] * rn[j, 1] + rp[i, 2] * rn[j, 2];
            SetM(ref qm, j, i, v);
        }
        qm.M44 = 1f;
        q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(qm));
        return float.IsFinite(q.W);

        static float[,]? Rows(in TransformRecord r)
        {
            var m = new float[3, 3] { { r.R0, r.R1, r.R2 }, { r.R3, r.R4, r.R5 }, { r.R6, r.R7, r.R8 } };
            for (var i = 0; i < 3; i++)
            {
                var len = MathF.Sqrt(m[i, 0] * m[i, 0] + m[i, 1] * m[i, 1] + m[i, 2] * m[i, 2]);
                if (len < 1f) return null;
                for (var j = 0; j < 3; j++) m[i, j] /= len;
            }
            return m;
        }

        static void SetM(ref Matrix4x4 m, int r, int c, float v)
        {
            switch (r * 3 + c)
            {
                case 0: m.M11 = v; break; case 1: m.M12 = v; break; case 2: m.M13 = v; break;
                case 3: m.M21 = v; break; case 4: m.M22 = v; break; case 5: m.M23 = v; break;
                case 6: m.M31 = v; break; case 7: m.M32 = v; break; case 8: m.M33 = v; break;
            }
        }
    }

    private bool IsObject(int slot) => slot > 0 && slot < _slotObject.Length && _slotObject[slot];

    private void BuildRigid(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before, FrameGraph current)
    {
        _rigid.Clear();
        var slots = current.Transforms.Count + 1;
        if (_slotDisp.Length < slots)
        {
            _slotDisp = new Vector3[slots];
            _slotObject = new bool[slots];
        }
        Array.Clear(_slotDisp, 0, slots);
        Array.Clear(_slotObject, 0, slots);
        if (_slotSky.Length < slots) _slotSky = new bool[slots];
        Array.Clear(_slotSky, 0, slots);
        if (_slotTurn.Length < slots) { _slotTurn = new Quaternion[slots]; _slotTurnOn = new bool[slots]; }
        Array.Clear(_slotTurnOn, 0, slots);
        if (_slotHeld.Length < slots) _slotHeld = new bool[slots];
        Array.Clear(_slotHeld, 0, slots);
        if (_slotMeasured.Length < slots) _slotMeasured = new bool[slots];
        Array.Clear(_slotMeasured, 0, slots);
        if (current.Transforms.Count > 0)
        {
            var t = current.Transforms[0];
            _wH = t.H;
            _cx = t.OFX / 65536f + (current.HasTarget ? current.TargetX : 0);
            _cy = t.OFY / 65536f % 240f + (current.HasTarget ? current.TargetY : 0);
        }
        if (!(_wH > 0f)) return;
        SlotDepths(now, slots);
        for (var i = 0; i < now.Length; i++)
        {
            var s = _source[i];
            if (s < 0) continue;
            AddPair(now[i].A, before[s].A);
            AddPair(now[i].B, before[s].B);
            AddPair(now[i].C, before[s].C);
        }
        _sceneryRotations.Clear();
        foreach (var t in current.Transforms)
            if (ScreenView.IsScenery(t.Serial)) _sceneryRotations.Add(RotationKey(t));
        _rigid.Solve();
        if (ExactCamera) UseGameCamera(current, now, before);
        if (!_rigid.Valid) return;
        if (ReprojectLog)
        {
            // how far, on screen, the measured motion is from the pairs it was fitted on
            double trueDx = 0, fitDx = 0, scrDx = 0; var nIn = 0;
            for (var i = 0; i < now.Length; i++)
            {
                var s = _source[i];
                if (s < 0) continue;
                for (var k = 0; k < 3; k++)
                {
                    var a = k == 0 ? now[i].A : k == 1 ? now[i].B : now[i].C;
                    var b = k == 0 ? before[s].A : k == 1 ? before[s].B : before[s].C;
                    if (!a.Native || !b.Native || a.Camera.Z < 1f || b.Camera.Z < 1f || !_rigid.Explains(b.Camera, a.Camera)) continue;
                    var p0 = _rigid.AtWeight(a.Camera, 0f);
                    trueDx += _h0 * (a.Camera.X / a.Camera.Z - b.Camera.X / b.Camera.Z);
                    fitDx += _h0 * (a.Camera.X / a.Camera.Z - p0.X / p0.Z);
                    scrDx += a.X - b.X;
                    nIn++;
                }
            }
            if (nIn > 0) Console.WriteLine($"[fitcheck] n={nIn} trueDx={trueDx / nIn:F2} fitDx={fitDx / nIn:F2} screenDx={scrDx / nIn:F2}");
        }

        // pieces the camera motion does not explain move on their own (characters, moving objects): their
        // median camera-space displacement
        for (var slot = 1; slot < slots && slot < _slotTris.Length; slot++)
        {
            if (_slotTris[slot] is not { Count: > 0 } list) continue;
            if (ReprojectLog && current.Transforms[slot - 1].TX == 0 && current.Transforms[slot - 1].TZ == 0)
                Console.WriteLine($"[skyslot] slot={slot} tris={list.Count} sourced={list.Count(i => _source[i] >= 0)} partner={(slot < _slotPartner.Length ? _slotPartner[slot] : -1)} fixed={FixedSlot(slot)} cy={_cy}");
            _dx.Clear(); _dy.Clear(); _dz.Clear();
            int fit = 0, all = 0, turnOnly = 0, still = 0, turned = 0;
            _slotDisp[slot] = Vector3.Zero;
            var hasTurn = CameraTurned(slot, out var turnQ);
            var turnT = new Vector3(current.Transforms[slot - 1].TX, current.Transforms[slot - 1].TY, current.Transforms[slot - 1].TZ);
            foreach (var i in list)
            {
                var s = _source[i];
                if (s < 0) continue;
                Measure(now[i].A, before[s].A);
                Measure(now[i].B, before[s].B);
                Measure(now[i].C, before[s].C);
            }
            // held by the camera and turned with it, known from the game's own transforms (the sky dome; its
            // triangles are often not paired at all): exact, whatever the pairs say, unless they contradict it
            if (hasTurn && !InModel(slot) && !IsSceneryRotation(current.Transforms[slot - 1]) && (all < 3 || turned * 2 >= turnOnly && turned >= fit))
            { _slotTurnOn[slot] = true; _slotTurn[slot] = turnQ; continue; }
            if (all < 3) continue;
            _slotMeasured[slot] = true;
            // its own motion, kept whatever it is classified as (a character's piece the camera happened to
            // explain becomes an object again with the rest of the character, and needs it)
            _dx.Sort(); _dy.Sort(); _dz.Sort();
            _slotDisp[slot] = new Vector3(_dx[_dx.Count / 2], _dy[_dy.Count / 2], _dz[_dz.Count / 2]);
            if (ReprojectLog && _dz.Count > 0)
            {
                var zs = list.Count > 0 ? now[list[0]].A.Camera.Z : 0f;
                if (zs > 6000f) Console.WriteLine($"[far] slot={slot} z={zs:F0} all={all} fit={fit} turn={turnOnly} turned={turned}/{hasTurn} still={still} d0=({_dx[0]:F0},{_dy[0]:F0},{_dz[0]:F0}) cy={_cy} T={current.Transforms[slot - 1].TX},{current.Transforms[slot - 1].TY},{current.Transforms[slot - 1].TZ}");
            }
            // held by the camera (unchanged relative to it while the camera moves: a cloud layer, the player's
            // weapon): stays where it was drawn
            if (still * 2 > all && !(_rigid.Rotation.W > 0.99999f && _rigid.Translation.Length() < 2f)) { _slotHeld[slot] = true; continue; }
            // held by the camera and only turned with it (the sky dome): rotation only
            if (turnOnly * 2 > all && turnOnly > fit) { _slotSky[slot] = true; continue; }
            // scenery: drawn with the scenery camera's own rotation (terrain pieces, rocks, static props) and
            // moving like the scenery; anything else (characters, also when facing the camera's way) is an object
            if (IsSceneryRotation(current.Transforms[slot - 1])) continue;
            // far away, the turn alone explains it as well as the full motion: the sky (rotation only)
            if (turnOnly * 2 > all) { _slotSky[slot] = true; continue; }
            // not moving on its own: the camera's motion explains most of it (a static prop with its own
            // rotation, a tree): moved with the scenery, never flipping to an object from one frame to the next
            if (fit * 2 > all) continue;
            // moving on its own: its pairs agree on one motion; scattered pairs (repetitive geometry matched to
            // the wrong neighbours) say nothing, and the piece stays with the camera
            // (the lists are sorted per axis: each axis is checked on its own)
            var md = _slotDisp[slot];
            int ax = 0, ay = 0, az = 0;
            for (var k = 0; k < _dx.Count; k++)
            {
                if (MathF.Abs(_dx[k] - md.X) <= 15f) ax++;
                if (MathF.Abs(_dy[k] - md.Y) <= 15f) ay++;
                if (MathF.Abs(_dz[k] - md.Z) <= 15f) az++;
            }
            var agree = Math.Min(ax, Math.Min(ay, az));
            if (agree * 2 < _dx.Count) { _slotMeasured[slot] = false; continue; }
            _slotObject[slot] = true;

            void Measure(in HleVertex n, in HleVertex p)
            {
                if (!n.Native || !p.Native || !(n.Camera.Z > 1f) || !(p.Camera.Z > 1f)) return;
                all++;
                if (Vector3.Distance(p.Camera, n.Camera) <= MathF.Max(2f, n.Camera.Z * 0.002f)) still++;
                if (_rigid.Explains(p.Camera, n.Camera)) fit++;
                if (_rigid.ExplainsTurn(p.Camera, n.Camera)) turnOnly++;
                if (hasTurn && Vector3.Distance(Vector3.Transform(n.Camera - turnT, turnQ) + turnT, p.Camera) <= MathF.Max(6f, n.Camera.Z * 0.01f)) turned++;
                var d = n.Camera - p.Camera;
                _dx.Add(d.X); _dy.Add(d.Y); _dz.Add(d.Z);
            }
        }
        // a character is one model: if any of its pieces moves on its own or is held by the camera, all of
        // them do (a piece moved with the scenery while its neighbours follow the character tore it apart)
        if (_model.Length >= slots)
        {
            var moving = new bool[slots];
            for (var slot = 1; slot < slots; slot++)
                if (_slotObject[slot] || FixedSlot(slot)) moving[Root(slot)] = true;
            for (var slot = 1; slot < slots; slot++)
            {
                var r = Root(slot);
                if (moving[r] && _modelParts[r] >= 2 && !WorldSlot(slot))
                {
                    _slotObject[slot] = true;
                    _slotHeld[slot] = false; // one rule for the whole character
                    _slotSky[slot] = false;
                    _slotTurnOn[slot] = false;
                }
            }
            // a piece without pairs this frame moves like its character's measured pieces (median)
            var mx = new List<float>(); var my = new List<float>(); var mz = new List<float>();
            for (var root = 1; root < slots; root++)
            {
                if (!moving[root] || _modelParts[root] < 2) continue;
                mx.Clear(); my.Clear(); mz.Clear();
                for (var slot = 1; slot < slots; slot++)
                    if (Root(slot) == root && _slotMeasured[slot] && _slotObject[slot]) { mx.Add(_slotDisp[slot].X); my.Add(_slotDisp[slot].Y); mz.Add(_slotDisp[slot].Z); }
                if (mx.Count == 0)
                {
                    // no piece of it measured: nothing to follow, its pieces stay with the camera
                    for (var slot = 1; slot < slots; slot++)
                        if (Root(slot) == root && !_slotMeasured[slot]) _slotObject[slot] = false;
                    continue;
                }
                mx.Sort(); my.Sort(); mz.Sort();
                var med = new Vector3(mx[mx.Count / 2], my[my.Count / 2], mz[mz.Count / 2]);
                for (var slot = 1; slot < slots; slot++)
                    if (Root(slot) == root && !_slotMeasured[slot] && _slotObject[slot]) _slotDisp[slot] = med;
            }
        }        if (ReprojectLog)
            Console.WriteLine($"[rigid] pairs={_rigid.Count} rot={2 * MathF.Acos(Math.Clamp(MathF.Abs(_rigid.Rotation.W), 0f, 1f)) * 2048f / MathF.PI:F1}u t={_rigid.Translation} objects={_slotObject.Take(slots).Count(b => b)}");

        void AddPair(in HleVertex n, in HleVertex p)
        {
            if (n.Native && p.Native && n.Camera.Z > 1f && p.Camera.Z > 1f) _rigid.Add(p.Camera, n.Camera);
        }
    }
    // the screen shift of a (non-scenery) object's centre, reprojected along its own motion, at this weight
    private float[] _objWeight = [];
    private Vector2[] _objShift = [];

    private bool ObjectShift(int slot, float weight, out Vector2 shift)
    {
        shift = default;
        if (slot <= 0 || slot >= _slotCentre.Length || WorldSlot(slot) || !(_slotCentre[slot].Z > 1f)) return false;
        if (_objWeight.Length < _slotCentre.Length)
        {
            _objWeight = new float[_slotCentre.Length];
            _objShift = new Vector2[_slotCentre.Length];
            Array.Fill(_objWeight, float.NaN);
        }
        if (_objWeight[slot] != weight || _objFrame != _current)
        {
            if (_objFrame != _current)
            {
                Array.Fill(_objWeight, float.NaN);
                _objFrame = _current;
            }
            _objWeight[slot] = weight;
            // the piece's centre in camera space, between its place last frame (same model point through its
            // previous pose) and now: a piece held by the camera does not move, others follow their own path
            var c = _slotCentre[slot];
            // (a partner that would jump the piece far in one frame is another object: no motion)
            // the pose partner must agree with what the piece's own corner pairs measured (look-alike pieces, e.g.
            // the forest's cards, can be given another piece's pose): otherwise the measured motion is used
            var poseOk = PreviousCamera(slot, c, out var was) && was.Z > 1f;
            if (IsObject(slot) && (!poseOk || Vector3.Distance(c - was, _slotDisp[slot]) > MathF.Max(20f, c.Z * 0.03f)))
            {
                was = c - _slotDisp[slot];
                poseOk = was.Z > 1f;
            }
            _objShift[slot] = poseOk && Vector3.Distance(was, c) < MathF.Max(250f, c.Z * 0.1f)
                ? ScreenOf(Vector3.Lerp(was, c, weight)) - ScreenOf(c)
                : Vector2.Zero;
        }
        shift = _objShift[slot];
        return float.IsFinite(shift.X);
    }

    private FrameGraph? _objFrame;

    private Vector2 ScreenOf(Vector3 c) => new(_wH * c.X / c.Z, _wH * c.Y / c.Z);
    private void TurnOnly(ref HleVertex v, float weight)
    {
        if (!_rot) return;
        var p = Turn(new Vector2(v.X, v.Y), weight);
        v.X = p.X;
        v.Y = p.Y;
    }

    // interpolated screen position of a triangle with no usable 3D pose
    public bool TryScreen(int index, in TriRecord tri, FrameGraph previous, float weight, out TriRecord moved)
    {
        moved = tri;
        if (_cut || previous != _previous || index >= _currentTris) return false;
        // unmoved since last frame, or part of an object held by the camera: as the game drew it
        // (2D only: a 3D triangle is decided per corner below, so an object's triangles never part ways)
        if (_fixedTri[index] && !(tri.A.Native || tri.B.Native || tri.C.Native)) return true;

        // geometry with its 3D camera position: taken to the world, moved back along its own motion and
        // projected again through the in-between camera. Every corner's motion depends on that corner only
        // (its position, its transform), so corners shared by neighbouring triangles move alike: no slits.
        if (_worldReady && (tri.A.Native || tri.B.Native || tri.C.Native))
        {
            // scenery: flat corners follow the field (shared with flat neighbours); an object's flat corners
            // move like its transform's centre
            var scenery = WorldSlot(tri.Transform) || WorldSlot(tri.TransformB) || WorldSlot(tri.TransformC) ||
                          World(in tri.A) || World(in tri.B) || World(in tri.C);
            var rest = 1f - weight;
            var owner = 0;
            // a tiny triangle (a snow flake, a spark) moves as one piece, by its first 3D corner
            if (Size(in tri) <= TinySize)
            {
                var lead = tri.A.Native ? tri.A : tri.B.Native ? tri.B : tri.C;
                var leadSlot = tri.A.Native ? tri.Transform : tri.B.Native ? tri.TransformB : tri.TransformC;
                float lx = lead.X, ly = lead.Y;
                Corner(ref lead, leadSlot, weight, rest, ref owner);
                float dx = lead.X - lx, dy = lead.Y - ly;
                moved.A.X += dx; moved.A.Y += dy;
                moved.B.X += dx; moved.B.Y += dy;
                moved.C.X += dx; moved.C.Y += dy;
                InterpDiag.WorldTris++;
                return true;
            }
            if (tri.A.Native) Corner(ref moved.A, tri.Transform, weight, rest, ref owner);
            if (tri.B.Native) Corner(ref moved.B, tri.TransformB, weight, rest, ref owner);
            if (tri.C.Native) Corner(ref moved.C, tri.TransformC, weight, rest, ref owner);
            if (!tri.A.Native) Flat(ref moved.A, scenery, owner, weight, rest);
            if (!tri.B.Native) Flat(ref moved.B, scenery, owner, weight, rest);
            if (!tri.C.Native) Flat(ref moved.C, scenery, owner, weight, rest);
            InterpDiag.WorldTris++;
            return true;
        }

        var source = _source[index];
        if (source >= 0)
        {
            // fixed on screen while the scene moves (HUD, overlays): stays where it is
            ref var was = ref CollectionsMarshal.AsSpan(previous.Tris)[source];
            if (Still(in was, in tri)) return true;
            if (ObjectOf(in tri) is { } obj)
            {
                // a 3D object (player model, weapon, HUD icon, tree, crate): each triangle goes from its own
                // previous place to its current one, unless that motion is unlike its object's (a mirrored
                // look-alike such as the other leg or another face of a box was paired): then like its object
                var own = Center(in tri) - (Center(in was) + _shift);
                if (!obj.Valid || (own - obj.Own).Length() <= MathF.Max(6f, Size(in tri) * 0.5f))
                {
                    moved.A = Blend(in was.A, in tri.A, weight, _shift);
                    moved.B = Blend(in was.B, in tri.B, weight, _shift);
                    moved.C = Blend(in was.C, in tri.C, weight, _shift);
                    return true;
                }
                var shift = obj.Own * (1f - weight);
                moved.A.X -= shift.X; moved.A.Y -= shift.Y;
                moved.B.X -= shift.X; moved.B.Y -= shift.Y;
                moved.C.X -= shift.X; moved.C.Y -= shift.Y;
                return true;
            }
            // moving on its own while the camera turns: its own motion, as one piece
            if (_rot && _independent[index])
            {
                moved.A = Blend(in was.A, in tri.A, weight, _shift);
                moved.B = Blend(in was.B, in tri.B, weight, _shift);
                moved.C = Blend(in was.C, in tri.C, weight, _shift);
                return true;
            }
        }
        // a flat screen sprite without a partner (a HUD digit that changed or has look-alikes): stays put
        if (source < 0 && Sprite(in tri)) return true;
        // entirely inside screen areas that stay put while the camera turns (HUD icons, the player model)
        // (only without 3D: the HUD is then known exactly, by its unmoved look-alikes)
        if (!_worldReady && InStillArea(in tri)) return true;
        if (OwnMotion && source >= 0)
        {
            // a paired triangle moving clearly unlike the scene around it moves on its own
            ref var before = ref CollectionsMarshal.AsSpan(previous.Tris)[source];
            var center = Center(in tri);
            var own = center - (Center(in before) + _shift);
            var field = Sample(center.X, center.Y);
            if ((own - field).Length() > MathF.Max(6f, field.Length() * 0.35f))
            {
                moved.A = Blend(in before.A, in tri.A, weight, _shift);
                moved.B = Blend(in before.B, in tri.B, weight, _shift);
                moved.C = Blend(in before.C, in tri.C, weight, _shift);
                return true;
            }
        }

        var back = 1f - weight;
        if (ObjectOf(in tri) is { } piece)
        {
            // a piece of a 3D object without a partner: moves like the rest of its object (its average own
            // motion), or stays put when the object has no pairs at all
            if (!piece.Valid) return true;
            var shift = piece.Own * back;
            moved.A.X -= shift.X; moved.A.Y -= shift.Y;
            moved.B.X -= shift.X; moved.B.Y -= shift.Y;
            moved.C.X -= shift.X; moved.C.Y -= shift.Y;
            return true;
        }
        Follow(ref moved.A, back);
        Follow(ref moved.B, back);
        Follow(ref moved.C, back);
        return true;
    }

    private void Rigid(ref HleVertex v, float back, Vector2 offset)
    {
        if (_rot)
        {
            var p = Turn(new Vector2(v.X, v.Y), 1f - back);
            v.X = p.X;
            v.Y = p.Y;
        }
        v.X -= offset.X * back;
        v.Y -= offset.Y * back;
    }

    // ---- 3D objects: triangles sharing a transform are one rigid piece ----
    private struct Piece
    {
        public bool Valid, Fixed;
        public Vector2 Offset, Own;
        public int Count, Still;
        public float SumX, SumY, OwnX, OwnY;
    }

    private Piece[] _pieces = [];
    private readonly List<float> _pieceX = [];

    private Piece? ObjectOf(in TriRecord tri)
    {
        var slot = tri.Transform;
        if (!PerObject || slot <= 0 || slot >= _pieces.Length || WorldSlot(slot)) return null;
        return _pieces[slot];
    }

    private static readonly bool PerObject = Environment.GetEnvironmentVariable("RECOMPONE_SCREEN_NO_OBJECTS") != "1";

    private void CollectObjects(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before, FrameGraph current)
    {
        var slots = current.Transforms.Count + 1;
        if (_pieces.Length < slots) _pieces = new Piece[slots];
        Array.Clear(_pieces, 0, slots);
        for (var i = 0; i < now.Length; i++)
        {
            var slot = now[i].Transform;
            if (slot <= 0 || slot >= slots || _source[i] < 0) continue;
            ref var piece = ref _pieces[slot];
            var center = Center(in now[i]);
            var was = Center(in before[_source[i]]);
            var residual = center - MapPrevious(was);
            var own = center - (was + _shift);
            piece.Count++;
            piece.SumX += residual.X;
            piece.SumY += residual.Y;
            piece.OwnX += own.X;
            piece.OwnY += own.Y;
            // stays on screen while the camera turn would have moved it: held by the camera
            if (_rot && own.Length() < OnScreenMotion && residual.Length() > IndependentMotion) piece.Still++;
        }
        for (var slot = 1; slot < slots; slot++)
        {
            ref var piece = ref _pieces[slot];
            if (piece.Count < 1) continue;
            piece.Valid = true;
            piece.Fixed = piece.Still * 2 > piece.Count;
            piece.Offset = new Vector2(piece.SumX / piece.Count, piece.SumY / piece.Count);
            piece.Own = new Vector2(piece.OwnX / piece.Count, piece.OwnY / piece.Count);
        }

        // second pass: the object's own motion without the pairs far from the first estimate (mirrored
        // look-alikes paired with the wrong part)
        for (var slot = 1; slot < slots; slot++)
        {
            _pieces[slot].OwnX = _pieces[slot].OwnY = 0f;
            _pieces[slot].Still = 0;
        }
        for (var i = 0; i < now.Length; i++)
        {
            var slot = now[i].Transform;
            if (slot <= 0 || slot >= slots || _source[i] < 0) continue;
            ref var piece = ref _pieces[slot];
            var own = Center(in now[i]) - (Center(in before[_source[i]]) + _shift);
            if ((own - piece.Own).Length() > MathF.Max(6f, Size(in now[i]) * 0.5f)) continue;
            piece.OwnX += own.X;
            piece.OwnY += own.Y;
            piece.Still++;
        }
        for (var slot = 1; slot < slots; slot++)
        {
            ref var piece = ref _pieces[slot];
            if (piece.Still > 0) piece.Own = new Vector2(piece.OwnX / piece.Still, piece.OwnY / piece.Still);
        }
    }

    // ---- screen areas that stay put while the camera turns ----
    // Learned over frames: in a cell where, while the scene turns, the paired triangles keep (almost) still,
    // the score rises; elsewhere it falls. Triangles entirely in high-score cells do not follow the scene.
    private readonly float[] _stillScore = new float[GridCols * GridRows];
    private readonly int[] _stillVotes = new int[GridCols * GridRows];
    private readonly int[] _moveVotes = new int[GridCols * GridRows];
    private const float StillOn = 3f;

    private void LearnStillAreas(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before)
    {
        if (!_rot) return;
        Array.Clear(_stillVotes);
        Array.Clear(_moveVotes);
        for (var i = 0; i < now.Length; i++)
        {
            if (_source[i] < 0) continue;
            var center = Center(in now[i]);
            var was = Center(in before[_source[i]]);
            var turned = (MapPrevious(was) - (was + _shift)).Length();
            if (turned < 8f) continue; // the camera turn would not have moved it much: no evidence
            var own = (center - (was + _shift)).Length();
            var cell = Cell(center);
            if (own < 3f) _stillVotes[cell]++;
            else _moveVotes[cell]++;
        }
        for (var cell = 0; cell < _stillScore.Length; cell++)
        {
            if (_stillVotes[cell] + _moveVotes[cell] == 0) continue;
            var target = _stillVotes[cell] > _moveVotes[cell] ? 6f : 0f;
            _stillScore[cell] += (target - _stillScore[cell]) * 0.35f;
        }
    }

    private bool InStillArea(in TriRecord tri)
    {
        if (!_rot) return false;
        return _stillScore[Cell(new Vector2(tri.A.X, tri.A.Y))] >= StillOn &&
               _stillScore[Cell(new Vector2(tri.B.X, tri.B.Y))] >= StillOn &&
               _stillScore[Cell(new Vector2(tri.C.X, tri.C.Y))] >= StillOn;
    }

    // half of a screen-aligned rectangle with screen-aligned texture: interface art, not perspective geometry
    private static bool Sprite(in TriRecord tri)
    {
        if (tri.A.Native || tri.B.Native || tri.C.Native) return false;
        // small only: digits and icons; the distant forest wall is made of large screen-aligned cards
        if (Size(in tri) > 16f) return false;
        return RightAngle(in tri.A, in tri.B, in tri.C) || RightAngle(in tri.B, in tri.C, in tri.A) ||
               RightAngle(in tri.C, in tri.A, in tri.B);

        // corner a with one edge horizontal and one vertical, in both screen and texture space
        static bool RightAngle(in HleVertex a, in HleVertex b, in HleVertex c) =>
            Aligned(a.X, a.Y, b.X, b.Y, c.X, c.Y) && (Aligned(a.U, a.V, b.U, b.V, c.U, c.V) || a.U == b.U && a.U == c.U);

        static bool Aligned(float ax, float ay, float bx, float by, float cx, float cy) =>
            (MathF.Abs(ay - by) < 0.5f && MathF.Abs(ax - cx) < 0.5f) || (MathF.Abs(ax - bx) < 0.5f && MathF.Abs(ay - cy) < 0.5f);
    }

    // every corner at the same place in both frames (within half a pixel)
    private bool Still(in TriRecord before, in TriRecord now)
    {
        static bool Same(in HleVertex a, in HleVertex b, Vector2 shift) =>
            MathF.Abs(a.X + shift.X - b.X) < 0.5f && MathF.Abs(a.Y + shift.Y - b.Y) < 0.5f;
        return Same(in before.A, in now.A, _shift) && Same(in before.B, in now.B, _shift) && Same(in before.C, in now.C, _shift);
    }

    private void Follow(ref HleVertex v, float back)
    {
        var f = Sample(v.X, v.Y) * back;
        if (_rot)
        {
            // camera turn: exact for any depth (a rotation maps screen points projectively)
            var p = Turn(new Vector2(v.X, v.Y), 1f - back);
            v.X = p.X;
            v.Y = p.Y;
        }
        v.X -= f.X;
        v.Y -= f.Y;
    }

    // ---- world geometry re-projected through the in-between camera ----
    // Vertices projected with the camera matrix itself (the ground, the scenery) carry their camera-space
    // position. With both frames' cameras known (C = S * U * world + T), such a point is taken back to the
    // world and projected again with the camera at the in-between moment: orientation slerped, position
    // lerped. Exact for any depth, and vertices shared by neighbouring triangles stay shared.
    private static readonly bool WorldEnabled = Environment.GetEnvironmentVariable("RECOMPONE_SCREEN_NO_WORLD") != "1";
    private readonly HashSet<int> _worldSerials = [];
    private bool _worldReady;
    private Quaternion _wqNow, _wqPrev, _wqConjNow;
    private Vector3 _wsNow, _wsPrev, _wtNow, _wPosNow, _wPosPrev;
    private float _wWeight = float.NaN;
    private Quaternion _wqAt;
    private Vector3 _wsAt, _wPosAt;

    private void PrepareWorld(FrameGraph current, FrameGraph previous)
    {
        _worldReady = false;
        _worldSerials.Clear();
        _wWeight = float.NaN;
        var slots = current.Transforms.Count + 1;
        if (_worldSlot.Length < slots) _worldSlot = new bool[slots];
        Array.Clear(_worldSlot, 0, slots);

        // the camera of each frame: the transform drawing the most triangles (the scenery), taken from the
        // frame's own records so it is the one its points were projected with
        var now = CameraOf(current);
        var before = CameraOf(previous);
        if (now < 0) return;
        var camera = current.Transforms[now];
        for (var index = 0; index < current.Transforms.Count; index++)
        {
            if (!SameMatrix(current.Transforms[index], camera)) continue;
            _worldSerials.Add(current.Transforms[index].Serial);
            _worldSlot[index + 1] = true;
        }

        if (!WorldEnabled || before < 0) return;
        var cameraBefore = previous.Transforms[before];
        if (camera.H <= 0 || Math.Abs(camera.H - cameraBefore.H) > 0) return;
        if (!Orthonormal(Rows(camera, _rowsNow), out _wqNow, out _wsNow) ||
            !Orthonormal(Rows(cameraBefore, _rowsPrev), out _wqPrev, out _wsPrev)) return;
        if (MathF.Abs(Quaternion.Dot(_wqNow, _wqPrev)) < 0.86f) return;
        if (Quaternion.Dot(_wqNow, _wqPrev) < 0f) _wqPrev = Quaternion.Negate(_wqPrev);
        _wqConjPrev = Quaternion.Conjugate(_wqPrev);
        _wqConjNow = Quaternion.Conjugate(_wqNow);
        _wtNow = new Vector3(camera.TX, camera.TY, camera.TZ);
        _wtPrev = new Vector3(cameraBefore.TX, cameraBefore.TY, cameraBefore.TZ);
        _wH = camera.H;
        // camera positions in each frame's world: p = -U^T * S^-1 * T
        _wPosNow = -Vector3.Transform(_wtNow / _wsNow, _wqConjNow);
        _wPosPrev = -Vector3.Transform(_wtPrev / _wsPrev, _wqConjPrev);
        if (WorldLog && _worldLogs == 5)
            foreach (var t in current.Transforms)
                Console.WriteLine($"[xf] serial={t.Serial} tris={t.Tris} h={t.H} ofx={t.OFX} ofy={t.OFY} t=({t.TX},{t.TY},{t.TZ}) r0=({t.R0},{t.R1},{t.R2}) world={_worldSerials.Contains(t.Serial)}");
        if (WorldLog && _worldLogs++ < 20)
            Console.WriteLine($"[world] serials={_worldSerials.Count} transforms={current.Transforms.Count} t=({camera.TX},{camera.TY},{camera.TZ}) prevT=({cameraBefore.TX},{cameraBefore.TY},{cameraBefore.TZ}) tris={camera.Tris}");
        _worldReady = true;
    }

    // the camera turn for flat geometry (the field and its turn) from the same records as the 3D one: the
    // captured view lags a frame while turning, and two cameras in one picture distort it
    private void UseWorldCamera(FrameGraph current, FrameGraph previous)
    {
        var now = current.Transforms[CameraOf(current)];
        var before = previous.Transforms[CameraOf(previous)];
        _qNow = _wqNow;
        _qPrev = _wqPrev;
        _sNow = _wsNow;
        _sPrev = _wsPrev;
        _h = _wH;
        _ofxNow = now.OFX / 65536f;
        _ofxPrev = before.OFX / 65536f;
        // projection centres are absolute: each frame's half of video memory
        _ofyNow = now.OFY / 65536f % 240f + (current.HasTarget ? current.TargetY : 0);
        _ofyPrev = before.OFY / 65536f % 240f + (previous.HasTarget ? previous.TargetY : 0);
        _mapPrev = Compose(_sNow, Matrix4x4.CreateFromQuaternion(_qNow), Matrix4x4.CreateFromQuaternion(_qPrev), _sPrev);
        _turnWeight = float.NaN;
        _rot = RotationEnabled;
    }

    private readonly float[] _rowsNow = new float[9], _rowsPrev = new float[9];
    private float _wH;

    private static (int X, int Y, int Z) _lastCamT;
    private static bool _hasLastCam;
    private static readonly Dictionary<FrameGraph, (int Index, int Count, int Serial)> _camCache = new(ReferenceEqualityComparer.Instance);

    internal static int CameraOf(FrameGraph graph)
    {
        // the transform the game's terrain projector used (exact). The terrain is projected in pieces, each
        // with its own origin (translation): always the first one projected in the frame, so consecutive frames
        // compare the same piece (picking the busiest piece alternated between two origins: the camera seemed
        // to jump thousands of units every frame and the scenery shook)
        // pieces alternate between frames: the piece whose origin is nearest the one chosen before (a frame
        // keeps its choice: it is asked for both as the current and as the previous frame)
        if (_camCache.TryGetValue(graph, out var cached) && cached.Count == graph.Transforms.Count && cached.Count > 0 &&
            cached.Serial == graph.Transforms[0].Serial) return cached.Index;
        var best = -1;
        var bestDistance = long.MaxValue;
        for (var i = 0; i < graph.Transforms.Count; i++)
        {
            var t = graph.Transforms[i];
            if (!ScreenView.IsScenery(t.Serial) || t.Tris == 0) continue;
            long dx = t.TX - _lastCamT.X, dy = t.TY - _lastCamT.Y, dz = t.TZ - _lastCamT.Z;
            var d = _hasLastCam ? dx * dx + dy * dy + dz * dz : -t.Tris;
            if (best < 0 || d < bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }
        if (best >= 0)
        {
            var chosen = graph.Transforms[best];
            _lastCamT = (chosen.TX, chosen.TY, chosen.TZ);
            _hasLastCam = true;
            if (_camCache.Count > 8) _camCache.Clear();
            _camCache[graph] = (best, graph.Transforms.Count, graph.Transforms[0].Serial);
            return best;
        }
        for (var i = 0; i < graph.Transforms.Count; i++)
            if (best < 0 || graph.Transforms[i].Tris > graph.Transforms[best].Tris) best = i;
        return best >= 0 && graph.Transforms[best].Tris >= 50 ? best : -1;
    }

    private static bool SameMatrix(in TransformRecord a, in TransformRecord b) =>
        a.R0 == b.R0 && a.R1 == b.R1 && a.R2 == b.R2 && a.R3 == b.R3 && a.R4 == b.R4 && a.R5 == b.R5 &&
        a.R6 == b.R6 && a.R7 == b.R7 && a.R8 == b.R8 && a.TX == b.TX && a.TY == b.TY && a.TZ == b.TZ;

    internal static float[] Rows(in TransformRecord t, float[] rows)
    {
        rows[0] = t.R0 / 4096f; rows[1] = t.R1 / 4096f; rows[2] = t.R2 / 4096f;
        rows[3] = t.R3 / 4096f; rows[4] = t.R4 / 4096f; rows[5] = t.R5 / 4096f;
        rows[6] = t.R6 / 4096f; rows[7] = t.R7 / 4096f; rows[8] = t.R8 / 4096f;
        return rows;
    }
    private const float WorldJump = 4000f;
    private const float TinySize = 12f;

    private bool FarOff(in Vector3 c) => !(c.Z > 1f) || MathF.Abs(c.X) * _wH > 900f * c.Z || MathF.Abs(c.Y) * _wH > 900f * c.Z;
    private static readonly bool WorldLog = Environment.GetEnvironmentVariable("RECOMPONE_WORLD_LOG") == "1";
    private int _worldLogs, _worldChecks, _poseLogs;

    // diagnostics: a 3D corner taken back to weight 0 must land where its partner was in the previous frame
    private void CheckWorld(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before)
    {
        var scenery = new List<float>();
        var objects = new List<float>();
        var raw = new List<float>();
        var turned = new List<float>();
        for (var i = 0; i < now.Length; i++)
        {
            var source = _source[i];
            if (source < 0 || !now[i].A.Native || !before[source].A.Native) continue;
            var v = now[i].A;
            var world = World(in v) || WorldSlot(now[i].Transform);
            var motion = _sceneryMotion;
            if (!world)
            {
                var slot = now[i].Transform;
                if (slot <= 0) _slotOfSerial.TryGetValue(v.Transform, out slot);
                if (!PoseMotion(slot, v.Camera, out motion)) continue;
            }
            if (!Reproject(ref v, 0f, motion)) continue;
            var target = new Vector2(before[source].A.X, before[source].A.Y) + _shift;
            var error = Vector2.Distance(new Vector2(v.X, v.Y), target);
            (world ? scenery : objects).Add(error);
            if (world) turned.Add(Vector2.Distance(MapPrevious(Center(in before[source])), Center(in now[i])));
            raw.Add(Vector2.Distance(new Vector2(now[i].A.X, now[i].A.Y), target));
        }
        static string Med(List<float> l)
        {
            if (l.Count == 0) return "-";
            l.Sort();
            return $"{l[l.Count / 2]:F1}/{l[l.Count * 9 / 10]:F1} n={l.Count}";
        }
        // per object transform: how many of its 3D corners, taken back through its partner pose, land on a
        // 3D corner the game really drew last frame
        var drawn = new HashSet<(int, int, int)>();
        foreach (ref readonly var t in before)
            foreach (var v in new[] { t.A, t.B, t.C })
                if (v.Native) drawn.Add(((int)MathF.Round(v.Camera.X / 2f), (int)MathF.Round(v.Camera.Y / 2f), (int)MathF.Round(v.Camera.Z / 2f)));
        var report = new System.Text.StringBuilder();
        for (var slot = 1; slot < _slotTris.Length && slot <= _current!.Transforms.Count; slot++)
        {
            if (WorldSlot(slot) || FixedSlot(slot) || _slotTris[slot] is not { Count: >= 4 } list) continue;
            int hit = 0, all = 0;
            foreach (var i in list)
                for (var k = 0; k < 3; k++)
                {
                    var v = k == 0 ? now[i].A : k == 1 ? now[i].B : now[i].C;
                    var vs = k == 0 ? now[i].Transform : k == 1 ? now[i].TransformB : now[i].TransformC;
                    if (vs <= 0) _slotOfSerial.TryGetValue(v.Transform, out vs);
                    if (vs != slot) continue;
                    if (!v.Native || !PreviousCamera(slot, v.Camera, out var was)) continue;
                    all++;
                    var found = false;
                    for (var dx = -1; dx <= 1 && !found; dx++)
                    for (var dy = -1; dy <= 1 && !found; dy++)
                    for (var dz = -1; dz <= 1 && !found; dz++)
                        found = drawn.Contains(((int)MathF.Round(was.X / 2f) + dx, (int)MathF.Round(was.Y / 2f) + dy, (int)MathF.Round(was.Z / 2f) + dz));
                    if (found) hit++;
                }
            var tr = _current.Transforms[slot - 1];
            if (all > 0 && hit < all) report.Append($" s{slot}(T={tr.TX},{tr.TY},{tr.TZ} tris={list.Count} hit={hit}/{all} partner={_slotPartner[slot]})");
            if (all == 0) report.Append($" s{slot}(T={tr.TX},{tr.TY},{tr.TZ} tris={list.Count} NOPARTNER)");
        }
        Console.WriteLine($"[posechk]{report}");
        Console.WriteLine($"[worldchk] scenery={Med(scenery)} objects={Med(objects)} raw={Med(raw)} turnOnly={Med(turned)} jump={Vector3.Distance(_wPosNow, _wPosPrev):F0}");
        _wWeight = float.NaN;
    }

    private bool World(in HleVertex v) => v.Native && _worldSerials.Contains(v.Transform);

    private bool WorldSlot(int slot) => slot > 0 && slot < _worldSlot.Length && _worldSlot[slot];

    // a 3D corner re-projected: scenery as fixed in the world; an object through its own transform in the
    // previous frame (the same model point placed by last frame's pose), or else along its transform's
    // median motion. A corner that cannot be re-projected (at the camera) follows the field.
    private void Corner(ref HleVertex v, int slot, float weight, float rest, ref int owner)
    {
        if (slot <= 0) _slotOfSerial.TryGetValue(v.Transform, out slot);
        // held by the camera (same matrix last frame, a HUD icon): exactly where the game drew it
        if (ModelShift(slot, weight, out var shift))
        {
            if (owner == 0) owner = slot;
            v.X += shift.X;
            v.Y += shift.Y;
            return;
        }
        if (FixedSlot(slot)) return;
        if (owner == 0 && slot > 0 && !WorldSlot(slot)) owner = slot;
        // far off screen (where the GTE saturates the words, so the same point may be flat in a neighbour):
        // the screen field, exact there for the far sky, keeps shared corners alike
        if (FarOff(in v.Camera) || !Reproject(ref v, weight, MotionOf(slot, in v))) Follow(ref v, rest);
    }

    private Vector3 MotionOf(int slot, in HleVertex v)
    {
        if (World(in v) || WorldSlot(slot)) return _sceneryMotion;
        if (PoseMotion(slot, v.Camera, out var motion)) return motion;
        return slot > 0 && slot < _slotMotion.Length && _slotMotionCount[slot] > 0 ? _slotMotion[slot] : _sceneryMotion;
    }

    // a flat corner: scenery follows the field; an object's moves like its transform's centre
    private void Flat(ref HleVertex v, bool scenery, int owner, float weight, float rest)
    {
        if (!scenery && ModelShift(owner, weight, out var piece))
        {
            v.X += piece.X;
            v.Y += piece.Y;
            return;
        }
        if (scenery || owner <= 0 || owner >= _slotCentre.Length || !(_slotCentre[owner].Z > 1f))
        {
            Follow(ref v, rest);
            return;
        }
        if (_centreWeight[owner] != weight)
        {
            _centreWeight[owner] = weight;
            var centre = new HleVertex { Camera = _slotCentre[owner], Native = true };
            _centreShift[owner] = Reproject(ref centre, weight, MotionOf(owner, in centre))
                ? new Vector2(centre.X, centre.Y) : new Vector2(float.NaN);
        }
        var shift = _centreShift[owner];
        if (!float.IsFinite(shift.X))
        {
            Follow(ref v, rest);
            return;
        }
        v.X += shift.X;
        v.Y += shift.Y;
    }

    // per transform: the mean camera-space position of its 3D corners (a stand-in for its flat corners)
    private Vector3[] _slotCentre = [];
    private float[] _centreWeight = [];
    private Vector2[] _centreShift = [];
    private int[] _centreCounts = [];

    private void CollectCentres(ReadOnlySpan<TriRecord> now, int slots)
    {
        if (_slotCentre.Length < slots)
        {
            _slotCentre = new Vector3[slots];
            _centreWeight = new float[slots];
            _centreShift = new Vector2[slots];
        }
        Array.Clear(_slotCentre, 0, slots);
        Array.Fill(_centreWeight, float.NaN, 0, slots);
        if (_centreCounts.Length < slots) _centreCounts = new int[slots];
        var counts = _centreCounts;
        Array.Clear(counts, 0, slots);
        foreach (ref readonly var t in now)
        {
            Add(in t.A);
            Add(in t.B);
            Add(in t.C);
        }
        for (var s = 1; s < slots; s++)
            if (counts[s] > 0) _slotCentre[s] /= counts[s];
        return;

        void Add(in HleVertex v)
        {
            if (!v.Native || !_slotOfSerial.TryGetValue(v.Transform, out var slot) || slot >= slots) return;
            _slotCentre[slot] += v.Camera;
            counts[slot]++;
        }
    }
    // ---- articulated models (characters) move as one piece ----
    // Their parts are posed by the game 20 times a second; interpolating each part on its own opens slits
    // at the joints. The whole model is moved by its centre's interpolated motion and keeps the pose the
    // game drew (like frame generation): smooth on screen, never torn. Parts close together in camera
    // space belong to one model; one with at least MinParts parts is articulated.
    private static readonly bool RigidModels = Environment.GetEnvironmentVariable("RECOMPONE_PART_INTERP") != "1";
    private const int MinParts = 4;
    private const float ModelReach = 700f;
    private int[] _model = [];
    private int[] _modelParts = [];
    private int[] _modelMoving = [];
    private Vector3[] _modelCentre = [];
    private Vector3[] _modelMotion = [];
    private int[] _modelCount = [];
    private float[] _modelWeight = [];
    private Vector2[] _modelShift = [];

    private int Root(int i)
    {
        while (_model[i] != i) i = _model[i] = _model[_model[i]];
        return i;
    }

    private void GroupModels(FrameGraph current, int slots)
    {
        if (_model.Length < slots)
        {
            _model = new int[slots];
            _modelParts = new int[slots];
            _modelMoving = new int[slots];
            _modelCentre = new Vector3[slots];
            _modelMotion = new Vector3[slots];
            _modelCount = new int[slots];
            _modelWeight = new float[slots];
            _modelShift = new Vector2[slots];
        }
        for (var i = 0; i < slots; i++) _model[i] = i;
        Array.Clear(_modelParts, 0, slots);
        Array.Clear(_modelMoving, 0, slots);
        Array.Clear(_modelCentre, 0, slots);
        Array.Clear(_modelMotion, 0, slots);
        Array.Clear(_modelCount, 0, slots);
        Array.Fill(_modelWeight, float.NaN, 0, slots);
        if (!RigidModels) return;
        bool Part(int s) => !WorldSlot(s) && _slotCorners.Length > s && _slotCorners[s] is { Count: > 0 };
        for (var a = 1; a < slots; a++)
        {
            if (!Part(a)) continue;
            var ta = current.Transforms[a - 1];
            var oa = new Vector3(ta.TX, ta.TY, ta.TZ);
            for (var b = a + 1; b < slots; b++)
            {
                if (!Part(b)) continue;
                var tb = current.Transforms[b - 1];
                if (Vector3.Distance(oa, new Vector3(tb.TX, tb.TY, tb.TZ)) > ModelReach) continue;
                int ra = Root(a), rb = Root(b);
                if (ra != rb) _model[rb] = ra;
            }
        }
        for (var s = 1; s < slots; s++)
        {
            if (!Part(s)) continue;
            var r = Root(s);
            _modelParts[r]++;
            if (!FixedSlot(s)) _modelMoving[r]++;
            foreach (var c in _slotCorners[s]!)
            {
                _modelCentre[r] += c;
                _modelMotion[r] += MotionOfPoint(s, c);
                _modelCount[r]++;
            }
        }
        for (var s = 1; s < slots; s++)
            if (_modelCount[s] > 0)
            {
                _modelCentre[s] /= _modelCount[s];
                _modelMotion[s] /= _modelCount[s];
            }
    }

    private Vector3 MotionOfPoint(int slot, Vector3 c) =>
        PoseMotion(slot, c, out var motion) ? motion
        : slot > 0 && slot < _slotMotion.Length && _slotMotionCount[slot] > 0 ? _slotMotion[slot] : _sceneryMotion;

    // the screen shift of the articulated model a part belongs to, at this weight
    private bool ModelShift(int slot, float weight, out Vector2 shift)
    {
        shift = default;
        if (!RigidModels || slot <= 0 || slot >= _model.Length || WorldSlot(slot)) return false;
        var r = Root(slot);
        // a model held by the camera as a whole (a HUD icon) stays exactly as drawn
        if (_modelParts[r] < MinParts || _modelCount[r] == 0 || _modelMoving[r] == 0) return false;
        if (_modelWeight[r] != weight)
        {
            _modelWeight[r] = weight;
            var centre = new HleVertex { Camera = _modelCentre[r], Native = true };
            var c = _modelCentre[r];
            float x0 = _wH * c.X / c.Z, y0 = _wH * c.Y / c.Z;
            _modelShift[r] = Reproject(ref centre, weight, _modelMotion[r]) ? new Vector2(centre.X, centre.Y) : new Vector2(float.NaN);
        }
        shift = _modelShift[r];
        return float.IsFinite(shift.X);
    }
    // ---- objects: each transform paired with its transform of the previous frame ----
    // The pairs of an object's triangles vote for the previous transform they came from. A model point is
    // then known exactly in both frames: v = R_now^-1 (c - T_now), c_before = R_before v + T_before.
    private readonly Dictionary<int, int> _slotOfSerial = new();
    private int[] _slotPartner = [];
    private Matrix4x4[] _slotInverse = [];
    private bool[] _slotInverseOk = [];
    private bool[] _slotFixed = [];

    // an object that did not move relative to the camera (HUD icons): drawn as the game drew it
    private bool FixedSlot(int slot) => slot > 0 && slot < _slotFixed.Length && _slotFixed[slot];
    private readonly Dictionary<int, int> _votes = new();

    private void MatchPoses(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before, FrameGraph current, int slots)
    {
        if (_slotPartner.Length < slots)
        {
            _slotPartner = new int[slots];
            _slotInverse = new Matrix4x4[slots];
            _slotInverseOk = new bool[slots];
            _slotFixed = new bool[slots];
        }
        Array.Clear(_slotPartner, 0, slots);
        Array.Clear(_slotFixed, 0, slots);
        _slotOfSerial.Clear();
        for (var i = 0; i < current.Transforms.Count; i++) _slotOfSerial[current.Transforms[i].Serial] = i + 1;
        if (!_worldReady || !PoseMatching) return;
        IndexPreviousMatrices(_previous!);
        // the 3D corners the game drew last frame, and each current transform's own 3D corners
        _drawnPrev.Clear();
        foreach (ref readonly var t in CollectionsMarshal.AsSpan(_previous!.Tris))
        {
            if (t.A.Native) _drawnPrev.Add(Cell3(t.A.Camera));
            if (t.B.Native) _drawnPrev.Add(Cell3(t.B.Camera));
            if (t.C.Native) _drawnPrev.Add(Cell3(t.C.Camera));
        }
        if (_slotCorners.Length < slots) Array.Resize(ref _slotCorners, slots);
        for (var k = 0; k < slots; k++) _slotCorners[k]?.Clear();
        foreach (ref readonly var t in now)
        {
            AddCorner(in t.A, t.Transform);
            AddCorner(in t.B, t.TransformB);
            AddCorner(in t.C, t.TransformC);
        }
        // every previous object transform as a pose in its frame's world: where its model origin is and how
        // its model axes lie (the camera taken out)
        var previousCount = _previous!.Transforms.Count;
        if (_prevPose.Length < previousCount + 1) _prevPose = new Pose[previousCount + 1];
        for (var j = 1; j <= previousCount; j++)
            _prevPose[j] = PoseOf(_previous.Transforms[j - 1], false);
        for (var slot = 1; slot < slots; slot++)
        {
            if (WorldSlot(slot)) continue;
            var t = current.Transforms[slot - 1];
            var m = new Matrix4x4(t.R0 / 4096f, t.R1 / 4096f, t.R2 / 4096f, 0, t.R3 / 4096f, t.R4 / 4096f, t.R5 / 4096f, 0,
                t.R6 / 4096f, t.R7 / 4096f, t.R8 / 4096f, 0, 0, 0, 0, 1);
            if (!Matrix4x4.Invert(m, out var inverse)) continue;
            _slotInverse[slot] = inverse;

            // the same matrix last frame: the object did not move relative to the camera (a HUD icon)
            if (_previousMatrices.TryGetValue(Key(in t), out var same))
            {
                _slotPartner[slot] = same;
                _slotFixed[slot] = true;
                continue;
            }
            // otherwise the previous transform with the closest pose in the world: a part moves a little per
            // frame, while other parts (the other arm, a look-alike crate) are far or turned otherwise
            // otherwise among the previous transforms with a close pose in the world (a part moves a little
            // per frame), the one that takes the most of this part's corners exactly onto corners the game
            // drew last frame; small parts close together (hand, fingers, gun) are told apart that way
            var pose = PoseOf(t, true);
            _candidates.Clear();
            for (var j = 1; j <= previousCount; j++)
            {
                ref readonly var q = ref _prevPose[j];
                if (!q.Valid) continue;
                var cost = Vector3.Distance(pose.Origin, q.Origin + _sceneryMotion) +
                           PoseTurnWeight * (Vector3.Distance(pose.X, q.X) + Vector3.Distance(pose.Y, q.Y) + Vector3.Distance(pose.Z, q.Z));
                if (cost < PoseReach) _candidates.Add((cost, j));
            }
            _candidates.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            int best = _candidates.Count > 0 ? _candidates[0].Item2 : 0, bestHits = -1;
            if (_candidates.Count > 1 && _slotCorners[slot] is { Count: > 0 } corners)
                for (var k = 0; k < _candidates.Count && k < 6; k++)
                {
                    _slotPartner[slot] = _candidates[k].Item2;
                    var hits = 0;
                    foreach (var c in corners)
                        if (PreviousCamera(slot, c, out var was) && DrawnBefore(was)) hits++;
                    if (hits > bestHits)
                    {
                        bestHits = hits;
                        best = _candidates[k].Item2;
                    }
                }
            _slotPartner[slot] = best;
        }
    }

    private readonly Dictionary<(long, long, long, long), int> _previousMatrices = new();

    // the exact matrix: rotation packed in 16-bit fields, translation as is
    private static (long, long, long, long) Key(in TransformRecord t) => (
        ((long)(ushort)t.R0 << 48) | ((long)(ushort)t.R1 << 32) | ((long)(ushort)t.R2 << 16) | (ushort)t.R3,
        ((long)(ushort)t.R4 << 48) | ((long)(ushort)t.R5 << 32) | ((long)(ushort)t.R6 << 16) | (ushort)t.R7,
        ((long)(ushort)t.R8 << 32) | (uint)t.TX,
        ((long)t.TY << 32) | (uint)t.TZ);

    private void IndexPreviousMatrices(FrameGraph previous)
    {
        _previousMatrices.Clear();
        var seen = new HashSet<(long, long, long, long)>();
        for (var i = 0; i < previous.Transforms.Count; i++)
        {
            var key = Key(previous.Transforms[i]);
            // a matrix used by several transforms (instances at the same place) names none of them
            if (!seen.Add(key)) _previousMatrices.Remove(key);
            else _previousMatrices[key] = i + 1;
        }
    }

    // paired 3D corners of the slot that its current partner places exactly on their partner's position
    private int Inliers(List<int> list, int slot, ReadOnlySpan<TriRecord> before)
    {
        var inliers = 0;
        var now = CollectionsMarshal.AsSpan(_current!.Tris);
        foreach (var i in list)
        {
            var source = _source[i];
            if (source < 0) continue;
            for (var corner = 0; corner < 3; corner++)
            {
                var a = corner == 0 ? now[i].A : corner == 1 ? now[i].B : now[i].C;
                var b = corner == 0 ? before[source].A : corner == 1 ? before[source].B : before[source].C;
                if (!a.Native || !b.Native) continue;
                if (!PreviousCamera(slot, a.Camera, out var was)) continue;
                if (Vector3.Distance(was, b.Camera) <= MathF.Max(4f, b.Camera.Z * 0.004f)) inliers++;
            }
        }
        return inliers;
    }

    private struct Pose
    {
        public bool Valid;
        public Vector3 Origin, X, Y, Z;
    }

    private Pose[] _prevPose = [];
    private readonly List<(float, int)> _candidates = [];
    private readonly HashSet<(int, int, int)> _drawnPrev = [];
    private List<Vector3>?[] _slotCorners = [];

    private static (int, int, int) Cell3(Vector3 c) =>
        ((int)MathF.Floor(c.X / 4f), (int)MathF.Floor(c.Y / 4f), (int)MathF.Floor(c.Z / 4f));

    // a point within ~4 units of a 3D corner drawn last frame
    private bool DrawnBefore(Vector3 c)
    {
        var (x, y, z) = Cell3(c);
        for (var dx = -1; dx <= 1; dx++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dz = -1; dz <= 1; dz++)
            if (_drawnPrev.Contains((x + dx, y + dy, z + dz))) return true;
        return false;
    }

    private void AddCorner(in HleVertex v, int slot)
    {
        if (!v.Native) return;
        if (slot <= 0) _slotOfSerial.TryGetValue(v.Transform, out slot);
        if (slot <= 0 || slot >= _slotCorners.Length) return;
        var list = _slotCorners[slot] ??= [];
        if (list.Count < 48) list.Add(v.Camera);
    }
    private const float PoseReach = 600f;
    private const float PoseTurnWeight = 400f;

    private Pose PoseOf(in TransformRecord t, bool now)
    {
        if (WorldCameraOf(t)) return default;
        var origin = new Vector3(t.TX, t.TY, t.TZ);
        Vector3 Axis(float a, float b, float c)
        {
            var d = new Vector3(a, b, c) / 4096f / (now ? _wsNow : _wsPrev);
            var r = Vector3.Transform(d, now ? _wqConjNow : _wqConjPrev);
            var len = r.Length();
            return len > 1e-4f ? r / len : r;
        }
        return new Pose
        {
            Valid = true,
            Origin = now ? ToWorldNow(origin) : ToWorldPrev(origin),
            X = Axis(t.R0, t.R3, t.R6),
            Y = Axis(t.R1, t.R4, t.R7),
            Z = Axis(t.R2, t.R5, t.R8)
        };
    }

    private bool WorldCameraOf(in TransformRecord t) => false;

    private static readonly bool PoseMatching = Environment.GetEnvironmentVariable("RECOMPONE_SCREEN_NO_POSE") != "1";
    private const float PoseJump = 3000f;

    private bool PoseMotion(int slot, Vector3 c, out Vector3 motion)
    {
        motion = default;
        if (!PreviousCamera(slot, c, out var was)) return false;
        motion = ToWorldNow(c) - ToWorldPrev(was);
        // a wrong partner (another object) moves the point far: not trusted
        return float.IsFinite(motion.X) && (motion - _sceneryMotion).Length() < PoseJump;
    }

    // the camera-space position last frame of the model point at c, through the slot's partner transform
    private bool PreviousCamera(int slot, Vector3 c, out Vector3 was)
    {
        was = default;
        if (slot <= 0 || slot >= _slotPartner.Length || _slotPartner[slot] <= 0) return false;
        var t = _current!.Transforms[slot - 1];
        var p = _previous!.Transforms[_slotPartner[slot] - 1];
        // rows of R (column-vector form) stored as the matrix rows: model = inverse * (c - T) in that form
        var d = c - new Vector3(t.TX, t.TY, t.TZ);
        ref readonly var inv = ref _slotInverse[slot];
        var model = new Vector3(
            inv.M11 * d.X + inv.M12 * d.Y + inv.M13 * d.Z,
            inv.M21 * d.X + inv.M22 * d.Y + inv.M23 * d.Z,
            inv.M31 * d.X + inv.M32 * d.Y + inv.M33 * d.Z);
        was = new Vector3(
            (p.R0 * model.X + p.R1 * model.Y + p.R2 * model.Z) / 4096f + p.TX,
            (p.R3 * model.X + p.R4 * model.Y + p.R5 * model.Z) / 4096f + p.TY,
            (p.R6 * model.X + p.R7 * model.Y + p.R8 * model.Z) / 4096f + p.TZ);
        return was.Z > 1f && float.IsFinite(was.X) && float.IsFinite(was.Y);
    }

    private const float OwnTolerance = 48f;

    // the world motion of a corner of a paired triangle, when both of its ends are 3D
    private bool VertexMotion(int index, int source, int corner, out Vector3 motion)
    {
        motion = default;
        ref readonly var now = ref CollectionsMarshal.AsSpan(_current!.Tris)[index];
        ref readonly var was = ref CollectionsMarshal.AsSpan(_previous!.Tris)[source];
        var a = corner == 0 ? now.A : corner == 1 ? now.B : now.C;
        var b = corner == 0 ? was.A : corner == 1 ? was.B : was.C;
        if (!a.Native || !b.Native || !(a.Camera.Z > 1f) || !(b.Camera.Z > 1f)) return false;
        motion = ToWorldNow(a.Camera) - ToWorldPrev(b.Camera);
        return float.IsFinite(motion.X) && float.IsFinite(motion.Y) && float.IsFinite(motion.Z);
    }

    private Vector3 ToWorldNow(Vector3 c) => Vector3.Transform((c - _wtNow) / _wsNow, _wqConjNow);

    private Vector3 ToWorldPrev(Vector3 c) => Vector3.Transform((c - _wtPrev) / _wsPrev, _wqConjPrev);

    // ---- per-object world motion: the median over its paired 3D corners ----
    private bool[] _worldSlot = [];
    private Vector3[] _slotMotion = [];
    private int[] _slotMotionCount = [];
    private readonly List<float> _mx = [], _my = [], _mz = [];
    private Vector3 _wtPrev, _sceneryMotion;
    private Quaternion _wqConjPrev;

    private void CollectWorldMotion(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before, int slots)
    {
        if (_slotMotion.Length < slots)
        {
            _slotMotion = new Vector3[slots];
            _slotMotionCount = new int[slots];
        }
        Array.Clear(_slotMotion, 0, slots);
        Array.Clear(_slotMotionCount, 0, slots);
        _sceneryMotion = Vector3.Zero;
        if (!_worldReady) return;
        // the scenery as one: its points are fixed in the world, but the world itself may be re-centred
        // between frames (the game keeps it around the camera), which is this shared motion
        _mx.Clear();
        _my.Clear();
        _mz.Clear();
        for (var slot = 1; slot < slots; slot++)
        {
            if (!WorldSlot(slot) || _slotTris[slot] is not { } scenery) continue;
            foreach (var i in scenery)
            {
                var source = _source[i];
                if (source < 0) continue;
                for (var corner = 0; corner < 3; corner++)
                {
                    if (!VertexMotion(i, source, corner, out var m)) continue;
                    _mx.Add(m.X);
                    _my.Add(m.Y);
                    _mz.Add(m.Z);
                }
            }
        }
        if (_mx.Count >= 8)
        {
            _mx.Sort();
            _my.Sort();
            _mz.Sort();
            _sceneryMotion = new Vector3(_mx[_mx.Count / 2], _my[_my.Count / 2], _mz[_mz.Count / 2]);
        }
        for (var slot = 1; slot < slots; slot++)
        {
            if (WorldSlot(slot)) continue;
            _mx.Clear();
            _my.Clear();
            _mz.Clear();
            var list = _slotTris[slot];
            if (list == null) continue;
            foreach (var i in list)
            {
                var source = _source[i];
                if (source < 0) continue;
                for (var corner = 0; corner < 3; corner++)
                {
                    if (!VertexMotion(i, source, corner, out var m)) continue;
                    _mx.Add(m.X);
                    _my.Add(m.Y);
                    _mz.Add(m.Z);
                }
            }
            if (_mx.Count == 0) continue;
            _mx.Sort();
            _my.Sort();
            _mz.Sort();
            _slotMotion[slot] = new Vector3(_mx[_mx.Count / 2], _my[_my.Count / 2], _mz[_mz.Count / 2]);
            _slotMotionCount[slot] = _mx.Count;
        }
    }

    private List<int>?[] _slotTris = [];

    private void IndexSlots(ReadOnlySpan<TriRecord> now, int slots)
    {
        if (_slotTris.Length < slots) Array.Resize(ref _slotTris, slots);
        for (var s = 0; s < slots; s++) _slotTris[s]?.Clear();
        for (var i = 0; i < now.Length; i++)
        {
            var slot = now[i].Transform;
            if (slot <= 0 || slot >= slots) continue;
            (_slotTris[slot] ??= []).Add(i);
        }
    }

    private bool Reproject(ref HleVertex v, float weight, Vector3 motion)
    {
        if (weight != _wWeight)
        {
            _wWeight = weight;
            _wqAt = Quaternion.Slerp(_wqPrev, _wqNow, weight);
            _wsAt = Vector3.Lerp(_wsPrev, _wsNow, weight);
            _wPosAt = Vector3.Lerp(_wPosPrev, _wPosNow, weight);
        }
        var c = v.Camera;
        if (!(c.Z > 1f)) return false;
        var world = ToWorldNow(c) - motion * (1f - weight);
        var at = _wsAt * Vector3.Transform(world - _wPosAt, _wqAt);
        if (!(at.Z > 16f) || !float.IsFinite(at.X) || !float.IsFinite(at.Y)) return false;
        // moved by the change of its projection, so the frame's own centre and offsets stay as they are
        var dx = _h0 * (at.X / at.Z - c.X / c.Z);
        var dy = _h0 * (at.Y / at.Z - c.Y / c.Z);
        if (MathF.Abs(dx) > 4000f || MathF.Abs(dy) > 4000f) return false;
        v.X += dx;
        v.Y += dy;
        v.Camera = at;
        v.Depth = at.Z;
        if (v.HasGteZ) v.Z = at.Z;
        return true;
    }

    private float _h0 => _wH;

    // ---- camera rotation between the two frames ----
    // Camera matrices may carry a scale per row (aspect); R = S * U with U orthonormal. A world-fixed
    // direction seen as d_now in the current camera was U_p * U_c^T * d_now in the previous one; at weight
    // t the camera orientation is slerp(U_p, U_c, t).
    private bool _rot;
    private Quaternion _qPrev, _qNow;
    private Vector3 _sNow, _sPrev;
    private float _h, _ofxNow, _ofyNow, _ofxPrev, _ofyPrev;
    private Matrix4x4 _mapPrev; // previous camera direction -> current camera direction
    private float _turnWeight = float.NaN;
    private Matrix4x4 _turn;    // current camera direction -> camera at _turnWeight

    private void PrepareRotation(FrameGraph current, FrameGraph previous)
    {
        _rot = false;
        _turnWeight = float.NaN;
        if (TurnLog && Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) &&
            Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks > 14000 && _turnLogs++ < 30)
            Console.WriteLine($"[turnchk] cur={current.HasView} prev={previous.HasView} h={current.ViewH}/{previous.ViewH} " +
                              $"r0={(current.HasView ? current.View[0] : 0):F3}/{(previous.HasView ? previous.View[0] : 0):F3} " +
                              $"r2={(current.HasView ? current.View[2] : 0):F3}/{(previous.HasView ? previous.View[2] : 0):F3} same={ReferenceEquals(current, previous)}");
        if (!RotationEnabled || !current.HasView || !previous.HasView || current.ViewH <= 0f ||
            MathF.Abs(current.ViewH - previous.ViewH) > 0.5f) return;
        if (!Orthonormal(current.View, out _qNow, out _sNow) || !Orthonormal(previous.View, out _qPrev, out _sPrev)) return;
        // a camera cut (more than ~60 degrees in one game frame) is not interpolated as a turn
        if (TurnLog) Console.WriteLine($"[turndot] {Quaternion.Dot(_qNow, _qPrev):F4} paired={Paired}/{Candidates}");
        if (MathF.Abs(Quaternion.Dot(_qNow, _qPrev)) < 0.86f) return;

        _h = current.ViewH;
        _ofxNow = current.ViewOfx;
        _ofyNow = current.ViewOfy;
        _ofxPrev = previous.ViewOfx;
        _ofyPrev = previous.ViewOfy;
        var uNow = Matrix4x4.CreateFromQuaternion(_qNow);
        var uPrev = Matrix4x4.CreateFromQuaternion(_qPrev);
        // row-vector convention of System.Numerics: transform(v, M) = v * M; build N = S_c U_c U_p^T S_p^-1
        _mapPrev = Compose(_sNow, uNow, uPrev, _sPrev);
        _rot = true;
    }

    private static readonly bool TurnLog = Environment.GetEnvironmentVariable("RECOMPONE_TURN_LOG") == "1";

    // RECOMPONE_TRI_DUMP=dir (diagnostics): a few frames' triangle lists while the camera turns
    private static readonly string? TriDump = Environment.GetEnvironmentVariable("RECOMPONE_TRI_DUMP");
    private int _dumps;
    private long _lastDump;

    private void DumpTris(ReadOnlySpan<TriRecord> now, FrameGraph current)
    {
        if (_dumps >= 6 || Environment.TickCount64 - _lastDump < 400) return;
        _lastDump = Environment.TickCount64;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(string.Create(ci, $"view {string.Join(' ', current.View)} t={string.Join(' ', current.ViewT)} h={current.ViewH} ofx={current.ViewOfx} ofy={current.ViewOfy} target={current.TargetX},{current.TargetY}"));
        for (var i = 0; i < now.Length; i++)
        {
            ref readonly var t = ref now[i];
            sb.Append(string.Create(ci, $"{i} {t.Transform} {t.Flags.TPage} {t.Flags.Clut} {_source[i]}"));
            foreach (var v in new[] { t.A, t.B, t.C })
                sb.Append(string.Create(ci, $" {v.X:F1} {v.Y:F1} {(v.Native ? 1 : 0)} {v.Camera.X:F1} {v.Camera.Y:F1} {v.Camera.Z:F1} {v.Transform}"));
            sb.AppendLine();
        }
        File.WriteAllText(Path.Combine(TriDump!, $"tris{_dumps++}.txt"), sb.ToString());
    }
    private int _turnLogs;

    private void LogTurn(ReadOnlySpan<TriRecord> now, ReadOnlySpan<TriRecord> before, FrameGraph current, FrameGraph previous)
    {
        if (Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks < 12000) return;
        _turnLogs++;
        var sb = new System.Text.StringBuilder();
        sb.Append($"[turn] cur={string.Join(",", current.View.Select(v => v.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)))} ");
        sb.Append($"prev={string.Join(",", previous.View.Select(v => v.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)))} ");
        sb.Append($"h={current.ViewH} ofx={current.ViewOfx}/{previous.ViewOfx} ofy={current.ViewOfy}/{previous.ViewOfy} ");
        sb.Append($"target=({current.TargetX},{current.TargetY})/({previous.TargetX},{previous.TargetY}) pairs=");
        var n = 0;
        for (var i = 0; i < now.Length && n < 30; i += 7)
        {
            if (_source[i] < 0) continue;
            var a = Center(in now[i]);
            var b = Center(in before[_source[i]]);
            var mapped = MapPrevious(b);
            sb.Append($"{a.X:F1}:{a.Y:F1}<{b.X:F1}:{b.Y:F1}>{mapped.X:F1}:{mapped.Y:F1}|rot={_rot};");
            n++;
        }
        Console.WriteLine(sb.ToString().Replace(',', ',').Replace("F1", ""));
    }

    private static readonly bool RotationEnabled = Environment.GetEnvironmentVariable("RECOMPONE_SCREEN_NO_TURN") != "1";

    // maps a camera direction of frame B to frame A: S_a * U_a * U_b^T * S_b^-1 (as a column-vector matrix)
    internal static Matrix4x4 Compose(Vector3 sA, Matrix4x4 uA, Matrix4x4 uB, Vector3 sB)
    {
        // System.Numerics matrices from quaternions are row-vector (v * M); their transpose is the column form
        var a = Matrix4x4.Transpose(uA);
        var b = Matrix4x4.Transpose(uB);
        var m = Matrix4x4.Multiply(a, Matrix4x4.Transpose(b)); // U_a * U_b^T, column form
        var result = Matrix4x4.Identity;
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
            Set(ref result, r, c, Get(m, r, c) * Component(sA, r) / Component(sB, c));
        return result;
    }

    private static float Component(Vector3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;

    internal static float Get(in Matrix4x4 m, int r, int c) => r switch
    {
        0 => c == 0 ? m.M11 : c == 1 ? m.M12 : m.M13,
        1 => c == 0 ? m.M21 : c == 1 ? m.M22 : m.M23,
        _ => c == 0 ? m.M31 : c == 1 ? m.M32 : m.M33
    };

    private static void Set(ref Matrix4x4 m, int r, int c, float value)
    {
        switch (r * 3 + c)
        {
            case 0: m.M11 = value; break;
            case 1: m.M12 = value; break;
            case 2: m.M13 = value; break;
            case 3: m.M21 = value; break;
            case 4: m.M22 = value; break;
            case 5: m.M23 = value; break;
            case 6: m.M31 = value; break;
            case 7: m.M32 = value; break;
            default: m.M33 = value; break;
        }
    }

    // camera matrix (rows) -> orientation and row scales
    internal static bool Orthonormal(float[] r, out Quaternion q, out Vector3 scale)
    {
        q = Quaternion.Identity;
        var r0 = new Vector3(r[0], r[1], r[2]);
        var r1 = new Vector3(r[3], r[4], r[5]);
        var r2 = new Vector3(r[6], r[7], r[8]);
        scale = new Vector3(r0.Length(), r1.Length(), r2.Length());
        if (scale.X < 1e-3f || scale.Y < 1e-3f || scale.Z < 1e-3f) return false;
        r0 /= scale.X;
        r1 /= scale.Y;
        r2 /= scale.Z;
        // column-form rows r0..r2 = U; System.Numerics wants the row-vector form, i.e. U^T
        var m = new Matrix4x4(r0.X, r1.X, r2.X, 0, r0.Y, r1.Y, r2.Y, 0, r0.Z, r1.Z, r2.Z, 0, 0, 0, 0, 1);
        q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
        return float.IsFinite(q.X) && float.IsFinite(q.W);
    }

    private static Vector3 Apply(in Matrix4x4 m, Vector3 d) => new(
        m.M11 * d.X + m.M12 * d.Y + m.M13 * d.Z,
        m.M21 * d.X + m.M22 * d.Y + m.M23 * d.Z,
        m.M31 * d.X + m.M32 * d.Y + m.M33 * d.Z);

    // previous frame point -> where the camera turn alone puts it in the current frame
    private Vector2 MapPrevious(Vector2 p)
    {
        var shifted = p + _shift;
        if (!_rot) return shifted;
        // screen points and projection centres are both absolute (the lower half of video memory has its
        // centre 240 lower), so each frame's own centre is used as is
        var d = new Vector3((p.X - _ofxPrev) / _h, (p.Y - _ofyPrev) / _h, 1f);
        var e = Apply(in _mapPrev, d);
        if (e.Z < 0.05f) return shifted;
        return new Vector2(_ofxNow + _h * e.X / e.Z, _ofyNow + _h * e.Y / e.Z);
    }

    // current frame point -> where it is with the camera turned back to weight t
    private Vector2 Turn(Vector2 p, float t)
    {
        if (t != _turnWeight)
        {
            _turnWeight = t;
            var qt = Quaternion.Slerp(_qPrev, _qNow, t);
            _turn = Compose(_sNow, Matrix4x4.CreateFromQuaternion(qt), Matrix4x4.CreateFromQuaternion(_qNow), _sNow);
        }
        var d = new Vector3((p.X - _ofxNow) / _h, (p.Y - _ofyNow) / _h, 1f);
        var e = Apply(in _turn, d);
        if (e.Z < 0.05f) return p;
        return new Vector2(_ofxNow + _h * e.X / e.Z, _ofyNow + _h * e.Y / e.Z);
    }

    public bool TryBlend(int index, in TriRecord tri, FrameGraph previous, float weight, out TriRecord blended)
    {
        blended = tri;
        if (_cut || previous != _previous || index >= _currentTris || _source[index] < 0) return false;
        ref var before = ref CollectionsMarshal.AsSpan(previous.Tris)[_source[index]];
        blended.A = Blend(in before.A, in tri.A, weight, _shift);
        blended.B = Blend(in before.B, in tri.B, weight, _shift);
        blended.C = Blend(in before.C, in tri.C, weight, _shift);
        return true;
    }

    public void Clear()
    {
        _current = _previous = null;
        _currentTris = _previousTris = -1;
    }

    private static ulong Look(in TriRecord tri)
    {
        var hash = 1469598103934665603ul;
        void Add(uint value) => hash = (hash ^ value) * 1099511628211ul;
        var f = tri.Flags;
        Add((f.Textured ? 1u : 0u) | (f.SemiTrans ? 2u : 0u) | (f.Gouraud ? 4u : 0u) | (f.RawTexture ? 8u : 0u));
        if (f.Textured)
        {
            Add(f.TPage);
            Add(f.Clut);
            Add(Uv(in tri.A));
            Add(Uv(in tri.B));
            Add(Uv(in tri.C));
        }
        if (!f.Textured || !f.RawTexture)
        {
            Add(Rgb(in tri.A));
            if (f.Gouraud)
            {
                Add(Rgb(in tri.B));
                Add(Rgb(in tri.C));
            }
        }
        return hash;
    }

    private static uint Uv(in HleVertex v) => (uint)(int)MathF.Round(v.U) & 0xFFFFu | ((uint)(int)MathF.Round(v.V) & 0xFFFFu) << 16;

    private static uint Rgb(in HleVertex v) => v.R | (uint)v.G << 8 | (uint)v.B << 16;

    private static Vector2 Center(in TriRecord tri) =>
        new((tri.A.X + tri.B.X + tri.C.X) / 3f, (tri.A.Y + tri.B.Y + tri.C.Y) / 3f);

    private static float Size(in TriRecord tri)
    {
        var minX = MathF.Min(tri.A.X, MathF.Min(tri.B.X, tri.C.X));
        var maxX = MathF.Max(tri.A.X, MathF.Max(tri.B.X, tri.C.X));
        var minY = MathF.Min(tri.A.Y, MathF.Min(tri.B.Y, tri.C.Y));
        var maxY = MathF.Max(tri.A.Y, MathF.Max(tri.B.Y, tri.C.Y));
        return MathF.Max(maxX - minX, maxY - minY);
    }

    private static HleVertex Blend(in HleVertex before, in HleVertex after, float weight, Vector2 shift)
    {
        var v = after;
        var bx = before.X + shift.X;
        var by = before.Y + shift.Y;
        v.X = bx + (after.X - bx) * weight;
        v.Y = by + (after.Y - by) * weight;
        if (before.HasGteZ && after.HasGteZ) v.Z = before.Z + (after.Z - before.Z) * weight;
        if (before.Depth > 0f && after.Depth > 0f) v.Depth = before.Depth + (after.Depth - before.Depth) * weight;
        return v;
    }
}






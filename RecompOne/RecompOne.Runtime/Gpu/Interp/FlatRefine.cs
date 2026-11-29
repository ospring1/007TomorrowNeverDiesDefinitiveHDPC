using System.Numerics;
using System.Runtime.InteropServices;
using RecompOne.Runtime.Hle;

namespace RecompOne.Runtime.Interp;

// Games cut polygons near the camera in screen space: the new corners lie on edges between projected
// corners, but are only known as integer screen positions (no 3D point). They snap a whole PS1 pixel at a
// time while their 3D neighbours move smoothly, and leave their polygons without perspective. Each such
// corner lying on the edge between two 3D corners of neighbouring triangles is rebuilt as the point of that
// 3D edge it shows: exact sub-pixel position, depth and camera-space point, the same for every triangle
// that shares it.
internal static class FlatRefine
{
    private const float OnEdge = 1.25f;

    private static readonly Dictionary<long, List<int>> At = new();
    private static readonly Stack<List<int>> Spare = new();
    private static readonly Dictionary<long, HleVertex> Solved = new();
    private static readonly List<HleVertex> Candidates = [];
    private static readonly HashSet<long> Ring = [];
    // with the single-frame reprojection the 3D point is needed (to move the corner with its neighbours) but the
    // drawn position stays the game's whole pixel (sub-pixel positions there made the scenery tremble)
    private static readonly bool ForReprojection = Environment.GetEnvironmentVariable("RECOMPONE_REPROJECT") == "1";
    public static readonly bool Enabled = ForReprojection || Environment.GetEnvironmentVariable("RECOMPONE_NO_FLAT_REFINE") != "1";
    public static long Refined;

    private static long Key(float x, float y) => ((long)(int)MathF.Round(x) << 32) ^ (uint)(int)MathF.Round(y);

    public static void Run(FrameGraph graph)
    {
        if (!Enabled) return;
        var tris = CollectionsMarshal.AsSpan(graph.Tris);
        foreach (var list in At.Values)
        {
            list.Clear();
            Spare.Push(list);
        }
        At.Clear();
        Solved.Clear();
        var flats = 0;
        for (var i = 0; i < tris.Length; i++)
        {
            ref readonly var t = ref tris[i];
            if (!t.Flags.Textured) continue;
            Index(in t.A, i);
            Index(in t.B, i);
            Index(in t.C, i);
            if (!t.A.Native || !t.B.Native || !t.C.Native) flats++;
        }
        if (flats == 0) return;

        for (var i = 0; i < tris.Length; i++)
        {
            ref var t = ref tris[i];
            if (!t.Flags.Textured || (t.A.Native && t.B.Native && t.C.Native)) continue;
            // a large all-flat triangle is a shape the renderer put on whole pixels on purpose (the iris mask)
            if (!t.A.Native && !t.B.Native && !t.C.Native && Span(in t) >= 120f) continue;
            Refine(ref t.A, tris);
            Refine(ref t.B, tris);
            Refine(ref t.C, tris);
        }
    }

    private static float Span(in TriRecord t) =>
        MathF.Max(MathF.Max(t.A.X, MathF.Max(t.B.X, t.C.X)) - MathF.Min(t.A.X, MathF.Min(t.B.X, t.C.X)),
            MathF.Max(t.A.Y, MathF.Max(t.B.Y, t.C.Y)) - MathF.Min(t.A.Y, MathF.Min(t.B.Y, t.C.Y)));

    private static void Index(in HleVertex v, int tri)
    {
        var key = Key(v.X, v.Y);
        if (!At.TryGetValue(key, out var list))
        {
            list = Spare.Count > 0 ? Spare.Pop() : [];
            At[key] = list;
        }
        list.Add(tri);
    }

    private static void Refine(ref HleVertex v, Span<TriRecord> tris)
    {
        if (v.Native) return;
        var key = Key(v.X, v.Y);
        if (Solved.TryGetValue(key, out var done))
        {
            if (done.Native) Apply(ref v, in done);
            return;
        }

        // the 3D corners of the triangles around this corner, and of their neighbours
        Candidates.Clear();
        Ring.Clear();
        if (At.TryGetValue(key, out var own))
            foreach (var i in own)
            {
                Gather(in tris[i].A, tris);
                Gather(in tris[i].B, tris);
                Gather(in tris[i].C, tris);
            }

        var best = default(HleVertex);
        var bestDistance = OnEdge;
        for (var a = 0; a < Candidates.Count; a++)
        for (var b = a + 1; b < Candidates.Count; b++)
        {
            var p = Candidates[a];
            var q = Candidates[b];
            float dx = q.X - p.X, dy = q.Y - p.Y;
            var length2 = dx * dx + dy * dy;
            if (length2 < 9f) continue;
            var s = ((v.X - p.X) * dx + (v.Y - p.Y) * dy) / length2;
            if (s <= 0.02f || s >= 0.98f) continue;
            var distance = MathF.Abs((v.X - p.X) * dy - (v.Y - p.Y) * dx) / MathF.Sqrt(length2);
            if (distance >= bestDistance) continue;
            if (!(p.Camera.Z > 0f) || !(q.Camera.Z > 0f)) continue;
            // the 3D point of the edge that projects at screen fraction s: 1/z is linear on screen
            var u = s * p.Camera.Z / ((1f - s) * q.Camera.Z + s * p.Camera.Z);
            var point = Vector3.Lerp(p.Camera, q.Camera, u);
            best = v;
            best.X = p.X + dx * s;
            best.Y = p.Y + dy * s;
            best.Camera = point;
            best.Depth = point.Z;
            best.Z = point.Z;
            best.HasGteZ = true;
            best.Native = true;
            best.Transform = p.Transform == q.Transform ? p.Transform : (u < 0.5f ? p.Transform : q.Transform);
            bestDistance = distance;
        }

        Solved[key] = best;
        if (best.Native)
        {
            Apply(ref v, in best);
            Refined++;
        }
    }

    private static void Gather(in HleVertex corner, Span<TriRecord> tris)
    {
        var key = Key(corner.X, corner.Y);
        if (!Ring.Add(key)) return;
        if (corner.Native) Candidates.Add(corner);
        if (!At.TryGetValue(key, out var around)) return;
        foreach (var i in around)
        {
            Add(in tris[i].A);
            Add(in tris[i].B);
            Add(in tris[i].C);
        }
    }

    private static void Add(in HleVertex corner)
    {
        if (!corner.Native) return;
        if (Ring.Add(Key(corner.X, corner.Y))) Candidates.Add(corner);
    }

    private static void Apply(ref HleVertex v, in HleVertex solved)
    {
        // texture coordinates and colour stay the triangle's own
        if (!ForReprojection)
        {
            v.X = solved.X;
            v.Y = solved.Y;
        }
        v.Camera = solved.Camera;
        v.Native = true;
        v.Transform = solved.Transform;
        // for the reprojection only the 3D point is wanted: the depth the texture is drawn with stays the
        // game's (a guessed depth on fans such as the sky dome bent the texture into star shapes)
        if (ForReprojection) return;
        v.Depth = solved.Depth;
        v.Z = solved.Z;
        v.HasGteZ = true;
    }
}

using RecompOne.Runtime.Context;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Memory;

namespace TomorrowNeverDies;

// Terrain vertex visibility for widescreen.
//
// The terrain renderer projects its vertices with one routine per mission (level05: 0x80078D80,
// args a0 = first vertex record, a1 = count). Records are 0x1C bytes: SXY at +0x10, depth at +0x14 and
// flags at +0x16, where bit 0 means "off screen": set when x < 0, x >= the screen width (screen struct
// +0x7C), y outside [ymin, ymax) or depth <= 0. Quads whose corners are all off screen are dropped, which
// cut the ground into a saw-tooth at the sides of a widescreen view. After the routine, a vertex that
// failed only because of the 4:3 width is marked visible again when it lies in the widened screen.
//
// The screen struct pointer and the y limits live at different addresses in each mission executable;
// tools/make_widescreen_config.py reads them from the generated code and writes WideTerrain.Levels.g.cs.
public static class WideTerrain
{
    private const uint Stride = 0x1Cu;
    private const uint XyOffset = 0x10u;
    private const uint DepthOffset = 0x14u;
    private const uint FlagsOffset = 0x16u;
    private const uint ScreenWidthOffset = 0x7Cu;

    private static uint _records;
    private static int _count;
    private static readonly uint[] _quad = new uint[4];

    public static long Restored;
    public static long QuadsRestored;

    // TND_TERRAIN_ALL=1 (diagnostics): draw every culled quad/cell in front of the camera, no width test
    private static readonly bool DrawAllEnv = Environment.GetEnvironmentVariable("TND_TERRAIN_ALL") == "1";
    public static bool DrawAll => DrawAllEnv || LiveProbe.Flag("drawall");

    // ---- subdivision grid (level05: 0x80080CB8, no args) ----
    // Near ground quads are subdivided into a grid projected by another routine: records of 0x10 bytes,
    // SXY at +0x8, depth at +0xC, flags at +0xE (bit 0 = off screen, same 4:3 test), (cols+1) * (rows+1) of
    // them from the grid base, all read from globals.
    public static long GridRestored;


    public static void GridAfter(CpuContext c, IMemory m, uint basePtr, uint colsAddr, uint rowsAddr,
        uint screenPtr, uint yMinAddr, uint yMaxAddr)
    {
        var screen = m.ReadU32(screenPtr);
        if ((screen & 0x1FFFFFFFu) >= 0x00200000u) return;
        // the game screen is 512 wide (WideSpace may widen the struct only while its own tests run)
        int width = Math.Min((int)(short)m.ReadU16(screen + ScreenWidthOffset), 512);
        if (width <= 0) return;
        int left = CullMargin.Left(width), right = CullMargin.Right(width);
        if (left <= 0 && right <= 0) return;
        int yMin = (short)m.ReadU16(yMinAddr), yMax = (short)m.ReadU16(yMaxAddr);
        var oy = CullMargin.Vertical(yMin, yMax);

        var grid = m.ReadU32(basePtr);
        int cols = (int)m.ReadU32(colsAddr) + 1, rows = (int)m.ReadU32(rowsAddr) + 1;
        if ((grid & 0x1FFFFFFFu) >= 0x00200000u || cols <= 0 || rows <= 0 || cols * rows > 4096) return;
        if (ClipBehind) ClipBehindCamera(m, grid, cols, rows, width, yMin, yMax);

        for (var i = 0u; i < (uint)(cols * rows); i++)
        {
            var rec = grid + i * 0x10u;
            var flags = m.ReadU16(rec + 0xEu);
            if ((flags & 1) == 0) continue;
            if ((short)m.ReadU16(rec + 0xCu) <= 0) continue;
            int x = (short)m.ReadU16(rec + 0x8u), y = (short)m.ReadU16(rec + 0xAu);
            if (y < yMin - oy || y >= yMax + oy) continue;
            if (x >= 0 && x < width && y >= yMin && y < yMax) continue;
            if (x < -left || x >= width + right) continue;
            m.WriteU16(rec + 0xEu, (ushort)(flags & ~1));
            GridRestored++;
        }

        if (NearLog && _gridLogs++ < 12)
        {
            int gx0 = int.MaxValue, gx1 = int.MinValue, gy0 = int.MaxValue, gy1 = int.MinValue, behind = 0;
            for (var i = 0u; i < (uint)(cols * rows); i++)
            {
                var rec = grid + i * 0x10u;
                if ((short)m.ReadU16(rec + 0xCu) <= 0) { behind++; continue; }
                int x = (short)m.ReadU16(rec + 0x8u), y = (short)m.ReadU16(rec + 0xAu);
                gx0 = Math.Min(gx0, x); gx1 = Math.Max(gx1, x); gy0 = Math.Min(gy0, y); gy1 = Math.Max(gy1, y);
            }
            Console.WriteLine($"[grid] {Where} cols={cols} rows={rows} x=[{gx0},{gx1}] y=[{gy0},{gy1}] behind={behind} screen x<{width + right} y<{yMax + oy}");
        }
    }

    private static int _gridLogs, _cellLogs, _quadLogs, _quadLogVersion;

    // ---- near grid vertices behind the camera ----
    // The near quad is cut into a fixed 8x8 grid; a cell with a corner behind the camera is dropped whole (the
    // GTE can not project that corner). On a 4:3 screen those cells lie off the picture; on a wide one their
    // front part shows in a bottom corner as a black wedge with a straight edge (also at 20 fps). Such a corner
    // is moved along the grid edge to its neighbour in front of the camera, to the point that still projects
    // within the console's coordinate range (+-1000): the cell is drawn, and the part left out lies far beyond
    // the screen's edge. (The grid buffer holds exactly 9x9 records: a finer grid is not an option.)
    private static bool ClipBehind => ClipBehindEnv || LiveProbe.Flag("clipbehind");
    private static readonly bool ClipBehindEnv = Environment.GetEnvironmentVariable("TND_CLIP_BEHIND") == "1";
    public static long BehindClipped;

    private static void ClipBehindCamera(IMemory m, uint grid, int cols, int rows, int width, int yMin, int yMax)
    {
        float h = RecompOne.Runtime.Gte.ReadControl(26) & 0xFFFF;
        float ofx = (int)RecompOne.Runtime.Gte.ReadControl(24) / 65536f;
        float ofy = (int)RecompOne.Runtime.Gte.ReadControl(25) / 65536f;
        if (h <= 0f) return;
        // the grid records keep the vertex itself (+0 x, +2 y, +4 z) and the GTE still holds the camera transform
        // the projector used: the camera-space point is computed here (the projector stores its results through
        // the stack, so no 3D point is kept per record)
        Span<float> rot = stackalloc float[9];
        for (var i = 0; i < 5; i++)
        {
            var w = RecompOne.Runtime.Gte.ReadControl(i);
            rot[i * 2] = (short)w / 4096f;
            if (i * 2 + 1 < 9) rot[i * 2 + 1] = (short)(w >> 16) / 4096f;
        }
        float tx = (int)RecompOne.Runtime.Gte.ReadControl(5), ty = (int)RecompOne.Runtime.Gte.ReadControl(6), tz = (int)RecompOne.Runtime.Gte.ReadControl(7);
        var rm = rot.ToArray();
        System.Numerics.Vector3 Camera(uint rec)
        {
            float x = (short)m.ReadU16(rec), y = (short)m.ReadU16(rec + 2u), z = (short)m.ReadU16(rec + 4u);
            return new(rm[0] * x + rm[1] * y + rm[2] * z + tx, rm[3] * x + rm[4] * y + rm[5] * z + ty, rm[6] * x + rm[7] * y + rm[8] * z + tz);
        }
        Span<(int dr, int dc)> dirs = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        int seen = 0, noPoint = 0, noFront = 0, done = 0;
        for (var r = 0; r < rows; r++)
        for (var col = 0; col < cols; col++)
        {
            var rec = grid + (uint)(r * cols + col) * 0x10u;
            if ((short)m.ReadU16(rec + 0xCu) > 0) continue;
            seen++;
            var bc = Camera(rec);
            if (bc.Z > 1f) { noPoint++; continue; } // (in front after all: the game's 0 means something else)
            // the neighbour furthest in front
            System.Numerics.Vector3? front = null;
            foreach (var (dr, dc) in dirs)
            {
                int nr = r + dr, nc = col + dc;
                if (nr < 0 || nr >= rows || nc < 0 || nc >= cols) continue;
                var nrec = grid + (uint)(nr * cols + nc) * 0x10u;
                if ((short)m.ReadU16(nrec + 0xCu) <= 0) continue;
                var nc3 = Camera(nrec);
                if (nc3.Z <= 1f) continue;
                if (front == null || nc3.Z > front.Value.Z) front = nc3;
            }
            if (front is not { } f) { noFront++; continue; }
            done++;
            // smallest step from the neighbour towards the corner that leaves the coordinate range: search the
            // furthest point (t from 0 = neighbour to 1 = corner) still in front and within +-1000
            var from = f; var to = bc;
            float lo = 0f, hi = 1f;
            for (var i = 0; i < 24; i++)
            {
                var mid = (lo + hi) / 2f;
                var p = from + (to - from) * mid;
                var ok = p.Z > 1f && MathF.Abs(ofx + p.X * h / p.Z) <= 1000f && MathF.Abs(ofy + p.Y * h / p.Z) <= 1000f;
                if (ok) lo = mid; else hi = mid;
            }
            var q = from + (to - from) * lo;
            if (q.Z <= 1f) continue;
            int sx = (int)MathF.Round(ofx + q.X * h / q.Z), sy = (int)MathF.Round(ofy + q.Y * h / q.Z);
            m.WriteU16(rec + 0x8u, (ushort)(short)sx);
            m.WriteU16(rec + 0xAu, (ushort)(short)sy);
            m.WriteU16(rec + 0xCu, (ushort)Math.Clamp((int)MathF.Round(q.Z), 1, 0x7FFF));
            var off = sx < 0 || sx >= width || sy < yMin || sy >= yMax;
            m.WriteU16(rec + 0xEu, (ushort)((m.ReadU16(rec + 0xEu) & ~3) | (off ? 1 : 0)));
            BehindClipped++;
        }
        if (NearLog && seen > 0 && _clipLogs++ < 20)
            Console.WriteLine($"[clipbehind] {Where} behind={seen} nopoint={noPoint} nofront={noFront} moved={done} h={h} ofx={ofx} ofy={ofy}");
    }

    private static int _clipLogs;

    // ---- subdivision grid cells (level05: 0x800813AC, a0 = cols, a1 = rows, a2 = grid base) ----
    // Each cell's result is written to its first vertex record +0x6: 3 = drop, 0 = draw, 2 = near (a corner
    // closer than 600). Like the quad culler, a cell with every corner outside even the widened screen is
    // only tested against the 4:3 edges; it is drawn when its box crosses the widened screen.
    private static int _gridCols, _gridRows;
    private static uint _gridBase;
    public static long CellsRestored;

    public static void CellsBefore(CpuContext c, IMemory m)
    {
        _gridCols = (short)c.A0;
        _gridRows = (short)c.A1;
        _gridBase = c.A2;
    }

    public static void CellsAfter(CpuContext c, IMemory m, uint screenPtr, uint yMinAddr, uint yMaxAddr)
    {
        if (_gridCols <= 0 || _gridRows <= 0 || _gridCols * _gridRows > 4096) return;
        var screen = m.ReadU32(screenPtr);
        if ((screen & 0x1FFFFFFFu) >= 0x00200000u || (_gridBase & 0x1FFFFFFFu) >= 0x00200000u) return;
        // the game screen is 512 wide (WideSpace may widen the struct only while its own tests run)
        int width = Math.Min((int)(short)m.ReadU16(screen + ScreenWidthOffset), 512);
        if (width <= 0) return;
        int left = CullMargin.Left(width), right = CullMargin.Right(width);
        if (left <= 0 && right <= 0) return;
        int yMin = (short)m.ReadU16(yMinAddr), yMax = (short)m.ReadU16(yMaxAddr);
        var oy = CullMargin.Vertical(yMin, yMax);
        var rowStride = (uint)(_gridCols + 1) * 0x10u;
        Span<uint> corners = stackalloc uint[4];

        for (var r = 0; r < _gridRows; r++)
        for (var col = 0; col < _gridCols; col++)
        {
            var rec = _gridBase + (uint)r * rowStride + (uint)col * 0x10u;
            if (m.ReadU16(rec + 0x6u) != 3) continue;
            corners[0] = rec;
            corners[1] = rec + 0x10u;
            corners[2] = rec + rowStride;
            corners[3] = rec + rowStride + 0x10u;

            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            var near = false;
            var usable = true;
            foreach (var v in corners)
            {
                var depth = (short)m.ReadU16(v + 0xCu);
                if (depth <= 0)
                {
                    usable = false;
                    break;
                }

                near |= depth < 600;
                int x = (short)m.ReadU16(v + 0x8u), y = (short)m.ReadU16(v + 0xAu);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }

            if (!usable && NearLog && _cellLogs++ < 40)
                Console.WriteLine($"[cellbehind] {Where} r={r} c={col} " + string.Join(" ", corners.ToArray().Select(v =>
                    $"({(short)m.ReadU16(v + 0x8u)},{(short)m.ReadU16(v + 0xAu)} z={(short)m.ReadU16(v + 0xCu)})")));
            if (!usable || (!DrawAll && !Saturated(minX, maxX, minY, maxY) &&
                            (maxX < -left || minX >= width + right || maxY < yMin - oy || minY >= yMax + oy))) continue;
            if (maxX - minX > 2048 || maxY - minY > 2048) continue;
            m.WriteU16(rec + 0x6u, (ushort)(near ? 2 : 0));
            CellsRestored++;
        }
    }

    // ---- quad culling (level05: 0x80077750, a0-a3 = the 4 corner records, returns 3 = drop the quad) ----
    // A quad with every corner outside even the widened screen can still cross it (large ground quads near
    // the camera); the game only tests its edges against the 4:3 screen. Such a quad is drawn (code 0) when
    // all corners are in front of the camera and its box crosses the widened screen.
    // TND_TERRAIN_KEEP_SATURATED=1 (test, off): a quad with a corner whose screen coordinate saturated at +-1024
    // is kept whatever its box says. It thinned the black wedge in a bottom corner while turning, but also
    // brought back quads the game drops for other reasons (a dark quad on the ground at the mission start)
    private static readonly bool KeepSaturatedEnv = Environment.GetEnvironmentVariable("TND_TERRAIN_KEEP_SATURATED") == "1";
    private static bool KeepSaturated => KeepSaturatedEnv || LiveProbe.Flag("keepsat");

    // TND_NEAR_CULL_LOG=1 (diagnostics): quads close to the camera dropped by the box test
    // (live: log=1 in live.cfg, the counters restart on every change of the file)
    private static readonly bool NearLogEnv = Environment.GetEnvironmentVariable("TND_NEAR_CULL_LOG") == "1";
    private static int _nearLogs, _behindLogs, _satLogs, _logVersion;

    private static bool NearLog
    {
        get
        {
            if (NearLogEnv) return true;
            if (!LiveProbe.Flag("log")) return false;
            if (_logVersion != LiveProbe.Version)
            {
                _logVersion = LiveProbe.Version;
                _nearLogs = _behindLogs = _satLogs = _gridLogs = _cellLogs = _clipLogs = 0;
            }
            return true;
        }
    }

    private static string Where => RenderReplay.InView ? "view" : "game";

    // ---- terrain quads reaching behind the camera ----
    // Close to the camera the ground is drawn by the 8x8 near grid, placed for a 4:3 view; a terrain quad with a
    // corner behind the camera is dropped (the GTE can not project that corner), as the grid covers that ground
    // on a 4:3 screen. On a wide one the ground at a bottom corner lies beside the grid: drawn by nothing, the
    // background shows through (a black wedge with a straight edge, at 20 fps too). Such a quad is drawn when
    // its visible part reaches the wide margins: each corner behind the camera is moved, in camera space, to the
    // point of its edges towards the corners in front that still projects within the console's range; the
    // records are put back before the next quad. (TND_QUAD_CLIP=0 off; quadclip=0/1 in live.cfg)
    private static readonly string? QuadClipEnv = Environment.GetEnvironmentVariable("TND_QUAD_CLIP");
    private static bool QuadClip => LiveProbe.Value("quadclip") is { } v ? v == "1" : QuadClipEnv == "1";
    private static readonly List<(uint Address, uint Xy, uint DepthFlags)> _clipped = [];
    public static long QuadsClipped;
    private static int _whyLogs;
    // diagnostics: none behind / no 3D point / front corner not in front / not in the margins / clipped
    public static readonly long[] ClipWhy = new long[5];

    private static void RestoreClipped(IMemory m)
    {
        foreach (var (a, xy, df) in _clipped)
        {
            m.WriteU32(a + XyOffset, xy);
            m.WriteU32(a + DepthOffset, df);
        }
        _clipped.Clear();
    }

    private static bool TryClipBehind(CpuContext c, IMemory m, int width, int yMin, int yMax)
    {
        Span<bool> behind = stackalloc bool[4];
        var anyBehind = false;
        var anyFront = false;
        for (var i = 0; i < 4; i++)
        {
            behind[i] = (short)m.ReadU16(_quad[i] + DepthOffset) <= 0;
            anyBehind |= behind[i];
            anyFront |= !behind[i];
        }
        if (!anyBehind || !anyFront) { ClipWhy[0]++; return false; }
        // the record keeps the vertex (+0 x, +4 y, +8 z) and the GTE still holds the terrain's camera transform
        // (the projector stores its results through one scratch slot, so no 3D point is kept per record)
        Span<float> rm = stackalloc float[9];
        for (var i = 0; i < 5; i++)
        {
            var w = RecompOne.Runtime.Gte.ReadControl(i);
            rm[i * 2] = (short)w / 4096f;
            if (i * 2 + 1 < 9) rm[i * 2 + 1] = (short)(w >> 16) / 4096f;
        }
        float tx = (int)RecompOne.Runtime.Gte.ReadControl(5), ty = (int)RecompOne.Runtime.Gte.ReadControl(6), tz = (int)RecompOne.Runtime.Gte.ReadControl(7);
        var cam = new System.Numerics.Vector3[4];
        for (var i = 0; i < 4; i++)
        {
            var rec = _quad[i];
            float x = (short)m.ReadU16(rec), y = (short)m.ReadU16(rec + 4u), z = (short)m.ReadU16(rec + 8u);
            cam[i] = new(rm[0] * x + rm[1] * y + rm[2] * z + tx, rm[3] * x + rm[4] * y + rm[5] * z + ty, rm[6] * x + rm[7] * y + rm[8] * z + tz);
            if (!behind[i] && cam[i].Z <= 1f) { ClipWhy[2]++; return false; }
            if (behind[i] && cam[i].Z > 1f) { ClipWhy[1]++; return false; } // (the transform is not the one projected with)
        }
        float h = RecompOne.Runtime.Gte.ReadControl(26) & 0xFFFF;
        float ofx = (int)RecompOne.Runtime.Gte.ReadControl(24) / 65536f;
        float ofy = (int)RecompOne.Runtime.Gte.ReadControl(25) / 65536f;
        if (h <= 0f) return false;
        System.Numerics.Vector2 Project(System.Numerics.Vector3 p) => new(ofx + p.X * h / p.Z, ofy + p.Y * h / p.Z);
        // the furthest point from a front corner towards a behind one that stays in front and in range
        System.Numerics.Vector3 Clip(System.Numerics.Vector3 front, System.Numerics.Vector3 back)
        {
            float lo = 0f, hi = 1f;
            for (var k = 0; k < 24; k++)
            {
                var mid = (lo + hi) / 2f;
                var p = front + (back - front) * mid;
                var s = p.Z > 1f ? Project(p) : default;
                if (p.Z > 1f && MathF.Abs(s.X) <= 1000f && MathF.Abs(s.Y) <= 1000f) lo = mid; else hi = mid;
            }
            return front + (back - front) * lo;
        }
        // corners of a quad record set: 0 1 / 2 3 (edges 0-1, 0-2, 1-3, 2-3)
        ReadOnlySpan<int> n0 = [1, 2], n1 = [0, 3], n2 = [0, 3], n3 = [1, 2];
        var moved = new System.Numerics.Vector3[4];
        for (var i = 0; i < 4; i++)
        {
            if (!behind[i]) { moved[i] = cam[i]; continue; }
            var adj = i switch { 0 => n0, 1 => n1, 2 => n2, _ => n3 };
            var sum = System.Numerics.Vector3.Zero;
            var count = 0;
            foreach (var j in adj)
                if (!behind[j]) { sum += Clip(cam[j], cam[i]); count++; }
            if (count == 0)
                for (var j = 0; j < 4; j++)
                    if (!behind[j]) { sum += Clip(cam[j], cam[i]); count++; }
            moved[i] = sum / count;
            if (moved[i].Z <= 1f) return false;
        }
        // only when the visible part reaches the wide margins (the 4:3 picture is the grid's)
        var margin = WideSpace.Margin;
        var reaches = false;
        for (var i = 0; i < 4; i++)
        {
            var s = Project(moved[i]);
            if (s.X < margin || s.X > 512 + margin) reaches = true;
        }
        if (!reaches) { ClipWhy[3]++; return false; }
        for (var i = 0; i < 4; i++)
        {
            if (!behind[i]) continue;
            var rec = _quad[i];
            _clipped.Add((rec, m.ReadU32(rec + XyOffset), m.ReadU32(rec + DepthOffset)));
            var s = Project(moved[i]);
            int sx = Math.Clamp((int)MathF.Round(s.X), -1023, 1023), sy = Math.Clamp((int)MathF.Round(s.Y), -1023, 1023);
            m.WriteU16(rec + XyOffset, (ushort)(short)sx);
            m.WriteU16(rec + XyOffset + 2, (ushort)(short)sy);
            m.WriteU16(rec + DepthOffset, (ushort)Math.Clamp((int)MathF.Round(moved[i].Z), 1, 0x7FFF));
            m.WriteU16(rec + FlagsOffset, (ushort)(m.ReadU16(rec + FlagsOffset) & ~3));
        }
        c.V0 = 0u;
        QuadsClipped++;
        ClipWhy[4]++;
        return true;
    }

    private static bool Saturated(int minX, int maxX, int minY, int maxY) =>
        KeepSaturated && (minX <= -1024 || maxX >= 1023 || minY <= -1024 || maxY >= 1023);

    public static void QuadBefore(CpuContext c, IMemory m)
    {
        RestoreClipped(m);
        _quad[0] = c.A0;
        _quad[1] = c.A1;
        _quad[2] = c.A2;
        _quad[3] = c.A3;
    }

    public static void QuadAfter(CpuContext c, IMemory m, uint screenPtr, uint yMinAddr, uint yMaxAddr)
    {
        // live: quadlog=1 lists every quad with a corner towards the bottom right and the game's verdict
        if (LiveProbe.Flag("quadlog") && !RenderReplay.InView)
        {
            if (_quadLogVersion != LiveProbe.Version) { _quadLogVersion = LiveProbe.Version; _quadLogs = 0; }
            var touches = _quad.Any(r => (short)m.ReadU16(r + XyOffset) > 450 && (short)m.ReadU16(r + XyOffset + 2) > 150);
            if (touches && _quadLogs++ < 200)
                Console.WriteLine($"[quad] v0={c.V0} " + string.Join(" ", _quad.Select(r =>
                    $"({(short)m.ReadU16(r + XyOffset)},{(short)m.ReadU16(r + XyOffset + 2)} z={(short)m.ReadU16(r + DepthOffset)} f={m.ReadU16(r + FlagsOffset):X})")));
        }
        if (c.V0 != 3u) return;
        var screen = m.ReadU32(screenPtr);
        if ((screen & 0x1FFFFFFFu) >= 0x00200000u) return;
        // the game screen is 512 wide (WideSpace may widen the struct only while its own tests run)
        int width = Math.Min((int)(short)m.ReadU16(screen + ScreenWidthOffset), 512);
        if (width <= 0) return;
        int left = CullMargin.Left(width), right = CullMargin.Right(width);
        if (left <= 0 && right <= 0) return;
        int yMin = (short)m.ReadU16(yMinAddr), yMax = (short)m.ReadU16(yMaxAddr);
        var oy = CullMargin.Vertical(yMin, yMax);

        if (QuadClip && TryClipBehind(c, m, width, yMin, yMax)) return;
        if (LiveProbe.Flag("allquads")) { c.V0 = 0u; return; } // test: every dropped quad drawn

        int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
        foreach (var rec in _quad)
        {
            if ((short)m.ReadU16(rec + DepthOffset) <= 0)
            {
                if (NearLog && _behindLogs++ < 200)
                    Console.WriteLine($"[behind] {Where} t={Environment.TickCount64 % 100000} " +
                                      string.Join(" ", _quad.Select(r => $"({(short)m.ReadU16(r + XyOffset)},{(short)m.ReadU16(r + XyOffset + 2)} z={(short)m.ReadU16(r + DepthOffset)} f={m.ReadU16(r + FlagsOffset):X})")));
                return;
            }
            // a GTE overflow (flag bit 1) saturates the coordinate to +-1024 in the same direction: still usable here
            int x = (short)m.ReadU16(rec + XyOffset), y = (short)m.ReadU16(rec + XyOffset + 2);
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }

        if (!DrawAll && !Saturated(minX, maxX, minY, maxY) &&
            (maxX < -left || minX >= width + right || maxY < yMin - oy || minY >= yMax + oy))
        {
            if (NearLog && _nearLogs < 300)
            {
                var minZ = _quad.Min(r => (int)(short)m.ReadU16(r + DepthOffset));
                if (minZ < 2000)
                {
                    _nearLogs++;
                    Console.WriteLine($"[nearcull] {Where} t={Environment.TickCount64 % 100000} box x=[{minX},{maxX}] y=[{minY},{maxY}] lim x=[{-left},{width + right}) y=[{yMin - oy},{yMax + oy}) " +
                                      string.Join(" ", _quad.Select(r => $"({(short)m.ReadU16(r + XyOffset)},{(short)m.ReadU16(r + XyOffset + 2)} z={(short)m.ReadU16(r + DepthOffset)} f={m.ReadU16(r + FlagsOffset):X})")));
                }
            }
            return;
        }
        if (maxX - minX > 2048 || maxY - minY > 2048) return;
        if (NearLog && Saturated(minX, maxX, minY, maxY) && _satLogs++ < 300)
            Console.WriteLine($"[keepsat] {Where} t={Environment.TickCount64 % 100000} ov={Environment.TickCount64 - RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayTicks} " +
                              string.Join(" ", _quad.Select(r => $"({(short)m.ReadU16(r + XyOffset)},{(short)m.ReadU16(r + XyOffset + 2)} z={(short)m.ReadU16(r + DepthOffset)} f={m.ReadU16(r + FlagsOffset):X})")));
        c.V0 = 0u;
        QuadsRestored++;
    }

    public static void Before(CpuContext c, IMemory m)
    {
        RestoreClipped(m);
        if (NearLog && _whyLogs++ % 30 == 0)
            Console.WriteLine($"[quadclip] none={ClipWhy[0]} nopoint={ClipWhy[1]} notfront={ClipWhy[2]} inside={ClipWhy[3]} clipped={ClipWhy[4]}");
        _records = c.A0;
        _count = (int)c.A1;
        // the ground is projected with the camera matrix itself: the interpolation's camera of this frame
        RecompOne.Runtime.Interp.ScreenView.Capture();
        if (FindCamera) ProbeCamera(m);
        if (DumpView && _viewDumps < 40) DumpRefView(m);
    }

    // TND_VIEW_DUMP=1 (diagnostics): the GsRVIEW2-like view at 0x80115C4C next to the GTE camera matrix
    private static readonly bool DumpView = Environment.GetEnvironmentVariable("TND_VIEW_DUMP") == "1";
    private static int _viewDumps;
    private static long _lastViewDump;

    private static void DumpRefView(IMemory m)
    {
        var now = Environment.TickCount64;
        if (now - _lastViewDump < 300) return;
        _lastViewDump = now;
        _viewDumps++;
        var words = new int[8];
        for (var i = 0; i < 8; i++) words[i] = (int)m.ReadU32(0x80115C4Cu + (uint)i * 4u);
        Span<short> r = stackalloc short[9];
        for (var i = 0; i < 5; i++)
        {
            var w = RecompOne.Runtime.Gte.ReadControl(i);
            r[i * 2] = (short)w;
            if (i * 2 + 1 < 9) r[i * 2 + 1] = (short)(w >> 16);
        }
        Span<int> t = stackalloc int[3];
        for (var i = 0; i < 3; i++) t[i] = (int)RecompOne.Runtime.Gte.ReadControl(5 + i);
        Console.WriteLine($"[view] rview=({string.Join(",", words)}) R=({string.Join(",", r.ToArray())}) T=({t[0]},{t[1]},{t[2]})");
    }

    // TND_FIND_CAM=1 (diagnostics): look for the matrix the terrain is projected with in main RAM
    private static readonly bool FindCamera = Environment.GetEnvironmentVariable("TND_FIND_CAM") == "1";
    private static long _lastProbe;

    private static void ProbeCamera(IMemory m)
    {
        var now = Environment.TickCount64;
        if (now - _lastProbe < 2000) return;
        _lastProbe = now;
        Span<uint> rt = stackalloc uint[5];
        Span<int> tr = stackalloc int[3];
        for (var i = 0; i < 5; i++) rt[i] = RecompOne.Runtime.Gte.ReadControl(i);
        for (var i = 0; i < 3; i++) tr[i] = (int)RecompOne.Runtime.Gte.ReadControl(5 + i);
        var hits = new List<string>();
        for (var a = 0x80000000u; a < 0x80200000u && hits.Count < 12; a += 4)
        {
            if (m.ReadU32(a) != rt[0] || m.ReadU32(a + 4) != rt[1] || m.ReadU32(a + 8) != rt[2] || m.ReadU32(a + 12) != rt[3] ||
                (m.ReadU32(a + 16) & 0xFFFFu) != (rt[4] & 0xFFFFu)) continue;
            var trOk = (int)m.ReadU32(a + 0x14) == tr[0] && (int)m.ReadU32(a + 0x18) == tr[1] && (int)m.ReadU32(a + 0x1C) == tr[2];
            hits.Add($"0x{a:X8}{(trOk ? "+TR" : "")}");
        }
        Console.WriteLine($"[cam] rt0=0x{rt[0]:X8} tr=({tr[0]},{tr[1]},{tr[2]}) at: {string.Join(" ", hits)}");
    }

    // second projector with the same record layout (level05: 0x80075AB4, far scenery), no arguments: the
    // records and their count are globals
    public static void AfterGlobals(CpuContext c, IMemory m, uint basePtr, uint countAddr, uint screenPtr,
        uint yMinAddr, uint yMaxAddr)
    {
        _records = m.ReadU32(basePtr);
        _count = (short)m.ReadU16(countAddr);
        if ((_records & 0x1FFFFFFFu) >= 0x00200000u) return;
        After(c, m, screenPtr, yMinAddr, yMaxAddr);
    }

    public static void After(CpuContext c, IMemory m, uint screenPtr, uint yMinAddr, uint yMaxAddr)
    {
        if (_count <= 0 || _count > 4096) return;

        var screen = m.ReadU32(screenPtr);
        if ((screen & 0x1FFFFFFFu) >= 0x00200000u) return;
        // the game screen is 512 wide (WideSpace may widen the struct only while its own tests run)
        int width = Math.Min((int)(short)m.ReadU16(screen + ScreenWidthOffset), 512);
        if (width <= 0) return;
        int left = CullMargin.Left(width), right = CullMargin.Right(width);
        if (left <= 0 && right <= 0) return;
        int yMin = (short)m.ReadU16(yMinAddr), yMax = (short)m.ReadU16(yMaxAddr);
        var oy = CullMargin.Vertical(yMin, yMax);

        for (var i = 0u; i < (uint)_count; i++)
        {
            var rec = _records + i * Stride;
            var flags = m.ReadU16(rec + FlagsOffset);
            if ((flags & 1) == 0) continue;
            if ((short)m.ReadU16(rec + DepthOffset) <= 0) continue;
            int x = (short)m.ReadU16(rec + XyOffset), y = (short)m.ReadU16(rec + XyOffset + 2);
            if (y < yMin - oy || y >= yMax + oy) continue;
            if (x >= 0 && x < width && y >= yMin && y < yMax) continue; // off screen for another reason
            if (x < -left || x >= width + right) continue;
            m.WriteU16(rec + FlagsOffset, (ushort)(flags & ~1));
            Restored++;
        }
    }
}

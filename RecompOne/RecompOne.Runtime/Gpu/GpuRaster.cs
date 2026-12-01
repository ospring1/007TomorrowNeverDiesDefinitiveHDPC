using System.Numerics;
using RecompOne.Runtime.Events;

namespace RecompOne.Runtime;

//old soft raster
public sealed partial class Gpu
{
    private struct Vert
    {
        public int X, Y, R, G, B, U, V;
        public float Px, Py, Pw;
        public bool Precise;
        public bool PreciseW;
        public bool Native;
        public bool IgnoreDepth;
        public uint Prim;
        public Vector3 Camera; //camera space, for interp
        public int Transform;
    }

    private static readonly RenderPrimEvent _primEvent = new();

    private static readonly bool WatchSky = Environment.GetEnvironmentVariable("TND_WATCH_SKY") == "1";
    private static int _watchHits, _watch2DCount, _regionLogs;
    private static bool _regionArmed;
    private static int _lineLogs, _satLogs;
    // diagnostics: TND_POOL_LOG=1 counts polygon packets per 8 KB block of RAM (finds the packet buffers)
    public static readonly bool PoolLog = Environment.GetEnvironmentVariable("TND_POOL_LOG") == "1";
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, int> PoolHistogram = new();
    public static readonly uint[] PoolMin = [uint.MaxValue, uint.MaxValue, uint.MaxValue];
    public static readonly uint[] PoolMax = [0, 0, 0];
    private static int _poolFrames;

    // per published frame: the address range each region's packets came from
    public static void PoolFrame()
    {
        if (!PoolLog || !Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) ||
            Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks < 15000 || _poolFrames++ > 40) { Reset(); return; }
        Console.WriteLine($"[poolframe] A=[{PoolMin[0]:X6},{PoolMax[0]:X6}] B=[{PoolMin[1]:X6},{PoolMax[1]:X6}] C=[{PoolMin[2]:X6},{PoolMax[2]:X6}]");
        Reset();

        static void Reset()
        {
            for (var i = 0; i < 3; i++) { PoolMin[i] = uint.MaxValue; PoolMax[i] = 0; }
        }
    }
    private static readonly double RegionAfter =
        double.TryParse(Environment.GetEnvironmentVariable("TND_REGION_AFTER"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var ra) ? ra : 0.0;
    private static readonly bool OnlyFan = Environment.GetEnvironmentVariable("TND_ONLY_FAN") == "1";

    private static readonly (int Y0, int Y1, int MinW)? Watch2D = ParseWatch2D();

    private static (int, int, int)? ParseWatch2D()
    {
        var s = Environment.GetEnvironmentVariable("TND_WATCH_2D");
        if (string.IsNullOrEmpty(s)) return null;
        var p = s.Split(',');
        if (p.Length > 3) Watch2DAfter = double.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture);
        Watch2DSemi = p.Length <= 4 || p[4] == "1";
        Watch2DBlack = p.Length > 4 && p[4] is "b" or "t";
        Watch2DTri = p.Length > 4 && p[4] == "t";
        Watch2DRect = p.Length > 4 && p[4] is "r" or "rb";
        if (p.Length > 4 && p[4] == "rb") Watch2DBlack = true;
        return p.Length >= 3 ? (int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2])) : null;
    }

    // TND_WATCH_CLUT=hex[,minX[,afterMs]]
    private static readonly string[] WatchClutArgs = (Environment.GetEnvironmentVariable("TND_WATCH_CLUT") ?? "").Split(',');
    private static readonly int WatchClut = WatchClutArgs[0].Length > 0 ? Convert.ToInt32(WatchClutArgs[0], 16) : -1;
    private static readonly int WatchClutMinX = WatchClutArgs.Length > 1 ? int.Parse(WatchClutArgs[1]) : int.MinValue;
    private static readonly long WatchClutAfter = WatchClutArgs.Length > 2 ? long.Parse(WatchClutArgs[2]) : 15000;
    private static double Watch2DAfter;
    private static bool Watch2DSemi, Watch2DBlack, Watch2DTri, Watch2DRect;

    private static bool NearDot(Span<Vert> v)
    {
        foreach (var q in v)
            if (Math.Abs(q.X - 170) < 12 && Math.Abs(q.Y % 240 - 186) < 8 && q.Native && q.Pw > 450 && q.Pw < 550) return true;
        return false;
    }

    // A large triangle whose corners all sit at the same depth is part of a flat shape held in front of the
    // camera (the mission opening's iris mask is a fan of them around the hole). When the hole is almost
    // closed its inner corners are a pixel apart and neighbouring triangles leave sub-pixel slits that the
    // console's 1x raster rounds away but a high resolution shows as thin streaks.
    // TND_REGION_CLUT=hex (diagnostics): the region log only shows polygons with this palette
    private static readonly int RegionClut = Environment.GetEnvironmentVariable("TND_REGION_CLUT") is { Length: > 0 } rc ? Convert.ToInt32(rc, 16) : -1;

    private static readonly bool OldFan = Environment.GetEnvironmentVariable("TND_OLD_FAN") == "1";

    private bool IsFlatScreenFan(Span<Vert> v)
    {
        if (!IsFlatShape(v)) return false;
        var w = Math.Max(v[0].X, Math.Max(v[1].X, v[2].X)) - Math.Min(v[0].X, Math.Min(v[1].X, v[2].X));
        var h = Math.Max(v[0].Y, Math.Max(v[1].Y, v[2].Y)) - Math.Min(v[0].Y, Math.Min(v[1].Y, v[2].Y));
        if (w >= 120 || h >= 120) return true;
        // smaller pieces of the mask (between a large hole and the screen edge) still reach a corner off
        // screen; at least two 3D corners at the same depth so ordinary scenery is not taken for it
        if (OldFan || w + h < 12) return false;
        var natives = 0;
        var off = false;
        for (var i = 0; i < 3; i++)
        {
            if (v[i].Native) natives++;
            off |= OffScreen(in v[i]);
        }
        return natives >= 2 && off;
    }

    private bool OffScreen(in Vert p) =>
        p.X < _drawAreaLeft - 1 || p.X > _drawAreaLeft + 700 || p.Y < _drawAreaTop - 1 || p.Y > _drawAreaBottom + 1;

    // every 3D corner at one depth (a corner may miss its match)
    private static bool IsFlatShape(Span<Vert> v)
    {
        // all 3D corners at one depth (a corner may miss its match)
        float depth = float.NaN;
        var natives = 0;
        for (var i = 0; i < 3; i++)
        {
            if (!v[i].Native) continue;
            if (natives++ == 0) depth = v[i].Pw;
            else if (v[i].Pw != depth) return false;
        }
        // (the corners without a match would otherwise keep sub-pixel neighbours and open slits)
        return natives >= (OldFan ? 3 : 1);
    }

    private static bool TooLarge(in Vert a, in Vert b, in Vert c)
    {
        var minX = Math.Min(a.X, Math.Min(b.X, c.X));
        var maxX = Math.Max(a.X, Math.Max(b.X, c.X));
        var minY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
        var maxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
        return maxX - minX >= 1024 || maxY - minY >= 512;
    }

    private void DrawPolygon()
    {
        var cmd = _fifo[0];
        var gouraud = (cmd & (1u << 28)) != 0;
        var quad = (cmd & (1u << 27)) != 0;
        var tex = (cmd & (1u << 26)) != 0;
        var semi = (cmd & (1u << 25)) != 0;
        var raw = (cmd & (1u << 24)) != 0;
        var n = quad ? 4 : 3;

        Span<Vert> v = stackalloc Vert[4];
        Span<bool> shifted = stackalloc bool[4];
        Span<uint> words = stackalloc uint[4];
        var idx = 1;
        var clut = 0;
        int cr = (int)(cmd & 0xFF), cg = (int)((cmd >> 8) & 0xFF), cb = (int)((cmd >> 16) & 0xFF);

        for (var i = 0; i < n; i++)
        {
            if (gouraud && i > 0)
            {
                var cw = _fifo[idx++];
                cr = (int)(cw & 0xFF);
                cg = (int)((cw >> 8) & 0xFF);
                cb = (int)((cw >> 16) & 0xFF);
            }

            v[i].R = cr;
            v[i].G = cg;
            v[i].B = cb;

            var slot = idx;
            var vw = _fifo[idx++];
            words[i] = vw;
            v[i].X = _drawOffsetX + CoordX(vw);
            v[i].Y = _drawOffsetY + CoordY(vw);
            v[i].Precise = false;
            v[i].PreciseW = false;
            v[i].Native = false;
            v[i].IgnoreDepth = false;
            v[i].Prim = 0;
            
            var shiftY = 0;
            shifted[i] = false;
            if (ParityPolys != null) _how[i] = '-';
            Hle.NativeVertex native = default;
            var byAddress = _fifoBase != 0u && Hle.NativeGeometry.TryTake(_fifoBase + (uint)slot * 4u, vw, out native);
            if (byAddress || Hle.NativeGeometry.TryAnchorWord(vw, AnchorRowShift, out native, out shiftY))
            {
                if (ParityPolys != null) _how[i] = byAddress ? 'A' : shiftY != 0 ? 'S' : 'W';
                v[i].Px = _drawOffsetX + native.Screen.X;
                v[i].Py = _drawOffsetY + native.Screen.Y + shiftY;
                v[i].Pw = native.Camera.Z;
                v[i].Camera = native.Camera;
                v[i].Transform = native.Transform;
                v[i].Native = v[i].Precise = v[i].PreciseW = true;
                v[i].IgnoreDepth = native.IgnoreDepth;
                shifted[i] = shiftY != 0;
            }

            if (tex)
            {
                var uvw = _fifo[idx++];
                v[i].U = (int)(uvw & 0xFF);
                v[i].V = (int)((uvw >> 8) & 0xFF);
                if (i == 0) clut = (int)((uvw >> 16) & 0xFFFF);
                else if (i == 1) SetTexpageFromWord((uvw >> 16) & 0xFFFF);
            }
        }

        // corners whose word is ambiguous (clamped off-screen corners): the point next to the polygon's exact corners
        if (Hle.NativeGeometry.ResolveEnabled && tex)
        {
            int exact = 0;
            var centre = System.Numerics.Vector3.Zero;
            for (var i = 0; i < n; i++)
                if (v[i].Precise) { exact++; centre += v[i].Camera; }
            if (exact > 0 && exact < n)
            {
                centre /= exact;
                var spread = 0f;
                for (var i = 0; i < n; i++)
                    if (v[i].Precise) spread = MathF.Max(spread, System.Numerics.Vector3.Distance(v[i].Camera, centre));
                var reach = (spread * 4f + 2f * centre.Z + 500f) * exact;
                Span<System.Numerics.Vector3> known = stackalloc System.Numerics.Vector3[4];
                var nk = 0;
                var transform = int.MinValue;
                for (var i = 0; i < n; i++)
                {
                    if (!v[i].Precise) continue;
                    known[nk++] = v[i].Camera;
                    transform = transform == int.MinValue || transform == v[i].Transform ? v[i].Transform : int.MaxValue;
                }
                if (transform == int.MaxValue) transform = int.MinValue; // (corners of several transforms: no preference)
                for (var i = 0; i < n; i++)
                {
                    if (v[i].Precise || !Hle.NativeGeometry.TryResolve(words[i], known[..nk], reach, transform, out var r)) continue;
                    v[i].Px = _drawOffsetX + r.Screen.X;
                    v[i].Py = _drawOffsetY + r.Screen.Y;
                    v[i].Pw = r.Camera.Z;
                    v[i].Camera = r.Camera;
                    v[i].Transform = r.Transform;
                    v[i].Native = v[i].Precise = v[i].PreciseW = true;
                    v[i].IgnoreDepth = r.IgnoreDepth;
                    if (ParityPolys != null) _how[i] = 'R';
                }
            }
        }

        if (tex)
        {
            // how many corners are placed at their exact (sub-pixel) projection
            VertexTotal += n;
            var imprecise = 0;
            for (var i = 0; i < n; i++) if (v[i].Precise) VertexPrecise++; else imprecise++;
            var half = Parity;
            HalfTotal[half] += n;
            HalfPrecise[half] += n - imprecise;
            if (ParityPolys != null && half < 2)
            {
                ulong key = (ulong)clut;
                var mask = 0;
                for (var i = 0; i < n; i++)
                {
                    key = key * 1000003UL ^ (uint)(ushort)v[i].X ^ (ulong)(ushort)(v[i].Y - _drawAreaTop) << 16;
                    if (v[i].Precise) mask |= 1 << i;
                }
                var sb = new System.Text.StringBuilder($"n={n} clut={clut:X4} tp=({_texPageX},{_texPageY}) top={_drawAreaTop} off={_drawOffsetY} base=0x{_fifoBase:X8}");
                for (var i = 0; i < n; i++)
                    sb.Append($" ({v[i].X},{v[i].Y} {_how[i]}{(v[i].Precise ? $" p={v[i].Px:F1},{v[i].Py:F1} w={v[i].Pw:F0}" : "")})");
                ParityPolys[half][key] = (mask, sb.ToString());
            }
            if (ExplainBig && imprecise > 0 && imprecise < n && Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) && ++_bigCount % 25 == 0 && _bigLogs < 60)
            {
                int bx0 = int.MaxValue, bx1 = int.MinValue, by0 = int.MaxValue, by1 = int.MinValue;
                for (var i = 0; i < n; i++) { bx0 = Math.Min(bx0, v[i].X); bx1 = Math.Max(bx1, v[i].X); by0 = Math.Min(by0, v[i].Y); by1 = Math.Max(by1, v[i].Y); }
                if ((bx1 - bx0) * (by1 - by0) > 6000)
                {
                    _bigLogs++;
                    var sb = new System.Text.StringBuilder($"[big] #{_bigCount} resolved={Hle.NativeGeometry.Resolved} parity={Parity} clut={clut:X4} t={(Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0:F1}s base=0x{_fifoBase:X8}");
                    for (var i = 0; i < n; i++)
                        sb.Append(v[i].Precise ? $" [ok {v[i].Px:F1},{v[i].Py:F1} z{v[i].Pw:F0}]" : $" [{Hle.NativeGeometry.Explain(words[i])}]");
                    Console.WriteLine(sb.ToString());
                }
            }
            if (ZCheck && imprecise == 0 && n >= 3 && _zLogs < 60)
            {
                float zmin = float.MaxValue, zmax = 0f;
                int sx0 = int.MaxValue, sx1 = int.MinValue, sy0 = int.MaxValue, sy1 = int.MinValue;
                for (var i = 0; i < n; i++)
                {
                    zmin = MathF.Min(zmin, v[i].Pw); zmax = MathF.Max(zmax, v[i].Pw);
                    sx0 = Math.Min(sx0, v[i].X); sx1 = Math.Max(sx1, v[i].X); sy0 = Math.Min(sy0, v[i].Y); sy1 = Math.Max(sy1, v[i].Y);
                }
                if (zmin > 0f && zmax / zmin > 2.5f && sx1 - sx0 < 80 && sy1 - sy0 < 80)
                {
                    _zLogs++;
                    var sb = new System.Text.StringBuilder($"[zcheck] parity={Parity} clut={clut:X4} tp=({_texPageX},{_texPageY}) t={(Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0:F1}s");
                    for (var i = 0; i < n; i++) sb.Append($" ({v[i].X},{v[i].Y} z{v[i].Pw:F0})");
                    Console.WriteLine(sb.ToString());
                }
            }
            if (ExplainClut == clut) { if (Parity < 2) { _explainViewTotal += n; _explainViewImprecise += imprecise; } else { _explainGameTotal += n; _explainGameImprecise += imprecise; } }
            if (ExplainClut == clut && (_explainViewTotal + _explainGameTotal) % 20000 < n)
                Console.WriteLine($"[explain] views imprecise {_explainViewImprecise}/{_explainViewTotal} game imprecise {_explainGameImprecise}/{_explainGameTotal}");
            if (imprecise > 0 && ExplainClut == clut && (Parity < 2 ? _explainLogs < 20 : _explainSkip < 4) &&
                Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks > ExplainAfter)
            {
                if (Parity < 2) _explainLogs++; else _explainSkip++;
                var sb = new System.Text.StringBuilder($"[explain] parity={Parity} n={n} top={_drawAreaTop} offY={_drawOffsetY} base=0x{_fifoBase:X8}");
                for (var i = 0; i < n; i++)
                    sb.Append(v[i].Precise ? $" [ok {v[i].Px:F1},{v[i].Py:F1}]" : $" [{Hle.NativeGeometry.Explain(words[i])}]");
                Console.WriteLine(sb.ToString());
            }
            if (imprecise > 0 && ImpreciseStats != null)
            {
                var key = (Parity << 8 | _texPageX / 64 | (_texPageY / 256) << 4) << 16 | clut;
                ImpreciseStats.TryGetValue(key, out var c0);
                ImpreciseStats[key] = c0 + imprecise;
            }
        }

        if (quad && Hle.NativeGeometry.HasAnchors && AnchorBillboard(v, words) && tex && semi && _blendMode == 1)
            EmitLight(v, clut, raw);

        if (tex && EstimateDepth) FillMissingW(v, n);

        // an untextured polygon with only some corners resolved as 3D is a 2D box whose corners happen to
        // sit on projected points (screen corners, edges): it is drawn and widened as 2D, not interpolated
        if (!tex)
        {
            int natives = 0, fx0 = int.MaxValue, fx1 = int.MinValue;
            for (var i = 0; i < n; i++)
            {
                if (v[i].Native) natives++;
                fx0 = Math.Min(fx0, v[i].X);
                fx1 = Math.Max(fx1, v[i].X);
            }

            var fullWidthBox = quad && fx0 <= _drawAreaLeft && fx1 >= _drawAreaRight;
            if (natives > 0 && (natives < n || fullWidthBox))
                for (var i = 0; i < n; i++)
                {
                    if (!v[i].Native) continue;
                    v[i].Native = v[i].Precise = v[i].PreciseW = false;
                    v[i].Transform = 0;
                }
        }

        // diagnostics: TND_SHOW_IMPRECISE=1 tints textured polygons with a corner left at whole pixels (magenta:
        // some corners, green: none had a 3D point)
        if (ShowImprecise && tex)
        {
            var exact = 0;
            for (var i = 0; i < n; i++) if (v[i].Precise) exact++;
            if (exact < n)
            {
                raw = false;
                for (var i = 0; i < n; i++)
                {
                    v[i].R = exact == 0 ? 40 : 255;
                    v[i].G = exact == 0 ? 255 : 0;
                    v[i].B = exact == 0 ? 40 : 255;
                }
            }
        }

        // diagnostics: TND_WATCH_SKY=1 reports who writes the packet of the first 2D sky tile seen
        if (WatchSky && tex && quad && !v[0].Native && clut == 0x7CA0 && _texPageX == 768 && _texPageY == 0 &&
            _fifoBase != 0 && Dispatch.Dispatcher.WatchOffset == uint.MaxValue)
        {
            Dispatch.Dispatcher.WatchOffset = (_fifoBase + 8u) & 0x1FFFFFu;
            Dispatch.Dispatcher.WatchHit = static _ =>
            {
                if (_watchHits++ > 40) return;
                var cpu = Runtime.Cpu;
                Console.WriteLine($"[watch] write to sky packet: ra=0x{cpu?.RA ?? 0:X8} sp=0x{cpu?.SP ?? 0:X8}");
            };
            Console.WriteLine($"[watch] sky tile packet at 0x{_fifoBase:X8} x=[{v[0].X},{v[1].X}]");
        }

        // diagnostics: TND_WATCH_CLUT=hex reports who writes the packet of the first 2D prim with that palette
        if (WatchClut >= 0 && tex && clut == WatchClut && !v[0].Native && _fifoBase != 0 &&
            Dispatch.Dispatcher.WatchOffset == uint.MaxValue && Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) &&
            Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks > WatchClutAfter &&
            v[0].X >= WatchClutMinX && v[1].X >= WatchClutMinX && v[2].X >= WatchClutMinX)
        {
            Dispatch.Dispatcher.WatchOffset = (_fifoBase + 8u) & 0x1FFFFFu;
            Dispatch.Dispatcher.WatchHit = static _ =>
            {
                if (_watchHits++ > 30) return;
                var cpu = Runtime.Cpu;
                Console.WriteLine($"[watchclut] write: ra=0x{cpu?.RA ?? 0:X8} sp=0x{cpu?.SP ?? 0:X8}");
            };
            Console.WriteLine($"[watchclut] packet at 0x{_fifoBase:X8} x=[{v[0].X},{v[1].X}] y=[{v[0].Y},{v[2].Y}]");
        }

        // diagnostics: TND_WATCH_2D=y0,y1,minWidth reports who writes the packet of the first matching 2D prim
        if (Watch2D is { } w2 && !Watch2DRect && !v[0].Native && _fifoBase != 0 && Dispatch.Dispatcher.WatchOffset == uint.MaxValue)
        {
            int wx0 = int.MaxValue, wx1 = int.MinValue, wy0 = int.MaxValue, wy1 = int.MinValue;
            for (var i = 0; i < n; i++)
            {
                wx0 = Math.Min(wx0, v[i].X); wx1 = Math.Max(wx1, v[i].X);
                wy0 = Math.Min(wy0, v[i].Y); wy1 = Math.Max(wy1, v[i].Y);
            }

            if (wy0 >= w2.Y0 && wy1 <= w2.Y1 && wx1 - wx0 >= w2.MinW && (!Watch2DBlack || wy1 - wy0 >= w2.MinW) &&
                (semi || !Watch2DSemi) &&
                (!Watch2DBlack || (cr <= 24 && cg <= 24 && cb <= 24)) && (!Watch2DTri || n == 3) && _watch2DCount < 6 &&
                Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) &&
                (Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0 >= Watch2DAfter)
            {
                _watch2DCount++;
                Dispatch.Dispatcher.WatchOffset = (_fifoBase + 8u) & 0x1FFFFFu;
                Dispatch.Dispatcher.WatchHit = static _ =>
                {
                    if (_watchHits++ > 60) return;
                    var cpu = Runtime.Cpu;
                    Console.WriteLine($"[watch2d] write: ra=0x{cpu?.RA ?? 0:X8} sp=0x{cpu?.SP ?? 0:X8}");
                };
                Console.WriteLine($"[watch2d] prim at 0x{_fifoBase:X8} n={n} tex={tex} semi={semi} rgb=({cr},{cg},{cb}) x=[{wx0},{wx1}] y=[{wy0},{wy1}] clut=0x{clut:X4} tpage=({_texPageX},{_texPageY})");
            }
        }

        if (v[0].Native && Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal)) _regionArmed = true;
        if (Hle.GpuHle.LogRegion is { } rg && _regionArmed && _regionLogs < 400)
        {
            int rx0 = int.MaxValue, rx1 = int.MinValue, ry0 = int.MaxValue, ry1 = int.MinValue, nat = 0;
            for (var i = 0; i < n; i++)
            {
                rx0 = Math.Min(rx0, v[i].X); rx1 = Math.Max(rx1, v[i].X);
                ry0 = Math.Min(ry0, v[i].Y); ry1 = Math.Max(ry1, v[i].Y);
                if (v[i].Native) nat++;
            }

            if ((RegionClut < 0 || clut == RegionClut) && rx1 >= rg.X0 && rx0 <= rg.X1 && ry1 >= rg.Y0 && ry0 <= rg.Y1 && (Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0 >= RegionAfter && ++_regionLogs > 0)
                Console.WriteLine("[region] " +$"region poly n={n} tex={tex} semi={semi} raw={raw} gouraud={gouraud} rgb=({cr},{cg},{cb}) " +
                                  $"x=[{rx0},{rx1}] y=[{ry0},{ry1}] native={nat} site=0x{(v[0].Native ? Gte.SiteOf(v[0].Transform) : 0):X8} clut=0x{clut:X4} tpage=({_texPageX},{_texPageY}) " +
                                  $"area=[{_drawAreaLeft},{_drawAreaTop}]-[{_drawAreaRight},{_drawAreaBottom}] base=0x{_fifoBase:X8} v=" +
                                  string.Join(" ", v[..n].ToArray().Select(q => $"({q.X},{q.Y}{(q.Native ? $" p={q.Px:F0},{q.Py:F0} w={q.Pw:F0}" : "")})")));
        }

        if (Hle.GpuHle.LogBars && !v[0].Native)
        {
            int bx0 = int.MaxValue, bx1 = int.MinValue, by0 = int.MaxValue, by1 = int.MinValue;
            for (var i = 0; i < n; i++)
            {
                bx0 = Math.Min(bx0, v[i].X); bx1 = Math.Max(bx1, v[i].X);
                by0 = Math.Min(by0, v[i].Y); by1 = Math.Max(by1, v[i].Y);
            }

            if (by0 - _drawAreaTop < 48 && (bx1 - bx0) * 8 >= _drawAreaRight - _drawAreaLeft)
                Hle.GpuHle.LogBar($"poly n={n} tex={tex} semi={semi} rgb=({cr},{cg},{cb}) x=[{bx0},{bx1}] y=[{by0},{by1}] " +
                                  $"area=[{_drawAreaLeft},{_drawAreaTop}]-[{_drawAreaRight},{_drawAreaBottom}] ofs=({_drawOffsetX},{_drawOffsetY})");
        }

        if (v[0].Native || v[1].Native || v[2].Native) Hle.GpuHle.Mark3D();
        else if (!tex && Hle.GpuHle.WidenFullWidthBoxes && Hle.GpuHle.WideAspect > 0f) WidenFullWidth(v[..n], semi, cr < 8 && cg < 8 && cb < 8 && !gouraud);

        if (_fifoBase != 0u && Hle.PrimIdentity.Any && !v[0].Native && Hle.PrimIdentity.TryResolve(_fifoBase, out var prim))
            for (var i = 0; i < n; i++)
                v[i].Prim = prim;

        //dispatch the render event for prims
        if (Event.HasAnyListeners<RenderPrimEvent>())
        {
            var e = _primEvent;
            e.Context = Runtime.Cpu!;
            e.Memory = Runtime.Mem!;
            e.Count = n;
            for (var i = 0; i < n; i++)
            {
                e.X[i] = v[i].X;
                e.Y[i] = v[i].Y;
            }

            e.DrawLeft = _drawAreaLeft;
            e.DrawRight = _drawAreaRight;
            e.DrawTop = _drawAreaTop;
            e.DrawBottom = _drawAreaBottom;
            e.Textured = tex;
            e.SemiTransparent = semi;
            e.Gouraud = gouraud;
            e.Raw = raw;
            e.Clut = clut;
            e.TexPage = 0;
            e.Skip = false;
            Event.Dispatch(e);
            if (e.Skip) return;
            for (var i = 0; i < n; i++)
            {
                var dx = e.X[i] - v[i].X;
                var dy = e.Y[i] - v[i].Y;
                v[i].X = e.X[i];
                v[i].Y = e.Y[i];
                if (v[i].Precise)
                {
                    v[i].Px += dx;
                    v[i].Py += dy;
                }
            }
        }

        // the console's GPU skips any triangle wider than 1023 or taller than 511 pixels (a quad is two
        // triangles, checked one by one); games rely on it to hide slivers whose far corner was projected
        // off to the coordinate limit (e.g. long thin streaks while a mission's opening iris is tiny)
        if (Hle.GpuHle.LogRegion != null && _satLogs < 60 && tex && clut == 0x7CA0 &&
            (v[0].X >= 1023 || v[1].X >= 1023 || v[2].X >= 1023 || n == 4 && v[3].X >= 1023) &&
            (Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0 >= RegionAfter)
        {
            _satLogs++;
            Console.WriteLine($"[sat] t={Environment.TickCount64 % 100000} n={n} " + string.Join(" ", v[..n].ToArray().Select(q =>
                $"({q.X},{q.Y} uv={q.U},{q.V}{(q.Native ? $" p={q.Px:F0},{q.Py:F0}" : "")})")));
        }

        if (PoolLog && _fifoBase != 0)
        {
            PoolHistogram.AddOrUpdate(_fifoBase >> 13, 1, static (_, c) => c + 1);
            var region = _fifoBase < 0x118000u ? 0 : _fifoBase < 0x1C8000u ? 1 : 2;
            PoolMin[region] = Math.Min(PoolMin[region], _fifoBase);
            PoolMax[region] = Math.Max(PoolMax[region], _fifoBase);
        }

        var fan = n == 3 && tex && IsFlatScreenFan(v);
        if (fan) FanCount++;
        // stable mode (TND_LEGACY_ANCHORS): points found in the lower half of video memory only tell the iris
        // mask apart; everything else keeps the console's whole-pixel corners there, as before (sub-pixel corners
        // on those frames made the whole scenery tremble)
        if (!fan && (Hle.NativeGeometry.LegacyRaster || IrisLegacy && Environment.TickCount64 - IrisSeen < 300))
            for (var i = 0; i < n; i++)
            {
                if (!shifted[i]) continue;
                // drawn at the console's whole-pixel corner and without perspective, as before; the 3D point
                // stays known (Native, Camera) for the interpolation's reprojection
                v[i].Precise = v[i].PreciseW = false;
            }
        if (OnlyFan && _regionArmed && !fan) return;
        if (OnlyFan && fan)
        {
            tex = false;
            for (var i = 0; i < 3; i++) v[i].R = v[i].G = v[i].B = 255;
        }
        if (fan)
        {
            // the game leaves out the triangles joining inner corners that land on the same pixel (zero area on
            // the console); with sub-pixel corners those joins open hairline slits, so the shape keeps the
            // console's whole-pixel corners and its edges meet exactly
            for (var i = 0; i < 3; i++)
            {
                v[i].Px = v[i].X;
                v[i].Py = v[i].Y;
                v[i].Native = v[i].Precise = v[i].PreciseW = false;
                v[i].Transform = 0;
            }
            // neighbouring mask triangles leave wedges under a pixel wide between them, opening from the hole
            // outwards, which the console's 1x raster never shows. Their outer corners lie off screen: those are
            // pushed out a few pixels so the wedges close, while the corners on the hole's edge stay exactly
            // where the game put them (the mask is opaque, overlaps are invisible)
            // where it meets a corner lying on another triangle's edge on screen (a T-junction) the wedge is
            // under a pixel too: every corner moves 3/4 of a pixel away from the triangle's centre (sub-pixel,
            // so the hole's edge barely changes)
            float cx = (v[0].X + v[1].X + v[2].X) / 3f, cy = (v[0].Y + v[1].Y + v[2].Y) / 3f;
            for (var i = 0; i < 3; i++)
            {
                var off = OffScreen(in v[i]);
                if (off)
                {
                    v[i].X += 3 * Math.Sign(v[i].X - cx);
                    v[i].Y += 3 * Math.Sign(v[i].Y - cy);
                }
                float dx = v[i].X - cx, dy = v[i].Y - cy;
                var len = MathF.Sqrt(dx * dx + dy * dy);
                v[i].Px = v[i].X + (len > 0f ? dx / len * 0.75f : 0f);
                v[i].Py = v[i].Y + (len > 0f ? dy / len * 0.75f : 0f);
                v[i].Precise = true;
            }
        }

        // Seams: T-junctions (a subdivided strip of ground next to a whole one, a model's parts) leave hairline gaps
        // the console's 1x raster rounded away; at a higher resolution they show the background as thin lines.
        // An opaque 3D polygon grows by SeamExpand console pixels away from its centre (overlaps are invisible).
        if (SeamExpand > 0f && tex && !semi && !fan && (v[0].Native || v[1].Native || v[2].Native || (quad && v[3].Native)))
        {
            float cx = 0f, cy = 0f;
            for (var i = 0; i < n; i++)
            {
                if (!v[i].Precise) { v[i].Px = v[i].X; v[i].Py = v[i].Y; }
                cx += v[i].Px; cy += v[i].Py;
            }
            cx /= n; cy /= n;
            for (var i = 0; i < n; i++)
            {
                float dx = v[i].Px - cx, dy = v[i].Py - cy;
                var len = MathF.Sqrt(dx * dx + dy * dy);
                if (len < 0.5f) continue;
                v[i].Px += dx / len * SeamExpand;
                v[i].Py += dy / len * SeamExpand;
                v[i].Precise = true;
            }
        }

        if (!TooLarge(v[0], v[1], v[2]))
            HleTri(v[0], v[1], v[2], HasInvalidW(v[0], v[1], v[2]), tex, gouraud, semi, raw, clut);
        if (quad && !TooLarge(v[1], v[2], v[3]))
            HleTri(v[1], v[2], v[3], HasInvalidW(v[1], v[2], v[3]), tex, gouraud, semi, raw, clut);
    }

    private void DrawRectangle()
    {
        var cmd = _fifo[0];
        var sz = (int)((cmd >> 27) & 3);
        var tex = (cmd & (1u << 26)) != 0;
        var semi = (cmd & (1u << 25)) != 0;
        var raw = (cmd & (1u << 24)) != 0;
        int cr = (int)(cmd & 0xFF), cg = (int)((cmd >> 8) & 0xFF), cb = (int)((cmd >> 16) & 0xFF);

        var idx = 1;
        var vw = _fifo[idx++];
        var x = _drawOffsetX + CoordX(vw);
        var y = _drawOffsetY + CoordY(vw);

        int u0 = 0, v0 = 0, clut = 0;
        if (tex)
        {
            var uvw = _fifo[idx++];
            u0 = (int)(uvw & 0xFF);
            v0 = (int)((uvw >> 8) & 0xFF);
            clut = (int)((uvw >> 16) & 0xFFFF);
        }

        int w, h;
        if (sz == 0)
        {
            var wh = _fifo[idx];
            w = (int)(wh & 0xFFFF);
            h = (int)((wh >> 16) & 0xFFFF);
        }
        else
        {
            w = h = sz == 1 ? 1 : sz == 2 ? 8 : 16;
        }

        // diagnostics: TND_WATCH_2D with flag r reports the writer of the first matching rectangle
        if (Watch2D is { } w2 && Watch2DRect && _fifoBase != 0 && Dispatch.Dispatcher.WatchOffset == uint.MaxValue &&
            y >= w2.Y0 && y + h <= w2.Y1 && w >= w2.MinW && (!Watch2DBlack || (!tex && cr < 8 && cg < 8 && cb < 8)) &&
            Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal) &&
            (Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0 >= Watch2DAfter)
        {
            Dispatch.Dispatcher.WatchOffset = (_fifoBase + 4u) & 0x1FFFFFu;
            Dispatch.Dispatcher.WatchHit = static _ =>
            {
                if (_watchHits++ > 30) return;
                var cpu = Runtime.Cpu;
                Console.WriteLine($"[watch2d] rect write: ra=0x{cpu?.RA ?? 0:X8} sp=0x{cpu?.SP ?? 0:X8}");
            };
            Console.WriteLine($"[watch2d] rect at 0x{_fifoBase:X8} tex={tex} semi={semi} rgb=({cr},{cg},{cb}) x={x} y={y} w={w} h={h}");
        }

        //dispatch event
        if (Event.HasAnyListeners<RenderPrimEvent>())
        {
            var e = _primEvent;
            e.Context = Runtime.Cpu!;
            e.Memory = Runtime.Mem!;
            e.Count = 2;
            e.X[0] = x;
            e.X[1] = x + w;
            e.Y[0] = y;
            e.Y[1] = y + h;
            e.DrawLeft = _drawAreaLeft;
            e.DrawRight = _drawAreaRight;
            e.DrawTop = _drawAreaTop;
            e.DrawBottom = _drawAreaBottom;
            e.Textured = tex;
            e.SemiTransparent = semi;
            e.Gouraud = false;
            e.Raw = raw;
            e.Clut = clut;
            e.TexPage = 0;
            e.Skip = false;
            Event.Dispatch(e);
            if (e.Skip) return;
            x = e.X[0];
            w = e.X[1] - e.X[0];
        }

        if (Hle.GpuHle.LogBars && y - _drawAreaTop < 48 && w * 8 >= _drawAreaRight - _drawAreaLeft)
            Hle.GpuHle.LogBar($"rect tex={tex} semi={semi} rgb=({cr},{cg},{cb}) x={x} w={w} y={y} h={h} " +
                              $"area=[{_drawAreaLeft},{_drawAreaTop}]-[{_drawAreaRight},{_drawAreaBottom}]");

        if (!tex && Hle.GpuHle.WidenFullWidthBoxes && Hle.GpuHle.WideAspect > 0f)
        {
            var areaW = _drawAreaRight - _drawAreaLeft + 1;
            var margin = Hle.GpuHle.WideMargin(areaW);
            var full = x <= _drawAreaLeft && x + w > _drawAreaRight;
            // an opaque bar drawn in pieces: each piece touching a side reaches that side's margin
            var piece = !semi && cr < 8 && cg < 8 && cb < 8 && h >= 4 && w * 4 >= areaW;
            if (full || piece)
            {
                // wide space: the game's x = 0 is already the left edge, the box only grows to the right
                var leftGrow = Hle.GpuHle.WideSpace ? 0 : margin;
                var rightGrow = Hle.GpuHle.WideSpace ? margin * 2 : margin;
                var touchesRight = x + w > _drawAreaRight;
                if (x <= _drawAreaLeft)
                {
                    x -= leftGrow;
                    w += leftGrow;
                }

                if (touchesRight) w += rightGrow;
            }
        }

        HleRect(x, y, w, h, u0, v0, clut, cr, cg, cb, tex, semi, raw);
    }

    // an untextured 2D box covering the whole 4:3 draw area (cutscene bars, fades) is stretched into the
    // widescreen margins so it still covers the screen
    private void WidenFullWidth(Span<Vert> v, bool semi, bool black)
    {
        int min = int.MaxValue, max = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
        foreach (ref var p in v)
        {
            min = Math.Min(min, p.X);
            max = Math.Max(max, p.X);
            minY = Math.Min(minY, p.Y);
            maxY = Math.Max(maxY, p.Y);
        }

        var areaW = _drawAreaRight - _drawAreaLeft + 1;
        var margin = Hle.GpuHle.WideMargin(areaW);
        if (margin <= 0) return;
        var full = min <= _drawAreaLeft && max >= _drawAreaRight;
        // an opaque bar drawn in pieces: each piece touching a side reaches that side's margin
        var piece = black && !semi && maxY - minY >= 4 && (max - min) * 4 >= areaW &&
                    (min <= _drawAreaLeft || max >= _drawAreaRight);
        if (!full && !piece) return;
        var left = min <= _drawAreaLeft;
        var right = max >= _drawAreaRight;
        foreach (ref var p in v)
        {
            var dx = left && p.X == min ? (Hle.GpuHle.WideSpace ? 0 : -margin) : right && p.X == max ? (Hle.GpuHle.WideSpace ? margin * 2 : margin) : 0;
            p.X += dx;
            if (p.Precise) p.Px += dx;
        }
    }

    private void DrawLine()
    {
        var cmd = _fifo[0];
        var gouraud = (cmd & (1u << 28)) != 0;
        var semi = (cmd & (1u << 25)) != 0;
        var idx = 1;

        int r0 = (int)(cmd & 0xFF), g0 = (int)((cmd >> 8) & 0xFF), b0 = (int)((cmd >> 16) & 0xFF);
        var a = LineVert(idx++, r0, g0, b0);
        int r1 = r0, g1 = g0, b1 = b0;
        if (gouraud)
        {
            var cw = _fifo[idx++];
            r1 = (int)(cw & 0xFF);
            g1 = (int)((cw >> 8) & 0xFF);
            b1 = (int)((cw >> 16) & 0xFF);
        }

        var b = LineVert(idx, r1, g1, b1);
        if (Hle.GpuHle.LogRegion != null && _regionArmed && _lineLogs < 200)
        {
            _lineLogs++;
            Console.WriteLine($"[line] ({a.X},{a.Y})-({b.X},{b.Y}) rgb=({r0},{g0},{b0}) semi={semi} base=0x{_fifoBase:X8}");
        }
        HleLine(in a, in b, semi, gouraud);
    }

    private void ExecutePolyline()
    {
        var cmd = _fifo[0];
        var gouraud = (cmd & (1u << 28)) != 0;
        var semi = (cmd & (1u << 25)) != 0;

        var pts = new List<Vert>();
        var idx = 1;
        int r = (int)(cmd & 0xFF), g = (int)((cmd >> 8) & 0xFF), b = (int)((cmd >> 16) & 0xFF);
        var first = true;
        while (idx < _fifoCount)
        {
            if (gouraud && !first)
            {
                var cw = _fifo[idx++];
                r = (int)(cw & 0xFF);
                g = (int)((cw >> 8) & 0xFF);
                b = (int)((cw >> 16) & 0xFF);
            }

            if (idx >= _fifoCount) break;
            pts.Add(LineVert(idx++, r, g, b));
            first = false;
        }

        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var c = pts[i + 1];
            HleLine(in a, in c, semi, gouraud);
        }
    }

    // a frame drawn with a zero drawing offset into an area lower in video memory carries the area's top in
    // its words (the game adds it): projected points are found that much higher
    // (not with the decoupled rendering: there the projected points of the lower frames already carry the
    // area's top, so a point found 240 rows higher is some other place on screen that happens to share the
    // pixel - a wrong depth and sub-pixel position on that frame only, whole pixels on the next: the distant
    // ground's edge shimmered at 10 Hz standing still. TND_REPLAY_ROWSHIFT=1 keeps it)
    private static readonly bool NoRowShift = Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") == "1" &&
                                              Environment.GetEnvironmentVariable("TND_REPLAY_ROWSHIFT") != "1";
    private int AnchorRowShift => !NoRowShift && _drawOffsetY == 0 && _drawAreaTop > 0 ? _drawAreaTop : 0;

    private Vert LineVert(int slot, int r, int g, int b)
    {
        var vw = _fifo[slot];
        var v = new Vert
        {
            X = _drawOffsetX + CoordX(vw),
            Y = _drawOffsetY + CoordY(vw),
            R = r, G = g, B = b
        };

        var shiftY = 0;
        if ((_fifoBase != 0u && Hle.NativeGeometry.TryTake(_fifoBase + (uint)slot * 4u, vw, out var native)) ||
            Hle.NativeGeometry.TryAnchorWord(vw, AnchorRowShift, out native, out shiftY))
        {
            v.Px = _drawOffsetX + native.Screen.X;
            v.Py = _drawOffsetY + native.Screen.Y + shiftY;
            v.Pw = native.Camera.Z;
            v.Camera = native.Camera;
            v.Transform = native.Transform;
            v.Native = v.Precise = v.PreciseW = true;
            v.IgnoreDepth = native.IgnoreDepth;
        }

        return v;
    }

    private void SetTexpageFromWord(uint tp)
    {
        _texPageX = (int)(tp & 0xF) * 64;
        _texPageY = (int)((tp >> 4) & 1) * 256;
        _blendMode = (int)((tp >> 5) & 3);
        _texDepth = (int)((tp >> 7) & 3);
        _texDisable = (tp & (1u << 11)) != 0;
    }

    private static int CoordX(uint w)
    {
        var x = (int)(w & 0x7FF);
        return (x & 0x400) != 0 ? x - 0x800 : x;
    }

    private static int CoordY(uint w)
    {
        var y = (int)((w >> 16) & 0x7FF);
        return (y & 0x400) != 0 ? y - 0x800 : y;
    }

    private static ushort To15(int r, int g, int b)
    {
        return (ushort)(((r >> 3) & 0x1F) | (((g >> 3) & 0x1F) << 5) | (((b >> 3) & 0x1F) << 10));
    }

    private static bool AnchorBillboard(Span<Vert> v, ReadOnlySpan<uint> words)
    {
        for (var i = 0; i < 4; i++)
            if (v[i].Precise) return false;

        int x0 = CoordX(words[0]), x1 = CoordX(words[1]), y0 = CoordY(words[0]), y2 = CoordY(words[2]);
        if (CoordX(words[2]) != x0 || CoordX(words[3]) != x1 || CoordY(words[1]) != y0 || CoordY(words[3]) != y2) return false;
        if (((x0 + x1) & 1) != 0 || ((y0 + y2) & 1) != 0) return false;

        var cx = (x0 + x1) >> 1;
        var cy = (y0 + y2) >> 1;
        if (!Hle.NativeGeometry.TryAnchor(cx, cy, out var anchor)) return false;

        var dx = anchor.Screen.X - cx;
        var dy = anchor.Screen.Y - cy;
        if (MathF.Abs(dx) > 1f || MathF.Abs(dy) > 1f) return false;

        for (var i = 0; i < 4; i++)
        {
            v[i].Px = v[i].X + dx;
            v[i].Py = v[i].Y + dy;
            v[i].Pw = anchor.Camera.Z;
            v[i].Precise = v[i].PreciseW = true;
            v[i].Transform = anchor.Transform;
            v[i].IgnoreDepth = anchor.IgnoreDepth;
            v[i].Camera = anchor.Camera;
        }

        return true;
    }

    private const int LightSamples = 6;
    private const float LightMinimum = 0.3f;
    private const float LightReach = 8f;
    private readonly Dictionary<ulong, Vector3> _textureAverages = new();

    private void EmitLight(ReadOnlySpan<Vert> v, int clut, bool raw)
    {
        var h = (short)Gte.ReadControl(26);
        if (h <= 0 || v[0].Pw <= 0f) return;

        int u0 = v[0].U, v0 = v[0].V, u1 = v[0].U, v1 = v[0].V;
        for (var i = 1; i < 4; i++)
        {
            u0 = Math.Min(u0, v[i].U);
            v0 = Math.Min(v0, v[i].V);
            u1 = Math.Max(u1, v[i].U);
            v1 = Math.Max(v1, v[i].V);
        }

        var texture = TextureAverage(u0, v0, u1, v1, clut);
        var tint = raw ? Vector3.One : new Vector3(v[0].R, v[0].G, v[0].B) / 128f;
        var color = texture * tint;
        if (Math.Max(color.X, Math.Max(color.Y, color.Z)) < LightMinimum) return;

        var half = Math.Max(Math.Abs(v[1].X - v[0].X), Math.Abs(v[2].Y - v[0].Y)) * 0.5f;
        var radius = half * v[0].Pw / h * LightReach;
        Hle.NativeGeometry.Light(new Hle.SceneLight(v[0].Camera, color, radius));
    }

    private Vector3 TextureAverage(int u0, int v0, int u1, int v1, int clut)
    {
        var page = CurTPage() & 0x19F;
        var key = (ulong)(uint)page | (ulong)(uint)clut << 16 | (ulong)(byte)u0 << 32 | (ulong)(byte)v0 << 40 |
                  (ulong)(byte)u1 << 48 | (ulong)(byte)v1 << 56;
        if (_textureAverages.TryGetValue(key, out var cached)) return cached;
        if (_textureAverages.Count > 4096) _textureAverages.Clear();

        var sum = Vector3.Zero;
        var count = 0;
        for (var y = 0; y < LightSamples; y++)
        for (var x = 0; x < LightSamples; x++)
        {
            var u = u0 + (u1 - u0) * (x + 0.5f) / LightSamples;
            var t = v0 + (v1 - v0) * (y + 0.5f) / LightSamples;
            var texel = Texel((int)u & 0xFF, (int)t & 0xFF, clut);
            if (texel == 0) continue;
            sum += new Vector3(texel & 0x1F, (texel >> 5) & 0x1F, (texel >> 10) & 0x1F) / 31f;
            count++;
        }

        var average = count > 0 ? sum / (LightSamples * LightSamples) : Vector3.Zero;
        _textureAverages[key] = average;
        return average;
    }

    private ushort Texel(int u, int v, int clut)
    {
        var x = _texPageX;
        var y = _texPageY + v;
        switch (_texDepth)
        {
            case 0:
            {
                var word = Shadow[(x + (u >> 2)) & 1023, y & 511];
                var index = (word >> ((u & 3) << 2)) & 0xF;
                return Shadow[((clut & 0x3F) * 16 + index) & 1023, (clut >> 6) & 511];
            }
            case 1:
            {
                var word = Shadow[(x + (u >> 1)) & 1023, y & 511];
                var index = (word >> ((u & 1) << 3)) & 0xFF;
                return Shadow[((clut & 0x3F) * 16 + index) & 1023, (clut >> 6) & 511];
            }
            default:
                return Shadow[(x + u) & 1023, y & 511];
        }
    }

    // A textured polygon with some corners known in 3D and some not would be drawn without perspective
    // correction (affine), and with perspective the next frame when all corners resolve: large polygons near
    // the camera then swim. The missing depths are estimated instead: on a plane 1/z is linear on screen, so
    // three 3D corners of the polygon give it exactly; otherwise the nearest projected points do.
    public static long VertexTotal, VertexPrecise;
    // the same by the half of video memory drawn into (the game alternates halves every frame)
    public static readonly long[] HalfTotal = new long[3], HalfPrecise = new long[3];
    // TND_PARITY_LOG=1: corners exact in one drawing list and not in the other (same polygon standing still)
    public static readonly Dictionary<ulong, (int Mask, string Text)>[]? ParityPolys =
        Environment.GetEnvironmentVariable("TND_PARITY_LOG") == "1" ? [new(), new()] : null;
    public static int Parity = 2;
    private readonly char[] _how = new char[4]; // which of the game's two drawing lists the views draw (2 = the game's own frames)
    // diagnostics: corners left at whole pixels, by texture page and palette
    // TND_EXPLAIN_CLUT=hex (diagnostics): why the corners of that palette's polygons find no 3D point
    private static readonly int ExplainClut = Environment.GetEnvironmentVariable("TND_EXPLAIN_CLUT") is { Length: > 0 } ec ? Convert.ToInt32(ec.Split(',')[0], 16) : -1;
    private static readonly long ExplainAfter = Environment.GetEnvironmentVariable("TND_EXPLAIN_CLUT") is { } ea && ea.Contains(',') ? long.Parse(ea.Split(',')[1]) : 14000;
    private static int _explainLogs, _explainSkip, _zLogs;
    // TND_ZCHECK=1 (diagnostics): small polygons whose corners' depths disagree (a corner given another object's point)
    private static readonly bool ExplainBig = Environment.GetEnvironmentVariable("TND_EXPLAIN_BIG") == "1";
    private static int _bigLogs, _bigCount;
    // RECOMPONE_SEAM_EXPAND=px (console pixels): opaque 3D polygons grow this much to close T-junction seams
    private static readonly float SeamExpand = float.TryParse(Environment.GetEnvironmentVariable("RECOMPONE_SEAM_EXPAND"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var se) ? se : 0f;
    private static readonly bool ShowImprecise =Environment.GetEnvironmentVariable("TND_SHOW_IMPRECISE") == "1";
    private static readonly bool ZCheck =Environment.GetEnvironmentVariable("TND_ZCHECK") == "1";
    private static long _explainViewTotal, _explainViewImprecise, _explainGameTotal, _explainGameImprecise;
    public static Dictionary<int, int>? ImpreciseStats =Environment.GetEnvironmentVariable("TND_IMPRECISE_LOG") == "1" ? new() : null;

    // when a triangle of the opening's iris mask was last drawn (decoupled rendering keeps the game's own frames
    // while the iris is on screen: the mask's fix relies on them)
    public static long IrisSeen;
    public static int FanCount; // iris-mask triangles drawn since last read
    // the stable mode's whole pixels while the iris is on screen (also with the decoupled rendering)
    private static readonly bool IrisLegacy = Environment.GetEnvironmentVariable("TND_LEGACY_ANCHORS") == "1";

    private static readonly bool EstimateDepth = Environment.GetEnvironmentVariable("TND_NO_DEPTH_ESTIMATE") != "1";

    private void FillMissingW(Span<Vert> v, int n)
    {
        int known = 0, missing = 0;
        for (var i = 0; i < n; i++)
        {
            if (v[i].PreciseW && float.IsFinite(v[i].Pw) && v[i].Pw > 0f) known++;
            else missing++;
        }
        // (a polygon without any 3D corner keeps the game's affine mapping: depths guessed from neighbours
        // alone wander from frame to frame and made the distant forest cards swim)
        if (known == 0 || missing == 0) return;

        // the plane through three 3D corners: 1/z = a x + b y + c
        if (known >= 3)
        {
            Span<int> k = stackalloc int[3];
            var m = 0;
            for (var i = 0; i < n && m < 3; i++)
                if (v[i].PreciseW && v[i].Pw > 0f) k[m++] = i;
            float x0 = Sx(v[k[0]]), y0 = Sy(v[k[0]]), x1 = Sx(v[k[1]]), y1 = Sy(v[k[1]]), x2 = Sx(v[k[2]]), y2 = Sy(v[k[2]]);
            float w0 = 1f / v[k[0]].Pw, w1 = 1f / v[k[1]].Pw, w2 = 1f / v[k[2]].Pw;
            var det = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (MathF.Abs(det) > 1f)
            {
                var a = ((w1 - w0) * (y2 - y0) - (w2 - w0) * (y1 - y0)) / det;
                var b = ((x1 - x0) * (w2 - w0) - (x2 - x0) * (w1 - w0)) / det;
                for (var i = 0; i < n; i++)
                {
                    if (v[i].PreciseW && v[i].Pw > 0f) continue;
                    var inv = w0 + a * (v[i].X - x0) + b * (v[i].Y - y0);
                    if (inv > 0f && float.IsFinite(inv)) SetW(ref v[i], 1f / inv);
                }
                return;
            }
        }
        for (var i = 0; i < n; i++)
        {
            if (v[i].PreciseW && v[i].Pw > 0f) continue;
            var shift = AnchorRowShift;
            if (Hle.NativeGeometry.EstimateDepth(v[i].X - _drawOffsetX, v[i].Y - _drawOffsetY, out var z) ||
                (shift > 0 && Hle.NativeGeometry.EstimateDepth(v[i].X - _drawOffsetX, v[i].Y - _drawOffsetY - shift, out z)))
                SetW(ref v[i], z);
        }

        static float Sx(in Vert p) => p.Precise ? p.Px : p.X;
        static float Sy(in Vert p) => p.Precise ? p.Py : p.Y;

        static void SetW(ref Vert p, float z)
        {
            p.Pw = z;
            p.PreciseW = true;
        }
    }

    // corners on two x and two y values only (an axis-aligned rectangle, or half of one)
    private static bool ScreenRect(Span<Vert> v, int n)
    {
        int x0 = v[0].X, y0 = v[0].Y, x1 = int.MinValue, y1 = int.MinValue;
        for (var i = 1; i < n; i++)
        {
            if (v[i].X != x0)
            {
                if (x1 == int.MinValue) x1 = v[i].X;
                else if (v[i].X != x1) return false;
            }
            if (v[i].Y != y0)
            {
                if (y1 == int.MinValue) y1 = v[i].Y;
                else if (v[i].Y != y1) return false;
            }
        }
        return true;
    }

    // TND_NO_PERSP=1 (test): textures without perspective correction (affine, as the PS1 draws them)
    private static readonly bool NoPerspective = Environment.GetEnvironmentVariable("TND_NO_PERSP") == "1";

    private static bool HasInvalidW(in Vert a, in Vert b, in Vert c)
    {
        return NoPerspective || !a.PreciseW || !b.PreciseW || !c.PreciseW || !float.IsFinite(a.Pw) || !float.IsFinite(b.Pw) || !float.IsFinite(c.Pw) || a.Pw <= 0f || b.Pw <= 0f || c.Pw <= 0f;
    }
}

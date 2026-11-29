using System.Globalization;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using RecompOne.Runtime.Config;

namespace RecompOne.Runtime.Assets.Textures;

// duckstation "texpage" packs from replacements/
// texpage-{P4|P8|C16|STP4|STP8|STC16}-{src}-{pal}-{srcW}x{srcH}-{x}-{y}-{w}x{h}-P{min}-{max}  (c16 has no pal)
// x/w in texels, y/h in rows. src = xxh3 of the vram rect (x >> 2 for 4bpp, >> 1 for 8bpp)
// pal = xxh3 of the clut, full or min..max (old packs: 0..max-min). ST = alpha 0x80 is semi
// smallest rect containing the draw wins, pngs load on a worker so the original shows until then
public static class DuckStationTextures
{
    private const int ModeP4 = 0, ModeP8 = 1, ModeC16 = 2;
    private const int CellSize = 16;
    private const int Cells = 256 / CellSize;
    private const long MemoryBudget = 1536L * 1024 * 1024;

    private sealed class Name
    {
        public int Mode;
        public bool Semi;
        public ulong PalHash;
        public int PalMin, PalMax;
        public string Path = "";
        public int State; // 0 idle, 1 loading, 2 ready, 3 failed
        public bool Matched;
        public ReplacementTexture? Texture;
    }

    private sealed class RectGroup
    {
        public int Mode, X, Y, W, H;
        public long Area;
        public readonly Dictionary<ulong, List<Name>> ByHash = [];
    }

    private sealed class RectHashEntry
    {
        public int Generation;
        public ulong Hash;
        public bool Valid;
    }

    private sealed class DrawEntry
    {
        public int Generation;
        public Name? Match;
        public RectGroup? Group;
        public int GroupGeneration;
    }

    private static readonly object _gate = new();
    private static List<RectGroup>[][]? _cells; // [mode][cell] -> groups touching the cell, smallest area first
    private static readonly Dictionary<(RectGroup, int, int), RectHashEntry> _rectHashes = [];
    private static readonly Dictionary<long, DrawEntry> _draws = [];
    private static readonly List<Name> _loaded = [];
    private static Task? _indexTask;
    private static long _loadedBytes;
    private static int _generation;
    private static bool _hooked;
    private static int _matchedNames;

    [ThreadStatic] private static XxHash3? _hasher;

    // bumped when we drop images so GlCore frees its copies
    public static int Generation => Volatile.Read(ref _generation);

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "replacements");

    public static bool Active
    {
        get
        {
            if (!DisplayOptions.HdTextures.Value) return false;
            EnsureIndex();
            return true;
        }
    }

    private static void EnsureIndex()
    {
        if (_indexTask != null) return;
        lock (_gate)
        {
            if (_indexTask != null) return;
            if (!_hooked)
            {
                _hooked = true;
                DisplayOptions.HdTextures.Changed += on => { if (!on) Evict("disabled"); };
            }

            _indexTask = Task.Run(BuildIndex);
        }
    }

    // index

    private static void BuildIndex()
    {
        var cells = new List<RectGroup>[3][];
        for (var m = 0; m < 3; m++)
        {
            cells[m] = new List<RectGroup>[Cells * Cells];
            for (var i = 0; i < cells[m].Length; i++) cells[m][i] = [];
        }

        var groups = new Dictionary<(int, int, int, int, int), RectGroup>();
        int files = 0, names = 0, skipped = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            if (Directory.Exists(Folder))
                foreach (var path in Directory.EnumerateFiles(Folder, "texpage-*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp")) continue;
                    files++;
                    if (!TryParse(Path.GetFileNameWithoutExtension(path), out var mode, out var semi, out var src,
                            out var pal, out var x, out var y, out var w, out var h, out var pmin, out var pmax))
                    {
                        skipped++;
                        continue;
                    }

                    var key = (mode, x, y, w, h);
                    if (!groups.TryGetValue(key, out var g))
                    {
                        g = new RectGroup { Mode = mode, X = x, Y = y, W = w, H = h, Area = (long)w * h };
                        groups[key] = g;
                    }

                    if (!g.ByHash.TryGetValue(src, out var list)) g.ByHash[src] = list = [];
                    list.Add(new Name
                    {
                        Mode = mode, Semi = semi, PalHash = pal, PalMin = pmin, PalMax = pmax, Path = path
                    });
                    names++;
                }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[hd-textures] cannot read '{Folder}': {ex.Message}");
        }

        foreach (var g in groups.Values)
        {
            int c0 = Math.Clamp(g.X / CellSize, 0, Cells - 1), c1 = Math.Clamp((g.X + g.W - 1) / CellSize, 0, Cells - 1);
            int r0 = Math.Clamp(g.Y / CellSize, 0, Cells - 1), r1 = Math.Clamp((g.Y + g.H - 1) / CellSize, 0, Cells - 1);
            for (var r = r0; r <= r1; r++)
            for (var c = c0; c <= c1; c++)
                cells[g.Mode][r * Cells + c].Add(g);
        }

        foreach (var perMode in cells)
        foreach (var list in perMode)
            list.Sort(static (a, b) => a.Area.CompareTo(b.Area));

        lock (_gate) _cells = cells;
        Console.WriteLine($"[hd-textures] {names} textures ({groups.Count} areas) from {files} files in " +
                          $"{sw.ElapsedMilliseconds} ms" + (skipped > 0 ? $", {skipped} names not understood" : ""));
    }

    private static bool TryParse(string title, out int mode, out bool semi, out ulong src, out ulong pal,
        out int x, out int y, out int w, out int h, out int pmin, out int pmax)
    {
        mode = 0; semi = false; src = pal = 0; x = y = w = h = pmin = pmax = 0;
        var p = title.Split('-');
        if (p.Length < 7 || p[0] != "texpage") return false;

        switch (p[1])
        {
            case "P4": mode = ModeP4; break;
            case "P8": mode = ModeP8; break;
            case "C16": mode = ModeC16; break;
            case "STP4": mode = ModeP4; semi = true; break;
            case "STP8": mode = ModeP8; semi = true; break;
            case "STC16": mode = ModeC16; semi = true; break;
            default: return false;
        }

        var i = 2;
        if (!Hex(p[i++], out src)) return false;
        if (mode != ModeC16)
        {
            if (p.Length < 10 || !Hex(p[i++], out pal)) return false;
        }

        if (!Size(p[i++], out var sw, out var sh) || sw <= 0 || sh <= 0) return false;
        if (!Int(p[i++], out x) || !Int(p[i++], out y)) return false;
        if (!Size(p[i++], out w, out h) || w <= 0 || h <= 0) return false;
        if (x < 0 || y < 0 || x + w > 256 || y + h > 256) return false;

        if (mode != ModeC16)
        {
            if (i + 1 >= p.Length || p[i].Length < 2 || p[i][0] != 'P') return false;
            if (!Int(p[i][1..], out pmin) || !Int(p[i + 1], out pmax)) return false;
            var full = mode == ModeP4 ? 15 : 255;
            if (pmin < 0 || pmax > full || pmin > pmax) return false;
        }

        return true;

        static bool Hex(string s, out ulong v) =>
            ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v) && s.Length == 16;

        static bool Int(string s, out int v) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v);

        static bool Size(string s, out int a, out int b)
        {
            a = b = 0;
            var k = s.IndexOf('x');
            return k > 0 && Int(s[..k], out a) && Int(s[(k + 1)..], out b);
        }
    }

    // hashing

    private static XxHash3 Hasher => _hasher ??= new XxHash3();

    // rows are read contiguous like duckstation
    private static bool HashVram(ushort[] vram, int left, int top, int words, int rows, out ulong hash)
    {
        hash = 0;
        if (words <= 0 || rows <= 0 || left < 0 || top < 0 || top + rows > 512) return false;
        if ((top + rows - 1) * 1024 + left + words > vram.Length) return false;

        var h = Hasher;
        h.Reset();
        for (var r = 0; r < rows; r++)
            h.Append(MemoryMarshal.AsBytes(vram.AsSpan((top + r) * 1024 + left, words)));
        hash = h.GetCurrentHashAsUInt64();
        return true;
    }

    private static ulong HashEntries(ushort[] vram, int start, int count) =>
        XxHash3.HashToUInt64(MemoryMarshal.AsBytes(vram.AsSpan(start, count)));

    private static int Shift(int mode) => mode switch { ModeP4 => 2, ModeP8 => 1, _ => 0 };

    private static (int Left, int Words) VramSpan(RectGroup g, int pageX)
    {
        var shift = Shift(g.Mode);
        var left = pageX + (g.X >> shift);
        var right = pageX + ((g.X + g.W) >> shift);
        return (left, right - left);
    }

    private static bool RectHash(ushort[] vram, RectGroup g, int pageX, int pageY, out ulong hash, out int generation)
    {
        var (left, words) = VramSpan(g, pageX);
        var top = pageY + g.Y;
        generation = VramTracker.Generation(left, top, Math.Max(1, words), g.H);

        var key = (g, pageX, pageY);
        if (!_rectHashes.TryGetValue(key, out var e))
        {
            if (_rectHashes.Count > 200000) _rectHashes.Clear();
            _rectHashes[key] = e = new RectHashEntry { Generation = generation - 1 };
        }

        if (e.Generation != generation)
        {
            e.Generation = generation;
            e.Valid = HashVram(vram, left, top, words, g.H, out e.Hash);
        }

        hash = e.Hash;
        return e.Valid;
    }

    private static bool PaletteMatches(ushort[] vram, Name n, int clut)
    {
        if (n.Mode == ModeC16) return true;

        var clutX = (clut & 0x3F) * 16;
        var clutY = (clut >> 6) & 0x1FF;
        var start = clutY * 1024 + clutX;
        var full = n.Mode == ModeP4 ? 15 : 255;

        if (n.PalMin == 0 && n.PalMax == full)
        {
            var count = n.Mode == ModeP4 ? 16 : Math.Min(256, 1024 - clutX);
            return HashEntries(vram, start, count) == n.PalHash;
        }

        if (clutX + n.PalMax >= 1024) return false;
        var range = n.PalMax - n.PalMin + 1;
        if (HashEntries(vram, start + n.PalMin, range) == n.PalHash) return true;
        return n.PalMin > 0 && HashEntries(vram, start, range) == n.PalHash; // older packs
    }

    // lookup

    public static bool TryResolve(Gpu gpu, int tpage, int clut, int u0, int v0, int w, int h,
        out ResolvedTexture result)
    {
        result = default;
        var cells = _cells;
        if (cells == null || w <= 0 || h <= 0 || u0 < 0 || v0 < 0 || u0 + w > 256 || v0 + h > 256) return false;

        var depth = (tpage >> 7) & 3;
        var mode = depth switch { 0 => ModeP4, 1 => ModeP8, _ => ModeC16 };
        var pageX = (tpage & 0xF) * 64;
        var pageY = ((tpage >> 4) & 1) * 256;
        var draw = TextureTile.Describe(tpage, clut, u0, v0, w, h);

        if (VramTracker.IsGpuDirty(draw.VramX, draw.VramY, draw.VramW, draw.H)) return false;

        var generation = VramTracker.Generation(draw.VramX, draw.VramY, draw.VramW, draw.H);
        if (mode != ModeC16)
            generation = generation * 31 + VramTracker.Generation(draw.ClutX, draw.ClutY, draw.ClutCount, 1);

        var key = (long)(tpage & 0x1FF)
                  | ((long)(clut & 0x7FFF) << 9)
                  | ((long)(u0 & 0xFF) << 24)
                  | ((long)(v0 & 0xFF) << 32)
                  | ((long)(w & 0x1FF) << 40)
                  | ((long)(h & 0x1FF) << 49);

        Name? match;
        RectGroup? group;
        lock (_gate)
        {
            if (!_draws.TryGetValue(key, out var entry))
            {
                if (_draws.Count > 65536) _draws.Clear();
                _draws[key] = entry = new DrawEntry { Generation = generation - 1 };
            }

            var stale = entry.Generation != generation;
            if (!stale && entry.Group != null)
            {
                var (left, words) = VramSpan(entry.Group, pageX);
                stale = VramTracker.Generation(left, pageY + entry.Group.Y, Math.Max(1, words), entry.Group.H) !=
                        entry.GroupGeneration;
            }

            if (stale)
            {
                entry.Generation = generation;
                entry.Match = Find(gpu.Vram, cells[mode], mode, pageX, pageY, clut, u0, v0, w, h,
                    out entry.Group, out entry.GroupGeneration);
            }

            match = entry.Match;
            group = entry.Group;
        }

        if (match == null || group == null) return false;

        var tex = Load(match);
        if (tex == null) return false;

        result.Texture = tex;
        result.Rect = TextureTile.Describe(tpage, clut, group.X, group.Y, group.W, group.H);
        result.Hit = true;
        return true;
    }

    private static Name? Find(ushort[] vram, List<RectGroup>[] cells, int mode, int pageX, int pageY, int clut,
        int u0, int v0, int w, int h, out RectGroup? group, out int groupGeneration)
    {
        group = null;
        groupGeneration = 0;
        var list = cells[(v0 / CellSize) * Cells + u0 / CellSize];

        foreach (var g in list)
        {
            if (g.X > u0 || g.Y > v0 || g.X + g.W < u0 + w || g.Y + g.H < v0 + h) continue;
            if (!RectHash(vram, g, pageX, pageY, out var hash, out var gen)) continue;
            if (!g.ByHash.TryGetValue(hash, out var names)) continue;

            foreach (var n in names)
            {
                if (!PaletteMatches(vram, n, clut)) continue;
                group = g;
                groupGeneration = gen;
                if (!n.Matched)
                {
                    n.Matched = true;
                    var total = ++_matchedNames;
                    if (total <= 5 || total % 250 == 0)
                        Console.WriteLine($"[hd-textures] {total} textures matched (latest: {Path.GetFileName(n.Path)})");
                }

                return n;
            }
        }

        return null;
    }

    // loading

    private static ReplacementTexture? Load(Name n)
    {
        switch (Volatile.Read(ref n.State))
        {
            case 2: return n.Texture;
            case 1:
            case 3: return null;
        }

        if (Interlocked.CompareExchange(ref n.State, 1, 0) != 0) return null;
        var generation = Generation;

        Task.Run(() =>
        {
            try
            {
                var data = File.ReadAllBytes(n.Path);
                var img = StbImageSharp.ImageResult.FromMemory(data, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                if (img.Width <= 0 || img.Height <= 0) throw new InvalidDataException("empty image");
                FixAlpha(img.Data, n.Semi);

                var tex = new ReplacementTexture
                {
                    Width = img.Width,
                    Height = img.Height,
                    Rgba = img.Data,
                    Mode = TextureMode.Rgba,
                    Filter = TextureFilter.Linear
                };

                bool evict;
                lock (_gate)
                {
                    if (generation != Generation)
                    {
                        n.State = 0; // dropped while loading: try again on the next use
                        return;
                    }

                    n.Texture = tex;
                    _loaded.Add(n);
                    _loadedBytes += tex.Rgba.Length;
                    evict = _loadedBytes > MemoryBudget;
                    Volatile.Write(ref n.State, 2);
                }

                if (evict) Evict("memory budget reached");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref n.State, 3);
                Console.Error.WriteLine($"[hd-textures] cannot load '{Path.GetFileName(n.Path)}': {ex.Message}");
            }
        });

        return null;
    }

    // png alpha -> renderer (<0.5 clear, <0.95 semi, else opaque)
    private static void FixAlpha(byte[] rgba, bool semi)
    {
        for (var i = 3; i < rgba.Length; i += 4)
        {
            var a = rgba[i];
            rgba[i] = semi
                ? a < 64 ? (byte)0 : a < 192 ? (byte)128 : (byte)255
                : a < 128 ? (byte)0 : (byte)255;
        }
    }

    private static void Evict(string reason)
    {
        int count;
        long bytes;
        lock (_gate)
        {
            count = _loaded.Count;
            bytes = _loadedBytes;
            foreach (var n in _loaded)
            {
                n.Texture = null;
                Volatile.Write(ref n.State, 0);
            }

            _loaded.Clear();
            _loadedBytes = 0;
            Interlocked.Increment(ref _generation);
        }

        if (count > 0)
            Console.WriteLine($"[hd-textures] released {count} textures ({bytes / (1024 * 1024)} MB): {reason}");
    }
}

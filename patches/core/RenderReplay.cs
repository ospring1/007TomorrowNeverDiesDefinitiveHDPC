using System.Numerics;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;
using RecompOne.Runtime.Sdk;
using InterpCore = RecompOne.Runtime.Interp.Interp;

namespace TomorrowNeverDies;

// Decoupled rendering (TND_RENDER_REPLAY=1). The mission's frame function (level05: 0x8002DA2C) runs the game
// logic, waits for the vertical blank, then draws everything in one call (level05: 0x8002E5C0) into the
// ordering table that the vertical-blank callback sends to the GPU next frame. The game logic stays at its 20
// frames a second; for every displayed frame in between, that drawing call runs again on a copy of the
// game's memory with the camera interpolated between the previous logic frame and this one, so the game itself
// draws every in-between view (nothing reprojected or guessed). Its list is sent to the GPU right away into a
// frame recorded apart (InterpBackend.BeginSide/EndSide), with the draw environment the game uses for that
// buffer; then the memory, CPU, GTE and the GPU's 3D points are put back exactly as the game's own drawing left
// them. The in-between frames are shown between the game's previous frame and this one (Interp.Replay).
//
// TND_CAM_TEST=dx / TND_CAM_LOG=1 (diagnostics): moves the camera view before the drawing / logs the camera.
public static class RenderReplay
{
    private const uint RenderLevel05 = 0x8002E5C0u;
    private const uint CallbackRa = 0x80025B74u; // the vertical-blank callback's DrawOTag (the mission's own list)
    private const uint ViewLevel05 = 0x80115C4Cu;

    private static readonly bool Enabled = Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") == "1";
    private static readonly int CamTest = int.TryParse(Environment.GetEnvironmentVariable("TND_CAM_TEST"), out var d) ? d : 0;
    private static readonly bool CamLog = Environment.GetEnvironmentVariable("TND_CAM_LOG") is { Length: > 0 };
    private static readonly uint CamLogFrom = Environment.GetEnvironmentVariable("TND_CAM_LOG") is { Length: > 2 } r ? Convert.ToUInt32(r.Split('-')[0], 16) : 0x800EA640u;
    private static readonly uint CamLogTo = Environment.GetEnvironmentVariable("TND_CAM_LOG") is { Length: > 2 } r2 ? Convert.ToUInt32(r2.Split('-')[1], 16) : 0x800EA700u;
    private static readonly bool Log = Environment.GetEnvironmentVariable("TND_REPLAY_LOG") == "1";
    private static readonly string? CutDump = Environment.GetEnvironmentVariable("TND_CUT_DUMP"); // diagnostics: RAM per frame around the cut
    private static readonly bool CutHoldsScreen =Environment.GetEnvironmentVariable("TND_CUT_SHOW") != "1";
    private static readonly int CutHoldMs = int.TryParse(Environment.GetEnvironmentVariable("TND_CUT_HOLD_MS"), out var chm) ? chm : 200;
    private static long _cutHoldUntil;
    private static readonly bool CutTrace =Environment.GetEnvironmentVariable("TND_CUT_TRACE") == "1"; // diagnostics: the camera around the opening's cuts
    private static int _irisLogs, _fanLogs;
    private static readonly int IrisFans = int.TryParse(Environment.GetEnvironmentVariable("TND_IRIS_FANS"), out var irf) ? irf : 12; // (the iris draws 19..48 per frame, play up to ~7)
    private static int _logs, _diffLogs, _snapFrames, _errors, _readFrames;
    private static readonly List<(uint Site, uint Caller, int X, int Z)> TrProbe = [];
    private static int _probeX;

    // ---- the camera's translation in a view ----
    // The game works the world out relative to the player in its logic (ground cells, objects), so in a view
    // nothing it draws moves with the player unless the translation is moved: every translation the drawing sets
    // gets the player's remaining move until the game frame's end, turned into the camera (R (p_N - p_t)).
    // The sky (held by the camera) and the player's own model (around the camera's point on the player) keep theirs.
    // (off: the user saw the scenery tremble and break with it; TND_REPLAY_TRSHIFT=1 to test)
    private static readonly bool TrShift = Environment.GetEnvironmentVariable("TND_REPLAY_TRSHIFT") == "1";
    private static readonly int TrSign = Environment.GetEnvironmentVariable("TND_REPLAY_TRSIGN") == "-1" ? -1 : 1;
    private static readonly HashSet<uint> SkySites = [0x800758E8u, 0x800759C4u];
    private const uint GroundSite = 0x800756D8u;
    private static int _offX, _offY, _offZ;
    private static int _rawX, _rawY;
    private static int _focusX, _focusY, _focusZ;
    private static bool _inShift;
    private static int _shifted, _kept;

    private static void PrepareShift(IMemory m, int pnx, int pny, int pnz)
    {
        // the player's remaining move (world), turned by the camera's rotation of this view
        double dx = pnx - (int)m.ReadU32(0x80117854u), dy = pny - (int)m.ReadU32(0x80117858u), dz = pnz - (int)m.ReadU32(0x8011785Cu);
        Span<short> r = stackalloc short[9];
        for (var i = 0; i < 9; i++) r[i] = (short)m.ReadU16(0x800EB3ECu + (uint)i * 2u);
        _offX = (int)Math.Round(TrSign * (r[0] * dx + r[1] * dy + r[2] * dz) / 4096.0);
        _offY = (int)Math.Round(TrSign * (r[3] * dx + r[4] * dy + r[5] * dz) / 4096.0);
        _offZ = (int)Math.Round(TrSign * (r[6] * dx + r[7] * dy + r[8] * dz) / 4096.0);
        // the camera's point on the player (the player's model sits around it)
        _focusX = (int)m.ReadU32(0x800EB400u);
        _focusY = (int)m.ReadU32(0x800EB404u);
        _focusZ = (int)m.ReadU32(0x800EB408u);
    }

    private static uint ShiftTr(int reg, uint val)
    {
        if (_inShift) return val;
        if (reg == 5) { _rawX = (int)val; return val; }
        if (reg == 6) { _rawY = (int)val; return val; }
        var site = RecompOne.Runtime.Gte.TrSite;
        var z = (int)val;
        if (SkySites.Contains(site)) return val;
        var nearPlayer = Math.Abs(_rawX - _focusX) < 350 && Math.Abs(z - _focusZ) < 350 && Math.Abs(_rawY - _focusY) < 700;
        if (nearPlayer && site != GroundSite) { _kept++; return val; }
        _shifted++;
        _inShift = true;
        RecompOne.Runtime.Gte.WriteControl(5, (uint)(_rawX + _offX));
        RecompOne.Runtime.Gte.WriteControl(6, (uint)(_rawY + _offY));
        _inShift = false;
        return (uint)(z + _offZ);
    }

    private static uint ProbeTr(int reg, uint val)
    {
        if (reg == 5) _probeX = (int)val;
        if (reg == 7) TrProbe.Add((RecompOne.Runtime.Gte.TrSite, RecompOne.Runtime.Gte.TrCaller, _probeX, (int)val));
        return val;
    }
    private static readonly (uint, int)[] Pokes = (Environment.GetEnvironmentVariable("TND_REPLAY_POKE") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split(':')).Select(p => (Convert.ToUInt32(p[0], 16), int.Parse(p[1]))).ToArray();
    private static readonly string? ReadsFile = Environment.GetEnvironmentVariable("TND_REPLAY_READS");
    private static readonly uint ReadsFn = Environment.GetEnvironmentVariable("TND_REPLAY_READS_FN") is { Length: > 0 } rf ? Convert.ToUInt32(rf, 16) : 0x80075680u;

    // diagnostics: the addresses the terrain and sky drawing reads, in one frame 15 s into the mission
    private static void TerrainReads(CpuContext c, IMemory m, Action<CpuContext, IMemory> fn)
    {
        var go = !_replaying && Dispatcher.LastOverlayName == "level05" && ++_readFrames == 300;
        if (!go) { fn(c, m); return; }
        var set = new HashSet<uint>();
        RecompOne.Runtime.Memory.RamLogger.ReadTap = a => set.Add(a & ~3u);
        RecompOne.Runtime.Memory.RamLogger.TrackReads = true;
        try { fn(c, m); }
        finally
        {
            RecompOne.Runtime.Memory.RamLogger.TrackReads = false;
            RecompOne.Runtime.Memory.RamLogger.ReadTap = null;
        }
        File.WriteAllLines(ReadsFile!, set.OrderBy(a => a).Select(a => (0x80000000u | a).ToString("X8")));
        Console.WriteLine($"[reads] {set.Count} words read by the terrain drawing");
    }
    // The objects' table keeps each object's position minus the player's (16-bit, x and z), refreshed every other
    // game frame. Each entry's axis and sign are learnt from how it changes with the player's step; the player's
    // position at its last refresh is kept, so in every view the entry is put at the object's position relative to
    // the player at that moment (objects slid by 2 steps every other frame otherwise).
    private sealed class ObjEntry { public int Axis, Sign, PRef, Votes; }
    private static readonly Dictionary<int, ObjEntry> Objects = new();
    private static readonly int[] PlayerAxes = [0x117854, 0x11785C];

    private static void LearnObjects(byte[] a, byte[] b)
    {
        var pa = new int[2];
        var pb = new int[2];
        for (var i = 0; i < 2; i++)
        {
            pa[i] = BitConverter.ToInt32(a, PlayerAxes[i]);
            pb[i] = BitConverter.ToInt32(b, PlayerAxes[i]);
        }
        foreach (var (from, to) in FollowRanges)
        for (var o = from; o < to && o + 2 <= b.Length; o += 2)
        {
            int va = BitConverter.ToInt16(a, o), vb = BitConverter.ToInt16(b, o);
            if (va == vb) continue;
            Objects.TryGetValue(o, out var e);
            var d = vb - va;
            if (e != null && e.Votes >= 2)
            {
                e.PRef = pb[e.Axis]; // refreshed with this frame's player
                continue;
            }
            // learn: the change is minus (sign +1) or plus one or two of the player's steps along an axis
            var found = false;
            for (var ax = 0; ax < 2 && !found; ax++)
            {
                var step = pb[ax] - pa[ax];
                if (Math.Abs(step) < 8) continue;
                for (var k = 1; k <= 2 && !found; k++)
                {
                    var tol = Math.Max(2, Math.Abs(step) * k / 12);
                    var sign = Math.Abs(d + k * step) <= tol ? 1 : Math.Abs(d - k * step) <= tol ? -1 : 0;
                    if (sign == 0) continue;
                    if (e == null) Objects[o] = e = new ObjEntry { Axis = ax, Sign = sign };
                    if (e.Axis == ax && e.Sign == sign) e.Votes++;
                    else { e.Axis = ax; e.Sign = sign; e.Votes = 1; }
                    e.PRef = pb[ax];
                    found = true;
                }
            }
        }
        _followCount = Objects.Count(kv => kv.Value.Votes >= 2);
    }

    private static void PlaceObjects(IMemory m)
    {
        Span<int> p = stackalloc int[2];
        for (var i = 0; i < 2; i++) p[i] = (int)m.ReadU32(0x80000000u + (uint)PlayerAxes[i]);
        foreach (var (o, e) in Objects)
        {
            if (e.Votes < 2) continue;
            var addr = 0x80000000u + (uint)o;
            var v = (short)m.ReadU16(addr);
            m.WriteU16(addr, (ushort)(v + e.Sign * (e.PRef - p[e.Axis])));
        }
    }

    // (off: learning the objects' table over time also took texture coordinates: textures turned to stripes and
    // then to black the longer one walked)
    private static readonly bool Follow = Environment.GetEnvironmentVariable("TND_REPLAY_FOLLOW") == "1";
    private static readonly (int, int)[] FollowRanges = [(0x11E000, 0x123000), (0x116600, 0x116800)];
    private static int _followCount;

    // The game keeps the world relative to the player: when the player moves by (dx, dy, dz), the objects' and the
    // ground's positions relative to it change by minus that, and copies of the player's position by that. Every
    // word or 16-bit half whose change is exactly one of those steps follows the player smoothly through the
    // in-between views (counters and pointers never change by exactly the player's step).
    private static void FindFollowers(byte[] a, byte[] b, List<(int, int, int, bool)> into)
    {
        const int Player = 0x117854;
        var steps = new int[3];
        var n = 0;
        for (var i = 0; i < 3; i++)
        {
            var d = BitConverter.ToInt32(b, Player + i * 4) - BitConverter.ToInt32(a, Player + i * 4);
            if (Math.Abs(d) >= 8 && Math.Abs(d) < 4096) steps[n++] = d;
        }
        if (n == 0) return;
        bool Matches(long d)
        {
            for (var i = 0; i < n; i++)
            {
                // one or two of the player's steps (the objects' table is refreshed every other frame)
                var tol = Math.Max(1, Math.Abs(steps[i]) / 16);
                if (Math.Abs(Math.Abs(d) - Math.Abs(steps[i])) <= tol || Math.Abs(Math.Abs(d) - 2L * Math.Abs(steps[i])) <= 2 * tol) return true;
            }
            return false;
        }
        // (level05) the objects' positions relative to the player
        foreach (var (from, to) in FollowRanges)
        for (var o = from; o < to && o + 4 <= a.Length; o += 4)
        {
            int va = BitConverter.ToInt32(a, o), vb = BitConverter.ToInt32(b, o);
            if (va == vb) continue;
            if (Matches((long)vb - va))
            {
                into.Add((o, va, vb, false));
                continue;
            }
            for (var h = 0; h < 4; h += 2)
            {
                int ha = BitConverter.ToInt16(a, o + h), hb = BitConverter.ToInt16(b, o + h);
                if (ha != hb && Matches(hb - ha)) into.Add((o + h, ha, hb, true));
            }
        }
        _followCount = into.Count;
    }

    // the objects' records (level05 0x8011E800..0x80120400, 0xA0 bytes each): their positions, whole 32-bit words,
    // moved a little since the previous frame (objects stepped at 20 fps while the camera moved at 240)
    // (off: no visible effect; the positions drawn are elsewhere)
    private static readonly bool Records = Environment.GetEnvironmentVariable("TND_REPLAY_RECORDS") == "1";

    private static void FindRecordMoves(byte[] a, byte[] b, List<(int, int, int, bool)> into)
    {
        for (var o = 0x11E800; o < 0x120400; o += 4)
        {
            int va = BitConverter.ToInt32(a, o), vb = BitConverter.ToInt32(b, o);
            if (va == vb) continue;
            var d = (long)vb - va;
            if (Math.Abs(d) <= 600 && Math.Abs(va) < 0x100000 && Math.Abs(vb) < 0x100000) into.Add((o, va, vb, false));
        }
    }

    private static readonly bool Generic = Environment.GetEnvironmentVariable("TND_REPLAY_GENERIC") is { Length: > 0 };
    private static readonly int LerpFrom = Environment.GetEnvironmentVariable("TND_REPLAY_GENERIC") is { Length: > 2 } g ? Convert.ToInt32(g.Split('-')[0], 16) & 0x1FFFFF : 0x11E000;
    private static readonly int LerpTo = Environment.GetEnvironmentVariable("TND_REPLAY_GENERIC") is { Length: > 2 } g2 ? Convert.ToInt32(g2.Split('-')[1], 16) & 0x1FFFFF : 0x123000;

    // game data between 0x800C0000 and 0x80140000 that changed by a little: whole words (positions) and
    // halves (angles, 16-bit coordinates)
    private static void FindLerps(byte[] a, byte[] b, List<(int, int, int, bool)> into)
    {
        // the object records (level05 0x8011E000..0x80123000): positions kept relative to the player, 16-bit
        for (var o = LerpFrom; o < LerpTo; o += 4)
        {
            int va = BitConverter.ToInt32(a, o), vb = BitConverter.ToInt32(b, o);
            if (va == vb) continue;
            var d = (long)vb - va;
            // (halves are left alone: the low half of a pointer moving a little looks just like an angle)
            if (Math.Abs(d) <= 2048 && va >= 0 && va < 0x10000 && vb >= 0 && vb < 0x10000) into.Add((o, va, vb, false));
        }
    }
    private static readonly string? SnapDump = Environment.GetEnvironmentVariable("TND_REPLAY_SNAPDUMP");
    private static readonly bool Diff = Environment.GetEnvironmentVariable("TND_REPLAY_DIFF") == "1";

    private const uint WaitLevel05 = 0x80025DB0u; // the drawing's wait for the callback (the idle time used)
    private const uint CloudsLevel05 = 0x80080CB8u; // the cloud layer's grid projection (inside the drawing)

    // The cloud layer is a grid laid out from the camera: projected again for every view it rearranges its
    // texture each view (the sky trembled at every turn). In a view it is projected with the game frame's own
    // camera (the same clouds all the frame long) and its points then slide on screen with the view's turn.
    private static Snapshot? _cloudSnap;
    private static float _cloudT;
    private static CameraState? _cloudBefore;
    private static readonly HashSet<uint> CloudPoints = [];

    private static void Clouds(CpuContext c, IMemory m, Action<CpuContext, IMemory> project)
    {
        if (!_replaying || _cloudSnap is not { } snap)
        {
            project(c, m);
            return;
        }
        CameraState.Write(m, snap.From, snap.To, 1f);
        RecompOne.Runtime.Hle.NativeGeometry.StoreHook = a => CloudPoints.Add(a);
        try { project(c, m); }
        finally
        {
            RecompOne.Runtime.Hle.NativeGeometry.StoreHook = null;
            CameraState.Write(m, _cloudBefore, snap.From, snap.To, CamAfter, _cloudT);
        }
    }

    private static void SlideClouds(IMemory m, Snapshot snap, float t)
    {
        if (CloudPoints.Count == 0) return;
        // a point at infinity moves on screen by H * angle: the view is (1 - t) of the frame's turn behind
        var h = (float)(short)RecompOne.Runtime.Gte.ReadControl(26);
        if (h <= 0) h = 256f;
        var behind = (float)CameraState.YawBehind(_cloudBefore, snap.From, snap.To, CamAfter, t) * (MathF.PI * 2f / 4096f);
        var pitch = CameraState.AngleDelta(snap.From.Pitch, snap.To.Pitch) * (MathF.PI * 2f / 4096f);
        var dx = -behind * h * CloudSignX;
        var dy = (1f - t) * h * pitch * 0.625f * CloudSignY;
        foreach (var a in CloudPoints) RecompOne.Runtime.Hle.NativeGeometry.ShiftStored(a, dx, dy, m);
        CloudPoints.Clear();
    }

    private static readonly float CloudSignX = Environment.GetEnvironmentVariable("TND_CLOUD_SX") == "-1" ? -1f : 1f;
    private static readonly float CloudSignY = Environment.GetEnvironmentVariable("TND_CLOUD_SY") == "-1" ? -1f : 1f;

    // TND_IRQ_LOG=1 (diagnostics, any mode): interrupts handled/merged and voices keyed, every 40 game frames
    private static int _irqLogFrames;

    public static void Register()
    {
        if (Environment.GetEnvironmentVariable("TND_IRQ_LOG") == "1")
            RecompOne.Runtime.Runtime.FrameStart += () =>
            {
                if (++_irqLogFrames % 40 != 0) return;
                var mg = RecompOne.Runtime.Interrupts.Merged;
                var sv = RecompOne.Runtime.Interrupts.Serviced;
                Console.WriteLine("[irqlog] " + string.Join(" | ", Enumerable.Range(0, 16).Where(i => mg[i] + sv[i] > 0).Select(i => $"irq{i}: serviced {sv[i]} merged {mg[i]}")) +
                                  $" | keyon {RecompOne.Runtime.Spu.KonBits} (views {RecompOne.Runtime.Spu.KonInView})");
                Array.Clear(mg);
                Array.Clear(sv);
                RecompOne.Runtime.Spu.KonBits = RecompOne.Runtime.Spu.KonInView = 0;
            };
        if (!Enabled && CamTest == 0 && !CamLog) return;
        Dispatcher.Arounds[RenderLevel05] = Draw;
        if (ReadsFile != null) Dispatcher.Arounds[ReadsFn] = TerrainReads;
        if (!Enabled) return;
        Dispatcher.Arounds[WaitLevel05] = Wait;
        // after a save state is loaded the camera history belongs to another moment
        SaveState.Loaded += () =>
        {
            _pendingSnap = null;
            _hasPrev = _hasPrev2 = false;
        };
        // (off: 0x80080CB8 also lays out the near ground; held there, the ground stepped at 20 fps when strafing)
        if (Environment.GetEnvironmentVariable("TND_REPLAY_CLOUDS") == "1") Dispatcher.Arounds[CloudsLevel05] = Clouds;
        LibGpu.Observe = Observe;
        InterpCore.Replay = true;
        RecompOne.Runtime.Spu.ViewProbe = () => _replaying;
    }

    // ---- what the game's own vertical-blank callback does: the draw environment used for each list ----
    private const int EnvSize = 0x5C;
    private static uint _envAddr;
    private static readonly byte[] _pendingEnv = new byte[EnvSize];
    private static readonly Dictionary<uint, byte[]> EnvFor = new();
    private static uint _lastOt, _prevOt;
    private static bool _replaying;
    public static bool InView => _replaying; // drawing an in-between view
    public static float ViewT { get; private set; } = 1f; // where the view lies between the two game frames (0..1)
    public static double Span => InterpCore.Backend?.LastSpan ?? 3.0; // vertical blanks per game frame

    private static void Observe(string call, CpuContext c, IMemory m)
    {
        if (_replaying || Dispatcher.LastOverlayName != "level05") return;
        if (call == "PutDrawEnv")
        {
            _envAddr = c.A0;
            for (var i = 0; i < EnvSize; i++) _pendingEnv[i] = m.ReadU8(c.A0 + (uint)i);
        }
        else if (call == "DrawOTag" && c.RA == CallbackRa && _envAddr != 0)
        {
            if (!EnvFor.TryGetValue(c.A0, out var env)) EnvFor[c.A0] = env = new byte[EnvSize];
            _pendingEnv.CopyTo(env, 0);
            if (c.A0 != _lastOt)
            {
                _prevOt = _lastOt;
                _lastOt = c.A0;
            }
        }
    }

    // ---- a frame's state right before its drawing (its in-between views start from it); two of them: the
    // pending frame's views are drawn during the next frame's drawing ----
    private sealed class Snapshot
    {
        public byte[] Ram = [], Scratch = [];
        public readonly CpuContext Ctx = new();
        public readonly uint[] GteData = new uint[32], GteCtl = new uint[32];
        public readonly RecompOne.Runtime.Hle.NativeGeometry.State Points = new();
        public readonly CameraState From = new(), To = new(), Before = new();
        public bool HasBefore;
        public int Steps;
        public bool HasRam;
        // the values that changed a little since the previous frame (positions, angles): interpolated too
        public readonly List<(int Off, int From, int To, bool Half)> Lerps = [];
        public uint Ot;
    }

    private static readonly Snapshot[] Snaps = [new(), new()];
    private static int _slot;
    private static Snapshot? _pendingSnap;

    // the state at the moment the views are drawn (put back afterwards)
    private static byte[] _ramNow = [], _spNow = [];
    private static readonly CpuContext CtxNow = new(), CtxCall = new();
    private static readonly uint[] GteDataNow = new uint[32], GteCtlNow = new uint[32];
    private static readonly RecompOne.Runtime.Hle.NativeGeometry.State PointsNow = new();

    // ---- the camera, as the drawing reads it ----
    private static readonly CameraState CamPrev = new(), CamNow = new(), CamPrev2 = new(), CamAfter = new();
    private static bool _hasPrev2;
    private static bool _hasPrev;
    private static Action<CpuContext, IMemory>? _render;
    private static long _lastWait;
    private static int _waitLogs;

    private static void Draw(CpuContext c, IMemory m, Action<CpuContext, IMemory> render)
    {
        if (Dispatcher.LastOverlayName != "level05" || m is not PSMemory mem)
        {
            render(c, m);
            return;
        }
        if (!Enabled)
        {
            Diagnostics(c, m, render);
            return;
        }
        if (_replaying)
        {
            render(c, m);
            return;
        }

        var backend = InterpCore.Backend;
        // views per game frame: the display rate times the game's frame interval (3 vertical blanks = 20 fps)
        var span = backend?.LastSpan ?? 3.0;
        var steps = InterpCore.Enabled ? Math.Clamp((int)Math.Round(InterpCore.EffectiveTarget * span / 60.0), 1, 16) : 1;
        CamNow.Read(m);
        // the list this drawing fills: the callback sends the previous list during this drawing's wait, so the
        // last one it sent is the one before that, in this drawing's buffer
        var ot = _lastOt;
        // (not while the opening's iris mask is on screen: shown as the game draws it, no slits)
        // the iris mask: many mask triangles in the last frame (a few look alike in play)
        var fans = RecompOne.Runtime.Gpu.FanCount;
        RecompOne.Runtime.Gpu.FanCount = 0;
        // (the opening iris: the first seconds of a mission)
        if (fans >= IrisFans && Environment.TickCount64 - Dispatcher.LastOverlayTicks < 8000) RecompOne.Runtime.Gpu.IrisSeen = Environment.TickCount64;
        if (Log && _fanLogs++ % 20 == 0) Console.WriteLine($"[fans] {fans} at {(Environment.TickCount64 - Dispatcher.LastOverlayTicks) / 1000.0:F1}s");
        var iris = Environment.TickCount64 - RecompOne.Runtime.Gpu.IrisSeen < 300;
        if (Log && iris && _irisLogs++ % 40 == 0) Console.WriteLine($"[replay] iris on screen: game frames only (overlay {Dispatcher.LastOverlayName}, {(Environment.TickCount64 - Dispatcher.LastOverlayTicks) / 1000.0:F1}s)");
        // a camera cut: no views for its frame (the new shot's scene is not drawn yet: the opening showed the
        // mission's start for a moment); the screen keeps the previous shot's last view
        var cutFrame = _hasPrev && CutHoldsScreen && CameraState.IsCut(CamPrev, CamNow);
        if (cutFrame) _cutHoldUntil = Environment.TickCount64 + CutHoldMs;
        var canReplay = steps > 1 && _hasPrev && backend != null && ot != 0 && EnvFor.ContainsKey(ot) && _envAddr != 0 && !iris &&
                         !cutFrame && Environment.TickCount64 >= _cutHoldUntil && !LiveProbe.Flag("noviews");
        if (CutDump != null && (Environment.TickCount64 - Dispatcher.LastOverlayTicks) is > 6300 and < 7300)
        {
            Directory.CreateDirectory(CutDump);
            var ram = new byte[0x200000];
            for (var i = 0; i < ram.Length; i += 4) BitConverter.TryWriteBytes(ram.AsSpan(i), m.ReadU32(0x80000000u + (uint)i));
            File.WriteAllBytes(Path.Combine(CutDump, $"ram_{RecompOne.Runtime.Interrupts.VBlankCount:D6}_{CamNow.Yaw}.bin"), ram);
        }
        if (CutTrace && (Environment.TickCount64 - Dispatcher.LastOverlayTicks) is > 3000 and < 13000)
            Console.WriteLine($"[drawtrace] {(Environment.TickCount64 - Dispatcher.LastOverlayTicks) / 1000.0:F2}s canReplay={canReplay} steps={steps} hasPrev={_hasPrev} ot=0x{ot:X8} env={EnvFor.ContainsKey(ot)} iris={iris} cut={cutFrame} " +
                              $"jumpPrev={(_hasPrev ? CameraState.Jump(CamPrev, CamNow) : -1)} turnPrev={(_hasPrev ? CameraState.Turn(CamPrev, CamNow) : -1):F0} yaw={CamNow.Yaw} vblank={RecompOne.Runtime.Interrupts.VBlankCount} f5A9D={m.ReadU8(0x800C5A9Du)} fAE92={m.ReadU8(0x800EAE92u)} zoomBase={(short)m.ReadU16(0x800EA7B8u)} zoom={(int)m.ReadU32(0x80115CF4u)} zoomOn={m.ReadU8(0x800C5B14u)} H={(short)RecompOne.Runtime.Gte.ReadControl(26)}");
        var snap = Snaps[_slot];
        if (canReplay)
        {
            if (snap.Ram.Length != mem.RamSize)
            {
                snap.Ram = new byte[mem.RamSize];
                snap.Scratch = new byte[mem.ScratchpadSize];
            }
            if (_ramNow.Length != mem.RamSize)
            {
                _ramNow = new byte[mem.RamSize];
                _spNow = new byte[mem.ScratchpadSize];
            }
            mem.SaveRam(snap.Ram);
            snap.Lerps.Clear();
            var prevSnap = Snaps[_slot ^ 1];
            if (prevSnap.HasRam && prevSnap.Ram.Length == snap.Ram.Length)
            {
                if (Records) FindRecordMoves(prevSnap.Ram, snap.Ram, snap.Lerps);
                if (Generic) FindLerps(prevSnap.Ram, snap.Ram, snap.Lerps);
                else if (Follow) LearnObjects(prevSnap.Ram, snap.Ram);
            }
            snap.HasRam = true;
            mem.SaveScratchpad(snap.Scratch);
            snap.Ctx.CopyFrom(c);
            RecompOne.Runtime.Gte.SaveRegisters(snap.GteData, snap.GteCtl);
        }

        if (Diff && canReplay && _diffLogs++ % 40 == 20 && Snaps[_slot ^ 1].Ram.Length == snap.Ram.Length)
        {
            // which values changed between the previous frame's and this frame's state, by a little
            var a = Snaps[_slot ^ 1].Ram;
            var b = snap.Ram;
            var sb = new System.Text.StringBuilder("[replaydiff]");
            var n = 0;
            for (var o = 0x0E0000; o < 0x140000 && n < 160; o += 4)
            {
                int va = BitConverter.ToInt32(a, o), vb = BitConverter.ToInt32(b, o);
                if (va == vb) continue;
                var d = (long)vb - va;
                if (Math.Abs(d) > 4000 || Math.Abs(va) > 0x00800000) continue;
                sb.Append($" {0x80000000u | (uint)o:X8}:{va}>{vb}");
                n++;
            }
            Console.WriteLine(sb.ToString());
        }

        if (SnapDump != null && canReplay && ++_snapFrames is >= 300 and < 303)
            File.WriteAllBytes(Path.Combine(SnapDump, $"snap{_snapFrames - 300}.bin"), snap.Ram);

        // the game's own frame (the previous frame's views are drawn during its wait)
        _render = render;
        render(c, m);
        _pendingSnap = null; // not drawn during this frame's wait: too late now

        if (canReplay)
        {
            RecompOne.Runtime.Hle.NativeGeometry.Save(snap.Points);
            snap.From.CopyFrom(CamPrev);
            snap.HasBefore = _hasPrev2;
            if (_hasPrev2) snap.Before.CopyFrom(CamPrev2);
            snap.To.CopyFrom(CamNow);
            snap.Steps = steps;
            snap.Ot = ot;
            _pendingSnap = snap;
            _slot ^= 1;
        }
        if (_hasPrev)
        {
            CamPrev2.CopyFrom(CamPrev);
            _hasPrev2 = true;
        }
        CamPrev.CopyFrom(CamNow);
        _hasPrev = true;
    }

    // The next frame's drawing waits here for the vertical-blank callback: idle time, used to draw the pending
    // frame's in-between views (on a copy of the state it had right before its drawing), then the state is put
    // back and the wait goes on.
    private static void Wait(CpuContext c, IMemory m, Action<CpuContext, IMemory> wait)
    {
        var w0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_pendingSnap is { } snap && !_replaying && m is PSMemory mem && _render != null)
        {
            _pendingSnap = null;
            Burst(c, mem, snap);
        }
        var w1 = System.Diagnostics.Stopwatch.GetTimestamp();
        wait(c, m);
        if (Log && !_replaying)
        {
            var w2 = System.Diagnostics.Stopwatch.GetTimestamp();
            double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (_waitLogs++ % 20 == 0) Console.WriteLine($"[budget] frame={Ms(w0 - _lastWait):F1}ms burst={Ms(w1 - w0):F1} wait={Ms(w2 - w1):F1}");
            _lastWait = w0;
        }
    }

    // No interrupt (TND_REPLAY_IRQ_OLD=1: as before) runs on a view's copy of the memory. The timers (the
    // sound driver's clock) are handled right after the view they came in, on the game's real state (put back for
    // that and kept again), at most ~2.5 ms late; the vertical blanks are counted and delivered after the views
    // (the game's vblank callback sleeps until its flip time). Handled on the copy, the sound driver's writes to
    // the sound chip were kept and its state thrown away (sounds keyed twice, a looping sound never stopped).
    private static readonly bool IrqSafe = Environment.GetEnvironmentVariable("TND_REPLAY_IRQ_OLD") != "1";
    private static int _timerServices;

    private static void ServiceTimersBetweenViews(CpuContext c, PSMemory mem)
    {
        if (!RecompOne.Runtime.Interrupts.AnyPending) return;
        var view = new CpuContext();
        view.CopyFrom(c);
        mem.LoadRam(_ramNow);
        mem.LoadScratchpad(_spNow);
        c.CopyFrom(CtxNow);
        RecompOne.Runtime.Gte.LoadRegisters(GteDataNow, GteCtlNow);
        RecompOne.Runtime.Hle.NativeGeometry.Load(PointsNow);
        _replaying = false;
        RecompOne.Runtime.Gpu.VramLocked = false;
        RecompOne.Runtime.Interrupts.Deferred = false;
        try
        {
            RecompOne.Runtime.Interrupts.PollNow(c, mem);
        }
        finally
        {
            RecompOne.Runtime.Interrupts.Deferred = true;
            RecompOne.Runtime.Gpu.VramLocked = true;
            _replaying = true;
            mem.SaveRam(_ramNow);
            mem.SaveScratchpad(_spNow);
            CtxNow.CopyFrom(c);
            RecompOne.Runtime.Gte.SaveRegisters(GteDataNow, GteCtlNow);
            RecompOne.Runtime.Hle.NativeGeometry.Save(PointsNow);
            c.CopyFrom(view);
            _timerServices++;
        }
    }

    private static void Burst(CpuContext c, PSMemory mem, Snapshot snap)
    {
        var backend = InterpCore.Backend;
        if (backend == null || !EnvFor.TryGetValue(snap.Ot, out var env)) return;
        IMemory m = mem;
        int clipX = (short)(env[0] | env[1] << 8), clipY = (short)(env[2] | env[3] << 8);

        CamAfter.Read(mem); // the next game frame's camera (its logic already ran)
        // a cut right after this frame: its scene is already the new shot's while the camera values still hold
        // the old one (the opening's mission-start frames): no views, the screen keeps the last ones
        if (CutHoldsScreen && CameraState.IsCut(snap.To, CamAfter))
        {
            _cutHoldUntil = Environment.TickCount64 + CutHoldMs;
            return;
        }
        var before = snap.HasBefore ? snap.Before : null;
        mem.SaveRam(_ramNow);
        mem.SaveScratchpad(_spNow);
        CtxNow.CopyFrom(c);
        RecompOne.Runtime.Gte.SaveRegisters(GteDataNow, GteCtlNow);
        RecompOne.Runtime.Hle.NativeGeometry.Save(PointsNow);

        _replaying = true;
        RecompOne.Runtime.Interrupts.Deferred = IrqSafe;
        RecompOne.Runtime.Interrupts.DeferVBlank = IrqSafe;
        RecompOne.Runtime.Gpu.VramLocked = true;
        var fansBefore = RecompOne.Runtime.Gpu.FanCount; // the views' own mask-like triangles are not counted
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        long renderTicks = 0, emitTicks = 0;
        try
        {
            for (var k = 1; k <= snap.Steps; k++)
            {
                var t = k / (double)snap.Steps;
                mem.LoadRam(snap.Ram);
                mem.LoadScratchpad(snap.Scratch);
                c.CopyFrom(snap.Ctx);
                RecompOne.Runtime.Gte.LoadRegisters(snap.GteData, snap.GteCtl);
                RecompOne.Runtime.Hle.NativeGeometry.Load(snap.Points);
                foreach (var (off, from, to, half) in snap.Lerps)
                {
                    var v = from + (int)Math.Round((to - from) * t);
                    if (half) m.WriteU16(0x80000000u + (uint)off, (ushort)v);
                    else m.WriteU32(0x80000000u + (uint)off, (uint)v);
                }
                int pnx = (int)m.ReadU32(0x80117854u), pny = (int)m.ReadU32(0x80117858u), pnz = (int)m.ReadU32(0x8011785Cu);
                CameraState.Write(m, before, snap.From, snap.To, CamAfter, (float)t);
                if (CutTrace && k == 1 && (Environment.TickCount64 - Dispatcher.LastOverlayTicks) is > 3000 and < 13000)
                    Console.WriteLine($"[cuttrace] {(Environment.TickCount64 - Dispatcher.LastOverlayTicks) / 1000.0:F2}s from->to jump={CameraState.Jump(snap.From, snap.To)} turn={CameraState.Turn(snap.From, snap.To):F0} " +
                                      $"to->after jump={CameraState.Jump(snap.To, CamAfter)} turn={CameraState.Turn(snap.To, CamAfter):F0} yaw={snap.To.Yaw}");
                if (Log && k == 1)
                {
                    var jump = CameraState.Jump(snap.From, snap.To);
                    if (jump > 300 || CameraState.IsCut(snap.From, snap.To))
                        Console.WriteLine($"[cut] jump={jump} cut={CameraState.IsCut(snap.From, snap.To)} at {(Environment.TickCount64 - Dispatcher.LastOverlayTicks) / 1000.0:F2}s");
                }
                if (TrShift) PrepareShift(m, pnx, pny, pnz);
                if (Log && _logs % 40 == 0 && k == snap.Steps / 2 - 1) Console.WriteLine($"[trshift] k={k} player N=({pnx},{pny},{pnz}) t=({(int)m.ReadU32(0x80117854u)},{(int)m.ReadU32(0x80117858u)},{(int)m.ReadU32(0x8011785Cu)}) off=({_offX},{_offY},{_offZ}) focus=({_focusX},{_focusY},{_focusZ}) shifted={_shifted} kept={_kept}");
                _shifted = _kept = 0;
                var objTrWritten = (int)m.ReadU32(0x8001E154u);
                // TND_REPLAY_POKE=hexaddr:delta[,..] (diagnostics): adds delta to these 32-bit words in the views
                foreach (var (pa, pd) in Pokes) m.WriteU32(pa, (uint)((int)m.ReadU32(pa) + pd));
                _cloudSnap = snap;
                _cloudBefore = before;
                _cloudT = (float)t;
                ViewT = (float)t;
                if (Follow) PlaceObjects(m);
                CloudPoints.Clear();

                // the drawing first waits (0x80025DB0) until the vertical-blank callback has sent the previous
                // list (flag [0x800E2158]+0x138): on the copy there is nothing to wait for
                var game = m.ReadU32(0x800E2158u);
                if ((game & 0x1FFFFFFFu) < 0x00200000u) m.WriteU8(game + 0x138u, 0);
                var probeTr = Log && k == snap.Steps / 2 && _logs % 40 == 0;
                if (probeTr)
                {
                    TrProbe.Clear();
                    RecompOne.Runtime.Gte.TranslationHook = ProbeTr;
                }
                else if (TrShift) RecompOne.Runtime.Gte.TranslationHook = ShiftTr;
                var r0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    _render!(c, m);
                }
                catch (Exception e)
                {
                    // an in-between view must never take the game down: this frame keeps its own view only
                    if (_errors++ < 5) Console.WriteLine($"[replay] view {k}/{snap.Steps} failed: {e.GetType().Name}: {e.Message}");
                    break;
                }
                finally
                {
                    RecompOne.Runtime.Gte.TranslationHook = null;
                    if (probeTr)
                    {
                        RecompOne.Runtime.Gte.TranslationHook = null;
                        foreach (var g in TrProbe.GroupBy(e => (e.Site, e.Caller)).OrderByDescending(g => g.Count()).Take(14))
                            Console.WriteLine($"[trprobe] site=0x{g.Key.Site:X8} caller=0x{g.Key.Caller:X8} n={g.Count()} tz {g.Min(e => e.Z)}..{g.Max(e => e.Z)} tx {g.Min(e => e.X)}..{g.Max(e => e.X)}");
                    }
                }
                var r1 = System.Diagnostics.Stopwatch.GetTimestamp();
                renderTicks += r1 - r0;
                SlideClouds(m, snap, (float)t);
                if (Log && _logs % 40 == 0 && (k == 1 || k == snap.Steps / 2 || k == snap.Steps))
                    Console.WriteLine($"[replaytr] k={k} origin written x={objTrWritten} after=({(int)m.ReadU32(0x8001E154u)},{(int)m.ReadU32(0x8001E14Cu)}) TR=({(int)m.ReadU32(0x800EB440u)},{(int)m.ReadU32(0x800EB444u)},{(int)m.ReadU32(0x800EB448u)}) player=({(int)m.ReadU32(0x80117854u)},{(int)m.ReadU32(0x8011785Cu)}) cam=({(short)m.ReadU16(0x800EB3ECu)},{(short)m.ReadU16(0x800EB3F0u)})");

                if (!backend.BeginSide()) continue;
                for (var i = 0; i < EnvSize; i++) m.WriteU8(_envAddr + (uint)i, env[i]);
                CtxCall.CopyFrom(c);
                CtxCall.A0 = _envAddr;
                LibGpu.PutDrawEnv(CtxCall, m);
                CtxCall.A0 = snap.Ot;
                RecompOne.Runtime.Gpu.Parity = snap.Ot == 0x800E619Cu ? 0 : 1;
                LibGpu.DrawOTag(CtxCall, m);
                RecompOne.Runtime.Gpu.Parity = 2;
                backend.EndSide(t, clipX, clipY);
                emitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - r1;
                if (IrqSafe) ServiceTimersBetweenViews(c, mem);
            }
        }
        finally
        {
            _replaying = false;
            ViewT = 1f;
            RecompOne.Runtime.Gpu.VramLocked = false;
            RecompOne.Runtime.Gpu.FanCount = fansBefore;
            mem.LoadRam(_ramNow);
            mem.LoadScratchpad(_spNow);
            c.CopyFrom(CtxNow);
            RecompOne.Runtime.Gte.LoadRegisters(GteDataNow, GteCtlNow);
            RecompOne.Runtime.Hle.NativeGeometry.Load(PointsNow);
            if (IrqSafe)
            {
                // the timers due now, then the vertical blanks that came during the views, on the real state
                RecompOne.Runtime.Interrupts.Deferred = false;
                RecompOne.Runtime.Interrupts.PollNow(c, mem);
                RecompOne.Runtime.Interrupts.DeliverDeferredVBlanks(c, mem);
            }
        }
        if (Log && _logs++ % 40 == 0)
        {
            double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (RecompOne.Runtime.Gpu.ImpreciseStats is { } st)
            {
                // by drawing list: a palette left at whole pixels in one list and not in the other alternates every frame
                var keys = st.Keys.Select(k => k & 0xFFFFFF).Distinct()
                    .Select(k => (k, a: st.GetValueOrDefault(k), b: st.GetValueOrDefault(k | 1 << 24)))
                    .OrderByDescending(e => Math.Abs(e.a - e.b)).Take(12);
                Console.WriteLine("[imprecise] " + string.Join(" ", keys.Select(e => $"tp{(e.k >> 16) & 15}/{(e.k >> 20) & 15}:clut{e.k & 0xFFFF:X4}={e.a}/{e.b}")));
                st.Clear();
            }
            {
                var ht = RecompOne.Runtime.Gpu.HalfTotal; var hp = RecompOne.Runtime.Gpu.HalfPrecise;
                Console.WriteLine($"[halves] ot619C {hp[0] * 100.0 / Math.Max(1, ht[0]):F1}% of {ht[0]}  otA19C {hp[1] * 100.0 / Math.Max(1, ht[1]):F1}% of {ht[1]}  game {hp[2] * 100.0 / Math.Max(1, ht[2]):F1}% of {ht[2]}");
                ht[0] = ht[1] = ht[2] = hp[0] = hp[1] = hp[2] = 0;
                if (RecompOne.Runtime.Gpu.ParityPolys is { } pp && pp[0].Count > 0 && pp[1].Count > 0)
                {
                    var both = pp[0].Keys.Where(pp[1].ContainsKey).ToList();
                    var differ = both.Where(k => pp[0][k].Mask != pp[1][k].Mask).ToList();
                    Console.WriteLine($"[parity] polys {pp[0].Count}/{pp[1].Count} in both {both.Count} exactness differs {differ.Count}");
                    foreach (var k in differ.Take(25))
                    {
                        Console.WriteLine($"[parity]  619C {pp[0][k].Text}");
                        Console.WriteLine($"[parity]  A19C {pp[1][k].Text}");
                    }
                    pp[0].Clear(); pp[1].Clear();
                }
            }
            {
                var mg = RecompOne.Runtime.Interrupts.Merged;
                var sv = RecompOne.Runtime.Interrupts.Serviced;
                Console.WriteLine("[irqcount] " + string.Join(" | ", Enumerable.Range(0, 16).Where(i => mg[i] + sv[i] > 0).Select(i => $"irq{i}: serviced {sv[i]} merged {mg[i]}")) +
                                  $" | timer services between views {_timerServices}");
                Console.WriteLine($"[spukeys] keyon {RecompOne.Runtime.Spu.KonBits} (in views {RecompOne.Runtime.Spu.KonInView}) keyoff {RecompOne.Runtime.Spu.KoffBits} (in views {RecompOne.Runtime.Spu.KoffInView})");
                Array.Clear(mg);
                Array.Clear(sv);
                _timerServices = 0;
                RecompOne.Runtime.Spu.KonBits = RecompOne.Runtime.Spu.KonInView = RecompOne.Runtime.Spu.KoffBits = RecompOne.Runtime.Spu.KoffInView = 0;
            }
            Console.WriteLine($"[replay] burst={Ms(System.Diagnostics.Stopwatch.GetTimestamp() - started):F1}ms render={Ms(renderTicks):F1} emit={Ms(emitTicks):F1} steps={snap.Steps} " +
                              $"ot=0x{snap.Ot:X8} follow={_followCount} precise={RecompOne.Runtime.Gpu.VertexPrecise * 100.0 / Math.Max(1, RecompOne.Runtime.Gpu.VertexTotal):F0}% yaw {snap.From.Yaw}->{snap.To.Yaw} queued={InterpCore.SidesQueued} shown={InterpCore.SidesShown} real={InterpCore.RealShown}");
        }
    }
    // The camera the drawing reads: the camera coordinate system (GsCOORDINATE2 0x800EA678: matrix +4, position
    // +0x18, cached world matrix +0x24/+0x38), its base angles (0x800EA6C8/CA/CC), the final camera matrix the
    // terrain and objects are projected with (0x800EB3EC: matrix, translation +0x14) and the aim state the sky
    // follows (0x80115CB8 yaw, 0x80115CC4 pitch).
    private sealed class CameraState
    {
        // TND_REPLAY_CAM bits (tests): 1 = 0x800EA220 matrix/position, 2 = 0x800EA26C/26E angles, 4 = the values next to the camera, 8 = the aim state
        // bit 1 is on by default: 0x800EA220 is the camera the drawing picks the ground cells with; left at the
        // logic frame's angle, the in-between views of a turn lacked the cells at the trailing edge (a black
        // wedge in a bottom corner for a few frames). TND_REPLAY_CAM=0 turns it off.
        private static readonly int Bits = int.TryParse(Environment.GetEnvironmentVariable("TND_REPLAY_CAM"), out var cb) ? cb : 1;
        private static readonly uint[] Matrices = (Bits & 1) != 0 ? [0x800EA67Cu, 0x800EA69Cu, 0x800EB3ECu, 0x800EA220u] : [0x800EA67Cu, 0x800EA69Cu, 0x800EB3ECu];
        private static readonly uint[] Positions = (Bits & 1) != 0 ? [0x800EA690u, 0x800EA6B0u, 0x800EB400u, 0x800EA234u] : [0x800EA690u, 0x800EA6B0u, 0x800EB400u];
        // base angles, then the target the camera follows (0x800EA658/5A: the player's facing)
        private static readonly uint[] Angles16 = [0x800EA6C8u, 0x800EA6CAu, 0x800EA6CCu, 0x800EA658u, 0x800EA65Au, .. ((Bits & 2) != 0 ? new[] { 0x800EA26Cu, 0x800EA26Eu } : [])];
        // the aim state the sky follows, and the yaw copy (0x800C5B78, 0..4095) the cloud layer scrolls with
        private static readonly uint[] Angles32 = [0x80115CB8u, 0x80115CC4u, 0x800C5B78u];
        // the camera's other per-frame values next to it (positions, follow distances): plain numbers
        // + the player's position (0x80117854 x/y/z and its copy at 0x8011798C..0x8011799C): the camera follows it
        // + the ground's origin, which follows the player (0x8001E14C..0x8001E158, read by the terrain drawing)
        private static readonly uint[] Values32 = [0x80117854u, 0x80117858u, 0x8011785Cu, 0x8011798Cu, 0x80117990u, 0x80117994u, 0x80117998u, 0x8011799Cu,
            0x8001E14Cu, 0x8001E150u, 0x8001E154u, 0x8001E158u,
            // + the objects' origin (another copy of the player's position, 0x80126CD4..0x80126CE0)
            0x80126CD4u, 0x80126CD8u, 0x80126CDCu, 0x80126CE0u,
            .. ((Bits & 4) != 0 ? new[] { 0x800EA64Cu, 0x800EA650u, 0x800EA654u, 0x800EA660u, 0x800EA664u } : [])];

        // (0x800CF08C/0x800CF0A0: the camera the objects are drawn with)
        private readonly short[][] _m = [new short[9], new short[9], new short[9], new short[9], new short[9]];
        private readonly int[][] _p = [new int[3], new int[3], new int[3], new int[3], new int[3]];
        private readonly short[] _a16 = new short[7];
        private readonly int[] _v32 = new int[32];
        private readonly int[] _a32 = new int[3];
        public int Yaw => _a16[1];
        public int Pitch => _a16[0];

        public static int AngleDelta(int a, int b) => ((b - a) % 4096 + 4096 + 2048) % 4096 - 2048;

        public void Read(IMemory m)
        {
            for (var b = 0; b < Matrices.Length; b++)
            for (var i = 0; i < 9; i++) _m[b][i] = (short)m.ReadU16(Matrices[b] + (uint)i * 2u);
            for (var b = 0; b < Positions.Length; b++)
            for (var i = 0; i < 3; i++) _p[b][i] = (int)m.ReadU32(Positions[b] + (uint)i * 4u);
            for (var i = 0; i < Angles16.Length; i++) _a16[i] = (short)m.ReadU16(Angles16[i]);
            for (var i = 0; i < Values32.Length; i++) _v32[i] = (int)m.ReadU32(Values32[i]);
            for (var i = 0; i < Angles32.Length; i++) _a32[i] = (int)m.ReadU32(Angles32[i]);
        }

        public void CopyFrom(CameraState o)
        {
            for (var b = 0; b < _m.Length; b++)
            {
                o._m[b].CopyTo(_m[b], 0);
                o._p[b].CopyTo(_p[b], 0);
            }
            o._a16.CopyTo(_a16, 0);
            o._v32.CopyTo(_v32, 0);
            o._a32.CopyTo(_a32, 0);
        }

        // Through the frames before and after too (Catmull-Rom): the speed carries on smoothly from one game frame
        // to the next. In a straight line between two frames it changed at every frame (a tap on the turn
        // accelerates and slows down over a few frames): fine at 20 fps, a tremble at 240.
        // A camera cut (the opening's shots, a respawn): the camera jumps far between two game frames. Interpolated
        // through it, the views flew across the map in 1/20 s (the opening's "too fast" transitions); the original
        // just cuts. So no view goes across a cut: they show the new shot, and the curve takes no frame from the
        // other side of a cut. TND_CUT_DIST overrides the jump (world units) that counts as a cut.
        private static readonly int CutDist = int.TryParse(Environment.GetEnvironmentVariable("TND_CUT_DIST"), out var cd) ? cd : 1200;
        private static readonly int[] WorldPositions = [Array.IndexOf(Positions, 0x800EA690u), Array.IndexOf(Positions, 0x800EA234u)];
        public static int Cuts;
        private static readonly bool CutHoldsOld = Environment.GetEnvironmentVariable("TND_CUT_NEW") != "1";

        public static int Jump(CameraState a, CameraState b)
        {
            long best = 0;
            foreach (var k in WorldPositions)
            {
                if (k < 0) continue;
                long dx = a._p[k][0] - b._p[k][0], dy = a._p[k][1] - b._p[k][1], dz = a._p[k][2] - b._p[k][2];
                best = Math.Max(best, dx * dx + dy * dy + dz * dz);
            }
            return (int)Math.Sqrt(best);
        }

        // the angle (degrees) between the two views' forward directions
        public static double Turn(CameraState a, CameraState b)
        {
            var mf = Array.IndexOf(Matrices, 0x800EB3ECu);
            if (mf < 0) return 0;
            var ma = a._m[mf];
            var mb = b._m[mf];
            double dot = ma[6] * (double)mb[6] + ma[7] * (double)mb[7] + ma[8] * (double)mb[8];
            double la = Math.Sqrt(ma[6] * (double)ma[6] + ma[7] * (double)ma[7] + ma[8] * (double)ma[8]);
            double lb = Math.Sqrt(mb[6] * (double)mb[6] + mb[7] * (double)mb[7] + mb[8] * (double)mb[8]);
            return la > 1 && lb > 1 ? Math.Acos(Math.Clamp(dot / (la * lb), -1, 1)) * 180 / Math.PI : 0;
        }

        public static bool IsCut(CameraState a, CameraState b)
        {
            foreach (var k in WorldPositions)
            {
                if (k < 0) continue;
                long dx = a._p[k][0] - b._p[k][0], dy = a._p[k][1] - b._p[k][1], dz = a._p[k][2] - b._p[k][2];
                if (dx * dx + dy * dy + dz * dz > (long)CutDist * CutDist) return true;
            }
            // or the view turned more than 90 degrees at once (the final camera matrix's forward row)
            var mf = Array.IndexOf(Matrices, 0x800EB3ECu);
            if (mf >= 0)
            {
                var ma = a._m[mf];
                var mb = b._m[mf];
                double dot = ma[6] * (double)mb[6] + ma[7] * (double)mb[7] + ma[8] * (double)mb[8];
                double la = Math.Sqrt(ma[6] * (double)ma[6] + ma[7] * (double)ma[7] + ma[8] * (double)ma[8]);
                double lb = Math.Sqrt(mb[6] * (double)mb[6] + mb[7] * (double)mb[7] + mb[8] * (double)mb[8]);
                if (la > 1 && lb > 1 && dot / (la * lb) < 0) return true;
            }
            return false;
        }

        public static void Write(IMemory m, CameraState? p0, CameraState a, CameraState b, CameraState? p3, float t)
        {
            if (IsCut(a, b))
            {
                // the frame of a cut has the new shot's camera but not yet its scene (the opening showed the
                // mission's start behind it while the next shot loaded): its views keep the previous shot's camera
                Cuts++;
                if (CutHoldsOld) Write(m, a, a, 1f);
                else Write(m, b, b, 1f);
                return;
            }
            if (p0 != null && IsCut(p0, a)) p0 = null;
            if (p3 != null && IsCut(b, p3)) p3 = null;
            if (p0 == null || p3 == null || !Smooth)
            {
                Write(m, a, b, t);
                return;
            }
            for (var k = 0; k < Matrices.Length; k++)
            {
                var r = CubicRotation(p0._m[k], a._m[k], b._m[k], p3._m[k], t);
                for (var i = 0; i < 9; i++) m.WriteU16(Matrices[k] + (uint)i * 2u, (ushort)r[i]);
            }
            for (var k = 0; k < Positions.Length; k++)
            for (var i = 0; i < 3; i++)
                m.WriteU32(Positions[k] + (uint)i * 4u, (uint)(int)Math.Round(CR(p0._p[k][i], a._p[k][i], b._p[k][i], p3._p[k][i], t)));
            for (var i = 0; i < Angles16.Length; i++) m.WriteU16(Angles16[i], (ushort)CubicAngle(p0._a16[i], a._a16[i], b._a16[i], p3._a16[i], t));
            for (var i = 0; i < Values32.Length; i++)
                m.WriteU32(Values32[i], (uint)(int)Math.Round(CR(p0._v32[i], a._v32[i], b._v32[i], p3._v32[i], t)));
            for (var i = 0; i < Angles32.Length; i++) m.WriteU32(Angles32[i], (uint)CubicAngle(p0._a32[i], a._a32[i], b._a32[i], p3._a32[i], t));
        }

        private static readonly bool Smooth = Environment.GetEnvironmentVariable("TND_REPLAY_LINEAR") != "1";

        private static double CR(double p0, double p1, double p2, double p3, double t) =>
            0.5 * (2 * p1 + (-p0 + p2) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t * t + (-p0 + 3 * p1 - 3 * p2 + p3) * t * t * t);

        // the yaw at t (unwrapped, relative to b's) for the cloud slide
        // the yaw at t minus b's yaw (unwrapped): how far behind the frame's own camera the view is
        public static double YawBehind(CameraState? p0, CameraState a, CameraState b, CameraState? p3, float t)
        {
            if (p0 == null || p3 == null || !Smooth) return AngleDelta(a.Yaw, b.Yaw) * (t - 1.0);
            return CubicAngleValue(p0.Yaw, a.Yaw, b.Yaw, p3.Yaw, t) - (a.Yaw + AngleDelta(a.Yaw, b.Yaw));
        }

        private static double CubicAngleValue(int p0, int a, int b, int p3, float t)
        {
            double u1 = a, u0 = a + AngleDelta(a, p0), u2 = a + AngleDelta(a, b), u3 = u2 + AngleDelta(b, p3);
            return CR(u0, u1, u2, u3, t);
        }

        private static int CubicAngle(int p0, int a, int b, int p3, float t) => (int)Math.Round(CubicAngleValue(p0, a, b, p3, t));

        private static short[] CubicRotation(short[] m0, short[] m1, short[] m2, short[] m3, float t)
        {
            Span<float> s0 = stackalloc float[3], s1 = stackalloc float[3], s2 = stackalloc float[3], s3 = stackalloc float[3];
            var q0 = ToQuat(m0, s0);
            var q1 = ToQuat(m1, s1);
            var q2 = ToQuat(m2, s2);
            var q3 = ToQuat(m3, s3);
            if (!float.IsFinite(q0.W) || !float.IsFinite(q1.W) || !float.IsFinite(q2.W) || !float.IsFinite(q3.W)) return Slerp(m1, m2, t);
            // the same hemisphere as q1
            if (Quaternion.Dot(q0, q1) < 0) q0 = -q0;
            if (Quaternion.Dot(q2, q1) < 0) q2 = -q2;
            if (Quaternion.Dot(q3, q2) < 0) q3 = -q3;
            var q = Quaternion.Normalize(new Quaternion(
                (float)CR(q0.X, q1.X, q2.X, q3.X, t), (float)CR(q0.Y, q1.Y, q2.Y, q3.Y, t),
                (float)CR(q0.Z, q1.Z, q2.Z, q3.Z, t), (float)CR(q0.W, q1.W, q2.W, q3.W, t)));
            var r = Matrix4x4.CreateFromQuaternion(q);
            float[] rows = [r.M11, r.M12, r.M13, r.M21, r.M22, r.M23, r.M31, r.M32, r.M33];
            var res = new short[9];
            for (var row = 0; row < 3; row++)
            {
                var s = (float)CR(s0[row], s1[row], s2[row], s3[row], t);
                for (var col = 0; col < 3; col++) res[row * 3 + col] = (short)Math.Clamp(MathF.Round(rows[row * 3 + col] * s), -32768f, 32767f);
            }
            return res;
        }

        public static void Write(IMemory m, CameraState a, CameraState b, float t)
        {
            for (var k = 0; k < Matrices.Length; k++)
            {
                var r = Slerp(a._m[k], b._m[k], t);
                for (var i = 0; i < 9; i++) m.WriteU16(Matrices[k] + (uint)i * 2u, (ushort)r[i]);
            }
            for (var k = 0; k < Positions.Length; k++)
            for (var i = 0; i < 3; i++)
                m.WriteU32(Positions[k] + (uint)i * 4u, (uint)(int)Math.Round(a._p[k][i] + (b._p[k][i] - a._p[k][i]) * (double)t));
            for (var i = 0; i < Angles16.Length; i++) m.WriteU16(Angles16[i], (ushort)Angle(a._a16[i], b._a16[i], t));
            for (var i = 0; i < Values32.Length; i++) m.WriteU32(Values32[i], (uint)(int)Math.Round(a._v32[i] + (b._v32[i] - a._v32[i]) * (double)t));
            for (var i = 0; i < Angles32.Length; i++) m.WriteU32(Angles32[i], (uint)Angle(a._a32[i], b._a32[i], t));
        }

        // angles of 4096 per turn: the short way round
        private static int Angle(int a, int b, float t)
        {
            var d = ((b - a) % 4096 + 4096 + 2048) % 4096 - 2048;
            return a + (int)MathF.Round(d * t);
        }

        // rotation matrices (4096 = 1.0, any row scale kept) interpolated as rotations
        private static short[] Slerp(short[] a, short[] b, float t)
        {
            var res = new short[9];
            Span<float> sa = stackalloc float[3], sb = stackalloc float[3];
            var qa = ToQuat(a, sa);
            var qb = ToQuat(b, sb);
            if (!float.IsFinite(qa.W) || !float.IsFinite(qb.W))
            {
                for (var i = 0; i < 9; i++) res[i] = (short)MathF.Round(a[i] + (b[i] - a[i]) * t);
                return res;
            }
            var q = Quaternion.Slerp(qa, qb, t);
            var r = Matrix4x4.CreateFromQuaternion(q);
            float[] rows = [r.M11, r.M12, r.M13, r.M21, r.M22, r.M23, r.M31, r.M32, r.M33];
            for (var row = 0; row < 3; row++)
            {
                var s = sa[row] + (sb[row] - sa[row]) * t;
                for (var col = 0; col < 3; col++) res[row * 3 + col] = (short)Math.Clamp(MathF.Round(rows[row * 3 + col] * s), -32768f, 32767f);
            }
            return res;
        }

        private static Quaternion ToQuat(short[] m, Span<float> scale)
        {
            var f = new float[9];
            for (var row = 0; row < 3; row++)
            {
                var len = MathF.Sqrt(m[row * 3] * (float)m[row * 3] + m[row * 3 + 1] * (float)m[row * 3 + 1] + m[row * 3 + 2] * (float)m[row * 3 + 2]);
                scale[row] = len;
                if (len < 1f) return new Quaternion(float.NaN, 0, 0, float.NaN);
                for (var col = 0; col < 3; col++) f[row * 3 + col] = m[row * 3 + col] / len;
            }
            var mat = new Matrix4x4(f[0], f[1], f[2], 0, f[3], f[4], f[5], 0, f[6], f[7], f[8], 0, 0, 0, 0, 1);
            return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(mat));
        }
    }

    private static string Probe(IMemory m) =>
        $"coord=({(short)m.ReadU16(0x800EA67Cu)},{(short)m.ReadU16(0x800EA680u)}) t=({(int)m.ReadU32(0x800EA690u)},{(int)m.ReadU32(0x800EA698u)}) " +
        $"workm=({(short)m.ReadU16(0x800EA69Cu)},{(short)m.ReadU16(0x800EA6A0u)}) cam=({(short)m.ReadU16(0x800EB3ECu)},{(short)m.ReadU16(0x800EB3F0u)}) " +
        $"camT=({(int)m.ReadU32(0x800EB400u)},{(int)m.ReadU32(0x800EB408u)}) yaw={(short)m.ReadU16(0x800EA6CAu)} flg={(int)m.ReadU32(0x800EA678u)}";

    private static void Diagnostics(CpuContext c, IMemory m, Action<CpuContext, IMemory> render)
    {
        if (CamLog)
        {
            var sb = new System.Text.StringBuilder("[camlog]");
            for (var a = CamLogFrom; a < CamLogTo; a += 2) sb.Append(a % 16 == 0 ? $" |{a & 0xFFF:X3} " : " ").Append((short)m.ReadU16(a));
            Console.WriteLine(sb.ToString());
            render(c, m);
            return;
        }
        var w = new int[8];
        for (var i = 0; i < 8; i++) w[i] = (int)m.ReadU32(ViewLevel05 + (uint)i * 4u);
        if (_logs++ % 40 == 0) Console.WriteLine($"[camtest] view=({string.Join(",", w)})");
        m.WriteU32(ViewLevel05, (uint)(w[0] + CamTest));
        m.WriteU32(ViewLevel05 + 12u, (uint)(w[3] + CamTest));
        render(c, m);
    }
}

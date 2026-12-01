using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;

namespace TomorrowNeverDies;

// Save states for testing (F5 save, F8 load), like an emulator's, so a bug seen at one exact spot can be
// reached again after a rebuild. The game is recompiled: its call stack is the host's, so a state can only be
// taken and put back where that stack is always the same - the entry of the mission's frame function
// (level05: 0x8002DA2C, called once per frame by the mission loop). There the whole machine state the game
// keeps is RAM, scratchpad, CPU and GTE registers and video memory; they go to savestates/<mission>.sav.
// Not kept: sound chip and CD drive state (music may glitch after a load), the renderer's 3D points (rebuilt by
// the next frame).
public static class SaveState
{
    private const uint Magic = 0x32535453; // "STS2"
    private static readonly Dictionary<string, uint> FrameFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        // the drawing call of the mission loop (0x8002DA2C itself is entered once and loops inside)
        ["level05"] = 0x8002E5C0u,
        ["level05_ptbr"] = 0x8002E5C0u,
    };

    public static bool SaveRequested, LoadRequested;
    private static int _liveVersion;
    public static Action? Loaded; // other patches drop what they kept from the frames before

    public static void Register()
    {
        foreach (var address in FrameFunctions.Values.Distinct())
        {
            Dispatcher.Arounds.TryGetValue(address, out var earlier);
            Dispatcher.Arounds[address] = (c, m, original) =>
            {
                if (FrameFunctions.TryGetValue(Dispatcher.LastOverlayName, out var a) && a == address && m is PSMemory mem)
                    Poll(c, mem);
                if (earlier != null) earlier(c, m, original);
                else original(c, m);
            };
        }
    }

    // slot 0 = the quick one (F5/F8, savestates/<level>.sav; TND_SAVESTATE_FILE overrides it: tests use their own
    // file, never the player's); slots 1..Slots from the Saves menu: savestates/<level>_slotN.sav
    public const int Slots = 8;
    private static readonly string? QuickOverride = Environment.GetEnvironmentVariable("TND_SAVESTATE_FILE");
    private static int _slot;

    public static string FileFor(string overlay, int slot = -1)
    {
        if (slot < 0) slot = _slot;
        var level = overlay.Replace("_ptbr", "", StringComparison.OrdinalIgnoreCase);
        if (slot == 0 && !string.IsNullOrEmpty(QuickOverride)) return QuickOverride;
        return Path.Combine(AppContext.BaseDirectory, "savestates", slot == 0 ? level + ".sav" : $"{level}_slot{slot}.sav");
    }

    // the Saves menu: the level a state can be taken in now, and what a slot holds
    public static bool Available => FrameFunctions.ContainsKey(Dispatcher.LastOverlayName);

    public static DateTime? SlotTime(int slot)
    {
        var path = FileFor(Dispatcher.LastOverlayName, slot);
        return File.Exists(path) ? File.GetLastWriteTime(path) : null;
    }

    public static void RequestSave(int slot) { _slot = slot; SaveRequested = true; }

    public static void RequestLoad(int slot) { _slot = slot; LoadRequested = true; }

    private static bool _announced;

    private static void Poll(CpuContext c, PSMemory mem)
    {
        if (!_announced)
        {
            _announced = true;
            Console.WriteLine($"[savestate] ready in {Dispatcher.LastOverlayName} (F5 save, F8 load)");
        }
        if (RecompOne.Runtime.Host.InputManager.SaveStateKey) { RecompOne.Runtime.Host.InputManager.SaveStateKey = false; RequestSave(0); }
        if (RecompOne.Runtime.Host.InputManager.LoadStateKey) { RecompOne.Runtime.Host.InputManager.LoadStateKey = false; RequestLoad(0); }
        // (tests: save=1 / load=1 in live.cfg, once per change of the file)
        if (LiveProbe.Enabled && (LiveProbe.Flag("save") || LiveProbe.Flag("load") || LiveProbe.Int("saveslot") > 0 || LiveProbe.Int("loadslot") > 0) && _liveVersion != LiveProbe.Version)
        {
            _liveVersion = LiveProbe.Version;
            if (LiveProbe.Flag("save")) RequestSave(0);
            if (LiveProbe.Flag("load")) RequestLoad(0);
            if (LiveProbe.Int("saveslot") > 0) RequestSave(LiveProbe.Int("saveslot"));
            if (LiveProbe.Int("loadslot") > 0) RequestLoad(LiveProbe.Int("loadslot"));
        }
        if (SaveRequested)
        {
            SaveRequested = false;
            try { Save(c, mem); }
            catch (Exception e) { Console.WriteLine($"[savestate] save failed: {e.Message}"); }
        }
        if (LoadRequested)
        {
            // only from the same call site as the save (same host call stack); the drawing is also called from
            // elsewhere (cutscenes)
            if (SavedCaller(Dispatcher.LastOverlayName) is { } ra && ra != c.RA) return;
            LoadRequested = false;
            try { Load(c, mem); }
            catch (Exception e) { Console.WriteLine($"[savestate] load failed: {e.Message}"); }
        }
    }

    // the return address the state was saved with (the header of its file)
    private static uint? SavedCaller(string overlay)
    {
        var path = FileFor(overlay);
        if (!File.Exists(path)) return null;
        using var r = new BinaryReader(File.OpenRead(path));
        if (r.ReadUInt32() != Magic) return null;
        r.ReadString();
        return r.ReadUInt32();
    }

    private static void Save(CpuContext c, PSMemory mem)
    {
        var overlay = Dispatcher.LastOverlayName;
        var path = FileFor(overlay);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var ram = new byte[mem.RamSize];
        var scratch = new byte[mem.ScratchpadSize];
        mem.SaveRam(ram);
        mem.SaveScratchpad(scratch);
        var gteData = new uint[32];
        var gteCtl = new uint[32];
        RecompOne.Runtime.Gte.SaveRegisters(gteData, gteCtl);
        var vram = ReadVram();

        using var w = new BinaryWriter(File.Create(path));
        w.Write(Magic);
        w.Write(overlay);
        w.Write(c.RA);
        w.Write(ram.Length); w.Write(ram);
        w.Write(scratch.Length); w.Write(scratch);
        for (var i = 1; i < 32; i++) w.Write(c[i]);
        w.Write(c.HI); w.Write(c.LO); w.Write(c.SR); w.Write(c.Cause); w.Write(c.EPC); w.Write(c.BadVAddr);
        foreach (var v in gteData) w.Write(v);
        foreach (var v in gteCtl) w.Write(v);
        w.Write(vram.Length);
        foreach (var v in vram) w.Write(v);
        Console.WriteLine($"[savestate] saved {path}");
    }

    private static void Load(CpuContext c, PSMemory mem)
    {
        var overlay = Dispatcher.LastOverlayName;
        var path = FileFor(overlay);
        if (!File.Exists(path))
        {
            Console.WriteLine($"[savestate] no state for {overlay}");
            return;
        }
        using var r = new BinaryReader(File.OpenRead(path));
        if (r.ReadUInt32() != Magic) throw new InvalidDataException("not a save state");
        var saved = r.ReadString();
        if (!string.Equals(saved.Replace("_ptbr", ""), overlay.Replace("_ptbr", ""), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"state is for {saved}, the game is in {overlay}");
        r.ReadUInt32(); // caller (checked before)
        var ram = r.ReadBytes(r.ReadInt32());
        var scratch = r.ReadBytes(r.ReadInt32());
        if (ram.Length != mem.RamSize || scratch.Length != mem.ScratchpadSize) throw new InvalidDataException("memory size differs");
        var regs = new uint[32];
        for (var i = 1; i < 32; i++) regs[i] = r.ReadUInt32();
        uint hi = r.ReadUInt32(), lo = r.ReadUInt32(), sr = r.ReadUInt32(), cause = r.ReadUInt32(), epc = r.ReadUInt32(), bad = r.ReadUInt32();
        var gteData = new uint[32];
        var gteCtl = new uint[32];
        for (var i = 0; i < 32; i++) gteData[i] = r.ReadUInt32();
        for (var i = 0; i < 32; i++) gteCtl[i] = r.ReadUInt32();
        var vram = new ushort[r.ReadInt32()];
        for (var i = 0; i < vram.Length; i++) vram[i] = r.ReadUInt16();

        mem.LoadRam(ram);
        mem.LoadScratchpad(scratch);
        for (var i = 1; i < 32; i++) c[i] = regs[i];
        c.HI = hi; c.LO = lo; c.SR = sr; c.Cause = cause; c.EPC = epc; c.BadVAddr = bad;
        RecompOne.Runtime.Gte.LoadRegisters(gteData, gteCtl);
        WriteVram(vram);
        Loaded?.Invoke();
        Console.WriteLine($"[savestate] loaded {path}");
    }

    private static ushort[] ReadVram()
    {
        int w = RecompOne.Runtime.Gpu.VramWidth, h = RecompOne.Runtime.Gpu.VramHeight;
        var px = new ushort[w * h];
        var backend = RecompOne.Runtime.Hle.GpuHle.Backend;
        if (backend == null)
        {
            RecompOne.Runtime.Runtime.Gpu!.Vram.AsSpan(0, px.Length).CopyTo(px);
            return px;
        }
        if (RecompOne.Runtime.Host.GpuJobs.Claimed && !RecompOne.Runtime.Host.GpuJobs.IsOwner)
            RecompOne.Runtime.Host.GpuJobs.Run(() => backend.ReadVram(0, 0, w, h, px));
        else
            backend.ReadVram(0, 0, w, h, px);
        return px;
    }

    private static void WriteVram(ushort[] px)
    {
        int w = RecompOne.Runtime.Gpu.VramWidth, h = RecompOne.Runtime.Gpu.VramHeight;
        px.AsSpan().CopyTo(RecompOne.Runtime.Runtime.Gpu!.Vram);
        RecompOne.Runtime.Hle.GpuHle.Backend?.WriteVram(0, 0, w, h, px);
    }
}

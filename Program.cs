using RecompOne.Runtime.Memory;
using RecompOne.Runtime.Updates;
using Recompiled;
using RecompOne.Runtime.Dispatch;

// launch.cfg next to the executable: KEY=VALUE switches applied before anything reads them (a build
// can ship with its own defaults, e.g. the stable launcher). Values already set by the caller win.
{
    var cfg = Path.Combine(AppContext.BaseDirectory, "launch.cfg");
    if (File.Exists(cfg))
        foreach (var raw in File.ReadAllLines(cfg))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            if (Environment.GetEnvironmentVariable(key) == null) Environment.SetEnvironmentVariable(key, line[(eq + 1)..].Trim());
        }

    // the game logic runs at 20 fps: a menu rate up to 20 is its own (no interpolation)
    RecompOne.Runtime.Interp.Interp.NativeCeiling = 20;

    // TND_RENDER_REPLAY=auto: the frame rate chosen in the video menu decides at start - "game's original FPS"
    // (display.fps 0) runs the game as it is (20 fps, the stable mode), anything above it the 240 Hz redraw
    if (Environment.GetEnvironmentVariable("TND_RENDER_REPLAY") == "auto")
    {
        var fps = 0;
        if (int.TryParse(Environment.GetEnvironmentVariable("RECOMPONE_FPS"), out var forced)) fps = forced;
        else
            try
            {
                var settings = Path.Combine(AppContext.BaseDirectory, "settings.json");
                if (File.Exists(settings))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settings));
                    if (doc.RootElement.TryGetProperty("options", out var options) &&
                        options.TryGetProperty("display.fps", out var value) && value.TryGetInt32(out var chosen)) fps = chosen;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"[launch] settings not read ({e.Message}): game's original FPS");
            }
        // (the game logic runs at 20 fps: 20 or less leaves nothing to draw in between)
        Environment.SetEnvironmentVariable("TND_RENDER_REPLAY", fps > 20 ? "1" : "0");
        // and nothing interpolated at all in the original mode (a target of 20 started the old interpolation: the
        // Bond in pieces, the sky trembling); a change in the menu across that line asks for a restart
        RecompOne.Runtime.Interp.Interp.StartedInterpolated = fps > 20;
        Console.WriteLine($"[launch] frame rate {(fps > 20 ? fps + " fps: redraw" : "original: game as it is")}");
    }
}

// before anything touches the settings, so the game's defaults are the ones written on first boot
TomorrowNeverDies.DefaultControls.Register();
TomorrowNeverDies.NativeAim.Register();
TomorrowNeverDies.RenderReplay.Register();
TomorrowNeverDies.WideParticles.Register();
TomorrowNeverDies.CloudLayer.Register();
TomorrowNeverDies.SaveState.Register();TomorrowNeverDies.GameTiming.Register();

if (AutoUpdater.HandleRelaunch(args)) return 0;
args = AutoUpdater.ConsumeArguments(args);

var buildStamp = new[] { "tomorrowneverdies.dll", "RecompOne.Runtime.dll", "RecompOne.UI.dll", "RecompOne.UI.BigPicture.dll" }
    .Select(n => Path.Combine(AppContext.BaseDirectory, n)).Where(File.Exists).Select(File.GetLastWriteTime)
    .DefaultIfEmpty(DateTime.Now).Max().ToString("dd/MM HH:mm");
var title = $"007 Tomorrow Never Dies PC  (build {buildStamp})";

RecompOne.Runtime.Runtime.UserInterface = RecompOne.UI.BigPicture.UserInterfaces.Create();
TomorrowNeverDies.SavesMenu.Register();

var asm = System.Reflection.Assembly.GetExecutingAssembly();

if (Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith(".languages.json", StringComparison.OrdinalIgnoreCase)) is { } languagesRes)
    RecompOne.UI.Localization.MergeEmbedded(asm, languagesRes);

if (Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith(".TomorrowNeverDies.ico", StringComparison.OrdinalIgnoreCase)) is { } iconRes)
{
    using var iconStream = asm.GetManifestResourceStream(iconRes)!;
    using var iconMem = new MemoryStream();
    iconStream.CopyTo(iconMem);
    RecompOne.Runtime.Runtime.SetIcon(iconMem.ToArray());
}

// every GTE projection is recorded (config preciseAll), which lets the renderer interpolate frames
// between the 20 fps mission logic and present at the monitor refresh rate
RecompOne.Runtime.Hle.NativeGeometry.Enabled = Environment.GetEnvironmentVariable("TND_NO_NATIVE") != "1";
// TND projects model vertices into a table and copies the screen words into the primitives
RecompOne.Runtime.Hle.NativeGeometry.AnchorFallback = Environment.GetEnvironmentVariable("TND_NO_ANCHORS") != "1";
// the ground is projected before the runtime's flip of the previous frame: its points are two flips old when drawn
RecompOne.Runtime.Hle.NativeGeometry.OlderAnchors = Environment.GetEnvironmentVariable("TND_NO_OLDER_ANCHORS") != "1";
// TND_WATCH_ADDR=hex (diagnostics): who writes a RAM word (return address of the writing function)
if (Environment.GetEnvironmentVariable("TND_WATCH_ADDR") is { Length: > 0 } watch)
{
    RecompOne.Runtime.Dispatch.Dispatcher.WatchOffset = Convert.ToUInt32(watch, 16) & 0x1FFFFFu;
    var watchHits = 0;
    var seen = new HashSet<uint>();
    RecompOne.Runtime.Dispatch.Dispatcher.WatchHit = _ =>
    {
        var cpu = RecompOne.Runtime.Runtime.Cpu;
        if (cpu == null || watchHits > 400) return;
        watchHits++;
        if (seen.Add(cpu.RA)) Console.WriteLine($"[watchaddr] ra=0x{cpu.RA:X8} sp=0x{cpu.SP:X8} overlay={RecompOne.Runtime.Dispatch.Dispatcher.LastOverlayName}");
    };
}

// TND_LOG_REGION=x0,y0,x1,y1: log polygons touching that screen rectangle while a mission is loaded
if (Environment.GetEnvironmentVariable("TND_LOG_REGION") is { } region && region.Split(',') is { Length: 4 } rp)
    RecompOne.Runtime.Events.Event.AddListener<RecompOne.Runtime.Events.OverlayLoadedEvent>(e =>
        RecompOne.Runtime.Hle.GpuHle.LogRegion = e.Name.StartsWith("level", StringComparison.OrdinalIgnoreCase)
            ? (int.Parse(rp[0]), int.Parse(rp[1]), int.Parse(rp[2]), int.Parse(rp[3]))
            : null);

// TND_DUMP_VRAM=seconds: write the VRAM (1024x512 RGB555 raw) to vram.bin that long after a mission loads
if (int.TryParse(Environment.GetEnvironmentVariable("TND_DUMP_VRAM"), out var dumpAfter))
    RecompOne.Runtime.Events.Event.AddListener<RecompOne.Runtime.Events.OverlayLoadedEvent>(e =>
    {
        if (!e.Name.StartsWith("level", StringComparison.OrdinalIgnoreCase)) return;
        new Thread(() =>
        {
            Thread.Sleep(dumpAfter * 1000);
            if (RecompOne.Runtime.Runtime.Gpu is not { } gpu) return;
            var px = gpu.Vram;
            var bytes = new byte[px.Length * 2];
            Buffer.BlockCopy(px, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "vram.bin"), bytes);
            Console.WriteLine("[vram] dumped");
        }) { IsBackground = true }.Start();
    });

// TND_LOG_BARS=1: log wide boxes/fills at the top of the screen while a mission is loaded
if (Environment.GetEnvironmentVariable("TND_LOG_BARS") == "1")
    RecompOne.Runtime.Events.Event.AddListener<RecompOne.Runtime.Events.OverlayLoadedEvent>(e =>
        RecompOne.Runtime.Hle.GpuHle.LogBars = e.Name.StartsWith("level", StringComparison.OrdinalIgnoreCase));

// widescreen (Settings > Video > Aspect ratio), 16:9 by default
TomorrowNeverDies.Widescreen.Register();

// generated code may reach addresses the static analysis did not find; keep running and log them
Dispatcher.Tolerant = true;

// this fork never self-updates from an upstream release
AutoUpdater.Enabled = false;

// TND_CLOCK_PROBE=1: prints the game's root counter 2 clock once a second (frame timing diagnostics)
if (Environment.GetEnvironmentVariable("TND_CLOCK_PROBE") == "1")
    new Thread(() =>
    {
        uint lastFr = 0;
        var lastVb = 0;
        long lastWc = 0, lastWt = 0, lastWq = 0, lastWg = 0, lastWcl = 0, lastPub = 0, lastInt = 0, lastPres = 0, lastAh = 0, lastAm = 0, lastAc = 0, lastAd = 0, lastSt = 0;
        while (true)
        {
            Thread.Sleep(1000);
            var mem = RecompOne.Runtime.Runtime.Mem;
            if (mem == null) continue;
            var fr = mem.ReadU32(0x800C5BB4u);
            var vb = RecompOne.Runtime.Interrupts.VBlankCount;
            var backend = RecompOne.Runtime.Interp.Interp.Backend;
            var st = backend?.Stats;
            long pub = st?.Published ?? 0, itp = st?.Interpolated ?? 0, pres = st?.Presented ?? 0;
            Console.WriteLine($"[clock] vblanks/s={vb - lastVb} logic/s={fr - lastFr} " +
                              $"interp: enabled={RecompOne.Runtime.Interp.Interp.Enabled} target={RecompOne.Runtime.Interp.Interp.EffectiveTarget} " +
                              $"published/s={pub - lastPub} interpolated/s={itp - lastInt} presented/s={pres - lastPres} " +
                              $"tris={st?.LastTris} idMatch={st?.LastIdMatched} heur={st?.LastHeuristicMatched} rej={st?.LastRejected} groups={st?.LastGroups} camOnly={st?.LastCameraOnly} camJumps={st?.LastCameraJumps} warped={st?.TrisWarped} ungrouped={st?.TrisUngrouped} badPose={st?.TrisInvalidPose} placeFail={st?.TrisPlaceFailed} prims[ids={st?.LastPrimIds} paired={st?.LastPrimsPaired} tracked={st?.LastPrimsTracked} rej={st?.LastPrimsRejected}] " +
                              $"anchors[n={RecompOne.Runtime.Hle.NativeGeometry.AnchorCount} hit/s={RecompOne.Runtime.Hle.NativeGeometry.AnchorHits - lastAh} miss/s={RecompOne.Runtime.Hle.NativeGeometry.AnchorMisses - lastAm} conflict/s={RecompOne.Runtime.Hle.NativeGeometry.AnchorConflicts - lastAc}] addrHit/s={RecompOne.Runtime.Hle.NativeGeometry.AddressHits - lastAd} stores/s={RecompOne.Runtime.Hle.NativeGeometry.Stores - lastSt} " +
                              $"wide[objects/s={TomorrowNeverDies.WideCull.Restored - lastWc} (byCenter={TomorrowNeverDies.WideCull.CenterRestored} hidden={TomorrowNeverDies.WideCull.SeenHidden} unproj={TomorrowNeverDies.WideCull.SkipUnprojected} far={TomorrowNeverDies.WideCull.SkipFar} inside={TomorrowNeverDies.WideCull.SkipInside}) terrainVerts/s={TomorrowNeverDies.WideTerrain.Restored - lastWt} quads/s={TomorrowNeverDies.WideTerrain.QuadsRestored - lastWq} gridVerts/s={TomorrowNeverDies.WideTerrain.GridRestored - lastWg} cells/s={TomorrowNeverDies.WideTerrain.CellsRestored - lastWcl}] " +
                              $"overlays={string.Join(',', Dispatcher.ActiveNames)} " +
                              $"prep[ok={RecompOne.Runtime.Interp.InterpDiag.Ok} noMatch={RecompOne.Runtime.Interp.InterpDiag.NoMatch} notLerp={RecompOne.Runtime.Interp.InterpDiag.NotLerp} inv={RecompOne.Runtime.Interp.InterpDiag.InvertFail} endp={RecompOne.Runtime.Interp.InterpDiag.EndpointFail}] " +
                              $"ungrouped[native={RecompOne.Runtime.Interp.InterpDiag.UngroupedNative} flat={RecompOne.Runtime.Interp.InterpDiag.UngroupedFlat}] screen[paired={RecompOne.Runtime.Interp.InterpDiag.ScreenPaired}/{RecompOne.Runtime.Interp.InterpDiag.ScreenCandidates} blended={RecompOne.Runtime.Interp.InterpDiag.ScreenBlended} noBest={RecompOne.Runtime.Interp.InterpDiag.NoBest} far={RecompOne.Runtime.Interp.InterpDiag.TooFar} amb={RecompOne.Runtime.Interp.InterpDiag.Ambiguous} size={RecompOne.Runtime.Interp.InterpDiag.SizeOff} flow=({RecompOne.Runtime.Interp.InterpDiag.FlowX:F1},{RecompOne.Runtime.Interp.InterpDiag.FlowY:F1})/{RecompOne.Runtime.Interp.InterpDiag.FlowSamples} turnFrames={RecompOne.Runtime.Interp.InterpDiag.TurnFrames} residual={RecompOne.Runtime.Interp.InterpDiag.Residual:F1} raw={RecompOne.Runtime.Interp.InterpDiag.RawMotion:F1}]");
            if (RecompOne.Runtime.Gpu.PoolLog)
            {
                var pools = RecompOne.Runtime.Gpu.PoolHistogram.ToArray().OrderBy(p => p.Key)
                    .Select(p => $"{p.Key << 13:X6}:{p.Value}");
                Console.WriteLine($"[pool] {string.Join(" ", pools)}");
                RecompOne.Runtime.Gpu.PoolHistogram.Clear();
            }
            lastFr = fr;
            lastVb = vb;
            lastWc = TomorrowNeverDies.WideCull.Restored; lastWt = TomorrowNeverDies.WideTerrain.Restored; lastWq = TomorrowNeverDies.WideTerrain.QuadsRestored; lastWg = TomorrowNeverDies.WideTerrain.GridRestored; lastWcl = TomorrowNeverDies.WideTerrain.CellsRestored; lastPub = pub; lastInt = itp; lastPres = pres; lastAh = RecompOne.Runtime.Hle.NativeGeometry.AnchorHits; lastAm = RecompOne.Runtime.Hle.NativeGeometry.AnchorMisses; lastAc = RecompOne.Runtime.Hle.NativeGeometry.AnchorConflicts; lastAd = RecompOne.Runtime.Hle.NativeGeometry.AddressHits; lastSt = RecompOne.Runtime.Hle.NativeGeometry.Stores;
        }
    }) { IsBackground = true }.Start();

RecompOne.Runtime.Runtime.Run(() => Entry.Run(new PSMemory(0x00400000), args.Length > 0 ? args[0] : null, title));
return 0;







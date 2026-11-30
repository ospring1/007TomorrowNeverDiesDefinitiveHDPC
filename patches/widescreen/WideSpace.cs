using RecompOne.Runtime;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Hle;

namespace TomorrowNeverDies;

// Widescreen without a 4:3 "cone": inside the missions the game is made to draw a wider screen.
//  - the GTE projection centre (OFX) moves right by the margin m, so the left edge of the widescreen picture
//    is the game's x = 0 and the right edge is 512 + 2m;
//  - the screen struct width (+0x7C, read by the terrain, scenery and HUD code, and +0xF8, read by the object
//    culling) becomes 512 + 2m, so every "is it on screen" test of the game covers the whole 16:9 picture,
//    on both sides, and the HUD lays itself out across it (right-anchored items use the width);
//  - the renderer maps the game's x = 0 to the left edge of the widescreen target (GpuHle.WideSpace).
// Menus (SHELL.EXE) keep the 4:3 picture, stretched by the widescreen options.
public static class WideSpace
{
    private const int GameWidth = 512;
    private const uint WidthOffset = 0x7Cu, CullWidthOffset = 0xF8u;

    private static string _overlay = "";
    public static bool Active { get; private set; }
    public static int Margin { get; private set; }
    public static int Width => GameWidth + 2 * Margin;

    public static void Register()
    {
        Event.AddListener<OverlayLoadedEvent>(e =>
        {
            _overlay = e.Name;
            _saved.Clear();
            _clipSaved.Clear();
            Update();
            // the mission's first frames would show whatever the display points at while the level loads
            // (the old 4:3 loading screen, then textures being uploaded): black until it draws its first 3D
            if (Active) GpuHle.HoldBlackUntil3D();
        });
        Event.AddListener<DispEnvEvent>(_ => Update());
    }

    public static void Update()
    {
        var mission = _overlay.StartsWith("level", StringComparison.OrdinalIgnoreCase);
        var margin = mission && WidescreenOptions.WideSpace.Value && GpuHle.WideAspect > 0f ? GpuHle.WideMargin(GameWidth) : 0;
        if (margin != Margin || (margin > 0) != Active)
        {
            Margin = margin;
            Active = margin > 0;
            GpuHle.WideSpace = Active;
            Gte.SetOfxShift(margin);
        }

    }

    // The screen struct width can not stay widened all the time: the game also uses "width == 512" to pick
    // its high detail modes (models and terrain lose their textures otherwise). It is widened only while the
    // functions that decide what is on screen, or lay out the HUD, run (tools/make_widescreen_config.py
    // hooks them with Enter/Exit), and put back right after.
    private static readonly Stack<(uint Address, ushort Width, ushort CullWidth)> _saved = new();

    public static void Enter(RecompOne.Runtime.Context.CpuContext c, RecompOne.Runtime.Memory.IMemory m)
    {
        if (!Active || !ScreenStructs.Pointer.TryGetValue(_overlay, out var ptrAddr))
        {
            _saved.Push((0u, 0, 0));
            return;
        }

        var screen = m.ReadU32(ptrAddr);
        if ((screen & 0x1FFFFFFFu) >= 0x00200000u || screen < 0x80000000u)
        {
            _saved.Push((0u, 0, 0));
            return;
        }

        var width = m.ReadU16(screen + WidthOffset);
        var cull = m.ReadU16(screen + CullWidthOffset);
        _saved.Push((screen, width, cull));
        if (width is GameWidth or GameWidth - 1) m.WriteU16(screen + WidthOffset, (ushort)(width + 2 * Margin));
        if (cull is GameWidth or GameWidth - 1) m.WriteU16(screen + CullWidthOffset, (ushort)(cull + 2 * Margin));
    }

    // The library routines that split polygons close to the camera drop the pieces lying outside a clip
    // rectangle (a1: x, y, w, h) measured from the projection centre: OFX +/- w/2. With the centre moved by
    // the margin that window is exactly the old 4:3 picture, so near trees and walls were cut on both
    // sides. The rectangle is widened by both margins while the routine runs (they call each other with
    // the same rectangle, so a nested call finds it already widened).
    private static readonly Stack<(uint Address, ushort Width, ushort Height, ushort NewWidth, ushort NewHeight)> _clipSaved = new();
    private static int _clipLogs, _clipLogVersion;

    // tests (live.cfg): clipx=n / clipy=n widen the window further by n on each side, cliplog=1 prints it
    private static int ClipExtraX => LiveProbe.Int("clipx");
    private static int ClipExtraY => LiveProbe.Int("clipy");

    public static void ClipEnter(RecompOne.Runtime.Context.CpuContext c, RecompOne.Runtime.Memory.IMemory m)
    {
        var rect = c.A1;
        if (!Active || (rect & 0x1FFFFFFFu) >= 0x00200000u || rect < 0x80000000u ||
            _clipSaved.Any(s => s.Address == rect))
        {
            _clipSaved.Push((0u, 0, 0, 0, 0));
            return;
        }

        var width = m.ReadU16(rect + 4u);
        var height = m.ReadU16(rect + 6u);
        if (LiveProbe.Flag("cliplog"))
        {
            if (_clipLogVersion != LiveProbe.Version) { _clipLogVersion = LiveProbe.Version; _clipLogs = 0; }
            if (_clipLogs++ < 8)
                Console.WriteLine($"[clip] rect=0x{rect:X8} ({(short)m.ReadU16(rect)},{(short)m.ReadU16(rect + 2u)} {width}x{height}) ra=0x{c.RA:X8} " +
                                  $"ofx={(int)RecompOne.Runtime.Gte.ReadControl(24) >> 16} ofy={(int)RecompOne.Runtime.Gte.ReadControl(25) >> 16}");
        }
        var newWidth = (ushort)(width + 2 * Margin + 2 * ClipExtraX);
        var newHeight = (ushort)(height + 2 * ClipExtraY);
        _clipSaved.Push((rect, width, height, newWidth, newHeight));
        m.WriteU16(rect + 4u, newWidth);
        m.WriteU16(rect + 6u, newHeight);
        // test: clipdiv=n (live.cfg) sets the subdivision depth (rect +0)
        if (LiveProbe.Int("clipdiv") is > 0 and var div && _divSaved.Count == _clipSaved.Count - 1)
        {
            _divSaved.Push((rect, m.ReadU32(rect)));
            m.WriteU32(rect, (uint)div);
        }
    }

    private static readonly Stack<(uint Address, uint Div)> _divSaved = new();

    public static void ClipExit(RecompOne.Runtime.Context.CpuContext c, RecompOne.Runtime.Memory.IMemory m)
    {
        if (_clipSaved.Count == 0) return;
        var (rect, width, height, newWidth, newHeight) = _clipSaved.Pop();
        if (_divSaved.Count > _clipSaved.Count && _divSaved.Peek().Address == rect)
        {
            var (a, div) = _divSaved.Pop();
            m.WriteU32(a, div);
        }
        if (rect == 0) return;
        if (m.ReadU16(rect + 4u) == newWidth) m.WriteU16(rect + 4u, width);
        if (m.ReadU16(rect + 6u) == newHeight) m.WriteU16(rect + 6u, height);
    }

    // The message box (objective, briefing and in-mission messages) is opened with a 4:3 rectangle
    // (a1 = x, a2 = y, a3 = width): a full-width box is stretched over the whole wide picture, any other box is
    // moved right by the margin so it stays centred. Its text is laid out inside the box, so it follows.
    public static void MessageBox(RecompOne.Runtime.Context.CpuContext c, RecompOne.Runtime.Memory.IMemory m)
    {
        if (!Active) return;
        var x = (short)c.A1;
        var w = (short)c.A3;
        if (x <= 8 && x + w >= GameWidth - 8)
            c.A3 = (uint)(ushort)(w + 2 * Margin);
        else
            c.A1 = (uint)(ushort)(x + Margin);
    }

    public static void Exit(RecompOne.Runtime.Context.CpuContext c, RecompOne.Runtime.Memory.IMemory m)
    {
        if (_saved.Count == 0) return;
        var (screen, width, cull) = _saved.Pop();
        if (screen == 0) return;
        // put back only what is still the widened value (a function may have set the field itself)
        if (width is GameWidth or GameWidth - 1 && m.ReadU16(screen + WidthOffset) == width + 2 * Margin)
            m.WriteU16(screen + WidthOffset, width);
        if (cull is GameWidth or GameWidth - 1 && m.ReadU16(screen + CullWidthOffset) == cull + 2 * Margin)
            m.WriteU16(screen + CullWidthOffset, cull);
    }
}

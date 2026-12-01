using System.Numerics;
using Silk.NET.Input;
using Silk.NET.SDL;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Hardware;
using EventBus = RecompOne.Runtime.Events.Event;
using KeyboardEvent = RecompOne.Runtime.Events.KeyboardEvent;
using MouseEvent = RecompOne.Runtime.Events.MouseEvent;
using ControllerEvent = RecompOne.Runtime.Events.ControllerEvent;
using MouseAction = RecompOne.Runtime.Events.MouseAction;
using EvMouseButton = RecompOne.Runtime.Events.MouseButton;

namespace RecompOne.Runtime.Host;

public readonly record struct MenuPadState(
    bool Up, bool Down, bool Left, bool Right,
    bool Accept, bool Back, bool Alternate, bool Extra,
    bool LeftShoulder, bool RightShoulder,
    bool LeftStick, bool RightStick, bool Guide,
    float LeftX, float LeftY);

public enum PadStyle { Xbox, PlayStation, PlayStation5, Nintendo, SteamDeck, SteamController }

public static unsafe class InputManager
{
    private static IKeyboard? _keyboard;
    private static IMouse? _mouse;
    private static Sdl? _sdl;
    private static GameController* _pad0;
    private static GameController* _pad1;

    private const int AxisThreshold = 8000;
    private const int StickThreshold = 16000;
    private const int LeftTrigger = 100;
    private const int RightTrigger = 101;
    private const int LeftStickLeft = 102;
    private const int LeftStickRight = 103;
    private const int LeftStickUp = 104;
    private const int LeftStickDown = 105;
    private const int RightStickLeft = 106;
    private const int RightStickRight = 107;
    private const int RightStickUp = 108;
    private const int RightStickDown = 109;
    private static bool _topBarToggle;
    private static bool _fullscreenToggle;


    public static bool ConsumeTopBarToggle()
    {
        var v = _topBarToggle;
        _topBarToggle = false;
        return v;
    }

    public static bool ConsumeFullscreenToggle()
    {
        var v = _fullscreenToggle;
        _fullscreenToggle = false;
        return v;
    }

    public static void Initialize(IInputContext input)
    {
        if (input.Keyboards.Count > 0)
        {
            _keyboard = input.Keyboards[0];
            _keyboard.KeyDown += OnKeyDown;
            _keyboard.KeyUp += OnKeyUp;
        }

        if (input.Mice.Count > 0)
        {
            _mouse = input.Mice[0];
            _mouse.MouseMove += OnMouseMove;
            _mouse.MouseDown += OnMouseDown;
            _mouse.MouseUp += OnMouseUp;
            _mouse.Scroll += OnScroll;
        }


        try
        {
            _sdl = Sdl.GetApi();
            _sdl.SetHint("SDL_JOYSTICK_RAWINPUT", "0");
            _sdl.SetHint("SDL_GAMECONTROLLER_USE_BUTTON_LABELS", "0");
            _sdl.InitSubSystem(Sdl.InitGamecontroller);
            Rescan();
        }
        catch
        {
            _sdl = null;
        }
    }

    public static bool IsConnected => _pad0 != null;
    
    private static volatile bool _gameInput = true;
    
    public static bool GameInputEnabled
    {
        get => _gameInput;
        set
        {
            _gameInput = value;
            if (!value) ReleaseGameInput();
        }
    }
    
    public static MenuPadState MenuPad { get; private set; }
    
    public static PadStyle MenuPadStyle { get; private set; }

    public static bool IsPadConnected(int pad)
    {
        return pad == 0 ? _pad0 != null : _pad1 != null;
    }

    public static bool IsKeyDown(Key k)
    {
        return _keyboard?.IsKeyPressed(k) ?? false;
    }

    public static void Poll()
    {
        Controller.Analog = Settings.System.Input[0].Kind == PadKind.Analog;
        Controller.Analog2 = Settings.System.Input[1].Kind == PadKind.Analog;


        PollGamepadEvents();
        MenuPad = ReadMenuPad();
        Controller.Connected2 = _pad1 != null || Settings.System.Input[1].Keys.Any;
        if (PadScript.Active)
        {
            // scripted test input: the game gets only the script (no window focus needed)
            Controller.State = PadScript.State();
            Controller.State2 = 0xFFFF;
            Controller.LeftX = Controller.LeftY = Controller.RightX = Controller.RightY = 0x80;
            return;
        }
        if (!_gameInput || UiBlocksGame)
        {
            // a menu, popup or settings window in use takes every key and click away from the game
            ReleaseGameInput();
            SetLookCapture(false);
            return;
        }

        var state = PollKeyboard();
        ApplyMouseLook(ref state);
        PollGamepads(ref state);
        FlipAimVertical(ref state);
        ApplyDigitalLook(ref state);
        // a game's own controller layer (held-button combos, sticks as buttons): port 1, controller connected
        if (GamepadLayer != null && _pad0 != null) state.State = GamepadLayer(state.State);
        // RECOMPONE_STICK_TEST=lx,ly,rx,ry (diagnostics): hold the sticks at these values
        if (StickTest is { } st) state.Sticks = st;
        if (!_gameInput) return;
        Controller.State = state.State;
        Controller.State2 = state.State2;
        (Controller.LeftX, Controller.LeftY, Controller.RightX, Controller.RightY) = state.Sticks;
        (Controller.LeftX2, Controller.LeftY2, Controller.RightX2, Controller.RightY2) = state.Sticks2;
    }
    
    private struct GameInput
    {
        public ushort State;
        public ushort State2;
        public (byte, byte, byte, byte) Sticks;
        public (byte, byte, byte, byte) Sticks2;
    }
    
    private static void ReleaseGameInput()
    {
        Controller.State = 0xFFFF;
        Controller.State2 = 0xFFFF;
        Controller.LeftX = Controller.LeftY = Controller.RightX = Controller.RightY = 0x80;
        Controller.LeftX2 = Controller.LeftY2 = Controller.RightX2 = Controller.RightY2 = 0x80;
    }
    
    private static bool AnyButton(GameControllerButton button)
    {
        if (_sdl == null) return false;
        return (_pad0 != null && _sdl.GameControllerGetButton(_pad0, button) != 0) ||
               (_pad1 != null && _sdl.GameControllerGetButton(_pad1, button) != 0);
    }
    
    private static MenuPadState ReadMenuPad()
    {
        var pad = _pad0 != null ? _pad0 : _pad1;
        var x = pad != null ? Axis(pad, (int)GameControllerAxis.Leftx) : 0f;
        var y = pad != null ? Axis(pad, (int)GameControllerAxis.Lefty) : 0f;
        return new MenuPadState(
            AnyButton(GameControllerButton.DpadUp), AnyButton(GameControllerButton.DpadDown),
            AnyButton(GameControllerButton.DpadLeft), AnyButton(GameControllerButton.DpadRight),
            AnyButton(GameControllerButton.A), AnyButton(GameControllerButton.B),
            AnyButton(GameControllerButton.X), AnyButton(GameControllerButton.Y),
            AnyButton(GameControllerButton.Leftshoulder), AnyButton(GameControllerButton.Rightshoulder),
            AnyButton(GameControllerButton.Leftstick), AnyButton(GameControllerButton.Rightstick),
            AnyButton(GameControllerButton.Guide),
            x, y);
    }

    public static int? GetFirstPressedPadButton(int pad = 0)
    {
        var ctrl = pad == 0 ? _pad0 : _pad1;
        if (_sdl == null || ctrl == null) return null;
        for (var b = 0; b < (int)GameControllerButton.Max; b++)
            if (_sdl.GameControllerGetButton(ctrl, (GameControllerButton)b) != 0)
                return b;
        if (Pressed(ctrl, LeftTrigger)) return LeftTrigger;
        if (Pressed(ctrl, RightTrigger)) return RightTrigger;
        for (var b = LeftStickLeft; b <= RightStickDown; b++)
            if (Pressed(ctrl, b))
                return b;
        return null;
    }

    private static bool IsStickBinding(int b)
    {
        return b is >= LeftStickLeft and <= RightStickDown;
    }

    private static (GameControllerAxis Axis, bool Positive) AxisBinding(int b)
    {
        return b switch
        {
            LeftStickLeft => (GameControllerAxis.Leftx, false),
            LeftStickRight => (GameControllerAxis.Leftx, true),
            LeftStickUp => (GameControllerAxis.Lefty, false),
            LeftStickDown => (GameControllerAxis.Lefty, true),
            RightStickLeft => (GameControllerAxis.Rightx, false),
            RightStickRight => (GameControllerAxis.Rightx, true),
            RightStickUp => (GameControllerAxis.Righty, false),
            _ => (GameControllerAxis.Righty, true)
        };
    }

    public static void Shutdown()
    {
        CloseControllers();
        _sdl?.QuitSubSystem(Sdl.InitGamecontroller);
        _sdl?.Dispose();
        _sdl = null;
    }

    private static void PollGamepadEvents()
    {
        if (_sdl == null) return;
        Event ev;
        var changed = false;
        var anyCtrl = EventBus.HasAnyListeners<ControllerEvent>();
        while (_sdl.PollEvent(&ev) != 0)
        {
            if (ev.Type == (uint)EventType.Controllerdeviceadded) changed = true;
            if (ev.Type == (uint)EventType.Controllerdeviceremoved) changed = true;
            if (!anyCtrl) continue;
            if (!_gameInput && ev.Type != (uint)EventType.Controllerbuttonup) continue;
            if (ev.Type == (uint)EventType.Controllerbuttondown || ev.Type == (uint)EventType.Controllerbuttonup)
                EventBus.Dispatch(new ControllerEvent
                {
                    Device = ev.Cbutton.Which,
                    Button = ev.Cbutton.Button,
                    Pressed = ev.Type == (uint)EventType.Controllerbuttondown
                });
            else if (ev.Type == (uint)EventType.Controlleraxismotion)
                EventBus.Dispatch(new ControllerEvent
                {
                    Device = ev.Caxis.Which,
                    Axis = ev.Caxis.Axis,
                    Value = ev.Caxis.Value / 32768f
                });
        }

        if (changed) Rescan();
    }

    private static void CloseControllers()
    {
        if (_pad0 != null)
        {
            _sdl?.GameControllerClose(_pad0);
            _pad0 = null;
        }

        if (_pad1 != null)
        {
            _sdl?.GameControllerClose(_pad1);
            _pad1 = null;
        }
    }

    public readonly record struct PadDevice(string Id, string Name);

    private static readonly List<PadDevice> _devices = [];

    public static IReadOnlyList<PadDevice> Devices
    {
        get
        {
            lock (_devices)
            {
                return _devices.ToArray();
            }
        }
    }

    public static void RefreshDevices()
    {
        Rescan();
    }

    private static string DeviceId(int joystickIndex)
    {
        if (_sdl == null) return "";
        var guid = _sdl.JoystickGetDeviceGUID(joystickIndex);
        var text = new byte[33];
        fixed (byte* p = text)
        {
            _sdl.JoystickGetGUIDString(guid, p, text.Length);
        }

        var len = Array.IndexOf(text, (byte)0);
        return System.Text.Encoding.ASCII.GetString(text, 0, len < 0 ? text.Length : len);
    }

    private static string DeviceName(int joystickIndex)
    {
        if (_sdl == null) return "";
        var name = _sdl.GameControllerNameForIndexS(joystickIndex);
        return string.IsNullOrWhiteSpace(name) ? $"Controller {joystickIndex}" : name;
    }

    private static void Rescan()
    {
        if (_sdl == null) return;
        CloseControllers();

        var found = new List<(int Index, string Id, string Name)>();
        var n = _sdl.NumJoysticks();
        for (var i = 0; i < n; i++)
        {
            if (_sdl.IsGameController(i) != SdlBool.True) continue;
            found.Add((i, DeviceId(i), DeviceName(i)));
        }

        lock (_devices)
        {
            _devices.Clear();
            foreach (var f in found) _devices.Add(new PadDevice(f.Id, f.Name));
        }

        var used = new HashSet<int>();
        _pad0 = OpenFor(found, Settings.System.Input[0].Device, used);
        _pad1 = OpenFor(found, Settings.System.Input[1].Device, used);
        MenuPadStyle = StyleOf(_pad0 != null ? _pad0 : _pad1);
    }
    
    private static PadStyle StyleOf(GameController* pad)
    {
        if (Environment.GetEnvironmentVariable("SteamDeck") == "1") return PadStyle.SteamDeck;
        if (_sdl == null || pad == null) return PadStyle.Xbox;
        
        var name = _sdl.GameControllerNameS(pad) ?? "";
        if (name.Contains("Steam Deck", StringComparison.OrdinalIgnoreCase)) return PadStyle.SteamDeck;
        if (name.Contains("Steam Controller", StringComparison.OrdinalIgnoreCase)) return PadStyle.SteamController;
        
        return _sdl.GameControllerGetType(pad) switch
        {
            GameControllerType.ControllerTypePS3 or GameControllerType.ControllerTypePS4 => PadStyle.PlayStation,
            GameControllerType.ControllerTypePS5 => PadStyle.PlayStation5,
            GameControllerType.ControllerTypeNintendoSwitchPro or GameControllerType.ControllerTypeNintendoSwitchJoyconLeft or
                GameControllerType.ControllerTypeNintendoSwitchJoyconRight or
                GameControllerType.ControllerTypeNintendoSwitchJoyconPair => PadStyle.Nintendo,
            _ => PadStyle.Xbox
        };
    }

    private static GameController* OpenFor(List<(int Index, string Id, string Name)> found, string wanted,
        HashSet<int> used)
    {
        if (_sdl == null) return null;

        var pick = -1;
        if (!string.IsNullOrEmpty(wanted))
        {
            foreach (var f in found)
                if (f.Id == wanted && used.Add(f.Index))
                {
                    pick = f.Index;
                    break;
                }

            if (pick < 0) return null;
        }
        else
        {
            foreach (var f in found)
                if (used.Add(f.Index))
                {
                    pick = f.Index;
                    break;
                }

            if (pick < 0) return null;
        }

        var ctrl = _sdl.GameControllerOpen(pick);
        if (ctrl == null) used.Remove(pick);
        return ctrl;
    }

    private static GameInput PollKeyboard()
    {
        var input = new GameInput
        {
            State = 0xFFFF, State2 = 0xFFFF,
            Sticks = (0x80, 0x80, 0x80, 0x80), Sticks2 = (0x80, 0x80, 0x80, 0x80)
        };
        var kb = _keyboard;
        if (kb == null) return input;

        input.State = KeyState(kb, Settings.System.Input[0].Keys);
        input.State2 = KeyState(kb, Settings.System.Input[1].Keys);
        // while the aim key is held only the mouse (and the left stick) move the sight: these keyboard
        // buttons are let go (macros and conditional bindings, applied next, still work)
        if (MouseLook.Settings.AimBlockedButtons != 0 && MouseLookHeld()) input.State |= MouseLook.Settings.AimBlockedButtons;
        // original controls: while aiming the strafe keys move the sight sideways like the turn keys
        // (the game itself would lean with L2/R2)
        if (MouseLook.Settings.OriginalAimStrafeTurns && MouseLook.OriginalControls.Value && (AimKeyDown(kb) || MouseLook.SightActive))
        {
            if ((input.State & Controller.L2) == 0) input.State = (ushort)((input.State | Controller.L2) & ~Controller.Left);
            if ((input.State & Controller.R2) == 0) input.State = (ushort)((input.State | Controller.R2) & ~Controller.Right);
        }
        var macroBits = PollMacros(kb);
        // a running macro owns the d-pad: a held walk key (W/S) would hide its direction taps from the game
        if (_macroActive != null) input.State |= (ushort)(Controller.Up | Controller.Down | Controller.Left | Controller.Right);
        input.State &= (ushort)~macroBits;
        return input;
    }

    // ---- macros ----
    private static readonly Dictionary<string, bool> _macroWasDown = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<InputMacro> _macroQueue = new();
    private static InputMacro? _macroActive;
    private static int _macroStep;
    private static long _macroStepStart;
    private static long _macroGapUntil;
    private static int _wheelUp, _wheelDown;

    private static ushort PollMacros(IKeyboard kb)
    {
        var macros = InputMacros.List;
        if ((macros.Count == 0 && InputMacros.Conditional.Count == 0) || !_gameInput) return 0;

        ushort held = 0;
        foreach (var cond in InputMacros.Conditional)
            if (IsBindingPressed(kb, cond.While) && IsBindingPressed(kb, cond.Key))
                held |= cond.Buttons;

        var wheelUp = Interlocked.Exchange(ref _wheelUp, 0);
        var wheelDown = Interlocked.Exchange(ref _wheelDown, 0);

        foreach (var macro in macros)
        {
            var trig = macro.Trigger;
            var blocked = macro.Unless.Length > 0 && IsBindingPressed(kb, macro.Unless);
            var count = 0;
            if (trig.Equals("WheelUp", StringComparison.OrdinalIgnoreCase)) count = wheelUp;
            else if (trig.Equals("WheelDown", StringComparison.OrdinalIgnoreCase)) count = wheelDown;
            else
            {
                var down = IsBindingPressed(kb, trig);
                _macroWasDown.TryGetValue(trig, out var was);
                _macroWasDown[trig] = down;
                if (down && !was) count = 1;
            }

            if (blocked) continue;
            var busy = _macroActive != null || System.Diagnostics.Stopwatch.GetTimestamp() < _macroGapUntil;
            for (var i = 0; i < count; i++)
            {
                if (!busy && _macroQueue.Count == 0) _macroQueue.Enqueue(macro);
                else if (_macroQueue.Count < InputMacros.MaxQueued) _macroQueue.Enqueue(macro);
                busy = true;
            }
        }

        return (ushort)(held | RunMacroQueue());
    }

    private static ushort RunMacroQueue()
    {

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var msPerTick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        while (true)
        {
            if (_macroActive == null)
            {
                if (now < _macroGapUntil || !_macroQueue.TryDequeue(out _macroActive)) return 0;
                _macroStep = 0;
                _macroStepStart = now;
            }

            var steps = _macroActive.Steps;
            while (_macroStep < steps.Length && (now - _macroStepStart) * msPerTick >= steps[_macroStep].Ms)
            {
                _macroStepStart += (long)(steps[_macroStep].Ms / msPerTick);
                _macroStep++;
            }

            if (_macroStep < steps.Length) return steps[_macroStep].Buttons;
            _macroActive = null;
            _macroStepStart = now;
            _macroGapUntil = now + (long)(InputMacros.GapMs / msPerTick);
            return 0;
        }
    }

    private static ushort KeyState(IKeyboard kb, KeyBindings cfg)
    {
        ushort s = 0xFFFF;

        // a binding can list several inputs separated by '|', keyboard keys or MouseLeft/MouseRight/MouseMiddle
        void B(string binding, ushort bit)
        {
            if (binding.Length == 0) return;
            foreach (var raw in binding.Split('|'))
            {
                var name = raw.Trim();
                if (IsBindingPressed(kb, name))
                {
                    s &= (ushort)~bit;
                    return;
                }
            }
        }

        B(cfg.Cross, Controller.Cross);
        B(cfg.Circle, Controller.Circle);
        B(cfg.Square, Controller.Square);
        B(cfg.Triangle, Controller.Triangle);
        B(cfg.L1, Controller.L1);
        B(cfg.R1, Controller.R1);
        B(cfg.L2, Controller.L2);
        B(cfg.R2, Controller.R2);
        B(cfg.L3, Controller.L3);
        B(cfg.R3, Controller.R3);
        B(cfg.Start, Controller.Start);
        B(cfg.Select, Controller.Select);
        B(cfg.Up, Controller.Up);
        B(cfg.Down, Controller.Down);
        B(cfg.Left, Controller.Left);
        B(cfg.Right, Controller.Right);

        return s;
    }

    // ---- mouse look: while the hold binding is down, mouse motion drives a pad stick (port 1) ----
    private static readonly object _lookGate = new();
    private static Vector2 _lookLastPos;
    private static bool _lookHasPos;
    private static Vector2 _lookAccum;
    private static Vector2 _lookVelocity;
    private static long _lookLastTicks;
    private static bool _lookCaptured;

    private static readonly (byte, byte, byte, byte)? StickTest = Environment.GetEnvironmentVariable("RECOMPONE_STICK_TEST") is { Length: > 0 } t && t.Split(',') is { Length: 4 } p
        ? (byte.Parse(p[0]), byte.Parse(p[1]), byte.Parse(p[2]), byte.Parse(p[3])) : null;

    // the aim binding is down, whether mouse look is active or not
    private static bool AimKeyDown(IKeyboard kb)
    {
        foreach (var raw in MouseLook.Settings.Hold.Split('|'))
            if (raw.Trim() is { Length: > 0 } name && IsBindingPressed(kb, name))
                return true;
        return false;
    }

    private static bool MouseLookHeld()
    {
        var look = MouseLook.Settings;
        if (!look.Active || _keyboard == null || !_gameInput) return false;
        if (look.Always || MouseLook.SightActive) return true;
        foreach (var raw in look.Hold.Split('|'))
            if (raw.Trim() is { Length: > 0 } name && IsBindingPressed(_keyboard, name))
                return true;
        return false;
    }

    private static void TrackLookMotion(Vector2 position)
    {
        lock (_lookGate)
        {
            if (_lookHasPos) _lookAccum += position - _lookLastPos;
            _lookLastPos = position;
            _lookHasPos = true;
        }
    }

    private static void SetLookCapture(bool on)
    {
        if (_mouse == null || on == _lookCaptured) return;
        _lookCaptured = on;
        try
        {
            _mouse.Cursor.CursorMode = on ? CursorMode.Raw : CursorMode.Normal;
        }
        catch
        {
            try
            {
                _mouse.Cursor.CursorMode = on ? CursorMode.Disabled : CursorMode.Normal;
            }
            catch
            {
                // cursor capture unsupported, absolute motion still works inside the window
            }
        }

        lock (_lookGate) _lookHasPos = false;
    }

    // while aiming, Up/Down are swapped (keyboard W/S, controller d-pad and left stick): the game moves the
    // sight like a flight stick (Up lowers it), PC players expect Up to raise it
    private static void FlipAimVertical(ref GameInput input)
    {
        var look = MouseLook.Settings;
        if (!look.Enabled || !look.FlipAimVertical || ((input.State & look.AimButton) != 0 && !MouseLook.SightActive)) return;
        // Triangle + Up/Down switches weapon or item: not the sight
        if ((input.State & Controller.Triangle) == 0) return;
        var up = (input.State & Controller.Up) == 0;
        var down = (input.State & Controller.Down) == 0;
        input.State |= (ushort)(Controller.Up | Controller.Down);
        if (up) input.State = (ushort)(input.State & ~Controller.Down);
        if (down) input.State = (ushort)(input.State & ~Controller.Up);
    }

    // ---- digital look: mouse and controller sticks as d-pad presses (games without analog support) ----
    // The game reads the pad once per frame (20 Hz here). Motion is counted in "frames of press": the mouse
    // adds its raw pixels (no smoothing) as they arrive, a stick adds its deflection per frame. A button is
    // down while the running total for the current frame reaches one press; at each new frame the press is
    // paid off and the rest carries over. The state at the moment the game reads the pad therefore includes
    // all motion up to that moment (no extra frame of delay).
    private static Vector2 _mousePixels;          // raw mouse motion since the current game frame started
    private static long _pulseFrame = -1;
    private static float _accX, _accY;            // carried over from earlier frames, in presses
    private static float _lastX, _lastY;          // the current frame's total so far
    private static ushort _pulseBits;
    private static long _frameTicks;
    private static double _frameMs = 50.0;        // measured length of a game frame
    private static long _stickTicks;              // last stick reading (FpsSticks: native aim speed)

    private static void ApplyDigitalLook(ref GameInput input)
    {
        var look = MouseLook.Settings;
        if (!look.Active || !look.Digital) return;
        if (_macroActive != null || _macroQueue.Count > 0)
        {
            _mousePixels = Vector2.Zero;
            _accX = _accY = 0f;
            return;
        }

        var aiming = (input.State & look.AimButton) == 0 || MouseLook.SightActive; // active low

        var frame = Hardware.Controller.GameFrame;
        if (frame != _pulseFrame)
        {
            // the previous frame ended (the game read the pad): pay off what was pressed, keep the rest
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_frameTicks != 0)
            {
                var ms = (now - _frameTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (ms is > 10.0 and < 200.0) _frameMs += (ms - _frameMs) * 0.2;
            }
            _frameTicks = now;
            _pulseFrame = frame;
            _accX = Carry(_lastX, (_pulseBits & (Hardware.Controller.Right | Hardware.Controller.Left)) != 0);
            _accY = Carry(_lastY, (_pulseBits & (Hardware.Controller.Down | Hardware.Controller.Up)) != 0);
            _mousePixels = Vector2.Zero;
        }

        float Dz(byte b)
        {
            var d = (b - 128) / 127f;
            var a = MathF.Abs(d);
            if (a < look.PadDeadzone) return 0f;
            return MathF.Sign(d) * Math.Clamp((a - look.PadDeadzone) / (1f - look.PadDeadzone), 0f, 1f);
        }

        // mouse pixels -> presses: Sensitivity presses per pixel/ms over one game frame
        var mouse = _mousePixels / (float)_frameMs;
        if (!aiming) mouse.Y = 0f;
        var (lx, ly, rx, ry) = input.Sticks;
        // left stick: like the d-pad (walk/turn, or the sight while aiming); right stick: turning only
        // the game turns the player itself from the mouse (MouseLook.NativeYaw): no presses for it here
        if (MouseLook.NativeYaw && aiming)
        {
            mouse.X = 0f;
            if (MouseLook.NativePitch) mouse.Y = 0f;
        }
        float x, y;
        if (look.FpsSticks)
        {
            // like a PC shooter: the left stick walks and strafes (held buttons), the right stick turns / aims
            var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            var dt = _stickTicks == 0 ? 0f : (float)((nowTicks - _stickTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            _stickTicks = nowTicks;
            if (dt > 100f) dt = 0f;
            float sx = Dz(rx), sy = Dz(ry);
            if (aiming)
            {
                if (MouseLook.NativeYaw)
                {
                    // the game turns the sight itself: the stick adds motion like the mouse does
                    var speed = look.StickAimSpeed * MouseLook.AimSensitivity.Value * dt;
                    MouseLook.AddYaw(sx * speed);
                    if (MouseLook.NativePitch) MouseLook.AddPitch((look.InvertY ? -sy : sy) * speed);
                    sx = 0f;
                    if (MouseLook.NativePitch) sy = 0f;
                }
                x = mouse.X + sx;
                y = -mouse.Y - (look.InvertY ? -sy : sy);
            }
            else
            {
                x = mouse.X + sx;
                y = -mouse.Y;
                var walk = Dz(ly);
                var side = Dz(lx);
                if (walk < 0f) input.State &= unchecked((ushort)~Hardware.Controller.Up);
                if (walk > 0f) input.State &= unchecked((ushort)~Hardware.Controller.Down);
                if (side < 0f) input.State &= (ushort)~look.StrafeLeft;
                if (side > 0f) input.State &= (ushort)~look.StrafeRight;
            }
        }
        else
        {
            x = mouse.X + Dz(lx) + (aiming ? 0f : Dz(rx));
            // the game's sight follows the d-pad like a flight stick (Up lowers it): the mouse moves it the way
            // it is pushed, the left stick keeps the game's own convention
            // (the left stick's own d-pad presses were flipped already while aiming: same direction here)
            y = -mouse.Y + (aiming && look.FlipAimVertical ? -Dz(ly) : Dz(ly));
        }

        _lastX = Total(_accX, x);
        _lastY = Total(_accY, y);
        _pulseBits = 0;
        if (MathF.Abs(_lastX) >= 1f) _pulseBits |= _lastX > 0 ? Hardware.Controller.Right : Hardware.Controller.Left;
        if (MathF.Abs(_lastY) >= 1f) _pulseBits |= _lastY > 0 ? Hardware.Controller.Down : Hardware.Controller.Up;
        input.State &= (ushort)~_pulseBits;

        // a change of direction starts fresh; nothing piles up beyond one press
        static float Total(float carried, float value)
        {
            if (MathF.Abs(value) < 0.001f) return carried;
            if (MathF.Sign(carried) != 0 && MathF.Sign(carried) != MathF.Sign(value)) carried = 0f;
            return Math.Clamp(carried + value, -2f, 2f);
        }

        static float Carry(float total, bool pressed)
        {
            if (pressed) total -= MathF.Sign(total);
            return Math.Clamp(total, -0.999f, 0.999f);
        }
    }
    private static void ApplyMouseLook(ref GameInput input)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var dtMs = _lookLastTicks == 0 ? 0.0 : (now - _lookLastTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _lookLastTicks = now;

        Vector2 delta;
        lock (_lookGate)
        {
            delta = _lookAccum;
            _lookAccum = Vector2.Zero;
        }

        var look = MouseLook.Settings;
        var freed = MouseFreed;
        var held = !freed && MouseLookHeld();
        // outside the hold, optional horizontal-only mouse turning
        var turning = !freed && !held && look.Active && look.IdleTurn && _gameInput && _keyboard != null;
        // original controls: the cursor is held too while playing, so a click is never taken by the interface
        // (that let go of every button: firing closed the sight)
        var original = !freed && look.Enabled && MouseLook.OriginalControls.Value && _gameInput && _keyboard != null;
        SetLookCapture((held || turning || original) && look.CaptureCursor);
        if (!(held || turning) || dtMs <= 0.0 || dtMs > 250.0)
        {
            _lookVelocity = Vector2.Zero;
            return;
        }

        // a macro is holding buttons (Triangle + a direction): stick motion would pick another item
        if (_macroActive != null || _macroQueue.Count > 0)
        {
            _lookVelocity = Vector2.Zero;
            return;
        }

        if (turning) delta.Y = 0f;
        if (turning) delta *= look.TurnSensitivity * MouseLook.TurnSensitivityOption.Value / Math.Max(0.01f, look.Sensitivity);
        if (look.Digital)
        {
            // raw motion, scaled, straight to the d-pad presses (no smoothing: no added delay)
            var raw = delta * look.Sensitivity;
            if (MouseLook.NativeYaw)
            {
                // only while aiming: with the sight closed the game rebuilds this angle from the body each frame
                if (held)
                {
                    MouseLook.AddYaw(raw.X);
                    if (MouseLook.NativePitch) MouseLook.AddPitch(raw.Y);
                }
            }
            if (look.InvertY) raw.Y = -raw.Y;
            _mousePixels += raw;
            return;
        }
        // pixels per millisecond, smoothed with a short time constant so a 20 fps game still sees the motion
        var instant = delta / (float)dtMs;
        var alpha = (float)(1.0 - Math.Exp(-dtMs / Math.Max(1.0, look.SmoothingMs)));
        _lookVelocity += (instant - _lookVelocity) * alpha;

        var v = _lookVelocity * look.Sensitivity;
        if (look.InvertY) v.Y = -v.Y;

        static byte Axis(float value, float deadzone)
        {
            if (MathF.Abs(value) < 0.002f) return 0x80;
            var mag = Math.Clamp(deadzone + MathF.Abs(value) * (1f - deadzone), 0f, 1f);
            return (byte)Math.Clamp(128 + MathF.Sign(value) * mag * 127f, 0f, 255f);
        }

        var x = Axis(v.X, look.StickDeadzone);
        var y = Axis(v.Y, look.StickDeadzone);
        var s = input.Sticks;
        input.Sticks = look.RightStick ? (s.Item1, s.Item2, x, y) : (x, y, s.Item3, s.Item4);
    }

    // set every frame by the interface: the cursor is over a menu, window or popup
    public static volatile bool UiCapturesMouse;

    // set every frame by the interface: a menu/popup is open or the menu bar is showing
    public static volatile bool UiWantsCursor;

    // set every frame by the interface: a menu, popup or window is in use; the game gets no input at all
    public static volatile bool UiBlocksGame;

    // fullscreen menu opened with F1: the menu bar shows, the cursor is free and the game gets no input
    public static volatile bool MenuMode;

    // the cursor is locked for mouse look (the interface must not read its virtual position)
    public static bool CursorCaptured => _lookCaptured;

    // the game should not get the mouse right now (interface in use, or Alt held to free the cursor)
    public static bool MouseFreed => UiWantsCursor ||
                                     (_keyboard?.IsKeyPressed(Key.AltLeft) ?? false);

    // buttons whose press began over the interface stay away from the game until released
    private static readonly bool[] _mouseBlocked = new bool[8];

    private static bool GameMouseButton(MouseButton button)
    {
        if (_mouse == null) return false;
        var i = (int)button;
        var down = _mouse.IsButtonPressed(button);
        if (i is < 0 or >= 8) return down;
        if (!down)
        {
            _mouseBlocked[i] = false;
            return false;
        }

        return !_mouseBlocked[i] && !MouseFreed;
    }

    private static bool IsBindingPressed(IKeyboard kb, string name)
    {
        if (name.StartsWith("Mouse", StringComparison.OrdinalIgnoreCase))
        {
            if (_mouse == null || !_gameInput) return false;
            return name.ToLowerInvariant() switch
            {
                "mouseleft" => GameMouseButton(MouseButton.Left),
                "mouseright" => GameMouseButton(MouseButton.Right),
                "mousemiddle" => GameMouseButton(MouseButton.Middle),
                "mousex1" => GameMouseButton(MouseButton.Button4),
                "mousex2" => GameMouseButton(MouseButton.Button5),
                _ => false
            };
        }

        return Enum.TryParse<Key>(name, out var k) && kb.IsKeyPressed(k);
    }

    // A game patch's controller layer: gets port 1's pad state (active low) after every other input and returns
    // the state the game reads. PadDown/PadAxis read port 1's controller directly (binding numbers as in the
    // settings: 0.. buttons, 100/101 triggers, 102.. stick directions; axes 0..3 left x/y, right x/y).
    public static Func<ushort, ushort>? GamepadLayer;

    public static bool PadDown(int binding) => _pad0 != null && Pressed(_pad0, binding);

    public static float PadAxis(int axis) => _pad0 != null ? Axis(_pad0, axis) : 0f;

    private static byte Larger(byte a, byte b) => Math.Abs(a - 128) >= Math.Abs(b - 128) ? a : b;

    private static void PollGamepads(ref GameInput input)
    {
        if (_sdl == null) return;

        if (_pad0 != null)
        {
            var bind = Settings.System.Input[0].Gamepad;
            input.State = PadState(_pad0, bind, input.State);
            var (lx, ly) = Stick(_pad0, bind.LeftStickX, bind.LeftStickY);
            var (rx, ry) = Stick(_pad0, bind.RightStickX, bind.RightStickY);
            // combined with what the mouse already put there: per axis, the larger deflection wins (a
            // connected controller at rest must not cancel mouse look)
            var s = input.Sticks;
            input.Sticks = (Larger(lx, s.Item1), Larger(ly, s.Item2), Larger(rx, s.Item3), Larger(ry, s.Item4));
        }

        if (_pad1 != null)
        {
            var bind = Settings.System.Input[1].Gamepad;
            input.State2 = PadState(_pad1, bind, input.State2);
            var (lx, ly) = Stick(_pad1, bind.LeftStickX, bind.LeftStickY);
            var (rx, ry) = Stick(_pad1, bind.RightStickX, bind.RightStickY);
            input.Sticks2 = (lx, ly, rx, ry);
        }
    }

    private static float Axis(GameController* ctrl, int index)
    {
        if (_sdl == null || index < 0) return 0f;
        return Math.Clamp(_sdl.GameControllerGetAxis(ctrl, (GameControllerAxis)index) / 32767f, -1f, 1f);
    }

    private static (byte X, byte Y) Stick(GameController* ctrl, int xIndex, int yIndex)
    {
        var x = Axis(ctrl, xIndex);
        var y = Axis(ctrl, yIndex);
        var magnitude = MathF.Sqrt(x * x + y * y);
        if (magnitude < 1e-4f) return (0x80, 0x80);

        var extent = MathF.Max(MathF.Abs(x), MathF.Abs(y));
        var scale = MathF.Min(magnitude, 1f) / extent;
        return (AxisToByte(x * scale), AxisToByte(y * scale));
    }

    private static ushort PadState(GameController* ctrl, GamepadBindings pad, ushort s)
    {
        s = Apply(ctrl, pad.Cross, Controller.Cross, s);
        s = Apply(ctrl, pad.Circle, Controller.Circle, s);
        s = Apply(ctrl, pad.Square, Controller.Square, s);
        s = Apply(ctrl, pad.Triangle, Controller.Triangle, s);
        s = Apply(ctrl, pad.L1, Controller.L1, s);
        s = Apply(ctrl, pad.R1, Controller.R1, s);
        s = Apply(ctrl, pad.L2, Controller.L2, s);
        s = Apply(ctrl, pad.R2, Controller.R2, s);
        s = Apply(ctrl, pad.L3, Controller.L3, s);
        s = Apply(ctrl, pad.R3, Controller.R3, s);
        s = Apply(ctrl, pad.Start, Controller.Start, s);
        s = Apply(ctrl, pad.Select, Controller.Select, s);
        s = Apply(ctrl, pad.Up, Controller.Up, s);
        s = Apply(ctrl, pad.Down, Controller.Down, s);
        s = Apply(ctrl, pad.Left, Controller.Left, s);
        s = Apply(ctrl, pad.Right, Controller.Right, s);
        return s;
    }

    private static ushort Apply(GameController* ctrl, int[] bindings, ushort bit, ushort s)
    {
        foreach (var binding in bindings)
            if (Pressed(ctrl, binding))
                return (ushort)(s & ~bit);
        return s;
    }

    private static bool Pressed(GameController* ctrl, int binding)
    {
        if (_sdl == null) return false;
        if (binding == LeftTrigger)
            return _sdl.GameControllerGetAxis(ctrl, GameControllerAxis.Triggerleft) > AxisThreshold;
        if (binding == RightTrigger)
            return _sdl.GameControllerGetAxis(ctrl, GameControllerAxis.Triggerright) > AxisThreshold;
        if (IsStickBinding(binding))
        {
            var (axis, positive) = AxisBinding(binding);
            var v = _sdl.GameControllerGetAxis(ctrl, axis);
            return positive ? v > StickThreshold : v < -StickThreshold;
        }

        return _sdl.GameControllerGetButton(ctrl, (GameControllerButton)binding) != 0;
    }

    private static byte AxisToByte(float value)
    {
        var f = Math.Clamp(value, -1.0f, 1.0f);
        return (byte)Math.Clamp((int)MathF.Round((f + 1.0f) * 127.5f), 0, 255);
    }

    public static void SetRumble(byte large, byte small)
    {
        if (_sdl == null || _pad0 == null) return;
        var lo = (ushort)(large * 257);
        var hi = small != 0 ? (ushort)65535 : (ushort)0;
        var duration = large == 0 && small == 0 ? 0u : 500u;
        _sdl.GameControllerRumble(_pad0, lo, hi, duration);
    }

    public static volatile bool SaveStateKey, LoadStateKey;

    private static void OnKeyDown(IKeyboard kb, Key key, int _)
    {
        if (key == Key.F1) _topBarToggle = true;
        if (key == Key.F11) _fullscreenToggle = true;
        // save state (F5) / load state (F8): taken by the game's patches at the next safe point
        if (key == Key.F5) SaveStateKey = true;
        if (key == Key.F8) LoadStateKey = true;

        if (_gameInput && EventBus.HasAnyListeners<KeyboardEvent>())
            EventBus.Dispatch(new KeyboardEvent
            {
                Key = (int)key,
                Pressed = true
            });
    }

    private static void OnKeyUp(IKeyboard kb, Key key, int _)
    {
        if (EventBus.HasAnyListeners<KeyboardEvent>())
            EventBus.Dispatch(new KeyboardEvent
            {
                Key = (int)key,
                Pressed = false
            });
    }

    private static void OnMouseMove(IMouse mouse, Vector2 position)
    {
        TrackLookMotion(position);
        if (_gameInput && EventBus.HasAnyListeners<MouseEvent>())
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Move,
                X = (int)position.X,
                Y = (int)position.Y
            });
    }

    private static void OnMouseDown(IMouse mouse, MouseButton mouseButton)
    {
        if ((MouseFreed || !_gameInput) && (int)mouseButton is >= 0 and < 8)
            _mouseBlocked[(int)mouseButton] = true;
        if (_gameInput && EventBus.HasAnyListeners<MouseEvent>())
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Button,
                Button = MapMouseButton(mouseButton),
                Pressed = true,
                X = (int)mouse.Position.X,
                Y = (int)mouse.Position.Y
            });
    }

    private static void OnMouseUp(IMouse mouse, MouseButton mouseButton)
    {
        if (EventBus.HasAnyListeners<MouseEvent>())
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Button,
                Button = MapMouseButton(mouseButton),
                Pressed = false,
                X = (int)mouse.Position.X,
                Y = (int)mouse.Position.Y
            });
    }

    private static void OnScroll(IMouse mouse, ScrollWheel wheel)
    {
        if (_gameInput)
        {
            if (wheel.Y > 0) Interlocked.Increment(ref _wheelUp);
            else if (wheel.Y < 0) Interlocked.Increment(ref _wheelDown);
        }

        if (_gameInput && EventBus.HasAnyListeners<MouseEvent>())
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Wheel,
                Wheel = (int)wheel.Y,
                X = (int)mouse.Position.X,
                Y = (int)mouse.Position.Y
            });
    }

    private static EvMouseButton MapMouseButton(MouseButton button)
    {
        return button switch
        {
            MouseButton.Left => EvMouseButton.Left,
            MouseButton.Right => EvMouseButton.Right,
            MouseButton.Middle => EvMouseButton.Middle,
            _ => EvMouseButton.None
        };
    }
}

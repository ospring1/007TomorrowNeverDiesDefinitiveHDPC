namespace RecompOne.Runtime.Host;

// Mouse look for games without mouse support: while the hold binding is down (or always), mouse motion is
// turned into a pad stick deflection on port 1. The game sees an analog controller being moved.
public sealed class MouseLook
{
    public static MouseLook Settings { get; set; } = new();

    public bool Enabled { get; set; }

    // "original controls" in the input settings: the game's own controls, no mouse look
    public static readonly Config.Option<bool> OriginalControls = Config.Options.Bool("input.original_controls");

    public bool Active => Enabled && !OriginalControls.Value;

    // multipliers chosen in the input settings
    public static readonly Config.Option<float> AimSensitivity = Config.Options.Float("input.aim_sensitivity", 1f)
        .Normalized(static v => Math.Clamp(v, 0.1f, 4f));
    public static readonly Config.Option<float> TurnSensitivityOption = Config.Options.Float("input.turn_sensitivity", 1f)
        .Normalized(static v => Math.Clamp(v, 0.1f, 4f));

    // binding(s) that activate it, same names as KeyBindings ("MouseRight", "ShiftLeft", "A|B")
    public string Hold { get; set; } = "MouseRight";

    // active all the time instead of only while Hold is down
    public bool Always { get; set; }

    // full deflection at this many pixels per millisecond divided into 1 (higher = faster)
    public float Sensitivity { get; set; } = 1.0f;

    // minimum deflection once the mouse moves, to get past the game's own stick dead zone (0-1)
    public float StickDeadzone { get; set; } = 0.25f;

    // how long mouse motion keeps the stick deflected; covers games that read the pad at 20-30 Hz
    public double SmoothingMs { get; set; } = 45.0;

    public bool InvertY { get; set; }

    // when the hold binding is up, horizontal mouse motion still drives the stick X axis (turning)
    public bool IdleTurn { get; set; }

    // sensitivity used for that turning
    public float TurnSensitivity { get; set; } = 1.0f;

    // drive the right stick instead of the left one
    public bool RightStick { get; set; }

    // hide and lock the cursor while active so motion is never stopped by the screen edge
    public bool CaptureCursor { get; set; } = true;

    // games that read only the digital pad: mouse motion and both controller sticks become d-pad presses,
    // held for a share of the game's frames proportional to the speed (turning, and the sight while the
    // aim button is down). Sensitivity: frames of press per pixel/ms of mouse motion.
    public bool Digital { get; set; }

    // the pad button that means "aiming" for Digital (the sight moves on both axes while it is held)
    public ushort AimButton { get; set; } = Hardware.Controller.R1;

    // while aiming, the d-pad's Up raises the sight (the game lowers it, like a flight stick)
    public bool FlipAimVertical { get; set; }

    // with "original controls" on, L2/R2 from the keyboard become Left/Right while the hold binding is down
    public bool OriginalAimStrafeTurns { get; set; }

    // keyboard buttons ignored while the hold binding is down (e.g. WASD must not move the sight)
    public ushort AimBlockedButtons { get; set; }

    // stick dead zone for the controller sticks in Digital mode (0-1)
    public float PadDeadzone { get; set; } = 0.25f;

    // Digital mode, controller like a PC shooter: the left stick walks (Up/Down held) and strafes (StrafeLeft/
    // StrafeRight held), the right stick turns, and while aiming it moves the sight (natively when the game
    // takes the motion: StickAimSpeed pixels per millisecond at full deflection). Off: the left stick is the
    // d-pad (walk and turn) and the right stick turns.
    public bool FpsSticks { get; set; }
    public ushort StrafeLeft { get; set; } = Hardware.Controller.L2;
    public ushort StrafeRight { get; set; } = Hardware.Controller.R2;
    public float StickAimSpeed { get; set; } = 0.6f;

    // ---- native yaw: a game patch turns the player itself with the mouse (fine steps, no d-pad) ----
    // While NativeYaw is set (by the game, e.g. only in gameplay), horizontal mouse motion is not turned into
    // d-pad presses but collected here (scaled pixels); the game patch takes it once per game frame.
    // set by the game: a sight is open (any sight: the aim button's, an item's such as a laser designator),
    // whatever button opened it; counts as aiming everywhere below
    public static volatile bool SightActive;

    public static volatile bool NativeYaw;
    // the game also takes the vertical motion natively (otherwise it goes through the d-pad)
    public static volatile bool NativePitch;
    private static float _yawPixels;
    private static readonly object YawGate = new();

    private static float _pitchPixels;

    public static void AddYaw(float pixels)
    {
        lock (YawGate) _yawPixels += pixels;
    }

    // vertical mouse motion while aiming (screen pixels, down positive)
    public static void AddPitch(float pixels)
    {
        lock (YawGate) _pitchPixels += pixels;
    }

    public static float TakePitch()
    {
        lock (YawGate)
        {
            var v = _pitchPixels;
            _pitchPixels = 0f;
            return v;
        }
    }

    public static float TakeYaw()
    {
        lock (YawGate)
        {
            var v = _yawPixels;
            _yawPixels = 0f;
            return v;
        }
    }
}
using System.Globalization;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Hardware;
using RecompOne.Runtime.Host;

namespace TomorrowNeverDies;

// Default keyboard/mouse layout for port 1 (used when no settings.json exists or after a reset), in the
// style of PC shooters, on top of the PS1 controls:
//   Cross fire, Circle look-at/open/talk, Square use item (medkit), Triangle + d-pad switch weapon/item,
//   L1 crouch (L1 + move = stealth), R1 sniper mode, L2/R2 strafe, d-pad / left stick move and turn.
//
// WASD only walks (W/S forward/back, A/D strafe). The mouse turns (horizontal motion -> left stick X);
// holding the right button enters sniper mode and mouse motion moves the sight (both stick axes).
// Q/E switch item, wheel and 1/2 switch weapon: macros that hold Triangle and tap a direction.
// While aiming, Q/E lean left/right instead (like PUBG).
public static class DefaultControls
{
    public const string AimButton = "MouseRight";

    public static void Register()
    {
        PortSettings.PrimaryKind = PadKind.Analog;
        PortSettings.PrimaryKeys = static () => new KeyBindings
        {
            Up = "W", Down = "S",         // walk
            L2 = "A", R2 = "D",           // strafe
            Left = "Left", Right = "Right", // keyboard turning (the mouse turns too)
            Cross = "MouseLeft",          // fire
            R1 = AimButton,               // sniper / aim
            L1 = "ControlLeft",           // crouch
            Circle = "F",                 // look at target, open doors, talk
            Square = "X",                 // use item (medkit, armor)
            Triangle = "Tab",             // manual: hold + direction
            L3 = "", R3 = "",
            Start = "Enter",
            Select = "Backspace"
        };
        // the controller's too, before anything below touches the settings (they are created on first use: set
        // at the end, a first boot without settings.json wrote the generic controller layout)
        PortSettings.PrimaryAnalog = PadLayout.Defaults;

        InputMacros.List.Clear();
        InputMacros.Conditional.Clear();
        AddItemCycle("Q", Controller.Down, AimButton); // next item (not while aiming)
        AddItemCycle("E", Controller.Up, AimButton);   // previous item (not while aiming)
        // while aiming Q/E lean left/right (the strafe buttons lean in sniper mode)
        InputMacros.Conditional.Add(new ConditionalBinding { Key = "Q", While = AimButton, Buttons = Controller.L2 });
        InputMacros.Conditional.Add(new ConditionalBinding { Key = "E", While = AimButton, Buttons = Controller.R2 });
        AddSwitch("WheelUp", Controller.Up);    // weapon
        AddSwitch("Number1", Controller.Up);
        AddSwitch("WheelDown", Controller.Down);
        AddSwitch("Number2", Controller.Down);

        MouseLook.Settings = new MouseLook
        {
            Enabled = Environment.GetEnvironmentVariable("TND_MOUSE_AIM") != "0",
            Hold = AimButton,
            IdleTurn = Environment.GetEnvironmentVariable("TND_MOUSE_TURN") != "0",
            Sensitivity = EnvFloat("TND_MOUSE_SENS", 1.0f),
            TurnSensitivity = EnvFloat("TND_MOUSE_TURN_SENS", 0.7f), // tuned by playing: "1.00x" in the settings
            StickDeadzone = EnvFloat("TND_MOUSE_DEADZONE", 0.25f),
            SmoothingMs = EnvFloat("TND_MOUSE_SMOOTH", 45f),
            InvertY = Environment.GetEnvironmentVariable("TND_MOUSE_INVERT") == "1",
            // 007 reads only the digital pad: mouse and both sticks become d-pad presses (sight while aiming,
            // turning otherwise)
            Digital = Environment.GetEnvironmentVariable("TND_MOUSE_ANALOG") != "1",
            AimButton = Controller.R1,
            // original controls: A/D move the sight sideways while aiming (like the arrow keys)
            OriginalAimStrafeTurns = true,
            // W / stick up raise the sight while aiming (the game would lower it)
            FlipAimVertical = Environment.GetEnvironmentVariable("TND_AIM_FLIGHT") != "1",
            // while aiming WASD / arrows / strafe do not move or lean the sight (Q/E still lean)
            AimBlockedButtons = (ushort)(Controller.Up | Controller.Down | Controller.Left | Controller.Right | Controller.L2 | Controller.R2),
            // controller like a shooter: left stick walks/strafes, right stick turns/aims (TND_PAD_CLASSIC=1: the
            // left stick is the d-pad, as before)
            FpsSticks = Environment.GetEnvironmentVariable("TND_PAD_CLASSIC") != "1",
            StickAimSpeed = EnvFloat("TND_PAD_AIM_SPEED", 0.6f)
        };
        PadLayout.Register();
    }

    // hold Triangle, tap the direction while still holding it, then let go; each step spans 2+ frames at 20 fps
    private static void AddSwitch(string trigger, ushort direction, string unless = "")
    {
        InputMacros.List.Add(new InputMacro
        {
            Trigger = trigger,
            Unless = unless,
            Steps =
            [
                (Controller.Triangle, 110),
                ((ushort)(Controller.Triangle | direction), 120),
                (Controller.Triangle, 110)
            ]
        });
    }

    // Triangle opens the weapon list; once it is open, Triangle + Left switches to the item list (the left tab)
    // and Triangle + Up/Down steps through it. A direction sent before the list is open is lost, so the macro
    // holds Triangle alone first (as holding Tab does), then switches to the items and steps once.
    // TND_ITEM_OPEN_MS tunes the wait for the list to open.
    private static readonly int ItemListOpenMs = (int)EnvFloat("TND_ITEM_OPEN_MS", 250f);

    private static void AddItemCycle(string trigger, ushort direction, string unless = "")
    {
        InputMacros.List.Add(new InputMacro
        {
            Trigger = trigger,
            Unless = unless,
            Steps =
            [
                (Controller.Triangle, ItemListOpenMs),                      // open the list
                ((ushort)(Controller.Triangle | Controller.Left), 150),     // switch to the item tab
                (Controller.Triangle, 150),
                ((ushort)(Controller.Triangle | direction), 150),           // step one item
                (Controller.Triangle, 150)
            ]
        });
    }

    private static float EnvFloat(string name, float fallback)
    {
        return float.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var v) ? v : fallback;
    }
}


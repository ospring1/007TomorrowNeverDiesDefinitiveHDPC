using RecompOne.Runtime.Config;
using RecompOne.Runtime.Hardware;
using RecompOne.Runtime.Host;

namespace TomorrowNeverDies;

// Controller layout like a PC/console shooter (port 1, Xbox names; PlayStation in brackets):
//   left stick walk + strafe, right stick turn / move the sight
//   RT [R2] fire (Cross)          LT [L2] aim (R1, sniper mode)
//   A [Cross] look at / open / talk (Circle)   X [Square] use item (Square)
//   B [Circle] crouch (L1)        Y [Triangle] Triangle (the game's own menu combos)
//   LB [L1] items: tap = next item; hold = item list open, d-pad up/down step through it
//   RB [R1] weapons: tap = next weapon; hold = weapon list open, d-pad up/down step through it
//   Start / Back [Options / Share] Start / Select
// The game's weapon and item lists open while Triangle is held (Triangle + Left turns to the item tab,
// Triangle + Up/Down steps): LB/RB play that from one shoulder button.
public static class PadLayout
{
    private const int A = 0, B = 1, X = 2, Y = 3, Back = 4, Start = 6, LeftShoulder = 9, RightShoulder = 10;
    private const int DpadUp = 11, DpadDown = 12, DpadLeft = 13, DpadRight = 14, LeftTrigger = 100, RightTrigger = 101;

    public static GamepadBindings Defaults() => new()
    {
        Cross = [RightTrigger],
        R1 = [LeftTrigger],
        Circle = [A],
        Square = [X],
        Triangle = [Y],
        L1 = [B],
        L2 = [], R2 = [], L3 = [], R3 = [],
        Start = [Start],
        Select = [Back],
        Up = [DpadUp], Down = [DpadDown], Left = [DpadLeft], Right = [DpadRight]
    };

    // the item list needs Triangle held this long before it takes the turn to the item tab
    private static readonly int OpenMs = int.TryParse(Environment.GetEnvironmentVariable("TND_ITEM_OPEN_MS"), out var o) ? o : 250;
    private const int StepMs = 150;
    // a press shorter than this is a tap (next item / weapon)
    private const int TapMs = 300;

    private sealed class Shoulder(int button, bool items)
    {
        public readonly int Button = button;
        public readonly bool Items = items;
        public long Since = -1;     // pressed at (ms), -1 = up
        public bool Stepped;        // the d-pad stepped the list while held
        public bool Blocked;        // pressed while aiming: ignored until released
    }

    private static readonly Shoulder ItemShoulder = new(LeftShoulder, true);
    private static readonly Shoulder WeaponShoulder = new(RightShoulder, false);

    // a tap's sequence still playing after the button came up: (buttons, until ms)
    private static readonly Queue<(ushort Buttons, int Ms)> Tail = new();
    private static long _tailStepStart;

    private static long Now => Environment.TickCount64;

    public static void Register()
    {
        PortSettings.PrimaryAnalog = Defaults;
        InputManager.GamepadLayer = Layer;
    }

    private static ushort Layer(ushort state)
    {
        const ushort dpad = Controller.Up | Controller.Down | Controller.Left | Controller.Right;
        var now = Now;

        // a tap's remaining steps own the triangle and the d-pad until they are done
        if (Tail.Count > 0)
        {
            var (buttons, ms) = Tail.Peek();
            if (now - _tailStepStart >= ms)
            {
                Tail.Dequeue();
                _tailStepStart = now;
                if (Tail.Count == 0) return (ushort)(state | dpad | Controller.Triangle);
                (buttons, _) = Tail.Peek();
            }
            return (ushort)((state | dpad | Controller.Triangle) & ~buttons);
        }

        // while aiming (LT, or any sight open) LB/RB lean left/right: the strafe buttons lean in sniper mode
        var aiming = (state & Controller.R1) == 0 || MouseLook.SightActive;
        if (aiming)
        {
            // (a press made while aiming is no list action, also after the sight closes, until released)
            foreach (var b in new[] { ItemShoulder, WeaponShoulder })
            {
                b.Since = -1;
                if (InputManager.PadDown(b.Button)) b.Blocked = true;
            }
            if (InputManager.PadDown(LeftShoulder)) state &= unchecked((ushort)~Controller.L2);
            if (InputManager.PadDown(RightShoulder)) state &= unchecked((ushort)~Controller.R2);
            return state;
        }

        foreach (var s in new[] { ItemShoulder, WeaponShoulder })
        {
            var down = InputManager.PadDown(s.Button);
            if (!down) s.Blocked = false;
            if (s.Blocked) continue;
            if (down && s.Since < 0)
            {
                s.Since = now;
                s.Stepped = false;
            }
            if (!down && s.Since >= 0)
            {
                var held = now - s.Since;
                s.Since = -1;
                if (!s.Stepped && held < TapMs) StartTap(s, held);
                continue;
            }
            if (!down) continue;

            // held: the list is open (Triangle); the item list takes Triangle + Left once first
            var e = now - s.Since;
            state |= dpad;
            state &= unchecked((ushort)~Controller.Triangle);
            if (s.Items && e < OpenMs) return state;
            if (s.Items && e < OpenMs + StepMs) return (ushort)(state & ~Controller.Left);
            // the physical d-pad only: the left stick's walking also holds Up/Down (walking forward stepped the
            // list, so RB never switched while walking; same as W/S with the keyboard macros)
            var up = InputManager.PadDown(DpadUp);
            var dn = InputManager.PadDown(DpadDown);
            if (up || dn) s.Stepped = true;
            if (up) state &= unchecked((ushort)~Controller.Up);
            if (dn) state &= unchecked((ushort)~Controller.Down);
            return state;
        }
        return state;
    }

    // a quick press: open the list as a hold would, step once (next) and let go
    private static void StartTap(Shoulder s, long held)
    {
        Tail.Clear();
        if (s.Items)
        {
            if (held < OpenMs) Tail.Enqueue((Controller.Triangle, (int)(OpenMs - held)));
            Tail.Enqueue(((ushort)(Controller.Triangle | Controller.Left), StepMs));
            Tail.Enqueue((Controller.Triangle, StepMs));
            Tail.Enqueue(((ushort)(Controller.Triangle | Controller.Down), StepMs));
            Tail.Enqueue((Controller.Triangle, StepMs));
        }
        else
        {
            if (held < 110) Tail.Enqueue((Controller.Triangle, (int)(110 - held)));
            Tail.Enqueue(((ushort)(Controller.Triangle | Controller.Down), 120));
            Tail.Enqueue((Controller.Triangle, 110));
        }
        Tail.Enqueue((0, 120)); // let go before anything else
        _tailStepStart = Now;
    }
}

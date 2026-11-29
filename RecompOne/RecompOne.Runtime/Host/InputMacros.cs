namespace RecompOne.Runtime.Host;

// A key, mouse button or wheel notch that plays a timed sequence of pad buttons (port 1), for games that
// need a button combination where a PC player expects one key (e.g. hold Triangle + Up to switch weapon).
// Each step holds its buttons for Ms milliseconds; keep steps longer than one game frame.
public sealed class InputMacro
{
    // binding name: a key ("D1", "Q"), "MouseLeft"/"MouseRight"/"MouseMiddle", or "WheelUp"/"WheelDown"
    public string Trigger { get; init; } = "";
    public (ushort Buttons, int Ms)[] Steps { get; init; } = [];

    // the macro does not fire while this binding is held (e.g. "MouseRight" to give the key another job
    // while aiming)
    public string Unless { get; init; } = "";
}

// A key that holds pad buttons only while another binding is held (e.g. Q leans left while aiming).
public sealed class ConditionalBinding
{
    public string Key { get; init; } = "";
    public string While { get; init; } = "";
    public ushort Buttons { get; init; }
}

public static class InputMacros
{
    public static List<InputMacro> List { get; } = [];

    public static List<ConditionalBinding> Conditional { get; } = [];

    // presses while a macro is still playing are dropped beyond this many queued ones; 0 = only one at a
    // time (games that open a selection screen on the combo can lock up when it is replayed back to back)
    public static int MaxQueued { get; set; } = 0;

    // pause after each macro so the game sees the buttons released before the next one starts
    public static int GapMs { get; set; } = 120;
}

using System.Numerics;

namespace RecompOne.UI;

//may people be happy! - flaffy
public static class Autohide
{
    private const double CursorIdleMs = 5000.0;
    private const float RevealPixels = 2f;

    private static double _lastActivity;
    private static bool _barShown;

    public static bool CursorHidden { get; private set; }

    // in fullscreen the bar always auto-hides as an overlay, so the game uses the whole screen
    private static bool AutoHiding => InterfaceOptions.AutoHideMenuBar || DisplayOptions.Fullscreen.Value;

    public static bool BarOverlay => AutoHiding && !InterfaceOptions.HideMenuBar;

    public static bool BarVisible => !InterfaceOptions.HideMenuBar && (!AutoHiding || _barShown);

    public static void Update()
    {
        var io = ImGui.GetIO();
        var now = FrameClock.Now;
        if (io.MouseDelta != Vector2.Zero || io.MouseWheel != 0f || io.MouseWheelH != 0f ||
            io.MouseDown[0] || io.MouseDown[1] || io.MouseDown[2])
            _lastActivity = now;

        var menuOpen = ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
        CursorHidden = now - _lastActivity > CursorIdleMs && !menuOpen && !ImGui.IsAnyItemActive();

        // while the cursor is locked for mouse look its position is virtual: it must not reveal the bar or
        // make the interface take the mouse (F1 or Alt free the cursor to reach the menus)
        var captured = RecompOne.Runtime.Host.InputManager.CursorCaptured;
        if (captured && !menuOpen) _barShown = false;

        // fullscreen: the bar never reveals itself; F1 opens and closes it (menu mode), and while it is open
        // the game gets nothing
        if (DisplayOptions.Fullscreen.Value)
        {
            var menuMode = RecompOne.Runtime.Host.InputManager.MenuMode;
            _barShown = menuMode && !InterfaceOptions.HideMenuBar;
            RecompOne.Runtime.Host.InputManager.UiWantsCursor = menuMode || menuOpen;
            RecompOne.Runtime.Host.InputManager.UiBlocksGame = menuMode || menuOpen;
            // in fullscreen the cursor only shows while the F1 menu is open
            CursorHidden = !menuMode && !menuOpen;
            return;
        }

        // the game lets go of the mouse (no capture, no clicks) while the interface is in use: a menu or popup
        // open, a widget under the cursor or being used, or the cursor on the visible menu bar. (ImGui's
        // WantCaptureMouse is no use here: it is also set over the game picture.)
        var overBar = !captured && ImGui.IsMousePosValid() && BarVisible &&
                      io.MousePos.Y - ImGui.GetMainViewport().Pos.Y <= ImGui.GetFrameHeight();
        RecompOne.Runtime.Host.InputManager.UiWantsCursor =
            menuOpen || ImGui.IsAnyItemActive() || (!captured && ImGui.IsAnyItemHovered()) || overBar;

        // a menu, popup or focused window takes the keyboard and the clicks away from the game entirely
        RecompOne.Runtime.Host.InputManager.UiBlocksGame =
            menuOpen || ImGui.IsAnyItemActive() || (!captured && io.WantCaptureKeyboard);

        if (!BarOverlay)
        {
            _barShown = false;
            return;
        }

        var valid = ImGui.IsMousePosValid();
        var y = io.MousePos.Y - ImGui.GetMainViewport().Pos.Y;
        if (CursorHidden || (captured && !menuOpen)) _barShown = false;
        else if (valid && y <= RevealPixels * Theme.Scale) _barShown = true;
        else if (_barShown && !menuOpen && (!valid || y > ImGui.GetFrameHeight())) _barShown = false;
    }
}

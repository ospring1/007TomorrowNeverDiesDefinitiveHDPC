using RecompOne.UI;

namespace TomorrowNeverDies;

// "Saves" in the top menu bar (F1 in fullscreen): save states in numbered slots per level, besides the quick one
// (F5 / F8). Each line shows when the slot was saved; loading an empty slot is disabled.
public static class SavesMenu
{
    public static void Register()
    {
        MenuRegistry.Menu("saves.menu").After("menu.system").Custom(Draw);
    }

    private static void Draw()
    {
        if (!SaveState.Available)
        {
            Ui.Note(Localization.T("saves.unavailable"));
            return;
        }
        Ui.Note(Localization.T("saves.quick_hint"));
        Ui.Separator();
        for (var slot = 1; slot <= SaveState.Slots; slot++)
        {
            var when = SaveState.SlotTime(slot);
            var label = $"{Localization.T("saves.slot")} {slot}   " + (when is { } t ? t.ToString("dd/MM HH:mm:ss") : Localization.T("saves.empty"));
            if (Ui.MenuItem($"{Localization.T("saves.save")}  ·  {label}##save{slot}", null, false, true))
                SaveState.RequestSave(slot);
            if (Ui.MenuItem($"{Localization.T("saves.load")}  ·  {label}##load{slot}", null, false, when != null))
                SaveState.RequestLoad(slot);
            if (slot < SaveState.Slots) Ui.Separator();
        }
    }
}

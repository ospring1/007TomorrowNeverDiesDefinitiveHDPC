using RecompOne.Runtime.Config;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Hle;
using RecompOne.UI;

namespace TomorrowNeverDies;

public static class WidescreenOptions
{
    // display aspect for gameplay (Hor+: more of the world at the sides)
    public static readonly Option<float> Aspect = Options.Float("widescreen.aspect", 16f / 9f)
        .Normalized(static v => Math.Clamp(v, 1f, 3f));

    public static readonly Option<bool> OriginalAspect = Options.Bool("widescreen.original_aspect");

    // menus, title, loading screens and full-frame movies (4:3 art) are stretched to fill the screen
    public static readonly Option<bool> Stretch2D = Options.Bool("widescreen.stretch_2d", true);

    // missions draw a wider screen (no 4:3 culling at the sides, HUD at the screen edges)
    public static readonly Option<bool> WideSpace = Options.Bool("widescreen.wide_space", true);
}

// Widescreen: the runtime renders gameplay into a wider target (the game's 4:3 picture in the middle, the
// margins filled by geometry the game now keeps: WideCull, WideTerrain), keeps 2D boxes such as cutscene bars
// reaching the sides, and stretches screens that have no 3D.
public static class Widescreen
{
    private static readonly (string Label, float Value)[] Presets =
    [
        ("16:10", 16f / 10f),
        ("16:9", 16f / 9f),
        ("21:9", 21f / 9f),
    ];

    public static void Register()
    {
        Event.AddListener<RuntimeReadyEvent>(_ => Apply());
        WidescreenOptions.Aspect.Changed += _ => Apply();
        WidescreenOptions.OriginalAspect.Changed += _ => Apply();
        WidescreenOptions.Stretch2D.Changed += _ => Apply();
        WidescreenOptions.WideSpace.Changed += _ => TomorrowNeverDies.WideSpace.Update();
        TomorrowNeverDies.WideSpace.Register();
        SettingsPages.Page(SettingsPages.Display).Add("widescreen", Draw, 150);
    }

    public static void Apply()
    {
        var wide = !WidescreenOptions.OriginalAspect.Value;
        var aspect = WidescreenOptions.Aspect.Value;
        Display.SourceAspect = 4f / 3f;
        Display.OutputAspect = 4f / 3f;
        Display.TargetAspect = wide ? aspect : 4f / 3f;
        Display.WideAspect = wide && aspect > 4f / 3f + 0.01f ? aspect : 0f;
        GpuHle.Stretch2D = WidescreenOptions.Stretch2D.Value;
        GpuHle.WidenFullWidthBoxes = true;
        TomorrowNeverDies.WideSpace.Update();
    }

    private static void Draw()
    {
        float aspect = WidescreenOptions.Aspect;
        bool original = WidescreenOptions.OriginalAspect;
        var preset = Array.FindIndex(Presets, p => MathF.Abs(p.Value - aspect) < 0.001f);

        string[] items = [Localization.T("widescreen.original"), .. Presets.Select(static p => p.Label), Localization.T("widescreen.custom")];
        var index = original ? 0 : preset >= 0 ? preset + 1 : items.Length - 1;
        if (Ui.Combo(Localization.T("widescreen.aspect"), items[index], items, ref index, Localization.T("widescreen.aspect_hint")))
        {
            if (index == 0)
            {
                WidescreenOptions.OriginalAspect.Value = true;
            }
            else
            {
                if (index <= Presets.Length) WidescreenOptions.Aspect.Value = Presets[index - 1].Value;
                WidescreenOptions.OriginalAspect.Value = false;
            }
        }

        if (!original && preset < 0)
        {
            var custom = aspect;
            if (Ui.Slider(Localization.T("widescreen.custom"), ref custom, 1.34f, 2.5f, "%.3f : 1"))
                WidescreenOptions.Aspect.Value = custom;
        }

        SettingsWidgets.Toggle(WidescreenOptions.Stretch2D, "widescreen.stretch_2d", "widescreen.stretch_2d_hint");
        SettingsWidgets.Toggle(WidescreenOptions.WideSpace, "widescreen.wide_space", "widescreen.wide_space_hint");
    }
}

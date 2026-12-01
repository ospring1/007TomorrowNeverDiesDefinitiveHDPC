
namespace RecompOne.UI;

public static class DisplayPage
{
    private static readonly string[] Backends = ["auto", "gl45", "gl33", "gl21"];

    public static void Register()
    {
        //some games may not need these so make it toglable by the game
        SettingsPages.Page(SettingsPages.Display, "settings.display", 5).WithIcon(FontSet.Desktop)
            .Add("window", DrawWindow, 0)
            .Add("renderer", DrawRenderer, 100)
            .Add("frame_rate", DrawFrameRate, 200, "settings.display.frame_rate",
                static () => Features.FrameInterpolation);
    }

    private static void DrawWindow()
    {
        if (SettingsWidgets.Toggle(DisplayOptions.Fullscreen, "settings.display.fullscreen"))
            HostWindow.SetFullscreen(DisplayOptions.Fullscreen);

        if (SettingsWidgets.Toggle(DisplayOptions.VSync, "settings.display.vsync", "settings.display.vsync_hint"))
            HostWindow.SetVSync(DisplayOptions.VSync);

        // fullscreen refresh rate: the rates the monitor offers at the desktop resolution
        var rates = HostWindow.AvailableRefreshRates();
        var choices = new List<(int, string)> { (0, Localization.T("settings.display.refresh_rate.monitor")) };
        foreach (var r in rates) choices.Add((r, $"{r} Hz"));
        if (DisplayOptions.RefreshRate.Value > 0 && !rates.Contains(DisplayOptions.RefreshRate.Value))
            choices.Add((DisplayOptions.RefreshRate.Value, $"{DisplayOptions.RefreshRate.Value} Hz"));
        using (Ui.Disabled(!DisplayOptions.Fullscreen))
        {
            if (SettingsWidgets.Combo(DisplayOptions.RefreshRate, "settings.display.refresh_rate", choices.ToArray(),
                    "settings.display.refresh_rate_hint"))
                HostWindow.ApplyRefreshRate();
        }
    }

    private static void DrawRenderer()
    {
        if (SettingsWidgets.Slider(DisplayOptions.RenderScale, "settings.display.render_scale", 1, 8, "%dx",
                "settings.display.render_scale_hint"))
            NoticePopup.Show(Localization.T("common.restart_required"));

        var scale = DisplayOptions.RenderScale.Value;
        var lines = GpuHle.LastDisplayH;
        var width = GpuHle.LastDisplayW;
        if (lines > 0)
            Ui.Note(Localization.T("settings.display.render_scale_lines",
                width, lines, width * scale, lines * scale, scale));

        if (scale != GlVram.Scale)
            Ui.Note(Localization.T("settings.display.restart_pending"));

        ImGui.Spacing();

        var backends = Backends.Select(static b => (b, b)).ToArray();
        if (SettingsWidgets.Combo(DisplayOptions.Backend, "settings.display.backend", backends))
            NoticePopup.Show(Localization.T("common.restart_required"));

        Ui.Note(Localization.T("settings.display.backend_running", GpuBackendFactory.Selected));

        ImGui.Spacing();

        if (SettingsWidgets.Toggle(DisplayOptions.TrueColor, "settings.display.true_color", "settings.display.true_color_hint"))
            NoticePopup.Show(Localization.T("common.restart_required"));

        var trueColor = GlVram.TrueColor;
        using (Ui.Disabled(trueColor))
        {
            SettingsWidgets.Toggle(DisplayOptions.Dithering, "settings.display.dithering", "settings.display.dithering_hint");
        }

        ImGui.Spacing();

        var filters = new[]
        {
            (0, Localization.T("settings.display.texture_filter.off")),
            (1, Localization.T("settings.display.texture_filter.world")),
            (2, Localization.T("settings.display.texture_filter.all")),
        };
        SettingsWidgets.Combo(DisplayOptions.TextureFilter, "settings.display.texture_filter", filters,
            "settings.display.texture_filter_hint");

        ImGui.Spacing();
        SettingsWidgets.Toggle(DisplayOptions.HdTextures, "settings.display.hd_textures",
            "settings.display.hd_textures_hint");

        ImGui.Spacing();
        SettingsWidgets.Toggle(DisplayOptions.FmvFill, "settings.display.fmv_fill", "settings.display.fmv_fill_hint");
    }

    private static void DrawFrameRate()
    {
        var available = Interp.Available;
        using (Ui.Disabled(!available))
        {

            // (rates below the game's own are left out: "original" comes right before it)
            var steps = Interp.NativeCeiling > 0
                ? Interp.Steps.Where(s => s == Interp.Native || s >= Interp.NativeCeiling).ToArray()
                : Interp.Steps;
            var index = Math.Max(Array.IndexOf(steps, InterpOptions.TargetFps.Value), 0);

            if (Ui.Slider("##frame-rate", ref index, 0, steps.Length - 1, StepLabel(steps[index]),
                    Localization.T("settings.display.frame_rate_hint")))
            {
                var before = InterpOptions.TargetFps.Value;
                InterpOptions.TargetFps.Value = steps[Math.Clamp(index, 0, steps.Length - 1)];
                HostWindow.RefreshVSync();
                // the game picks its mode at start: crossing between its original rate and a higher one
                if (Interp.NeedsRestart(InterpOptions.TargetFps.Value) && !Interp.NeedsRestart(before))
                    NoticePopup.Show(Localization.T("common.restart_required"));
            }

            ImGui.Spacing();
            var latency = new[]
            {
                (0, Localization.T("settings.display.interp_latency.smooth")),
                (1, Localization.T("settings.display.interp_latency.low")),
            };
            SettingsWidgets.Combo(InterpOptions.Latency, "settings.display.interp_latency", latency,
                "settings.display.interp_latency_hint");
        }

        if (!available)
            Ui.Note(Localization.T("settings.display.frame_rate_needs_native"));
    }

    private static string StepLabel(int fps)
    {
        if (fps == Interp.Native) return Localization.T("settings.display.frame_rate_native");

        var effective = Interp.Resolve(fps, Interp.RefreshRate, Interp.VSync);
        return effective > 0 && effective != fps ? $"{fps} FPS ({effective})" : $"{fps} FPS";
    }
}

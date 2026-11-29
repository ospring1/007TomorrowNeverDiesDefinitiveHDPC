namespace RecompOne.Runtime.Config;

public static class InterfaceOptions
{
    public static readonly Option<string> Language = Options.String("interface.language");
    public static readonly Option<string> Accent = Options.String("interface.accent");
    public static readonly Option<string> Background = Options.String("interface.background");

    public static readonly Option<float> Scale = Options.Float("interface.scale", 1f)
        .Normalized(static v => Math.Clamp(v, 0.5f, 3f));

    public static readonly Option<bool> ShowFps = Options.Bool("interface.show_fps");
    public static readonly Option<bool> HideMenuBar = Options.Bool("interface.hide_menu_bar");
    public static readonly Option<bool> AutoHideMenuBar = Options.Bool("interface.autohide_menu_bar");

    static InterfaceOptions()
    {
        AutoHideMenuBar.Changed += static on =>
        {
            if (on && HideMenuBar) HideMenuBar.Value = false;
        };
        HideMenuBar.Changed += static hide =>
        {
            if (hide && AutoHideMenuBar) AutoHideMenuBar.Value = false;
        };
    }
}

public static class DisplayOptions
{
    public static readonly Option<bool> Fullscreen = Options.Bool("display.fullscreen");
    public static readonly Option<bool> VSync = Options.Bool("display.vsync");

    // fullscreen refresh rate in hz; 0 keeps the monitor's current one
    public static readonly Option<int> RefreshRate = Options.Int("display.refresh_rate", 0)
        .Normalized(static v => Math.Clamp(v, 0, 1000));

    public static readonly Option<int> RenderScale = Options.Int("display.render_scale", 4)
        .Normalized(static v => Math.Clamp(v, 1, 8));

    public static readonly Option<string> Backend = Options.String("display.backend", "auto");

    public static readonly Option<bool> Dithering = Options.Bool("display.dithering", true);
    public static readonly Option<bool> TrueColor = Options.Bool("display.true_color");

    // letterboxed fmvs fill the window
    public static readonly Option<bool> FmvFill = Options.Bool("display.fmv_fill", true);

    // 0 nearest, 1 bilinear on 3d only, 2 bilinear everywhere, 3 sharp (nearest with antialiased texel edges) on 3d
    public static readonly Option<int> TextureFilter = Options.Int("display.texture_filter")
        .Normalized(static v => Math.Clamp(v, 0, 3));

    // duckstation texpage packs from replacements/
    public static readonly Option<bool> HdTextures = Options.Bool("display.hd_textures", true);
}

public static class InputOptions
{
    // control layout shown in the game's button prompts and menus: auto (follows the last device used),
    // keyboard_mouse, xbox, playstation
    public static readonly Option<string> Layout = Options.String("input.layout", "auto");
}
namespace FanControlTrayAppWPF.Visuals;

/// <summary>
/// Canonical glyph strings used across the app.
/// Most entries are Segoe Fluent Icons codepoints; the fan glyph uses the bundled FanFont.ttf.
/// Single source of truth referenced by tray-icon renderers and the XML-overridable
/// <see cref="AppTheme"/> glyph property defaults.
/// Add new entries here rather than scattering raw codepoints through the codebase.
/// </summary>
internal static class GlyphCatalog
{
    // ===========================================================================
    // Generic UI glyphs (defaults for the AppTheme.Glyph* properties; user-overridable via theme.xml)
    // ===========================================================================

    public const string SETTINGS = "\uE713";  // Setting (gear)
    public const string POWER    = "\uE7E8";  // Power
    public const string INFO     = "\uE946";  // Info
    public const string EXIT     = "\uE8BB";  // ChromeClose
    public const string SUN      = "\uE706";  // Brightness (sun, for light theme)
    public const string MOON     = "\uE708";  // QuietHours (crescent moon, for dark theme)
    public const string FAN      = "\U000F1111";  // FanFont.ttf U+F1111

    public const string CURVE_WINDOW = "\uE9E9"; // Equalizer
    public const string ADD = "\uE710"; // Add
    public const string GROUP = "\uE81E"; // Map Layers
    public const string GROUP_ADD = "GROUP_ADD"; // Composite mask resource key
    public const string DELETE = "\uE653"; // Close
    public const string VIEW = "\uED1A"; // View
    public const string HIDE = "\uED1A"; // Hide

    public const string PIN = "\uE718"; // Pin
    public const string PINNED = "\uE840"; // Pinned

    public const string COLLAPSED = "\uE96D"; // Chevron Up Small
    public const string EXPANDED = "\uE96E"; // Chevron Down Small

    // Flyout text glyphs. These are rendered through IconFontFamily in XAML.
    public const string FLYOUT_FAN_GROUP        = "\uF246"; // Folder-like
    public const string FLYOUT_FAN_CONTROL_MODE_MANUAL = "\uE785"; // Unlock
    public const string FLYOUT_FAN_CONTROL_MODE_CURVE  = "\uE72E"; // Lock
    public const string FLYOUT_UNDOCK           = "\uE8A0"; // Undock arrows
    public const string FLYOUT_REDOCK           = "\uE8A2";

    // Flyout undock / redock arrows. DOCK is shown when the flyout is currently docked (click to
    // undock), UNDOCK is shown when it is currently undocked (click to redock). The aliases below
    // are what the XAML DataTrigger toggles between, so the codepoints can be swapped without
    // touching markup.
    public const string DOCK   = "\uE75B";
    public const string UNDOCK = "\uE75A";
    public const string FLYOUT_UNDOCK_ACTION = DOCK;
    public const string FLYOUT_REDOCK_ACTION = UNDOCK;

    // Slider-thumb glyph defaults. Picked from Segoe Fluent Icons so we ship a working catalog
    // without an external font asset.
    public const string CIRCLE  = "\uE91F";  // FullCircleMask
    public const string DIAMOND = "\uEB4B";  // Diamond
    public const string STAR    = "\uE735";  // FavoriteStarFill
    public const string SQUARE  = "\uE003";  // CheckboxFill (square)
    public const string HEART   = "\uEB52";  // HeartFill
}

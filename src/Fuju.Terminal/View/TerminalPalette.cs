using Fuju.Theming;

namespace Fuju.Terminal;

/// <summary>Built-in colour schemes for a terminal view. Use <c>Terminal(session).Theme(TerminalPalette.Nord.Apply)</c>.</summary>
/// <remarks>Only terminal tokens change. The inherited high-contrast theme takes precedence.</remarks>
public sealed class TerminalPalette
{
    private readonly uint _foreground, _background, _cursor, _selection;
    private readonly uint[] _ansi;

    private TerminalPalette(string name, uint foreground, uint background, uint cursor, uint selection, uint[] ansi)
    {
        Name = name;
        _foreground = foreground;
        _background = background;
        _cursor = cursor;
        _selection = selection;
        _ansi = ansi;
    }

    /// <summary>The display name of the scheme.</summary>
    public string Name { get; }

    /// <summary>Derives the terminal colours from an inherited theme, leaving high contrast unchanged.</summary>
    public Theme Apply(Theme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return theme.Variant == ThemeVariant.HighContrast ? theme : theme.With(SetColors);
    }

    private void SetColors(ThemeBuilder builder)
    {
        builder.Set(TerminalTheme.Foreground, Color.Hex(_foreground))
            .Set(TerminalTheme.Background, Color.Hex(_background))
            .Set(TerminalTheme.Cursor, Color.Hex(_cursor))
            .Set(TerminalTheme.Selection, Color.Hex(_selection))
            .Set(TerminalTheme.Search, TerminalTheme.Ansi(3));
        for (int i = 0; i < 16; i++)
            builder.Set(TerminalTheme.Ansi(i), Color.Hex(_ansi[i]));
    }

    /// <summary>All built-in schemes in display order, for use in a palette picker.</summary>
    public static IReadOnlyList<TerminalPalette> All => field ??= Array.AsReadOnly<TerminalPalette>(
    [
        CatppuccinFrappe, CatppuccinLatte, CatppuccinMacchiato, CatppuccinMocha,
        Dracula, GruvboxDark, GruvboxLight, Nord, RosePine, RosePineDawn, RosePineMoon,
        SolarizedDark, SolarizedLight, TokyoNight, TokyoNightDay, TokyoNightMoon, TokyoNightStorm
    ]);

    // Adapted to terminal tokens and ANSI slots 0–15. See NOTICE for sources, changes and licences.

    /// <summary>Catppuccin Frappé.</summary>
    public static TerminalPalette CatppuccinFrappe => field ??= new(
        "Catppuccin Frappé", 0xC6D0F5, 0x303446, 0xF2D5CF, 0x626880,
        [0x51576D, 0xE78284, 0xA6D189, 0xE5C890, 0x8CAAEE, 0xF4B8E4, 0x81C8BE, 0xB5BFE2,
         0x626880, 0xE78284, 0xA6D189, 0xE5C890, 0x8CAAEE, 0xF4B8E4, 0x81C8BE, 0xA5ADCE]);

    /// <summary>Catppuccin Latte.</summary>
    public static TerminalPalette CatppuccinLatte => field ??= new(
        "Catppuccin Latte", 0x4C4F69, 0xEFF1F5, 0xDC8A78, 0xACB0BE,
        [0xBCC0CC, 0xD20F39, 0x40A02B, 0xDF8E1D, 0x1E66F5, 0xEA76CB, 0x179299, 0x5C5F77,
         0xACB0BE, 0xD20F39, 0x40A02B, 0xDF8E1D, 0x1E66F5, 0xEA76CB, 0x179299, 0x6C6F85]);

    /// <summary>Catppuccin Macchiato.</summary>
    public static TerminalPalette CatppuccinMacchiato => field ??= new(
        "Catppuccin Macchiato", 0xCAD3F5, 0x24273A, 0xF4DBD6, 0x5B6078,
        [0x494D64, 0xED8796, 0xA6DA95, 0xEED49F, 0x8AADF4, 0xF5BDE6, 0x8BD5CA, 0xB8C0E0,
         0x5B6078, 0xED8796, 0xA6DA95, 0xEED49F, 0x8AADF4, 0xF5BDE6, 0x8BD5CA, 0xA5ADCB]);

    /// <summary>Catppuccin Mocha.</summary>
    public static TerminalPalette CatppuccinMocha => field ??= new(
        "Catppuccin Mocha", 0xCDD6F4, 0x1E1E2E, 0xF5E0DC, 0x585B70,
        [0x45475A, 0xF38BA8, 0xA6E3A1, 0xF9E2AF, 0x89B4FA, 0xF5C2E7, 0x94E2D5, 0xBAC2DE,
         0x585B70, 0xF38BA8, 0xA6E3A1, 0xF9E2AF, 0x89B4FA, 0xF5C2E7, 0x94E2D5, 0xA6ADC8]);

    /// <summary>Dracula.</summary>
    public static TerminalPalette Dracula => field ??= new(
        "Dracula", 0xF8F8F2, 0x282A36, 0xF8F8F2, 0x44475A,
        [0x21222C, 0xFF5555, 0x50FA7B, 0xF1FA8C, 0xBD93F9, 0xFF79C6, 0x8BE9FD, 0xF8F8F2,
         0x6272A4, 0xFF6E6E, 0x69FF94, 0xFFFFA5, 0xD6ACFF, 0xFF92DF, 0xA4FFFF, 0xFFFFFF]);

    /// <summary>Gruvbox Dark.</summary>
    public static TerminalPalette GruvboxDark => field ??= new(
        "Gruvbox Dark", 0xEBDBB2, 0x282828, 0xEBDBB2, 0x665C54,
        [0x282828, 0xCC241D, 0x98971A, 0xD79921, 0x458588, 0xB16286, 0x689D6A, 0xA89984,
         0x928374, 0xFB4934, 0xB8BB26, 0xFABD2F, 0x83A598, 0xD3869B, 0x8EC07C, 0xEBDBB2]);

    /// <summary>Gruvbox Light.</summary>
    public static TerminalPalette GruvboxLight => field ??= new(
        "Gruvbox Light", 0x3C3836, 0xFBF1C7, 0x3C3836, 0x3C3836,
        [0xFBF1C7, 0xCC241D, 0x98971A, 0xD79921, 0x458588, 0xB16286, 0x689D6A, 0x7C6F64,
         0x928374, 0x9D0006, 0x79740E, 0xB57614, 0x076678, 0x8F3F71, 0x427B58, 0x3C3836]);

    /// <summary>Nord.</summary>
    public static TerminalPalette Nord => field ??= new(
        "Nord", 0xD8DEE9, 0x2E3440, 0xD8DEE9, 0x4C566A,
        [0x3B4252, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x88C0D0, 0xE5E9F0,
         0x4C566A, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x8FBCBB, 0xECEFF4]);

    /// <summary>Rosé Pine.</summary>
    public static TerminalPalette RosePine => field ??= new(
        "Rosé Pine", 0xE0DEF4, 0x191724, 0xE0DEF4, 0x403D52,
        [0x26233A, 0xEB6F92, 0x31748F, 0xF6C177, 0x9CCFD8, 0xC4A7E7, 0xEBBCBA, 0xE0DEF4,
         0x6E6A86, 0xEB6F92, 0x31748F, 0xF6C177, 0x9CCFD8, 0xC4A7E7, 0xEBBCBA, 0xE0DEF4]);

    /// <summary>Rosé Pine Dawn.</summary>
    public static TerminalPalette RosePineDawn => field ??= new(
        "Rosé Pine Dawn", 0x464261, 0xFAF4ED, 0x464261, 0xDFDAD9,
        [0xF2E9E1, 0xB4637A, 0x286983, 0xEA9D34, 0x56949F, 0x907AA9, 0xD7827E, 0x464261,
         0x9893A5, 0xB4637A, 0x286983, 0xEA9D34, 0x56949F, 0x907AA9, 0xD7827E, 0x464261]);

    /// <summary>Rosé Pine Moon.</summary>
    public static TerminalPalette RosePineMoon => field ??= new(
        "Rosé Pine Moon", 0xE0DEF4, 0x232136, 0xE0DEF4, 0x44415A,
        [0x393552, 0xEB6F92, 0x3E8FB0, 0xF6C177, 0x9CCFD8, 0xC4A7E7, 0xEA9A97, 0xE0DEF4,
         0x6E6A86, 0xEB6F92, 0x3E8FB0, 0xF6C177, 0x9CCFD8, 0xC4A7E7, 0xEA9A97, 0xE0DEF4]);

    /// <summary>Solarized Dark.</summary>
    public static TerminalPalette SolarizedDark => field ??= new(
        "Solarized Dark", 0x839496, 0x002B36, 0x93A1A1, 0x586E75,
        [0x073642, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0xEEE8D5,
         0x002B36, 0xCB4B16, 0x586E75, 0x657B83, 0x839496, 0x6C71C4, 0x93A1A1, 0xFDF6E3]);

    /// <summary>Solarized Light.</summary>
    public static TerminalPalette SolarizedLight => field ??= new(
        "Solarized Light", 0x657B83, 0xFDF6E3, 0x586E75, 0x93A1A1,
        [0xEEE8D5, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0x073642,
         0xFDF6E3, 0xCB4B16, 0x93A1A1, 0x839496, 0x657B83, 0x6C71C4, 0x586E75, 0x002B36]);

    /// <summary>Tokyo Night.</summary>
    public static TerminalPalette TokyoNight => field ??= new(
        "Tokyo Night", 0xC0CAF5, 0x1A1B26, 0xC0CAF5, 0x283457,
        [0x15161E, 0xF7768E, 0x9ECE6A, 0xE0AF68, 0x7AA2F7, 0xBB9AF7, 0x7DCFFF, 0xA9B1D6,
         0x414868, 0xFF899D, 0x9FE044, 0xFABA4A, 0x8DB0FF, 0xC7A9FF, 0xA4DAFF, 0xC0CAF5]);

    /// <summary>Tokyo Night Day.</summary>
    public static TerminalPalette TokyoNightDay => field ??= new(
        "Tokyo Night Day", 0x3760BF, 0xE1E2E7, 0x3760BF, 0xB7C1E3,
        [0xB4B5B9, 0xF52A65, 0x587539, 0x8C6C3E, 0x2E7DE9, 0x9854F1, 0x007197, 0x6172B0,
         0xA1A6C5, 0xFF4774, 0x5C8524, 0xA27629, 0x358AFF, 0xA463FF, 0x007EA8, 0x3760BF]);

    /// <summary>Tokyo Night Moon.</summary>
    public static TerminalPalette TokyoNightMoon => field ??= new(
        "Tokyo Night Moon", 0xC8D3F5, 0x222436, 0xC8D3F5, 0x2D3F76,
        [0x1B1D2B, 0xFF757F, 0xC3E88D, 0xFFC777, 0x82AAFF, 0xC099FF, 0x86E1FC, 0x828BB8,
         0x444A73, 0xFF8D94, 0xC7FB6D, 0xFFD8AB, 0x9AB8FF, 0xCAABFF, 0xB2EBFF, 0xC8D3F5]);

    /// <summary>Tokyo Night Storm.</summary>
    public static TerminalPalette TokyoNightStorm => field ??= new(
        "Tokyo Night Storm", 0xC0CAF5, 0x24283B, 0xC0CAF5, 0x2E3C64,
        [0x1D202F, 0xF7768E, 0x9ECE6A, 0xE0AF68, 0x7AA2F7, 0xBB9AF7, 0x7DCFFF, 0xA9B1D6,
         0x414868, 0xFF899D, 0x9FE044, 0xFABA4A, 0x8DB0FF, 0xC7A9FF, 0xA4DAFF, 0xC0CAF5]);
}

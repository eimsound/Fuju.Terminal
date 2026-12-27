using Fuju.Theming;

namespace Fuju.Terminal;

/// <summary>Terminal colour tokens. Override them in the window or subtree theme.</summary>
public static class TerminalTheme
{
    /// <summary>Text without an explicit foreground.</summary>
    public static readonly ColorToken Foreground = ColorToken.DefineAlias(ThemeColors.Foreground);

    /// <summary>The surface behind all image and cell layers.</summary>
    public static readonly ColorToken Background = ColorToken.DefineAlias(ThemeColors.WindowBackground);

    /// <summary>Cursor colour when the application has not set one.</summary>
    public static readonly ColorToken Cursor = ColorToken.DefineAlias(ThemeColors.Foreground);

    /// <summary>Selection overlay tint.</summary>
    public static readonly ColorToken Selection = ColorToken.DefineAlias(ThemeColors.SelectionBackground);

    /// <summary>Search result tint.</summary>
    public static readonly ColorToken Search = ColorToken.DefineAlias(ThemeColors.Caution);

    private static readonly ColorToken[] s_ansi = CreatePalette();

    /// <summary>Colour token for an ANSI index from 0 to 15, with bright colours starting at 8.</summary>
    public static ColorToken Ansi(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, 16u);
        return s_ansi[index];
    }

    private static ColorToken[] CreatePalette()
    {
        // Ours: default ANSI colors for light and dark terminal surfaces.
        ReadOnlySpan<uint> light =
        [
            0x131619, 0xA33037, 0x47652C, 0x865600, 0x225789, 0x72357A, 0x006762, 0xA9ADB0,
            0x555B60, 0xC03B40, 0x51831C, 0xA06A00, 0x206AC5, 0x974BA1, 0x007E80, 0xE9E9E9
        ];
        ReadOnlySpan<uint> dark =
        [
            0x1D1F21, 0xCC6666, 0xB5BD68, 0xF0C674, 0x81A2BE, 0xB294BB, 0x8ABEB7, 0xC5C8C6,
            0x666666, 0xD54E53, 0xB9CA4A, 0xE7C547, 0x7AA6DA, 0xC397D8, 0x70C0B1, 0xEAEAEA
        ];
        var tokens = new ColorToken[16];
        for (int i = 0; i < tokens.Length; i++)
            tokens[i] = ColorToken.Define(Color.Hex(light[i]), Color.Hex(dark[i]), HighContrastRole.WindowText);
        return tokens;
    }
}

/// <summary>The cursor shown over the active cell.</summary>
public enum TerminalCursorShape
{
    /// <summary>Use the shape requested by the program.</summary>
    Automatic,
    /// <summary>A filled cell.</summary>
    Block,
    /// <summary>A vertical bar.</summary>
    Bar,
    /// <summary>A line below the cell.</summary>
    Underline,
    /// <summary>An outlined cell.</summary>
    Hollow
}

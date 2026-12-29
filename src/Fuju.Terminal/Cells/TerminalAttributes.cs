namespace Fuju.Terminal;

/// <summary>What a <see cref="TerminalColor"/> refers to.</summary>
public enum TerminalColorKind : byte
{
    /// <summary>The default text or background colour of the view.</summary>
    Default,
    /// <summary>An entry of the 256-colour palette. Entries 0 to 15 follow <see cref="TerminalTheme.Ansi"/>.</summary>
    Palette,
    /// <summary>A colour given directly.</summary>
    Rgb
}

/// <summary>The colour of a cell's text, background or underline: the default, a palette entry or a direct colour.</summary>
/// <remarks>The default value is <see cref="Default"/>.</remarks>
public readonly struct TerminalColor : IEquatable<TerminalColor>
{
    private readonly uint _value;

    private TerminalColor(TerminalColorKind kind, uint value)
    {
        Kind = kind;
        _value = value;
    }

    /// <summary>The default colour: the view's text colour for text and underlines, no fill for a background.</summary>
    public static TerminalColor Default => default;

    /// <summary>An entry of the 256-colour palette, as SGR 30 to 37, 90 to 97 or <c>38;5;n</c> selects.</summary>
    /// <param name="index">The entry from 0 to 255. Entries 0 to 15 are the ANSI colours of the theme, 16 to 255 the
    /// xterm colour cube and grey ramp.</param>
    public static TerminalColor Palette(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)index, 255u, nameof(index));
        return new(TerminalColorKind.Palette, (uint)index);
    }

    /// <summary>A direct colour, as SGR <c>38;2;r;g;b</c> selects. It does not follow the theme.</summary>
    public static TerminalColor Rgb(byte red, byte green, byte blue) =>
        new(TerminalColorKind.Rgb, (uint)red << 16 | (uint)green << 8 | blue);

    /// <summary>What the colour refers to.</summary>
    public TerminalColorKind Kind { get; }

    /// <summary>The palette entry for <see cref="TerminalColorKind.Palette"/>, otherwise 0.</summary>
    public int Index => Kind == TerminalColorKind.Palette ? (int)_value : 0;

    /// <summary>The opaque colour for <see cref="TerminalColorKind.Rgb"/>, otherwise transparent.</summary>
    public Color Color => Kind == TerminalColorKind.Rgb ? Color.Hex(_value) : default;

    // Opaque ARGB as the engine stores it: zero for the default, the xterm colour for palette entries.
    internal uint Argb => Kind switch
    {
        TerminalColorKind.Palette => 0xFF000000u | PaletteRgb((int)_value),
        TerminalColorKind.Rgb => 0xFF000000u | _value,
        _ => 0
    };

    internal int PaletteIndex => Kind == TerminalColorKind.Palette ? (int)_value : -1;

    internal static TerminalColor FromEngine(uint argb, int index) =>
        index >= 0 ? new(TerminalColorKind.Palette, (uint)index) :
        argb != 0 ? new(TerminalColorKind.Rgb, argb & 0xFFFFFF) : default;

    // Source: xterm's 256-colour palette (16 system colours, a 6x6x6 cube and a 24-step grey ramp).
    // Entries 0 to 15 only need to be non-zero here: the theme supplies them when painting.
    internal static uint PaletteRgb(int index)
    {
        ReadOnlySpan<uint> system =
        [
            0x000000, 0xCD0000, 0x00CD00, 0xCDCD00, 0x0000EE, 0xCD00CD, 0x00CDCD, 0xE5E5E5,
            0x7F7F7F, 0xFF0000, 0x00FF00, 0xFFFF00, 0x5C5CFF, 0xFF00FF, 0x00FFFF, 0xFFFFFF
        ];
        if (index < 16)
            return system[index];
        if (index >= 232)
        {
            uint grey = (uint)(8 + 10 * (index - 232));
            return grey << 16 | grey << 8 | grey;
        }
        int cube = index - 16;
        static uint Level(int value) => value == 0 ? 0u : (uint)(55 + 40 * value);
        return Level(cube / 36) << 16 | Level(cube / 6 % 6) << 8 | Level(cube % 6);
    }

    /// <inheritdoc/>
    public bool Equals(TerminalColor other) => (byte)Kind == (byte)other.Kind && _value == other._value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is TerminalColor other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine((byte)Kind, _value);

    /// <summary>Whether two colours are the same.</summary>
    public static bool operator ==(TerminalColor left, TerminalColor right) => left.Equals(right);

    /// <summary>Whether two colours differ.</summary>
    public static bool operator !=(TerminalColor left, TerminalColor right) => !left.Equals(right);

    /// <inheritdoc/>
    public override string ToString() => Kind switch
    {
        TerminalColorKind.Palette => $"Palette({_value})",
        TerminalColorKind.Rgb => $"#{_value:X6}",
        _ => "Default"
    };
}

/// <summary>Text styles of a terminal cell, as SGR selects them.</summary>
[Flags]
public enum TerminalTextStyle
{
    /// <summary>No style.</summary>
    None = 0,
    /// <summary>Bold text (SGR 1).</summary>
    Bold = 1,
    /// <summary>Italic text (SGR 3).</summary>
    Italic = 2,
    /// <summary>Faint text, drawn at half opacity (SGR 2).</summary>
    Faint = 4,
    /// <summary>Blinking text (SGR 5). A row view draws it steadily.</summary>
    Blink = 8,
    /// <summary>Text and background colours swapped (SGR 7).</summary>
    Inverse = 16,
    /// <summary>Text that is not drawn but is still copied (SGR 8).</summary>
    Invisible = 32,
    /// <summary>A line through the text (SGR 9).</summary>
    Strikethrough = 64,
    /// <summary>A line above the text (SGR 53).</summary>
    Overline = 128
}

/// <summary>The underline of a terminal cell, as SGR 4 and its subparameters select it.</summary>
public enum TerminalUnderline
{
    /// <summary>No underline.</summary>
    None,
    /// <summary>A single line (SGR 4).</summary>
    Single,
    /// <summary>Two lines (SGR 21 or 4:2).</summary>
    Double,
    /// <summary>A wavy line (SGR 4:3).</summary>
    Curly,
    /// <summary>A dotted line (SGR 4:4).</summary>
    Dotted,
    /// <summary>A dashed line (SGR 4:5).</summary>
    Dashed
}

/// <summary>The colours and styles of a terminal cell.</summary>
/// <remarks>The default value draws plain text in the default colours.</remarks>
public readonly struct TerminalAttributes : IEquatable<TerminalAttributes>
{
    /// <summary>The text colour.</summary>
    public TerminalColor Foreground { get; init; }

    /// <summary>The background colour.</summary>
    public TerminalColor Background { get; init; }

    /// <summary>The underline colour. The default follows the text colour.</summary>
    public TerminalColor UnderlineColor { get; init; }

    /// <summary>The text styles.</summary>
    public TerminalTextStyle Style { get; init; }

    /// <summary>The underline.</summary>
    public TerminalUnderline Underline { get; init; }

    /// <inheritdoc/>
    public bool Equals(TerminalAttributes other) => Foreground == other.Foreground && Background == other.Background &&
        UnderlineColor == other.UnderlineColor && (int)Style == (int)other.Style && (int)Underline == (int)other.Underline;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is TerminalAttributes other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Foreground, Background, UnderlineColor, (int)Style, (int)Underline);

    /// <summary>Whether two sets of attributes are the same.</summary>
    public static bool operator ==(TerminalAttributes left, TerminalAttributes right) => left.Equals(right);

    /// <summary>Whether two sets of attributes differ.</summary>
    public static bool operator !=(TerminalAttributes left, TerminalAttributes right) => !left.Equals(right);
}

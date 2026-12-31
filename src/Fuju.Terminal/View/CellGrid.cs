using System.Text;
using Fuju.Graphics;
using Fuju.Typography;

namespace Fuju.Terminal;

// The cell metrics, fonts and colour rules shared by every row a view paints.
// A terminal view and a row view each own one, so both draw cells the same way.
internal sealed class CellGrid
{
    internal readonly GlyphBuffer Buffer = new();
    internal readonly FontId[] Faces = new FontId[4];
    // One scratch buffer serves all shaping runs.
    internal readonly CellText Scratch = new();
    internal InheritedFont Font;
    internal float Width = 8, Height = 16, Baseline;
    // Device pixels per logical pixel, set when the view paints: a window that only changes it lays nothing out.
    internal float Scale = 1;

    private const float MinCell = 0.1f; // A cell always has a size to divide by.

    // Colours the program set on the engine: palette entries, default foreground and background.
    internal uint PaletteOverrides;
    internal uint? Foreground, Background;

    // Returns whether the cell size or the font changed, which invalidates shaped rows.
    internal bool Measure(LayoutPass pass, InheritedFont font)
    {
        var system = pass.TextSystem;
        var previous = Font;
        float previousWidth = Width, previousHeight = Height;
        Font = font;
        Faces[0] = Font.Font;
        Faces[1] = Font.FontWith(system, 700, Font.IsItalic);
        Faces[2] = Font.FontWith(system, Font.Weight, true);
        Faces[3] = Font.FontWith(system, 700, true);
        Shape(system, "M", 0);
        var metrics = system.GetFontMetrics(Font.Font, Font.Size);
        float natural = metrics.Ascent + metrics.Descent;
        Width = Math.Max(MinCell, Buffer.RunWidths[0] + Font.LetterSpacing);
        Height = Math.Max(MinCell, Math.Max(natural,
            float.IsNaN(Font.LineHeight) ? natural + metrics.LineGap : Font.LineHeight));
        Baseline = (Height - natural) / 2 + metrics.Ascent;
        return Font.Font != previous.Font || Font.Size != previous.Size ||
            Font.Weight != previous.Weight || Font.IsItalic != previous.IsItalic ||
            !Equals(Font.Features, previous.Features) || Font.Language != previous.Language ||
            previousWidth != Width || previousHeight != Height;
    }

    internal void Shape(ITextSystem system, ReadOnlySpan<char> text, int face, GlyphBuffer? buffer = null)
    {
        buffer ??= Buffer;
        buffer.Clear();
        system.ShapeRun(text, new ShapingRun(0, text.Length, Faces[face], Font.Size, 0,
            Font.Language, Font.Features ?? FontFeatures.NoLigatures), buffer);
    }

    internal Color DefaultColor(PaintContext context, bool background)
    {
        if (context.Theme.Variant == Theming.ThemeVariant.HighContrast)
            return context.Theme.Get(background ? TerminalTheme.Background : TerminalTheme.Foreground);
        if (background)
            return Background is { } bg ? Color.Argb(bg) : context.Theme.Get(TerminalTheme.Background);
        return Foreground is { } fg ? Color.Argb(fg) : context.Foreground;
    }

    internal Color Resolve(PaintContext context, uint argb, int index, Color fallback)
    {
        if (context.Theme.Variant == Theming.ThemeVariant.HighContrast)
            return fallback;
        if ((uint)index < 16 && (PaletteOverrides & (1u << index)) == 0)
            return context.Theme.Get(TerminalTheme.Ansi(index));
        return argb == 0 ? fallback : Color.Argb(argb);
    }

    internal Color CellColor(PaintContext context, in EngineCell cell, bool background) =>
        background != ((cell.Style & EngineStyle.Inverse) != 0)
            ? Resolve(context, cell.Background, cell.BackgroundIndex, DefaultColor(context, true))
            : Resolve(context, cell.Foreground, cell.ForegroundIndex, DefaultColor(context, false));

    internal Color InkColor(PaintContext context, in EngineCell cell)
    {
        var color = CellColor(context, cell, false);
        return (cell.Style & EngineStyle.Faint) != 0 ? color.WithAlpha(color.A * 0.5f) : color;
    }

    internal void Decorate(PaintContext context, in EngineCell cell, int column, int columns, Color color, float limit)
    {
        float left = column * Width;
        float width = Math.Min(columns * Width, limit - left);
        if (width <= 0)
            return;
        float thickness = Math.Max(1, 1 / Scale);
        if ((cell.Style & EngineStyle.Overline) != 0)
            context.FillRect(new Rect(left, 0, width, thickness), color);
        if ((cell.Style & EngineStyle.Strikethrough) != 0)
            context.FillRect(new Rect(left, Height / 2, width, thickness), color);
        if (cell.Underline == EngineUnderline.None)
            return;

        color = Resolve(context, cell.UnderlineColor, cell.UnderlineIndex, color).WithAlpha(color.A);
        float y = Math.Min(Height - thickness, Baseline + thickness);
        if (cell.Underline is EngineUnderline.Dotted or EngineUnderline.Dashed)
        {
            const int maxDashes = 512;
            float dash = cell.Underline == EngineUnderline.Dotted ? thickness : 4 * thickness;
            float step = Math.Max(dash + 2 * thickness, width / maxDashes);
            for (int i = 0; i < maxDashes && i * step < width; i++)
            {
                float x = i * step;
                context.FillRect(new Rect(left + x, y, Math.Min(dash, width - x), thickness), color);
            }
            return;
        }
        if (cell.Underline == EngineUnderline.Double && Height >= 3 * thickness)
        {
            y = Math.Min(y, Height - 3 * thickness);
            context.FillRect(new Rect(left, y + 2 * thickness, width, thickness), color);
        }
        context.DrawUnderline(left, y, width, thickness, color, cell.Underline == EngineUnderline.Curly);
    }
}

// Preserve UTF-16 to column correspondence across surrogate pairs, combining marks and wide cells.
internal sealed class CellText
{
    private char[] _text = [];
    private int[] _columns = [];
    internal int Length { get; private set; }
    internal ReadOnlySpan<char> Text => _text.AsSpan(0, Length);
    internal int Column(int index) => _columns[index];

    internal void Clear() => Length = 0;

    internal void Append(EngineRow row, int x) => Append(row.Cells, row.Scalars, x);

    // Scalars holds the clusters of cells whose count is not zero, the base scalar included.
    internal void Append(ReadOnlySpan<EngineCell> cells, ReadOnlySpan<uint> scalars, int x)
    {
        ref readonly var cell = ref cells[x];
        if (cell.Width is EngineWidth.SpacerHead or EngineWidth.SpacerTail)
            return;
        if (cell.IsImagePlaceholder || cell.Scalar == 0 || (cell.Style & EngineStyle.Invisible) != 0)
            Append(' ', x);
        else if (cell.Count == 0)
            Append(cell.Scalar, x);
        else
            foreach (uint scalar in scalars.Slice(cell.First, cell.Count))
                Append(scalar, x);
    }

    private void Append(uint scalar, int x)
    {
        if (_text.Length < Length + 2)
        {
            Array.Resize(ref _text, Math.Max(64, Length * 2 + 2));
            Array.Resize(ref _columns, _text.Length);
        }
        var rune = scalar != 0x10EEEE && Rune.TryCreate(scalar, out var valid) ? valid : Rune.ReplacementChar;
        int count = rune.EncodeToUtf16(_text.AsSpan(Length));
        _columns.AsSpan(Length, count).Fill(x);
        Length += count;
    }
}

// The glyphs of one row of cells, shaped once per change and painted every frame.
internal sealed class CellLine
{
    private ShapedGlyph[] _glyphs = [];
    private int _count;

    internal void Shape(CellGrid grid, ITextSystem system, ReadOnlySpan<EngineCell> cells, ReadOnlySpan<uint> scalars)
    {
        _count = 0;
        var text = grid.Scratch;
        for (int x = 0; x < cells.Length;)
        {
            ref readonly var cell = ref cells[x];
            if (!NeedsGlyph(cell))
            {
                x++;
                continue;
            }

            int face = (int)cell.Style & 3;
            text.Clear();
            do
                text.Append(cells, scalars, x++);
            while (x < cells.Length && SameInk(cell, cells[x]) && NeedsGlyph(cells[x]));

            grid.Shape(system, text.Text, face);
            var glyphs = grid.Buffer.Glyphs;
            if (_glyphs.Length < _count + glyphs.Length)
                Array.Resize(ref _glyphs, Math.Max(_count + glyphs.Length, _glyphs.Length * 2));

            int? last = null;
            float origin = 0;
            foreach (var glyph in glyphs)
            {
                int column = text.Column(glyph.Cluster);
                if (column != last)
                {
                    origin = glyph.X;
                    last = column;
                }
                _glyphs[_count++] = glyph with { X = column * grid.Width + glyph.X - origin, Cluster = column };
            }
        }

        static bool NeedsGlyph(in EngineCell cell) =>
            (cell.Scalar > 32 || cell.Count > 0) && !cell.IsImagePlaceholder && !TerminalSymbols.Contains(cell.Scalar) &&
            (cell.Style & EngineStyle.Invisible) == 0;
    }

    // Blinking cells are drawn only while lit. Decorations stop at the limit.
    internal void PaintText(CellGrid grid, PaintContext context, ReadOnlySpan<EngineCell> cells, bool lit, float limit)
    {
        int g = 0;
        for (int x = 0; x < cells.Length;)
        {
            int start = x++;
            ref readonly var cell = ref cells[start];
            if (!IsShown(cell) || TerminalSymbols.Contains(cell.Scalar))
                continue;
            while (x < cells.Length && SameInk(cell, cells[x]))
                x++;
            int first = g;
            while (g < _count && _glyphs[g].Cluster < x)
                g++;
            if (IsLit(cell) && g != first)
                context.DrawGlyphs(_glyphs.AsSpan(first, g - first), new Point(0, grid.Baseline), grid.Font.Size,
                    grid.InkColor(context, cell));
        }

        // A decoration is one line under all cells that share it, whatever is drawn in them.
        for (int x = 0; x < cells.Length;)
        {
            int start = x++;
            ref readonly var cell = ref cells[start];
            if (!IsShown(cell) || (cell.Underline == EngineUnderline.None && (cell.Style & Lines) == 0))
                continue;
            while (x < cells.Length && IsShown(cells[x]) && SameColor(cell, cells[x]) &&
                ((cell.Style ^ cells[x].Style) & (Lines | EngineStyle.Faint | EngineStyle.Blink)) == 0)
                x++;
            if (IsLit(cell))
                grid.Decorate(context, cell, start, x - start, grid.InkColor(context, cell), limit);
        }

        bool IsLit(in EngineCell cell) => lit || (cell.Style & EngineStyle.Blink) == 0;
        static bool IsShown(in EngineCell cell) => !cell.IsImagePlaceholder && (cell.Style & EngineStyle.Invisible) == 0;
    }

    private const EngineStyle Lines = EngineStyle.Overline | EngineStyle.Strikethrough;

    // RTL clusters may run backwards within a draw, never across its ink boundary.
    private static bool SameInk(in EngineCell a, in EngineCell b) => !b.IsImagePlaceholder &&
        !TerminalSymbols.Contains(b.Scalar) && a.Style == b.Style && SameColor(a, b);

    private static bool SameColor(in EngineCell a, in EngineCell b) => ((a.Style ^ b.Style) & EngineStyle.Inverse) == 0 &&
        a.Foreground == b.Foreground && a.ForegroundIndex == b.ForegroundIndex && a.Underline == b.Underline &&
        a.UnderlineColor == b.UnderlineColor && a.UnderlineIndex == b.UnderlineIndex &&
        ((a.Style & EngineStyle.Inverse) == 0 ||
         (a.Background == b.Background && a.BackgroundIndex == b.BackgroundIndex));
}

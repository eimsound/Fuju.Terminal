using System.Runtime.InteropServices;
using System.Text;
using Fuju.Graphics;
using Fuju.Typography;

namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    // One scratch buffer serves all shaping runs. Preserve UTF-16 to column
    // correspondence across surrogate pairs, combining marks and wide cells.
    private readonly CellText _scratch = new();
    private readonly TerminalSymbols _symbols = new();

    private sealed class CellText
    {
        private char[] _text = [];
        private int[] _columns = [];
        internal int Length { get; private set; }
        internal ReadOnlySpan<char> Text => _text.AsSpan(0, Length);
        internal int Column(int index) => _columns[index];

        internal void Clear() => Length = 0;

        internal void Append(EngineRow row, int x)
        {
            ref readonly var cell = ref row.Cells[x];
            if (cell.Width is EngineWidth.SpacerHead or EngineWidth.SpacerTail)
                return;
            if (cell.IsImagePlaceholder || cell.Scalar == 0 || (cell.Style & EngineStyle.Invisible) != 0)
                Append(' ', x);
            else if (cell.Count == 0)
                Append(cell.Scalar, x);
            else
                foreach (uint scalar in row.Grapheme(x))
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

    private Color DefaultColor(PaintContext context, bool background)
    {
        if (context.Theme.Variant == Theming.ThemeVariant.HighContrast)
            return context.Theme.Get(background ? TerminalTheme.Background : TerminalTheme.Foreground);
        if (background)
            return Frame.BackgroundOverride ? Color.Argb(Frame.Background) : context.Theme.Get(TerminalTheme.Background);
        return Frame.ForegroundOverride ? Color.Argb(Frame.Foreground) : context.Foreground;
    }

    private Color Resolve(PaintContext context, uint argb, int index, Color fallback)
    {
        if (context.Theme.Variant == Theming.ThemeVariant.HighContrast)
            return fallback;
        if ((uint)index < 16 && (Frame.PaletteOverrides & (1u << index)) == 0)
            return context.Theme.Get(TerminalTheme.Ansi(index));
        return argb == 0 ? fallback : Color.Argb(argb);
    }

    private Color CellColor(PaintContext context, in EngineCell cell, bool background) =>
        background != ((cell.Style & EngineStyle.Inverse) != 0)
            ? Resolve(context, cell.Background, cell.BackgroundIndex, DefaultColor(context, true))
            : Resolve(context, cell.Foreground, cell.ForegroundIndex, DefaultColor(context, false));

    private sealed class RowNode(TerminalNode owner, int y, bool background) : Node
    {
        // A synchronized release or another attachment's capture can give us
        // every row. Compare the cells and their out-of-line combining marks
        // before invalidating either plane.
        private EngineCell[] _cells = [];
        private uint[] _marks = [];
        private ShapedGlyph[] _glyphs = [];
        private int _count;
        private bool _dirty = true;
        internal bool Blinks { get; private set; }

        internal void Dirty()
        {
            _dirty = true;
            InvalidatePaint();
        }

        protected override void PaintContent(PaintContext context)
        {
            var row = owner.Frame.Rows[y];
            if (background)
            {
                PaintBackground(context, row.Cells);
                return;
            }
            if (_dirty)
            {
                ShapeRow(row);
                _dirty = false;
            }
            PaintText(context, row.Cells);
        }

        private void PaintBackground(PaintContext context, ReadOnlySpan<EngineCell> cells)
        {
            for (int x = 0; x < cells.Length;)
            {
                ref readonly var cell = ref cells[x];
                int start = x++;
                if (cell.Background == 0 && (cell.Style & EngineStyle.Inverse) == 0)
                    continue;

                Color color = owner.CellColor(context, cell, true);
                while (x < cells.Length && (cells[x].Background != 0 || (cells[x].Style & EngineStyle.Inverse) != 0)
                    && owner.CellColor(context, cells[x], true) == color)
                    x++;
                context.FillRect(new Rect(start * owner._width, 0, (x - start) * owner._width, owner._height), color);
            }
        }

        private void ShapeRow(EngineRow row)
        {
            _count = 0;
            var text = owner._scratch;
            var cells = row.Cells;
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
                    text.Append(row, x++);
                while (x < cells.Length && SameInk(cell, cells[x]) && NeedsGlyph(cells[x]));

                owner.Shape(WindowHost!.TextSystem, text.Text, face);
                var glyphs = owner._buffer.Glyphs;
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
                    _glyphs[_count++] = glyph with { X = column * owner._width + glyph.X - origin, Cluster = column };
                }
            }

            static bool NeedsGlyph(in EngineCell cell) =>
                (cell.Scalar > 32 || cell.Count > 0) && !cell.IsImagePlaceholder && !TerminalSymbols.Contains(cell.Scalar) &&
                (cell.Style & EngineStyle.Invisible) == 0;
        }

        private void PaintText(PaintContext context, ReadOnlySpan<EngineCell> cells)
        {
            int g = 0;
            for (int x = 0; x < cells.Length;)
            {
                int start = x++;
                ref readonly var cell = ref cells[start];
                if (cell.IsImagePlaceholder || (cell.Style & EngineStyle.Invisible) != 0)
                    continue;
                Color color = owner.CellColor(context, cell, false);
                if ((cell.Style & EngineStyle.Faint) != 0)
                    color = color.WithAlpha(color.A * 0.5f);
                bool visible = owner._lit || (cell.Style & EngineStyle.Blink) == 0;
                if (TerminalSymbols.Contains(cell.Scalar))
                {
                    if (visible)
                        owner._symbols.Paint(context, cell.Scalar, start * owner._width, owner._width, owner._height, color);
                }
                else
                {
                    while (x < cells.Length && SameInk(cell, cells[x]))
                        x++;
                    int first = g;
                    while (g < _count && _glyphs[g].Cluster < x)
                        g++;
                    if (visible && g != first)
                        context.DrawGlyphs(_glyphs.AsSpan(first, g - first), new Point(0, owner._baseline), owner._font.Size, color);
                }
                if (visible)
                    owner.Decorate(context, cell, start, x - start, color);
            }
        }

        // RTL clusters may run backwards within a draw, never across its ink boundary.
        private static bool SameInk(in EngineCell a, in EngineCell b) => !b.IsImagePlaceholder &&
            !TerminalSymbols.Contains(b.Scalar) && a.Style == b.Style && a.Foreground == b.Foreground &&
            a.ForegroundIndex == b.ForegroundIndex && a.Underline == b.Underline &&
            a.UnderlineColor == b.UnderlineColor && a.UnderlineIndex == b.UnderlineIndex &&
            ((a.Style & EngineStyle.Inverse) == 0 ||
             (a.Background == b.Background && a.BackgroundIndex == b.BackgroundIndex));

        internal bool Changed(EngineRow row)
        {
            var cells = row.Cells;
            bool same = MemoryMarshal.AsBytes(cells).SequenceEqual(MemoryMarshal.AsBytes(_cells.AsSpan()));
            if (same)
            {
                int x = 0;
                for (; x < cells.Length; x++)
                {
                    ref readonly var cell = ref cells[x];
                    if (cell.Count != 0 && !row.Grapheme(x).SequenceEqual(_marks.AsSpan(cell.First, cell.Count)))
                        break;
                }
                if (x == cells.Length)
                    return false;
            }

            if (_cells.Length != cells.Length)
                _cells = new EngineCell[cells.Length];
            cells.CopyTo(_cells);
            int length = cells[^1].First + cells[^1].Count;
            if (_marks.Length < length)
                _marks = new uint[length];
            Blinks = false;
            for (int x = 0; x < cells.Length; x++)
            {
                ref readonly var cell = ref cells[x];
                Blinks |= (cell.Style & EngineStyle.Blink) != 0;
                if (cell.Count != 0)
                    row.Grapheme(x).CopyTo(_marks.AsSpan(cell.First));
            }
            return true;
        }
    }

    private void Decorate(PaintContext context, in EngineCell cell, int column, int columns, Color color)
    {
        float left = column * _width;
        float width = Math.Min(columns * _width, _viewport.Width - left);
        if (width <= 0)
            return;
        float thickness = Math.Max(1, MathF.Round(_scale)) / _scale;
        if ((cell.Style & EngineStyle.Overline) != 0)
            context.FillRect(new Rect(left, 0, width, thickness), color);
        if ((cell.Style & EngineStyle.Strikethrough) != 0)
            context.FillRect(new Rect(left, _height / 2, width, thickness), color);
        if (cell.Underline == EngineUnderline.None)
            return;

        color = Resolve(context, cell.UnderlineColor, cell.UnderlineIndex, color).WithAlpha(color.A);
        float y = Math.Min(_height - thickness, _baseline + thickness);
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
        if (cell.Underline == EngineUnderline.Double && _height >= 3 * thickness)
        {
            y = Math.Min(y, _height - 3 * thickness);
            context.FillRect(new Rect(left, y + 2 * thickness, width, thickness), color);
        }
        context.DrawUnderline(left, y, width, thickness, color, cell.Underline == EngineUnderline.Curly);
    }
}

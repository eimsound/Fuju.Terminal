using System.Text;

namespace Fuju.Terminal;

/// <summary>
/// One row of terminal cells: a grapheme cluster, a width and attributes in each column. A
/// <see cref="TerminalRowsNode"/> draws rows as a terminal view does.
/// </summary>
/// <remarks>
/// <para>
/// Rows are immutable. Build them with <see cref="TerminalRowBuilder"/>, or lay out terminal output with
/// <see cref="FromOutput(ReadOnlySpan{char}, int)"/>.
/// </para>
/// <para>
/// A wide character takes two columns: its own, with width 2, and the next, with width 0. A row whose next wide
/// character did not fit ends with an empty column of width 0 before the character continues on the next row.
/// </para>
/// </remarks>
public sealed class TerminalRow
{
    private static readonly TerminalRow s_empty = new([], [], false);
    private readonly EngineCell[] _cells;
    private readonly uint[] _scalars;

    internal TerminalRow(EngineCell[] cells, uint[] scalars, bool continuation)
    {
        _cells = cells;
        _scalars = scalars;
        IsContinuation = continuation;
    }

    internal ReadOnlySpan<EngineCell> Cells => _cells;
    internal ReadOnlySpan<uint> Scalars => _scalars;

    /// <summary>The number of columns.</summary>
    public int Columns => _cells.Length;

    /// <summary>
    /// Whether the row continues the previous one, which ran out of columns. Copied text joins a continuation row to
    /// the row before it without a line break.
    /// </summary>
    public bool IsContinuation { get; }

    /// <summary>The number of columns the cell at a column takes: 1, 2 for a wide character, or 0 for the column a
    /// wide character covers and for an empty column left at the end of a row by a wide character that did not fit.</summary>
    /// <param name="column">The column, from 0.</param>
    public int GetWidth(int column) => Cell(column).Width switch
    {
        EngineWidth.Wide => 2,
        EngineWidth.Narrow => 1,
        _ => 0
    };

    /// <summary>The colours and styles of the cell at a column.</summary>
    /// <param name="column">The column, from 0.</param>
    public TerminalAttributes GetAttributes(int column) => Cell(column).Attributes;

    /// <summary>The grapheme cluster of the cell at a column, or an empty string for an empty cell and a column of
    /// width 0. Text with <see cref="TerminalTextStyle.Invisible"/> is returned as it is.</summary>
    /// <param name="column">The column, from 0.</param>
    public string GetText(int column)
    {
        var builder = new StringBuilder();
        AppendCell(builder, Cell(column));
        return builder.ToString();
    }

    /// <summary>The text this row copies as: trailing blanks are dropped, as a terminal's copy drops them.</summary>
    public override string ToString() => Join([this]);

    /// <summary>
    /// The text rows copy as, the same as a terminal copies the same rows: a line break before each row that is not
    /// a continuation, blanks at the end of each line and blank lines at the end dropped, and wide characters once.
    /// </summary>
    /// <param name="rows">The rows, in order.</param>
    public static string Join(IReadOnlyList<TerminalRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var builder = new StringBuilder();
        if (rows.Count > 0)
            AppendText(builder, rows, 0, 0, rows.Count - 1, rows[^1].Columns);
        return builder.ToString();
    }

    /// <summary>
    /// Changes the attributes of the cells that a range of the rows' copied text comes from, as to mark a search match
    /// found in <see cref="Join"/>'s text.
    /// </summary>
    /// <param name="rows">The rows, in order.</param>
    /// <param name="start">Where the range starts in the text <see cref="Join"/> gives for <paramref name="rows"/>, in
    /// UTF-16 code units.</param>
    /// <param name="length">The length of the range in UTF-16 code units.</param>
    /// <param name="change">Gives a cell's new attributes from its current ones.</param>
    /// <returns>The rows in a new array: a changed copy of each row with a cell in the range, and the same object for
    /// each other row.</returns>
    /// <remarks>
    /// <para>
    /// A range that starts or ends inside a cell's text, as inside a grapheme cluster or a surrogate pair, takes the
    /// whole cell, and a wide character's change covers both its columns. A space the text has for blanks between
    /// words comes from the blank cell it stands for. Line breaks have no cells. The part of a range past the end of
    /// the text changes nothing.
    /// </para>
    /// <para>Each call reads the text from the first row to the end of the range and copies the rows it changes. To
    /// mark many matches, pass them all to
    /// <see cref="WithAttributes(IReadOnlyList{TerminalRow}, ReadOnlySpan{ValueTuple{int, int}}, Func{TerminalAttributes, TerminalAttributes})"/>
    /// in one call: one call per match costs about as much as reading the text once for each.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="start"/> or <paramref name="length"/> is
    /// negative.</exception>
    public static TerminalRow[] WithAttributes(IReadOnlyList<TerminalRow> rows, int start, int length,
        Func<TerminalAttributes, TerminalAttributes> change)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return WithAttributes(rows, [(start, length)], change);
    }

    /// <summary>
    /// Changes the attributes of the cells that ranges of the rows' copied text come from, as to mark all the search
    /// matches found in <see cref="Join"/>'s text, in one pass over the text.
    /// </summary>
    /// <param name="rows">The rows, in order.</param>
    /// <param name="ranges">The ranges in the text <see cref="Join"/> gives for <paramref name="rows"/>, each a start
    /// and a length in UTF-16 code units, in order of their starts.</param>
    /// <param name="change">Gives a cell's new attributes from its current ones.</param>
    /// <returns>The rows in a new array: a changed copy of each row with a cell in a range, and the same object for
    /// each other row.</returns>
    /// <remarks>
    /// <para>
    /// Each range takes cells as in
    /// <see cref="WithAttributes(IReadOnlyList{TerminalRow}, int, int, Func{TerminalAttributes, TerminalAttributes})"/>.
    /// Ranges may touch, overlap and share a cell: <paramref name="change"/> applies once to each cell in any range.
    /// Empty ranges and the parts of ranges past the end of the text change nothing.
    /// </para>
    /// <para>
    /// The call reads the text once, up to the end of the last range, and copies each row it changes once, so its
    /// cost grows with the length of the text and the number of ranges. To draw one range differently, as the
    /// current match, pass the others or all of them here, then change that range with a second call.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A range's start or length is negative.</exception>
    /// <exception cref="ArgumentException">A range starts before the range before it.</exception>
    public static TerminalRow[] WithAttributes(IReadOnlyList<TerminalRow> rows,
        ReadOnlySpan<(int Start, int Length)> ranges, Func<TerminalAttributes, TerminalAttributes> change)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(change);
        for (int i = 0; i < ranges.Length; i++)
        {
            if (ranges[i].Start < 0 || ranges[i].Length < 0)
                throw new ArgumentOutOfRangeException(nameof(ranges), ranges[i], "A range's start or length is negative.");
            if (i > 0 && ranges[i].Start < ranges[i - 1].Start)
                throw new ArgumentException($"The range at {i} starts before the range before it.", nameof(ranges));
        }
        var result = new TerminalRow[rows.Count];
        for (int i = 0; i < result.Length; i++)
            result[i] = rows[i];
        if (ranges.IsEmpty || rows.Count == 0)
            return result;

        var marker = new RangeMarker(rows, ranges);
        Walk(rows, 0, 0, rows.Count - 1, rows[^1].Columns, false, ref marker);
        for (int y = 0; y < result.Length; y++)
            if (marker.Marks[y] is { } marks)
                result[y] = rows[y].WithAttributes(marks, change);
        return result;
    }

    // Marks the cells whose characters of the text fall in ranges ordered by their starts. Ranges that end before
    // the current character are passed once, so the walk costs the text's length and the number of ranges.
    private ref struct RangeMarker(IReadOnlyList<TerminalRow> rows, ReadOnlySpan<(int Start, int Length)> ranges)
        : ITextVisitor
    {
        private readonly ReadOnlySpan<(int Start, int Length)> _ranges = ranges;
        private readonly List<(int Row, int Column)> _blanks = [];
        private long _offset;
        private int _next;
        internal readonly bool[]?[] Marks = new bool[rows.Count][];

        public readonly bool Done => _next >= _ranges.Length;

        public readonly void Blank(int row, int column) => _blanks.Add((row, column));

        public void WriteBlanks()
        {
            foreach (var (row, column) in _blanks)
                Mark(row, column, 1);
            _blanks.Clear();
        }

        public readonly void DropBlanks() => _blanks.Clear();

        public void Write(TerminalRow row, int y, int x) => Mark(y, x, row.TextLength(x));

        public void Break(int count) => _offset += count;

        private void Mark(int row, int column, int length)
        {
            while (_next < _ranges.Length && (long)_ranges[_next].Start + _ranges[_next].Length <= _offset)
                _next++;
            // Later ranges start no earlier than this one, so none of them reaches the cell if this one starts after it.
            if (_next < _ranges.Length && _ranges[_next].Start < _offset + length)
                (Marks[row] ??= new bool[rows[row].Columns])[column] = true;
            _offset += length;
        }
    }

    /// <summary>Lays out terminal output in rows of a number of columns, as a terminal of that width shows it.</summary>
    /// <param name="text">The output: text with SGR colours and styles, and any other control sequences.</param>
    /// <param name="columns">The number of columns, from 1 to 32767.</param>
    /// <returns>The rows from the first to the last with any content, at least one. Each row has
    /// <paramref name="columns"/> columns. A row that a line feed or a carriage return and line feed starts is not
    /// a continuation; a row that the text ran onto is.</returns>
    /// <remarks>
    /// <para>
    /// The output goes to a new terminal screen of its own with the terminal's engine, so widths, grapheme clusters,
    /// tab stops, colours and styles follow the same rules as in a <see cref="TerminalNode"/>. A line feed also returns
    /// to the first column, as output through a pseudoterminal does.
    /// </para>
    /// <para>
    /// Other control sequences act on that screen only and leave the rows whatever they show after the output:
    /// cursor movement and erasing overwrite and clear cells, a carriage return rewrites the row, and queries, titles,
    /// bells, clipboard requests, hyperlinks and images have no effect. The rows show the main screen: what the output
    /// draws on the alternate screen is dropped. A column count the output sets (DECCOLM) is undone by reflowing to
    /// <paramref name="columns"/>. Colours the output redefines (OSC 4, 10 and 11) do not apply: cells keep their
    /// palette entries, whose colours follow the theme. Nothing carries over from one call to the next.
    /// </para>
    /// <para>Safe to call from any thread. Each thread reuses one screen.</para>
    /// </remarks>
    public static TerminalRow[] FromOutput(ReadOnlySpan<char> text, int columns)
    {
        ValidateColumns(columns);
        return OutputLayout.Current.Layout(text, columns);
    }

    /// <inheritdoc cref="FromOutput(ReadOnlySpan{char}, int)"/>
    /// <param name="utf8">The output as UTF-8 bytes: text with SGR colours and styles, and any other control sequences.</param>
    /// <param name="columns">The number of columns, from 1 to 32767.</param>
    public static TerminalRow[] FromOutput(ReadOnlySpan<byte> utf8, int columns)
    {
        ValidateColumns(columns);
        return OutputLayout.Current.Layout(utf8, columns);
    }

    private static void ValidateColumns(int columns)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, OutputLayout.MaxColumns);
    }

    internal static TerminalRow Empty => s_empty;

    internal static string ShownText(IReadOnlyList<TerminalRow> rows)
    {
        var builder = new StringBuilder();
        if (rows.Count > 0)
            AppendText(builder, rows, 0, 0, rows.Count - 1, rows[^1].Columns, shown: true);
        return builder.ToString();
    }

    private ref readonly EngineCell Cell(int column)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)column, (uint)_cells.Length, nameof(column));
        return ref _cells[column];
    }

    private void AppendCell(StringBuilder builder, in EngineCell cell)
    {
        if (cell.Width is EngineWidth.SpacerHead or EngineWidth.SpacerTail || cell.Scalar == 0)
            return;
        if (cell.Count == 0)
            Append(builder, cell.Scalar);
        else
            foreach (uint scalar in _scalars.AsSpan(cell.First, cell.Count))
                Append(builder, scalar);
    }

    private static void Append(StringBuilder builder, uint scalar)
    {
        Span<char> chars = stackalloc char[2];
        var rune = Rune.TryCreate(scalar, out var valid) ? valid : Rune.ReplacementChar;
        builder.Append(chars[..rune.EncodeToUtf16(chars)]);
    }

    // Plain text of a range, from a start column of the first row to an end column (exclusive) of the last.
    // Shown text reads hidden cells as blanks, as assistive technologies read a terminal view.
    internal static void AppendText(StringBuilder builder, IReadOnlyList<TerminalRow> rows,
        int startRow, int startColumn, int endRow, int endColumn, bool shown = false)
    {
        var writer = new TextWriter(builder);
        Walk(rows, startRow, startColumn, endRow, endColumn, shown, ref writer);
    }

    // What a walk of the text reports, in order: blanks that may become spaces, the spaces they became or their
    // removal, a cell's text and line breaks. Each character of the text comes from one report.
    internal interface ITextVisitor
    {
        bool Done { get; }
        void Blank(int row, int column);
        void WriteBlanks();
        void DropBlanks();
        void Write(TerminalRow row, int y, int x);
        void Break(int count);
    }

    private struct TextWriter(StringBuilder builder) : ITextVisitor
    {
        private int _blanks;
        public readonly bool Done => false;
        public void Blank(int row, int column) => _blanks++;
        public void WriteBlanks()
        {
            builder.Append(' ', _blanks);
            _blanks = 0;
        }
        public void DropBlanks() => _blanks = 0;
        public readonly void Write(TerminalRow row, int y, int x) => row.AppendCell(builder, row._cells[x]);
        public readonly void Break(int count) => builder.Append('\n', count);
    }

    // The rules of the engine's formatter with trimming and unwrapping: empty cells and spaces count as blanks,
    // written only before later text of the same line; rows without text count as blank lines, written only before
    // a later row with text; a row ends its line unless the next row continues it.
    internal static void Walk<T>(IReadOnlyList<TerminalRow> rows, int startRow, int startColumn, int endRow,
        int endColumn, bool shown, ref T visitor) where T : struct, ITextVisitor, allows ref struct
    {
        int blankRows = 0;
        for (int y = startRow; y <= endRow && !visitor.Done; y++)
        {
            var row = rows[y];
            var cells = row.Cells;
            int from = y == startRow ? Math.Min(startColumn, cells.Length) : 0;
            int to = y == endRow ? Math.Clamp(endColumn, from, cells.Length) : cells.Length;
            bool wrap = y + 1 < rows.Count && rows[y + 1].IsContinuation;
            bool text = false;
            for (int x = from; x < to && !text; x++)
                text = cells[x].Scalar != 0 && cells[x].Width is EngineWidth.Narrow or EngineWidth.Wide;
            if (!text)
            {
                blankRows++;
                continue;
            }
            visitor.Break(blankRows);
            blankRows = wrap ? 0 : 1;
            if (!row.IsContinuation)
                visitor.DropBlanks();
            for (int x = from; x < to; x++)
            {
                ref readonly var cell = ref cells[x];
                if (cell.Width is EngineWidth.SpacerHead or EngineWidth.SpacerTail)
                    continue;
                if (cell.Scalar is 0 or ' ' || (shown && (cell.Style & EngineStyle.Invisible) != 0))
                {
                    visitor.Blank(y, x);
                    continue;
                }
                visitor.WriteBlanks();
                visitor.Write(row, y, x);
            }
        }
    }

    internal int TextLength(int x)
    {
        ref readonly var cell = ref _cells[x];
        if (cell.Count == 0)
            return Rune.TryCreate(cell.Scalar, out var rune) ? rune.Utf16SequenceLength : 1;
        int length = 0;
        foreach (uint scalar in _scalars.AsSpan(cell.First, cell.Count))
            length += Rune.TryCreate(scalar, out var rune) ? rune.Utf16SequenceLength : 1;
        return length;
    }

    // A copy with other attributes in the marked columns, and in the columns their wide characters cover.
    internal TerminalRow WithAttributes(ReadOnlySpan<bool> marked, Func<TerminalAttributes, TerminalAttributes> change)
    {
        var cells = _cells.ToArray();
        for (int x = 0; x < cells.Length; x++)
        {
            if (!marked[x])
                continue;
            var attributes = change(cells[x].Attributes);
            cells[x].SetAttributes(attributes);
            if (x + 1 < cells.Length && cells[x + 1].Width == EngineWidth.SpacerTail)
                cells[x + 1].SetAttributes(attributes);
        }
        return new(cells, _scalars, IsContinuation);
    }
}

/// <summary>Builds a <see cref="TerminalRow"/> one cell at a time.</summary>
/// <remarks>The builder can be reused: <see cref="ToRow"/> copies the cells and <see cref="Clear"/> empties it.</remarks>
public sealed class TerminalRowBuilder
{
    private EngineCell[] _cells = new EngineCell[16];
    private uint[] _scalars = new uint[8];
    private int _count, _scalarCount;

    /// <summary>The number of columns so far.</summary>
    public int Columns => _count;

    /// <summary>Whether the row continues the previous one: copied text joins it to that row without a line break.</summary>
    public bool IsContinuation { get; set; }

    /// <summary>Appends a cell.</summary>
    /// <param name="text">One grapheme cluster: a character with any combining marks, or an emoji sequence. Empty
    /// for an empty cell. The builder does not check the cluster, and draws the text in the cell as it is.</param>
    /// <param name="width">The columns the cell takes: 1, or 2 for a wide character, which also takes the next column.</param>
    /// <param name="attributes">The cell's colours and styles.</param>
    /// <returns>The builder.</returns>
    public TerminalRowBuilder Append(ReadOnlySpan<char> text, int width = 1, TerminalAttributes attributes = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 2);
        if (_count + width > _cells.Length)
            Array.Resize(ref _cells, Math.Max(_count + width, _cells.Length * 2));

        uint first = 0;
        int count = 0, start = _scalarCount;
        while (!text.IsEmpty)
        {
            Rune.DecodeFromUtf16(text, out var rune, out int used);
            text = text[used..];
            if (count++ == 0)
                first = (uint)rune.Value;
            if (_scalarCount == _scalars.Length)
                Array.Resize(ref _scalars, _scalars.Length * 2);
            _scalars[_scalarCount++] = (uint)rune.Value;
        }
        if (count <= 1)
        {
            _scalarCount = start;
            count = 0;
        }

        _cells[_count++] = EngineCell.Create(first, count == 0 ? 0 : start, count,
            width == 2 ? EngineWidth.Wide : EngineWidth.Narrow, attributes);
        if (width == 2)
            _cells[_count++] = EngineCell.Create(0, 0, 0, EngineWidth.SpacerTail, attributes);
        return this;
    }

    /// <summary>Creates a row of the cells so far.</summary>
    public TerminalRow ToRow() => _count == 0 && !IsContinuation ? TerminalRow.Empty :
        new(_cells.AsSpan(0, _count).ToArray(), _scalars.AsSpan(0, _scalarCount).ToArray(), IsContinuation);

    /// <summary>Removes the cells and clears <see cref="IsContinuation"/>.</summary>
    /// <returns>The builder.</returns>
    public TerminalRowBuilder Clear()
    {
        _count = _scalarCount = 0;
        IsContinuation = false;
        return this;
    }
}

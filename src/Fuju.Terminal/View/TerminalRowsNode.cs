using System.Text;
using Fuju.Accessibility;
using Fuju.Graphics;
using Fuju.Styling;
using Fuju.Theming;
using Fuju.Typography;

namespace Fuju.Terminal;

/// <summary>
/// Rows of terminal cells drawn as a <see cref="TerminalNode"/> draws its rows: in the same font and cell size, with
/// wide characters across two columns, the same colours and styles, and box-drawing and block characters drawn to fit
/// the cells. Create it with <see cref="TerminalUI.Rows(IReadOnlyList{TerminalRow})"/>.
/// </summary>
/// <remarks>
/// <para>
/// It shows one row of cells per line and has no scrolling, cursor or selection of its own. Inside a
/// <c>.SelectionArea()</c> it takes part in the area's selection: a drag, select-all and copy run through it as
/// through text, and it copies as <see cref="TerminalRow.Join"/> does. Keep the rows of one line of output (a row and
/// its continuations) in one node: the area puts a line break between two nodes.
/// </para>
/// <para>
/// Blinking text is drawn steadily. The default background is not filled; set one on the node or a container.
/// Assistive technologies read the text it copies as, with hidden text (<see cref="TerminalTextStyle.Invisible"/>) as
/// blanks.
/// </para>
/// </remarks>
public sealed class TerminalRowsNode : Node, ICellRows
{
    private const int UnboundedColumns = 80;
    // The columns of the view measured last on this thread, for a view that is copied without being laid out.
    [ThreadStatic] private static int t_columns;
    private static readonly Style s_style = new Style().TextStyle(ThemeTextStyles.Code)
        .Foreground(TerminalTheme.Foreground).Disabled(static style => style.Opacity(0.6f));

    private readonly CellGrid _grid = new();
    private readonly Func<int, IReadOnlyList<TerminalRow>>? _layout;
    private readonly Participant _participant;
    private readonly CellLayers _layers;
    private readonly PaintPlane _symbols, _selection;
    private readonly PathBuilder _path = new();
    private IReadOnlyList<TerminalRow> _rows = [];
    private int[] _starts = [], _ends = [];
    private int _columns = -1, _selectionStart, _selectionEnd;
    private Point _origin;
    private string? _text;

    /// <summary>Creates a view of fixed rows.</summary>
    /// <param name="rows">The rows, from the top. The node does not watch the list for changes.</param>
    public TerminalRowsNode(IReadOnlyList<TerminalRow> rows) : this()
    {
        ArgumentNullException.ThrowIfNull(rows);
        SetRows(rows);
    }

    /// <summary>Creates a view whose rows are laid out for the width it is given.</summary>
    /// <param name="layout">
    /// Returns the rows for a number of columns: the columns of the cell size that fit the width, at least 1, or 80
    /// where the width is unbounded. It is called when the node is first measured and again whenever that number
    /// changes, as <c>columns =&gt; TerminalRow.FromOutput(text, columns)</c>. A list that copies an item it has not
    /// built builds the item without laying it out; its rows are then laid out for the number of columns that the
    /// view measured most recently on the same thread used.
    /// </param>
    public TerminalRowsNode(Func<int, IReadOnlyList<TerminalRow>> layout) : this()
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
    }

    private TerminalRowsNode()
    {
        _participant = new(this);
        _layers = new(this, _grid);
        AddChild(_symbols = new(context => _layers.PaintSymbols(context, lit: true)));
        AddChild(_selection = new(PaintSelection));
        this.Style(s_style).Clip().SelectionParticipant(_participant);
    }

    /// <summary>The rows shown: the fixed rows, or the rows last laid out.</summary>
    public IReadOnlyList<TerminalRow> Rows => _rows;

    private float Width => _grid.Width;
    private float Height => _grid.Height;

    private void SetRows(IReadOnlyList<TerminalRow> rows, bool measuring = false)
    {
        _rows = rows;
        _text = null;
        if (_starts.Length != rows.Count + 1)
        {
            _starts = new int[rows.Count + 1];
            _ends = new int[rows.Count];
        }
        int start = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0 && !rows[i].IsContinuation)
                start++;
            _starts[i] = start;
            _ends[i] = End(rows[i], i + 1 < rows.Count && rows[i + 1].IsContinuation);
            start += _ends[i];
        }
        _starts[rows.Count] = start;
        // The rows are between the symbols and the selection.
        while (Children.Length - 2 > rows.Count)
            RemoveChildAt(Children.Length - 2);
        while (Children.Length - 2 < rows.Count)
            InsertChild(Children.Length - 1, new RowView(this, Children.Length - 2).Clip());
        Repaint();
        if (!measuring)
            InvalidateLayout();
        InvalidateSemantics();
    }

    private string Text => _text ??= TerminalRow.ShownText(_rows);

    // The columns a selection can reach in a row: up to the row that continues it, or to the end of the text of
    // the line it ends. Positions then do not depend on the width the rows were laid out for.
    private static int End(TerminalRow row, bool continued)
    {
        var cells = row.Cells;
        int end = cells.Length;
        if (continued)
            return end > 0 && cells[end - 1].Width == EngineWidth.SpacerHead ? end - 1 : end;
        while (end > 0 && (cells[end - 1].Scalar is 0 or ' ' || cells[end - 1].Width == EngineWidth.SpacerHead) &&
            cells[end - 1].Width != EngineWidth.SpacerTail)
            end--;
        return end;
    }

    // A list builds an item that is not on screen to copy it, without laying it out.
    private void EnsureRows()
    {
        if (_layout != null && _columns < 0)
        {
            _columns = t_columns > 0 ? t_columns : UnboundedColumns;
            SetRows(_layout(_columns) ?? throw new InvalidOperationException("The layout returned no rows."));
        }
    }

    /// <inheritdoc/>
    protected override void OnInheritedTextChanged() => InvalidateLayout();

    /// <inheritdoc/>
    protected override TextLine GetFirstLine() => new(_origin.Y + _grid.Baseline, _origin.Y + _grid.Height / 2);

    /// <inheritdoc/>
    protected override Size MeasureContent(LayoutPass pass, in Constraints constraints, in Edges padding)
    {
        _origin = new(padding.Left, padding.Top);
        bool reflow = _grid.Measure(pass, ResolveInheritedFont(pass.TextSystem));
        if (_layout != null)
        {
            int columns = constraints.HasBoundedWidth
                ? Math.Clamp((int)MathF.Floor(constraints.MaxWidth / Width + 0.001f), 1, OutputLayout.MaxColumns)
                : UnboundedColumns;
            t_columns = columns;
            if (columns != _columns)
            {
                _columns = columns;
                var rows = _layout(columns) ?? throw new InvalidOperationException("The layout returned no rows.");
                SetRows(rows, measuring: true);
            }
        }

        int widest = 0;
        foreach (var row in _rows)
            widest = Math.Max(widest, row.Columns);
        if (reflow)
            Repaint();
        var size = new Size(widest * Width, _rows.Count * Height);
        foreach (var child in Children)
        {
            bool isRow = child is RowView;
            int row = isRow ? ((RowView)child).Index : 0;
            child.Measure(pass, Constraints.Tight(isRow ? new Size(_rows[row].Columns * Width, Height) : size));
            child.SetPosition(new(_origin.X, _origin.Y + row * Height));
        }
        return constraints.Constrain(size);
    }

    int ICellRows.RowCount => _rows.Count;

    ReadOnlySpan<EngineCell> ICellRows.Cells(int row) => _rows[row].Cells;

    private void Repaint()
    {
        InvalidatePaint();
        _symbols.InvalidatePaint();
        _selection.InvalidatePaint();
        foreach (var child in Children)
            (child as RowView)?.Dirty();
    }

    /// <inheritdoc/>
    protected override void PaintContent(PaintContext context)
    {
        _grid.Scale = context.Scale;
        var saved = context.PushTransform(_origin.X, _origin.Y, 1, 0, 0);
        _layers.PaintBackgrounds(context);
        context.PopTransform(saved);
    }

    // One shape, so that the tint is even where rows meet.
    private void PaintSelection(PaintContext context)
    {
        _path.Clear();
        for (int row = 0; row < _rows.Count; row++)
            if (Range(row, _selectionStart, _selectionEnd) is var (left, right) && right > left)
                TerminalSymbols.AddRect(_path, left * Width, row * Height, right * Width, (row + 1) * Height);
        context.FillPath(_path, default, 1, context.Theme.Get(TerminalTheme.Selection).WithAlpha(0.4f));
    }

    // The columns of a row inside a range of positions.
    private (int Left, int Right) Range(int row, int start, int end) =>
        (Math.Clamp(start - _starts[row], 0, _ends[row]), Math.Clamp(end - _starts[row], 0, _ends[row]));

    /// <inheritdoc/>
    protected override Node? HitTestChildren(float lx, float ly) => null;

    /// <inheritdoc/>
    protected override SemanticRole SemanticRoleHint => SemanticRole.Label;

    /// <inheritdoc/>
    protected override void DescribeSemantics(SemanticsBuilder semantics)
    {
        semantics.Value(Text);
        // A list names an item of text by its text.
        if (Parent is ListNode)
            semantics.Name(Text);
    }

    // Positions run through the columns of each row up to its end, with one more for the line break before a row
    // that is not a continuation, so a selection that ends at a line's end does not copy its line break.
    // An empty line still has a position, so a copy keeps it as an empty line.
    private int Length => _rows.Count == 0 ? 0 : Math.Max(1, _starts[^1]);

    private (int Row, int Column) Locate(int position)
    {
        int row = 0;
        while (row + 1 < _rows.Count && _starts[row + 1] <= position)
            row++;
        return (row, Math.Clamp(position - _starts[row], 0, _rows.Count == 0 ? 0 : _ends[row]));
    }

    private int HitTest(Point point)
    {
        if (_rows.Count == 0)
            return 0;
        float y = point.Y - _origin.Y;
        if (y < 0)
            return 0;
        int row = (int)(y / Height);
        if (row >= _rows.Count)
            return Length;
        var cells = _rows[row].Cells;
        float x = point.X - _origin.X;
        int column = Math.Clamp((int)MathF.Round(x / Width), 0, _ends[row]);
        if (column < _ends[row] && cells[column].Width == EngineWidth.SpacerTail)
            column += x < column * Width ? -1 : 1;
        return _starts[row] + column;
    }

    private void Select(int start, int end)
    {
        if (start == _selectionStart && end == _selectionEnd)
            return;
        _selectionStart = start;
        _selectionEnd = end;
        _selection.InvalidatePaint();
    }

    private void AppendText(int start, int end, SelectionContent content)
    {
        if (_rows.Count == 0 || end <= start)
            return;
        var (startRow, startColumn) = Locate(start);
        var (endRow, endColumn) = Locate(end);
        var builder = new StringBuilder();
        TerminalRow.AppendText(builder, _rows, startRow, startColumn, endRow, endColumn);
        content.Append(builder.ToString());
    }

    // A cell boundary next to a position in reading order, past wide characters and the empty end of a row.
    private int Step(int position, bool forward)
    {
        if (forward ? position >= Length : position <= 0)
            return position;
        var (row, column) = Locate(position);
        var cells = _rows[row].Cells;
        if (forward)
        {
            if (column >= _ends[row])
                return _starts[row + 1];
            column++;
            while (column < _ends[row] && cells[column].Width == EngineWidth.SpacerTail)
                column++;
            return _starts[row] + column;
        }
        if (column == 0)
        {
            // Back across the line break, or into the row this one continues.
            row--;
            cells = _rows[row].Cells;
            column = _ends[row];
            if (!_rows[row + 1].IsContinuation)
                return _starts[row] + column;
        }
        do
            column--;
        while (column > 0 && cells[column].Width == EngineWidth.SpacerTail);
        return _starts[row] + column;
    }

    private static bool IsWord(in EngineCell cell) =>
        cell.Scalar is not (0 or ' ') && cell.Width is EngineWidth.Narrow or EngineWidth.Wide;

    private bool IsWordAt(int position)
    {
        if (position >= Length)
            return false;
        var (row, column) = Locate(position);
        var cells = _rows[row].Cells;
        return column < _ends[row] && IsWord(cells[column]);
    }

    // The run of cells of one kind, text or blank, around a position within its row.
    private (int Start, int End) WordAt(int position)
    {
        if (_rows.Count == 0)
            return (0, 0);
        var (row, column) = Locate(position);
        var cells = _rows[row].Cells[.._ends[row]];
        if (cells.Length == 0)
            return (position, position);
        column = Math.Min(column, cells.Length - 1);
        while (column > 0 && cells[column].Width == EngineWidth.SpacerTail)
            column--;
        bool word = IsWord(cells[column]);
        int left = column, right = column + 1;
        while (left > 0 && (cells[left - 1].Width == EngineWidth.SpacerTail ? word : IsWord(cells[left - 1]) == word))
            left--;
        while (right < cells.Length && (cells[right].Width == EngineWidth.SpacerTail || IsWord(cells[right]) == word))
            right++;
        return (_starts[row] + left, _starts[row] + right);
    }

    // A line of output: a row with the rows that continue it.
    private (int Start, int End) LineAt(int position)
    {
        if (_rows.Count == 0)
            return (0, 0);
        int first = Locate(position).Row, last = first;
        while (first > 0 && _rows[first].IsContinuation)
            first--;
        while (last + 1 < _rows.Count && _rows[last + 1].IsContinuation)
            last++;
        return (_starts[first], _starts[last] + _ends[last]);
    }

    private int Move(int position, SelectionMovement movement, bool forward)
    {
        if (movement == SelectionMovement.Character)
            return Step(position, forward);
        if (movement == SelectionMovement.Paragraph)
        {
            var (start, end) = LineAt(position);
            if (forward)
                return position < end ? end : end < Length ? LineAt(end + 1).End : position;
            return position > start ? start : start > 0 ? LineAt(start - 1).Start : position;
        }
        int next = position;
        if (forward)
        {
            // A word movement goes past this word and the blanks after it; a word end movement past the
            // blanks and the next word.
            bool first = movement == SelectionMovement.Word;
            while (next < Length && IsWordAt(next) == first)
                next = Step(next, true);
            while (next < Length && IsWordAt(next) != first)
                next = Step(next, true);
            return next;
        }
        while (next > 0 && !IsWordAt(Step(next, false)))
            next = Step(next, false);
        while (next > 0 && IsWordAt(Step(next, false)))
            next = Step(next, false);
        return next;
    }

    private sealed class Participant(TerminalRowsNode owner) : ISelectionParticipant
    {
        public int Length
        {
            get
            {
                owner.EnsureRows();
                return owner.Length;
            }
        }

        public int HitTest(Point point) => owner.HitTest(point);

        public int GetRects(int start, int end, Span<Rect> rects)
        {
            int count = 0;
            for (int row = 0; row < owner._rows.Count && count < rects.Length; row++)
            {
                if (owner.Range(row, start, end) is var (left, right) && right > left)
                    rects[count++] = new Rect(owner._origin.X + left * owner.Width, owner._origin.Y + row * owner.Height,
                        (right - left) * owner.Width, owner.Height);
            }
            return count;
        }

        public void SetSelection(int start, int end) => owner.Select(start, end);

        public void GetContent(int start, int end, SelectionContent content)
        {
            owner.EnsureRows();
            owner.AppendText(start, end, content);
        }

        public (int Start, int End) WordAt(int position) => owner.WordAt(position);

        public (int Start, int End) ParagraphAt(int position) => owner.LineAt(position);

        public int Move(int position, SelectionMovement movement, bool forward) => owner.Move(position, movement, forward);
    }

    private sealed class RowView(TerminalRowsNode owner, int index) : Node
    {
        private readonly CellLine _line = new();
        private bool _dirty = true;
        internal int Index => index;

        internal void Dirty()
        {
            _dirty = true;
            InvalidatePaint();
        }

        protected override void PaintContent(PaintContext context)
        {
            var row = owner._rows[index];
            if (_dirty)
            {
                _line.Shape(owner._grid, WindowHost!.TextSystem, row.Cells, row.Scalars);
                _dirty = false;
            }
            _line.PaintText(owner._grid, context, row.Cells, true, Bounds.Width);
        }
    }
}

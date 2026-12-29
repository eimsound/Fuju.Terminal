using Fuju.Accessibility;
using Fuju.Typography;

namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    private ViewportText? _accessible;
    private bool _semanticsDirty, _lastCanWrite;

    /// <inheritdoc/>
    protected override SemanticRole SemanticRoleHint => SemanticRole.Terminal;

    /// <inheritdoc/>
    protected override SemanticText SemanticText => _accessible ??= new(this);

    private void UpdateSemantics()
    {
        _semanticsAt = default;
        _semanticsDirty = false;
        if (_accessible != null)
        {
            _accessible.Lines.Read(Frame);
            _accessible.Invalidate();
        }
        InvalidateSemantics();
    }

    /// <inheritdoc/>
    protected override void DescribeSemantics(SemanticsBuilder semantics)
    {
        if (_view == null)
            return;
        if (_semanticsDirty)
            UpdateSemantics();
        var lines = (_accessible ??= new(this)).Lines;
        var actions = SemanticActions.SetTextSelection;
        if (Frame.History > 0)
            actions |= SemanticActions.ScrollDown | SemanticActions.ScrollUp;
        semantics.ReadOnly(!CanWrite).Scroll(double.NaN, double.NaN, Frame.Top * _grid.Height, Frame.History * _grid.Height)
            .Actions(actions);
        if (Selection is { } selection)
        {
            int a = lines.Index(selection.Start), b = lines.Index(selection.End);
            semantics.TextSelection(a > b ? lines.Index(selection.Start, true) : a,
                a > b ? b : lines.Index(selection.End, true));
        }
        else if (Frame.Cursor.Visible)
        {
            int index = lines.Index(new(Frame.Cursor.X, Frame.Top + Frame.Cursor.Y));
            semantics.TextSelection(index, index);
        }
    }

    /// <inheritdoc/>
    protected override bool PerformSemanticAction(in SemanticActionRequest request)
    {
        if (_view == null || Frame.Columns == 0)
            return false;
        switch (request.Action)
        {
            case SemanticAction.ScrollUp: ScrollBy(Frame.Rows.Length); return true;
            case SemanticAction.ScrollDown: ScrollBy(-Frame.Rows.Length); return true;
            case SemanticAction.SetTextSelection when _accessible != null:
                var lines = _accessible.Lines;
                int start = Math.Min(request.SelectionAnchor, request.SelectionFocus);
                int end = Math.Max(request.SelectionAnchor, request.SelectionFocus);
                if (start < 0 || end > lines.TotalLength || lines.Top != Frame.Top || lines.Columns != Frame.Columns)
                    return false;
                Selection = start == end ? null : new(lines.PointAt(start), lines.PointAt(end - 1));
                return true;
            default: return false;
        }
    }

    private sealed class ViewportText(TerminalNode owner) : SemanticText
    {
        internal readonly ViewportSource Lines = new(owner._view?.Frame);
        public override TextSource Source => Lines;

        protected override Rect LineBounds(int paragraph, int line) =>
            new(owner._origin.X, owner._origin.Y + paragraph * owner._grid.Height, Lines.Columns * owner._grid.Width, owner._grid.Height);

        protected override (float Left, float Width) CharacterBounds(int paragraph, int line, int start, int end)
        {
            int left = Lines.Column(paragraph, start);
            int right = Lines.Column(paragraph, end);
            return (owner._origin.X + left * owner._grid.Width, (right - left) * owner._grid.Width);
        }
    }

    private sealed class ViewportSource : TextSource
    {
        private CellText[] _lines = [];
        private int[] _starts = [], _ends = [];
        internal int Top { get; private set; }
        internal int Columns { get; private set; }

        internal ViewportSource(EngineFrame? frame)
        {
            if (frame != null)
                Read(frame);
            else
            {
                _lines = [new()];
                _starts = [0];
                _ends = [0];
            }
        }

        internal void Read(EngineFrame frame)
        {
            Top = frame.Top;
            Columns = frame.Columns;
            int count = Math.Max(frame.Rows.Length, 1);
            if (_lines.Length != count)
            {
                Array.Resize(ref _lines, count);
                Array.Resize(ref _starts, count);
                Array.Resize(ref _ends, count);
            }

            int start = 0;
            for (int y = 0; y < count; y++)
            {
                _starts[y] = start;
                var line = _lines[y] ??= new();
                line.Clear();
                for (int x = 0; x < Columns; x++)
                    line.Append(frame.Rows[y], x);
                _ends[y] = Columns > 0 && frame.Rows[y].Cells[^1].Width == EngineWidth.SpacerHead ? Columns - 1 : Columns;
                start += line.Length + 1;
            }
        }

        public override int ParagraphCount => _lines.Length;
        public override int ParagraphStart(int paragraph) => _starts[paragraph];
        public override ReadOnlySpan<char> ParagraphText(int paragraph) => _lines[paragraph].Text;
        public override int SeparatorLength(int paragraph) => paragraph == _lines.Length - 1 ? 0 : 1;

        internal int Column(int paragraph, int index)
        {
            int offset = index - _starts[paragraph];
            return offset >= _lines[paragraph].Length ? _ends[paragraph] : _lines[paragraph].Column(offset);
        }

        internal TerminalPoint PointAt(int index)
        {
            int y = ParagraphOf(index);
            return new(Math.Min(Columns - 1, Column(y, index)), y + Top);
        }

        internal int Index(TerminalPoint point, bool after = false)
        {
            int y = point.Row - Top;
            if (y < 0)
                return 0;
            if (y >= _lines.Length)
                return TotalLength;
            var line = _lines[y];
            int i = 0;
            while (i < line.Length && line.Column(i) < point.Column + (after ? 1 : 0))
                i++;
            return _starts[y] + i;
        }
    }
}

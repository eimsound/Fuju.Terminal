using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fuju.Graphics;

namespace Fuju.Terminal;

internal interface ICellRows
{
    int RowCount { get; }
    ReadOnlySpan<EngineCell> Cells(int row);
}

/// <summary>
/// What a view paints over all of its rows as a whole, since its shapes go on from one row to the next.
/// </summary>
internal sealed class PaintPlane(Action<PaintContext> paint) : Node
{
    protected override void PaintContent(PaintContext context) => paint(context);
}

/// <summary>
/// Paints what fills the cells of a block of rows from edge to edge: their backgrounds, and the characters that join
/// from cell to cell.
/// </summary>
/// <remarks>
/// A cell seldom begins on a whole device pixel, and two shapes that each cover a part of the same pixel let what is
/// behind them through. So cells of one colour that touch are painted as one shape, which has no edge between them. A
/// shape in an opaque colour that is painted later covers its part of the shared pixel whatever is there, so the one
/// painted before goes a pixel further under it.
/// </remarks>
[SkipLocalsInit] // The parts of a character are written before they are read.
internal sealed class CellLayers(ICellRows rows, CellGrid grid)
{
    private readonly PathBuilder _path = new();
    private readonly List<Shape> _shapes = []; // In reading order.
    private readonly List<int> _firstOfRow = [];
    private readonly List<int> _cellsBefore = []; // For each row, the number of cells in the rows above it.
    private readonly List<int> _nextShape = []; // For each cell, the first shape that ends after it.
    private readonly List<(float From, float To)> _joints = [];

    // A character, or a run of background. The shapes of one group touch and share a colour, and are painted together.
    private struct Shape
    {
        internal Color Color;
        internal int Row, Start, End;
        internal uint Scalar; // 0 for a background.
        internal int Group, Next, Last; // The group's first shape, the one after this, and in the first one the last.
    }

    // Rectangles of the path being made that may still go on: two for the row, and two for every column.
    private readonly TerminalSymbols.Part[] _across = new TerminalSymbols.Part[2];
    private TerminalSymbols.Part[] _down = [];
    private int _firstDown = int.MaxValue, _lastDown = -1; // The columns with one.

    private enum Side { Left, Right, Top, Bottom }

    private Span<Shape> Shapes => CollectionsMarshal.AsSpan(_shapes);

    internal void PaintBackgrounds(PaintContext context)
    {
        Clear();
        for (int y = 0; y < rows.RowCount; y++)
        {
            var cells = rows.Cells(y);
            BeginRow(cells.Length);
            int start = 0;
            Color color = default;
            for (int x = 0; x <= cells.Length; x++)
            {
                Color next = x < cells.Length ? Background(context, cells[x]) : default;
                if (next == color)
                    continue;
                if (color.A > 0)
                    Add(new() { Color = color, Row = y, Start = start, End = x });
                (start, color) = (x, next);
            }
        }
        PaintShapes(context);
    }

    // Blinking characters are painted only while lit.
    internal void PaintSymbols(PaintContext context, bool lit)
    {
        Clear();
        for (int y = 0; y < rows.RowCount; y++)
        {
            var cells = rows.Cells(y);
            BeginRow(cells.Length);
            for (int x = 0; x < cells.Length; x++)
            {
                ref readonly var cell = ref cells[x];
                if (!IsSymbol(cell) || (!lit && (cell.Style & EngineStyle.Blink) != 0))
                    continue;
                Color color = SymbolColor(context, cell);
                if (TerminalSymbols.IsPowerlineOutline(cell.Scalar))
                {
                    _path.Clear();
                    TerminalSymbols.AddPowerline(_path, grid, cell.Scalar, x * grid.Width, y * grid.Height);
                    context.StrokePath(_path, default, 1, color, TerminalSymbols.Stroke(grid));
                }
                else if (color.A > 0)
                    Add(new() { Color = color, Row = y, Start = x, End = x + 1, Scalar = cell.Scalar });
            }
        }
        PaintShapes(context);
    }

    private Color Background(PaintContext context, in EngineCell cell) =>
        cell.Background != 0 || (cell.Style & EngineStyle.Inverse) != 0 ? grid.CellColor(context, cell, true) : default;

    private static bool IsSymbol(in EngineCell cell) =>
        TerminalSymbols.Contains(cell.Scalar) && (cell.Style & EngineStyle.Invisible) == 0;

    // Whether a symbol covers what is behind it at all times.
    private bool IsOpaque(PaintContext context, in EngineCell cell) =>
        (cell.Style & (EngineStyle.Blink | EngineStyle.Invisible)) == 0 && SymbolColor(context, cell).A >= 1;

    // Whether it is a block from the left of the cell to its right.
    private static bool IsWide(uint scalar) => scalar is >= 0x2580 and <= 0x2588;

    private Color SymbolColor(PaintContext context, in EngineCell cell)
    {
        Color color = grid.InkColor(context, cell);
        return color.WithAlpha(color.A * TerminalSymbols.Opacity(cell.Scalar));
    }

    private void Clear()
    {
        _shapes.Clear();
        _firstOfRow.Clear();
        _cellsBefore.Clear();
        _nextShape.Clear();
        _cells = 0;
    }

    private int _cells; // In the rows begun so far.

    private void BeginRow(int cells)
    {
        _firstOfRow.Add(_shapes.Count);
        _cellsBefore.Add(_cells);
        _cells += cells;
    }

    // Every cell up to this one that has no next shape yet has this.
    private void SetNextShape(int cells, int index)
    {
        int start = _nextShape.Count;
        if (cells <= start)
            return;
        CollectionsMarshal.SetCount(_nextShape, cells);
        CollectionsMarshal.AsSpan(_nextShape)[start..].Fill(index);
    }

    private void Add(Shape shape)
    {
        int index = _shapes.Count;
        shape.Group = index;
        _shapes.Add(shape);
        SetNextShape(_cellsBefore[shape.Row] + shape.End, index);
        if (index > _firstOfRow[^1])
            Connect(index - 1, index);
        if (shape.Row > 0)
            for (int i = FirstEndingFrom(shape.Row - 1, shape.Start); i < _firstOfRow[shape.Row] && _shapes[i].Start <= shape.End; i++)
                Connect(i, index);
    }

    // The first shape of a row that ends at a column or after it.
    private int FirstEndingFrom(int row, int column)
    {
        if (column == 0)
            return _firstOfRow[row];
        int cell = _cellsBefore[row] + column - 1;
        bool isLast = row + 1 == _firstOfRow.Count;
        return cell < (isLast ? _cells : _cellsBefore[row + 1]) ? _nextShape[cell] : isLast ? _shapes.Count : _firstOfRow[row + 1];
    }

    private void Connect(int a, int b)
    {
        var shapes = Shapes;
        if (shapes[a].Color != shapes[b].Color || (shapes[a].Row == shapes[b].Row && shapes[a].End != shapes[b].Start))
            return;
        (a, b) = (Group(shapes, a), Group(shapes, b));
        shapes[Math.Max(a, b)].Group = Math.Min(a, b);
    }

    private static int Group(Span<Shape> shapes, int index)
    {
        while (shapes[index].Group != index)
            index = shapes[index].Group = shapes[shapes[index].Group].Group;
        return index;
    }

    private void PaintShapes(PaintContext context)
    {
        SetNextShape(_cells, _shapes.Count);
        var shapes = Shapes;
        for (int i = 0; i < shapes.Length; i++)
        {
            int group = shapes[i].Group = Group(shapes, i);
            shapes[i].Next = -1;
            if (group != i)
                shapes[shapes[group].Last].Next = i;
            shapes[group].Last = i;
        }
        for (int i = 0; i < shapes.Length; i++)
            if (shapes[i].Group == i)
                PaintGroup(context, shapes, i);
    }

    private void PaintGroup(PaintContext context, Span<Shape> shapes, int first)
    {
        ref readonly var head = ref shapes[first];
        bool isBlock = head.Scalar == 0;
        for (int i = head.Next; i >= 0 && isBlock; i = shapes[i].Next)
            isBlock = shapes[i].Start == head.Start && shapes[i].End == head.End;
        Span<TerminalSymbols.Part> parts = stackalloc TerminalSymbols.Part[TerminalSymbols.MaxParts];
        if (isBlock || (head.Next < 0 && !TerminalSymbols.IsOutline(head.Scalar) &&
            (TerminalSymbols.IsBraille(head.Scalar) || GetParts(head, parts) == 1)))
        {
            PaintRects(context, shapes, first);
            return;
        }

        _path.Clear();
        for (int i = first; i >= 0; i = shapes[i].Next)
        {
            ref readonly var shape = ref shapes[i];
            float left = shape.Start * grid.Width, top = shape.Row * grid.Height;
            bool isOutline = TerminalSymbols.IsOutline(shape.Scalar);
            if (TerminalSymbols.IsDiagonal(shape.Scalar))
                TerminalSymbols.AddDiagonals(_path, grid, shape.Scalar, left, top);
            else if (TerminalSymbols.IsArc(shape.Scalar))
                TerminalSymbols.AddArc(_path, grid, shape.Scalar, left, top);
            else if (isOutline)
                TerminalSymbols.AddPowerline(_path, grid, shape.Scalar, left, top);
            foreach (ref readonly var part in parts[..GetParts(shape, parts)])
            {
                // What has no area, the straight end of an outline, is a rectangle only where it goes on.
                var whole = part;
                for (var side = Side.Left; side <= Side.Bottom; side++)
                {
                    FindJoints(context, shapes, i, part, side);
                    if (!TryExtend(shapes, i, ref whole, part, side))
                        foreach (var (from, to) in _joints)
                            AddRect(Beyond(part, side, from, to, inside: 0));
                }
                if (TerminalSymbols.IsBraille(shape.Scalar))
                    AddRect(whole);
                else
                    Join(whole, shape.Start);
            }
        }
        foreach (ref var part in _across.AsSpan())
            Finish(ref part);
        for (int column = _firstDown; column <= _lastDown; column++)
            foreach (ref var part in _down.AsSpan(2 * column, 2))
                Finish(ref part);
        (_firstDown, _lastDown) = (int.MaxValue, -1);
        context.FillPath(_path, default, 1, head.Color);
    }

    // Adds a rectangle to the path, as one with those it goes on from: a line along many cells is one rectangle.
    private void Join(in TerminalSymbols.Part part, int column)
    {
        bool isAcross = part.Right - part.Left >= part.Bottom - part.Top;
        if (!isAcross)
        {
            (_firstDown, _lastDown) = (Math.Min(_firstDown, column), Math.Max(_lastDown, column));
            if (_down.Length < 2 * column + 2)
                Array.Resize(ref _down, Math.Max(2 * column + 2, 2 * _down.Length));
        }
        var open = isAcross ? _across.AsSpan() : _down.AsSpan(2 * column, 2);
        foreach (ref var other in open)
        {
            bool goesOn = isAcross
                ? other.Top == part.Top && other.Bottom == part.Bottom && other.Left <= part.Left && other.Right >= part.Left
                : other.Left == part.Left && other.Right == part.Right && other.Top <= part.Top && other.Bottom >= part.Top;
            if (!goesOn)
                continue;
            other = new(other.Left, other.Top, MathF.Max(other.Right, part.Right), MathF.Max(other.Bottom, part.Bottom));
            return;
        }
        Finish(ref open[0]);
        (open[0], open[1]) = (open[1], part);
    }

    private void Finish(ref TerminalSymbols.Part part)
    {
        if (part.Right > part.Left && part.Bottom > part.Top)
            AddRect(part);
        part = default;
    }

    // Makes a part that goes on along all of a side a device pixel longer there. Both across and down fills a pixel
    // beyond a corner as well, so a background only does so where the one beyond the corner covers that pixel.
    private bool TryExtend(Span<Shape> shapes, int index, ref TerminalSymbols.Part whole, in TerminalSymbols.Part part, Side side)
    {
        bool isSide = side is Side.Left or Side.Right;
        if (_joints.Count != 1 || _joints[0] != (isSide ? (part.Top, part.Bottom) : (part.Left, part.Right)))
            return false;
        bool isAcross = whole.Left != part.Left || whole.Right != part.Right, isDown = whole.Top != part.Top || whole.Bottom != part.Bottom;
        if (isSide ? isDown : isAcross)
        {
            ref readonly var shape = ref shapes[index];
            if (side != Side.Bottom || whole.Left != part.Left || shape.Scalar != 0)
                return false;
            int beyond = FirstEndingFrom(shape.Row + 1, shape.End + 1);
            if (beyond >= shapes.Length || shapes[beyond].Row != shape.Row + 1 || shapes[beyond].Start > shape.End ||
                shapes[beyond].Group <= shape.Group || shapes[beyond].Color.A < 1)
                return false;
        }
        float past = 1 / grid.Scale;
        whole = side switch
        {
            Side.Left => whole with { Left = part.Left - past },
            Side.Right => whole with { Right = part.Right + past },
            Side.Top => whole with { Top = part.Top - past },
            _ => whole with { Bottom = part.Bottom + past }
        };
        return true;
    }

    // Shapes of rectangles that do not overlap: a block of background, or a character on its own.
    private void PaintRects(PaintContext context, Span<Shape> shapes, int first)
    {
        ref readonly var head = ref shapes[first];
        Color color = head.Color;
        Span<TerminalSymbols.Part> parts = stackalloc TerminalSymbols.Part[TerminalSymbols.MaxParts];
        float past = 1 / grid.Scale;
        if (head.Next >= 0)
        {
            Fill(new(head.Start * grid.Width, head.Row * grid.Height, head.End * grid.Width,
                (shapes[head.Last].Row + 1) * grid.Height));
            for (int i = first; i >= 0; i = shapes[i].Next)
            {
                GetParts(shapes[i], parts);
                for (var side = Side.Left; side <= Side.Bottom; side++)
                {
                    FindJoints(context, shapes, i, parts[0], side);
                    FillJoints(parts[0], side);
                }
            }
            return;
        }

        foreach (ref readonly var part in parts[..GetParts(head, parts)])
        {
            var whole = part;
            for (var side = Side.Left; side <= Side.Bottom; side++)
            {
                FindJoints(context, shapes, first, part, side);
                if (!TryExtend(shapes, first, ref whole, part, side))
                    FillJoints(part, side);
            }
            Fill(whole);
        }

        void FillJoints(in TerminalSymbols.Part part, Side side)
        {
            foreach (var (from, to) in _joints)
                Fill(Beyond(part, side, from, to, past));
        }

        void Fill(in TerminalSymbols.Part area) => context.FillRect(
            new Rect(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top), color);
    }

    // The rectangles of a shape in the view's coordinates. Cells that touch give the very same values.
    private int GetParts(in Shape shape, Span<TerminalSymbols.Part> parts)
    {
        float left = shape.Start * grid.Width, top = shape.Row * grid.Height;
        float right = shape.End * grid.Width, bottom = (shape.Row + 1) * grid.Height;
        if (shape.Scalar == 0)
        {
            parts[0] = new(left, top, right, bottom);
            return 1;
        }

        int count = TerminalSymbols.GetParts(grid, shape.Scalar, parts);
        foreach (ref var part in parts[..count])
            part = new(part.Left >= grid.Width ? right : left + part.Left, part.Top >= grid.Height ? bottom : top + part.Top,
                part.Right >= grid.Width ? right : left + part.Right, part.Bottom >= grid.Height ? bottom : top + part.Bottom);
        return count;
    }

    // A strip along a side of a part, a device pixel wide outside of it.
    private TerminalSymbols.Part Beyond(in TerminalSymbols.Part part, Side side, float from, float to, float inside)
    {
        float past = 1 / grid.Scale;
        return side switch
        {
            Side.Left => new(part.Left - past, from, part.Left + inside, to),
            Side.Right => new(part.Right - inside, from, part.Right + past, to),
            Side.Top => new(from, part.Top - past, to, part.Top + inside),
            _ => new(from, part.Bottom - inside, to, part.Bottom + past)
        };
    }

    private void AddRect(in TerminalSymbols.Part area) =>
        TerminalSymbols.AddRect(_path, area.Left, area.Top, area.Right, area.Bottom);

    // Where a part goes on past a side: under a shape that is painted later, and over a background of its own colour.
    private void FindJoints(PaintContext context, Span<Shape> shapes, int index, in TerminalSymbols.Part part, Side side)
    {
        _joints.Clear();
        ref readonly var shape = ref shapes[index];
        if (shape.Color.A < 1 || !Reaches(shape, part, side))
            return;
        bool isAcross = side is Side.Left or Side.Right;
        int row = side switch { Side.Top => shape.Row - 1, Side.Bottom => shape.Row + 1, _ => shape.Row };
        if ((uint)row >= (uint)_firstOfRow.Count)
            return;
        int start = side switch { Side.Left => shape.Start - 1, Side.Right => shape.End, _ => shape.Start };
        int end = isAcross ? start + 1 : shape.End;
        var (from, to) = isAcross ? (part.Top, part.Bottom) : (part.Left, part.Right);
        bool isClear = true;
        Span<TerminalSymbols.Part> parts = stackalloc TerminalSymbols.Part[TerminalSymbols.MaxParts];
        int last = row + 1 < _firstOfRow.Count ? _firstOfRow[row + 1] : shapes.Length;
        for (int i = FirstEndingFrom(row, start + 1); i < last && shapes[i].Start < end; i++)
        {
            ref readonly var other = ref shapes[i];
            isClear &= other.Group > shape.Group;
            if (other.Group <= shape.Group || other.Color.A < 1)
                continue;
            AddJoints(other, parts);
        }

        var cells = rows.Cells(row);
        if (shape.Scalar == 0)
        {
            // Every character is painted after every background. A single cell may be covered already, and where the same
            // block is in both cells the two cover what they share.
            for (int x = Math.Max(0, start); x < Math.Min(end, cells.Length) && (_joints.Count == 0 || end - start > 1); x++)
            {
                ref readonly var cell = ref cells[x];
                if (!IsSymbol(cell) || (isAcross && IsWide(cell.Scalar) &&
                    cells[side == Side.Left ? shape.Start : shape.End - 1] is var own && own.Scalar == cell.Scalar &&
                    IsOpaque(context, own) && IsOpaque(context, cell)))
                    continue;
                int joints = _joints.Count;
                AddJoints(new() { Row = row, Start = x, End = x + 1, Scalar = cell.Scalar }, parts);
                if (_joints.Count > joints && !IsOpaque(context, cell))
                    CollectionsMarshal.SetCount(_joints, joints);
            }
        }
        else if (isClear && (uint)start < (uint)cells.Length && Background(context, cells[start]) == shape.Color)
        {
            _joints.Clear();
            _joints.Add((from, to));
        }

        void AddJoints(in Shape other, Span<TerminalSymbols.Part> parts)
        {
            foreach (ref readonly var touching in parts[..GetParts(other, parts)])
            {
                if (!Reaches(other, touching, (Side)((int)side ^ 1)))
                    continue;
                float low = MathF.Max(from, isAcross ? touching.Top : touching.Left);
                float high = MathF.Min(to, isAcross ? touching.Bottom : touching.Right);
                if (low < high)
                    _joints.Add((low, high));
            }
        }
    }

    private bool Reaches(in Shape shape, in TerminalSymbols.Part part, Side side) => side switch
    {
        Side.Left => part.Left <= shape.Start * grid.Width,
        Side.Right => part.Right >= shape.End * grid.Width,
        Side.Top => part.Top <= shape.Row * grid.Height,
        _ => part.Bottom >= (shape.Row + 1) * grid.Height
    };
}

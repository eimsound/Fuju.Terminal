namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private readonly EngineFrame _scratch = new();

    private EngineFrame Inspect(int offset)
    {
        _engine.Capture(_scratch, offset, (ulong)Environment.TickCount64, force: true);
        return _scratch;
    }

    internal sealed class Anchor(EngineFrame frame, TerminalPoint point)
    {
        internal TerminalPoint Point = point;
        internal (ulong, ulong) Identity = frame.Rows[point.Row - frame.Top].Identity;
        internal readonly bool Alternate = frame.Alternate;
        internal int Line, Cell;
        internal bool Lost;
    }

    // Row ids survive scrolling. Eviction shifts retained rows toward zero.
    // A missing id must never silently select the row that replaced it.
    private bool Locate(Anchor anchor, int history)
    {
        if (anchor.Lost)
            return false;
        int row = Math.Min(history + _size.Rows - 1, anchor.Point.Row);
        while (row >= 0)
        {
            var frame = Inspect(Math.Max(0, history - row + _size.Rows - 1));
            if (anchor.Alternate != frame.Alternate)
                return false;
            for (int i = frame.Rows.Length - 1; i >= 0; --i)
                if (frame.Rows[i].Identity == anchor.Identity)
                {
                    anchor.Point = new(anchor.Point.Column, frame.Top + i);
                    return true;
                }
            row = frame.Top - 1;
        }
        anchor.Lost = true;
        return false;
    }

    // Resizing replaces the row identities. Save logical line distances
    // from the cursor and cell offsets within those lines across reflow.
    private void Reflow(Size size)
    {
        List<Anchor> anchors = [];
        foreach (var view in _views)
        {
            if (view.Top != null) anchors.Add(view.Top);
            if (view.First != null) anchors.Add(view.First);
            if (view.Last != null) anchors.Add(view.Last);
        }
        if (_input != null) anchors.Add(_input);
        if (_outputStart != null) anchors.Add(_outputStart);
        if (anchors.Count != 0)
        {
            var frame = Inspect(0);
            int history = frame.History;
            foreach (var anchor in anchors)
                if (!Locate(anchor, history))
                    anchor.Lost = true;
            MapLines(anchors, false);
        }
        _engine.Resize(size.Columns, size.Rows, size.CellWidth, size.CellHeight);
        _size = size;
        if (anchors.Count != 0)
            MapLines(anchors, true);
    }

    private void MapLines(List<Anchor> anchors, bool restore)
    {
        var frame = Inspect(0);
        int cursor = frame.History + frame.Cursor.Y;
        int end = frame.History + frame.Rows.Length;
        int line = 0, cell = 0, first = cursor;
        int oldest = 0;
        foreach (var anchor in anchors)
            if (!anchor.Lost)
                oldest = Math.Min(oldest, restore ? anchor.Line : anchor.Point.Row - cursor);
        // Walking backward from the cursor gives it line zero. On the
        // forward pass a soft wrap advances cells but not the line.
        while (first > 0)
        {
            if (first < frame.Top)
                frame = Inspect(frame.History - first + _size.Rows - 1);
            if (!frame.Rows[first - frame.Top].Continuation)
            {
                if ((restore ? line : first - cursor) <= oldest)
                    break;
                line--;
            }
            first--;
        }
        if (restore)
            foreach (var anchor in anchors)
                anchor.Identity = default;
        for (int y = first; y < end; y++)
        {
            if (y < frame.Top || y >= frame.Top + _size.Rows)
                frame = Inspect(Math.Max(0, frame.History - y));
            var row = frame.Rows[y - frame.Top];
            int width = _size.Columns - (row.Cells[^1].Width == EngineWidth.SpacerHead ? 1 : 0);
            foreach (var anchor in anchors)
            {
                if (anchor.Lost)
                    continue;
                if (!restore && anchor.Point.Row == y)
                {
                    anchor.Line = line;
                    anchor.Cell = cell + anchor.Point.Column;
                }
                if (restore && anchor.Line == line && anchor.Identity == default &&
                    (anchor.Cell < cell + width || !row.Wrap))
                {
                    anchor.Point = new(Math.Clamp(anchor.Cell - cell, 0, _size.Columns - 1), y);
                    anchor.Identity = row.Identity;
                }
            }
            if (row.Wrap)
                cell += width;
            else
            {
                cell = 0;
                line++;
            }
        }
        if (restore)
            foreach (var anchor in anchors)
                anchor.Lost |= anchor.Identity == default;
    }
}

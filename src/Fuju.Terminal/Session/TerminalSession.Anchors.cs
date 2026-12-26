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
        int row = anchor.Point.Row < history ? anchor.Point.Row : history + _size.Rows - 1;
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

    private List<Anchor> CurrentAnchors()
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
            bool alternate = frame.Alternate;
            int history = frame.History;
            anchors.RemoveAll(a => a.Alternate != alternate || !Locate(a, history));
        }
        return anchors;
    }

    // Resizing replaces the row identities. Save logical line distances
    // from the cursor and cell offsets within those lines across reflow.
    private void Reflow(Size size)
    {
        var anchors = CurrentAnchors();
        if (anchors.Count != 0)
            MapLines(anchors, false);
        _engine.Resize(size.Columns, size.Rows, size.CellWidth, size.CellHeight);
        _size = size;
        if (anchors.Count != 0)
            MapLines(anchors, true);
    }

    // The engine exposes only the active screen. Take logical coordinates
    // before DECSET hides the primary screen and restore them on DECRST.
    // IL and SD can replace a whole page of row ids, even outside the edit.
    private List<Anchor>? _hidden;
    private bool _escape, _csi, _privateMode, _screenMode;
    private int _parameter;

    private void WriteWithAnchors(ReadOnlySpan<byte> bytes)
    {
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!_escape && !_csi)
            {
                int next = bytes[i..].IndexOf((byte)0x1b);
                if (next < 0)
                    break;
                i += next;
            }
            byte ch = bytes[i];
            if (ch == 0x1b)
            {
                _escape = true;
                _csi = false;
                continue;
            }
            if (_escape)
            {
                _escape = false;
                _csi = ch == '[';
                _privateMode = _screenMode = false;
                _parameter = 0;
                continue;
            }
            if (ch is >= (byte)'0' and <= (byte)'9')
            {
                _parameter = Math.Min(65535, _parameter * 10 + ch - '0');
                continue;
            }
            if (ch == '?')
            {
                _privateMode = true;
                continue;
            }
            _screenMode |= _parameter is 47 or 1047 or 1049;
            if (ch == ';')
            {
                _parameter = 0;
                continue;
            }
            _csi = false;
            if (_privateMode ? !_screenMode || ch != 'h' && ch != 'l' : ch != 'L' && ch != 'T')
                continue;

            if (start < i)
                _engine.Write(bytes[start..i]);
            start = i + 1;
            if (_privateMode)
                SwitchScreen(bytes[i..start]);
            else
                ShiftRows(bytes[i..start], ch == 'L', Math.Max(1, _parameter));
        }
        if (start < bytes.Length)
            _engine.Write(bytes[start..]);
    }

    private void SwitchScreen(ReadOnlySpan<byte> final)
    {
        bool alternate = Inspect(0).Alternate;
        var primary = alternate ? null : CurrentAnchors();
        if (primary is { Count: > 0 })
            MapLines(primary, false);
        _engine.Write(final);
        if (Inspect(0).Alternate == alternate)
            return;
        if (alternate)
        {
            if (_hidden is { Count: > 0 })
                MapLines(_hidden, true);
            _hidden = null;
        }
        else
            _hidden = primary;
    }

    private void ShiftRows(ReadOnlySpan<byte> final, bool insert, int count)
    {
        var anchors = CurrentAnchors();
        if (anchors.Count == 0)
        {
            _engine.Write(final);
            return;
        }
        var frame = Inspect(0);
        int first = frame.History + (insert ? frame.Cursor.Y : 0);
        int end = frame.History + _size.Rows;
        string RowText(int y) => _engine.SelectText(0, y, _size.Columns - 1, y);
        var text = anchors.ConvertAll(a => RowText(a.Point.Row));
        _engine.Write(final);
        for (int i = 0; i < anchors.Count; i++)
        {
            var anchor = anchors[i];
            int y = anchor.Point.Row;
            frame = Inspect(Math.Max(0, frame.History - y));
            if (frame.Rows[y - frame.Top].Identity == anchor.Identity)
                continue;
            if (y >= first && y + count < end && RowText(y + count) == text[i])
                y += count;
            else if (RowText(y) != text[i])
            {
                anchor.Lost = true;
                continue;
            }
            anchor.Point = new(anchor.Point.Column, y);
            anchor.Identity = frame.Rows[y - frame.Top].Identity;
        }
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

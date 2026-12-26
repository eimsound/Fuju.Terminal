namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    private string _query = "";
    private TerminalSelection? _match;

    /// <summary>Find and reveal a case-insensitive match in the retained buffer. Repeat to advance, or pass empty text to clear.</summary>
    public bool Search(string text, bool backwards = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        var previous = _query == text ? _match : null;
        _query = text;
        _match = null;
        _overlay.InvalidatePaint();
        if (_view == null || text.Length == 0 || Frame.Columns == 0)
            return false;

        // Scan pages on a separate attachment. No intermediate viewport is
        // presented, and a soft-wrapped match can span two pages.
        using var probe = Session.Attach(static () => { });
        if (!probe.Capture(int.MaxValue))
            return false;
        var frame = probe.Frame;
        var positions = new TerminalPoint[text.Length];
        var prefix = new int[text.Length];
        for (int i = 1, j = 0; i < text.Length; i++)
        {
            while (j > 0 && !Equal(text[i], text[j]))
                j = prefix[j - 1];
            if (Equal(text[i], text[j]))
                j++;
            prefix[i] = j;
        }

        int nextRow = 0, matched = 0, next = 0;
        TerminalPoint? wrapped = null, candidate = null;
        TerminalPoint wrappedEnd = default, candidateEnd = default;
        int limit = frame.History + frame.Rows.Length;
        while (nextRow < limit)
        {
            int y = nextRow - frame.Top;
            if ((uint)y >= frame.Rows.Length)
                break;
            var row = frame.Rows[y];
            _scratch.Clear();
            for (int x = 0; x < frame.Columns; x++)
                _scratch.Append(row, x);

            for (int i = 0; i < _scratch.Length; i++)
            {
                var end = new TerminalPoint(_scratch.Column(i), nextRow);
                positions[next] = end;
                next = (next + 1) % text.Length;
                char ch = _scratch.Text[i];
                while (matched > 0 && !Equal(ch, text[matched]))
                    matched = prefix[matched - 1];
                if (Equal(ch, text[matched]))
                    matched++;
                if (matched != text.Length)
                    continue;
                matched = prefix[matched - 1];
                var start = positions[next];
                if (wrapped == null || backwards)
                {
                    wrapped = start;
                    wrappedEnd = end;
                }
                if (previous == null || (backwards ? Before(start, previous.Start) : Before(previous.Start, start)))
                {
                    candidate = start;
                    candidateEnd = end;
                    if (!backwards)
                        return Reveal(start, end);
                }
            }
            if (!row.Wrap)
                matched = 0;
            nextRow++;
            if (y + 1 == frame.Rows.Length && nextRow < limit &&
                !probe.Capture(Math.Max(0, frame.History - nextRow)))
                break;
        }
        return candidate is { } found ? Reveal(found, candidateEnd) :
            wrapped is { } wrap && Reveal(wrap, wrappedEnd);

        static bool Equal(char a, char b) => char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
        static bool Before(TerminalPoint a, TerminalPoint b) =>
            a.Row < b.Row || (a.Row == b.Row && a.Column < b.Column);
    }

    private bool Reveal(TerminalPoint start, TerminalPoint end)
    {
        _match = new(start, end);
        if (start.Row < Frame.Top || end.Row >= Frame.Top + Frame.Rows.Length)
        {
            int spare = Math.Max(0, Frame.Rows.Length - (end.Row - start.Row + 1));
            Refresh(Math.Max(0, Frame.History - start.Row + spare / 2));
        }
        return true;
    }
}

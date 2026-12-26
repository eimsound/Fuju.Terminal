namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    private TerminalSession.Attachment? _search;
    private string _query = "";
    private TerminalSelection? _match;

    /// <summary>Find and reveal a case-insensitive match in the retained buffer. Repeat to advance, or pass empty text to clear.</summary>
    /// <remarks>This scans synchronously. Use <see cref="SearchAsync"/> for interactive search in long histories.</remarks>
    public bool Search(string text, bool backwards = false) =>
        SearchCore(text, backwards, false, default).GetAwaiter().GetResult();

    /// <summary>Find and reveal the next match, yielding to UI work during long scans.</summary>
    /// <remarks>Call on the UI thread. A newer search or detachment stops this search and returns false.
    /// Canceling the token leaves the previous highlight and scroll position intact.</remarks>
    public Task<bool> SearchAsync(string text, bool backwards = false, CancellationToken cancellationToken = default)
    {
        // A window opened outside App.Run only installs its UI context inside a scope.
        return WindowHost is { } host ? host.RootScope.Run(Start) : Start();

        Task<bool> Start() => SearchCore(text, backwards, true, cancellationToken).AsTask();
    }

    private void StopSearch()
    {
        _search?.Dispose();
        _search = null;
    }

    private async ValueTask<bool> SearchCore(string text, bool backwards, bool yieldToUI, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(text);
        token.ThrowIfCancellationRequested();
        StopSearch();
        if (_view == null || text.Length == 0 || Frame.Columns == 0)
            return Reveal(text, null);

        // The synchronous entry point skips every yield. Only the probe's frame changes during the scan.
        var probe = _search = Session.TryAttach(static () => { });
        if (probe == null)
            return Reveal(text, null);
        try
        {
            var previous = _query == text ? _match : null;
            if (yieldToUI)
                await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (probe != _search || !probe.Capture(int.MaxValue))
                return false;
            return await Scan(probe, text, backwards, Convert(previous, _view, probe), yieldToUI, token);
        }
        finally
        {
            if (probe == _search)
                StopSearch();
        }
    }

    private async ValueTask<bool> Scan(TerminalSession.Attachment probe, string text, bool backwards,
        TerminalSelection? previous, bool yieldToUI, CancellationToken token)
    {
        var frame = probe.Frame;
        var grid = (frame.Columns, frame.Rows.Length, frame.Alternate);
        // Ours: leave most of a frame for input and paint. Never retain the whole history.
        const int sliceMs = 4;
        long slice = Environment.TickCount64;
        var positions = new TerminalPoint[text.Length];
        var prefix = new int[text.Length];
        for (int i = 1, j = 0; i < text.Length; i++)
        {
            if (yieldToUI && i % 4096 == 0 && Environment.TickCount64 - slice >= sliceMs)
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (probe != _search)
                    return false;
                slice = Environment.TickCount64;
            }
            while (j > 0 && !Equal(text[i], text[j]))
                j = prefix[j - 1];
            if (Equal(text[i], text[j]))
                j++;
            prefix[i] = j;
        }

        int nextRow = 0, matched = 0, next = 0;
        (TerminalPoint Start, TerminalPoint End)? wrapped = null, candidate = null;
        int limit = frame.History + frame.Rows.Length;
        while (nextRow < limit)
        {
            if (yieldToUI && Environment.TickCount64 - slice >= sliceMs)
            {
                await Task.Yield();
                slice = Environment.TickCount64;
            }
            token.ThrowIfCancellationRequested();
            if (probe != _search || grid != (Frame.Columns, Frame.Rows.Length, Frame.Alternate) ||
                grid != (frame.Columns, frame.Rows.Length, frame.Alternate))
                return false;
            int y = nextRow - frame.Top;
            if ((uint)y >= frame.Rows.Length)
                return false;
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
                    wrapped = (start, end);
                if (previous == null || (backwards ? Before(start, previous.Start) : Before(previous.Start, start)))
                {
                    candidate = (start, end);
                    if (!backwards)
                        return Reveal(text, Convert(new(start, end), probe, _view));
                }
            }
            if (!row.Wrap)
                matched = 0;
            nextRow++;
            if (y + 1 == frame.Rows.Length && nextRow < limit &&
                !probe.CaptureRow(nextRow))
                return false;
        }
        return Reveal(text, (candidate ?? wrapped) is { } hit ? Convert(new(hit.Start, hit.End), probe, _view) : null);

        static bool Equal(char a, char b) => char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
        static bool Before(TerminalPoint a, TerminalPoint b) =>
            a.Row < b.Row || (a.Row == b.Row && a.Column < b.Column);
    }

    // Each attachment exchanges points in its own captured frame; convert through the engine.
    private static TerminalSelection? Convert(TerminalSelection? value, TerminalSession.Attachment? from, TerminalSession.Attachment? to) =>
        value != null && from != null && to != null &&
        from.ToEngine(value.Start) is { } s && from.ToEngine(value.End) is { } e &&
        to.FromEngine(s) is { } start && to.FromEngine(e) is { } end
            ? value with { Start = start, End = end }
            : null;

    private bool Reveal(string text, TerminalSelection? match)
    {
        _query = text;
        if (_view != null)
            _view.Match = match;
        _match = match;
        _overlay.InvalidatePaint();
        if (match == null)
            return false;
        var (start, end, _) = match;
        if (start.Row < Frame.Top || end.Row >= Frame.Top + Frame.Rows.Length)
        {
            int spare = Math.Max(0, Frame.Rows.Length - (end.Row - start.Row + 1));
            Refresh(Math.Max(0, Frame.History - start.Row + spare / 2));
        }
        return true;
    }
}

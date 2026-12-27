using System.Text;

namespace Fuju.Terminal;

/// <summary>Portable text grid replay. Feed Vt to an empty grid of the same size.
/// Version 1 reproduces text, indexed and RGB SGR styles, soft wraps and cursor position.
/// Images, links, application modes and shell metadata are excluded.</summary>
public sealed record TerminalSnapshot(int Version, int Columns, int Rows, int HistoryRows,
    TerminalPoint Cursor, string Text, string Vt);

public sealed partial class TerminalSession
{
    /// <summary>Read plain text, optionally joining soft wraps and including retained history.</summary>
    public async Task<string> ReadAsync(bool includeHistory = false, bool unwrap = true,
        CancellationToken cancellationToken = default)
    {
        string result = "";
        await QueueAsync(() =>
        {
            result = _engine.ScreenText(includeHistory, unwrap);
            return null;
        }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Read an inclusive range of the retained grid. Row zero is the oldest retained row.</summary>
    public async Task<string> ReadAsync(TerminalSelection selection, bool unwrap = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        string result = "";
        await QueueAsync(() =>
        {
            int last = _engine.Grid.History + _size.Rows - 1;
            ValidatePoint(selection.Start, last);
            ValidatePoint(selection.End, last);
            result = Select(selection, unwrap);
            return null;
        }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private string Select(TerminalSelection s, bool unwrap) =>
        _engine.SelectText(s.Start.Column, s.Start.Row, s.End.Column, s.End.Row, s.Rectangle, unwrap);

    private void ValidatePoint(TerminalPoint point, int last)
    {
        if ((uint)point.Column >= _size.Columns || (uint)point.Row > last)
            throw new ArgumentOutOfRangeException(nameof(point));
    }

    /// <summary>Find non-overlapping matches. Results are UTF-16 offsets into unwrapped ReadAsync text.</summary>
    public async Task<IReadOnlyList<int>> SearchAsync(string text, bool includeHistory = true,
        bool ignoreCase = false, int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults);
        string source = await ReadAsync(includeHistory, true, cancellationToken).ConfigureAwait(false);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        List<int> hits = [];
        int index = 0;
        while (hits.Count < maxResults && (index = source.IndexOf(text, index, comparison)) >= 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hits.Add(index);
            index += text.Length;
        }
        return hits;
    }

    /// <summary>Take a consistent portable snapshot. Replays over 32 million UTF-16 units are rejected.</summary>
    public async Task<TerminalSnapshot> SnapshotAsync(bool includeHistory = false,
        CancellationToken cancellationToken = default)
    {
        TerminalSnapshot? result = null;
        await QueuePagesAsync(async () =>
        {
            result = await SnapshotAsyncCore(includeHistory, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return result!;
    }

    // No other executor job can mutate the terminal. Release the engine lock
    // between captures so views can keep painting during a long replay export.
    private async Task<TerminalSnapshot> SnapshotAsyncCore(bool includeHistory, CancellationToken token)
    {
        var frame = new EngineFrame();
        var vt = new StringBuilder("\e[0m");
        string text;
        lock (_gate)
        {
            text = _engine.ScreenText(includeHistory);
            _engine.Capture(frame, 0, (ulong)Environment.TickCount64, true);
        }
        var cursor = frame.Cursor;
        int history = includeHistory ? frame.History : 0;
        int total = history + _size.Rows;
        EngineCell pen = default;
        bool wrapped = false, spacer = false;
        int batch = 0;
        for (int row = 0; row < total;)
        {
            token.ThrowIfCancellationRequested();
            _stop.Token.ThrowIfCancellationRequested();
            int offset = Math.Max(0, history - row);
            if (history > 0)
                lock (_gate)
                    _engine.Capture(frame, offset, (ulong)Environment.TickCount64, true);
            for (int i = row - history + offset; i < frame.Rows.Length; i++, row++)
            {
                if (OperatingSystem.IsBrowser() && batch >= 16384)
                {
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    token.ThrowIfCancellationRequested();
                    _stop.Token.ThrowIfCancellationRequested();
                    batch = 0;
                }
                var line = frame.Rows[i];
                batch += line.Cells.Length;
                // A wide character supplies its own spacer, even across frame boundaries.
                if (spacer && line.Cells[0].Width != EngineWidth.Wide)
                    vt.Append(' ');
                int start = vt.Length;
                spacer = AppendLine(vt, line, ref pen);
                if (wrapped && !line.Wrap && vt.Length == start)
                {
                    // Printing advances a pending wrap. Clear the temporary cell again.
                    vt.Append("\e[0m \b\e[K");
                    pen = default;
                }
                wrapped = line.Wrap;
                if (!line.Wrap && row + 1 < total)
                {
                    // Scrolling creates a blank row in the current background.
                    // Its trimmed tail must inherit the terminal default.
                    if (pen.Background != 0 || pen.BackgroundIndex >= 0)
                    {
                        vt.Append("\e[0m");
                        pen = default;
                    }
                    vt.Append("\r\n");
                }
                if (vt.Length > 32_000_000)
                    throw new InvalidOperationException("The VT replay exceeds the snapshot limit.");
            }
        }
        if (spacer)
            vt.Append(' ');
        vt.Append($"\e[0m\e[{cursor.Y + 1};{cursor.X + 1}H");
        if (!cursor.Visible)
            vt.Append("\e[?25l");
        return new(1, _size.Columns, _size.Rows, history, new(cursor.X, history + cursor.Y), text, vt.ToString());
    }

    private static bool AppendLine(StringBuilder vt, EngineRow row, ref EngineCell pen)
    {
        var cells = row.Cells;
        int count = cells.Length;
        while (!row.Wrap && count > 0 && cells[count - 1].Scalar == 0 &&
            cells[count - 1].Background == 0 && cells[count - 1].Style == 0 && cells[count - 1].Underline == 0)
            count--;
        for (int x = 0; x < count; x++)
        {
            ref readonly var cell = ref cells[x];
            if (cell.Width == EngineWidth.SpacerTail)
                continue;
            if (pen.Style != cell.Style || pen.Underline != cell.Underline ||
                pen.Foreground != cell.Foreground || pen.Background != cell.Background ||
                pen.UnderlineColor != cell.UnderlineColor || pen.ForegroundIndex != cell.ForegroundIndex ||
                pen.BackgroundIndex != cell.BackgroundIndex || pen.UnderlineIndex != cell.UnderlineIndex)
            {
                AppendStyle(vt, cell);
                pen = cell;
            }
            if (cell.Width == EngineWidth.SpacerHead && row.Wrap && x == cells.Length - 1)
                return true;
            if (cell.Width == EngineWidth.SpacerHead || cell.IsImagePlaceholder || cell.Scalar == 0)
                vt.Append(' ');
            else if (cell.Count == 0)
                AppendScalar(vt, cell.Scalar);
            else
                foreach (uint scalar in row.Grapheme(x))
                    AppendScalar(vt, scalar);
        }
        return false;
    }

    private static void AppendScalar(StringBuilder vt, uint scalar)
    {
        if (scalar < 32 || scalar is >= 127 and < 160)
            vt.Append(' ');
        else if (scalar == 0x10EEEE || !Rune.TryCreate(scalar, out var rune))
            vt.Append((char)Rune.ReplacementChar.Value);
        else if (rune.IsBmp)
            vt.Append((char)rune.Value);
        else
        {
            Span<char> chars = stackalloc char[2];
            vt.Append(chars[..rune.EncodeToUtf16(chars)]);
        }
    }

    private static void AppendStyle(StringBuilder vt, in EngineCell cell)
    {
        vt.Append("\e[0");
        var style = cell.Style;
        if ((style & EngineStyle.Bold) != 0) vt.Append(";1");
        if ((style & EngineStyle.Faint) != 0) vt.Append(";2");
        if ((style & EngineStyle.Italic) != 0) vt.Append(";3");
        if ((style & EngineStyle.Blink) != 0) vt.Append(";5");
        if ((style & EngineStyle.Inverse) != 0) vt.Append(";7");
        if ((style & EngineStyle.Invisible) != 0) vt.Append(";8");
        if ((style & EngineStyle.Strikethrough) != 0) vt.Append(";9");
        if ((style & EngineStyle.Overline) != 0) vt.Append(";53");
        if (cell.Underline != 0) vt.Append(";4:").Append((int)cell.Underline);
        Color(vt, 38, cell.ForegroundIndex, cell.Foreground);
        Color(vt, 48, cell.BackgroundIndex, cell.Background);
        Color(vt, 58, cell.UnderlineIndex, cell.UnderlineColor);
        vt.Append('m');

        static void Color(StringBuilder vt, int channel, int index, uint argb)
        {
            if (index >= 0)
                vt.Append($";{channel};5;{index}");
            else if (argb != 0)
                vt.Append($";{channel};2;{argb >> 16 & 255};{argb >> 8 & 255};{argb & 255}");
        }
    }
}

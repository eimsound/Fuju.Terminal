using System.Numerics;
using System.Text;

namespace Fuju.Terminal;

// Lays out output on a screen of the terminal engine that each thread keeps for it.
internal sealed class OutputLayout
{
    internal const int MaxColumns = 32767;
    // Rows the screen keeps visible. Output that runs past them scrolls into history and is read back from there.
    private const int MaxScreenRows = 256;
    private static ReadOnlySpan<byte> LineFeedReturns => "\e[20h"u8;
    private static ReadOnlySpan<byte> PrimaryScreen => "\e[?47l"u8;

    [ThreadStatic] private static OutputLayout? t_current;
    private readonly EngineFrame _frame = new();
    private readonly List<TerminalRow> _rows = [];
    private TerminalEngine? _engine;
    private byte[] _bytes = new byte[256];

    internal static OutputLayout Current => t_current ??= new();

    internal TerminalRow[] Layout(ReadOnlySpan<char> text, int columns)
    {
        int length = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (_bytes.Length < length)
            _bytes = new byte[Math.Max(length, _bytes.Length * 2)];
        int count = Encoding.UTF8.GetBytes(text, _bytes);
        var rows = Layout(_bytes.AsSpan(0, count), columns);
        if (_bytes.Length > 64 * 1024)
            _bytes = new byte[256];
        return rows;
    }

    internal TerminalRow[] Layout(ReadOnlySpan<byte> utf8, int columns)
    {
        // Each character takes at most two columns and each line feed starts a row.
        int lines = utf8.Count((byte)'\n');
        long estimate = lines + (2L * (utf8.Length - lines) + columns - 1) / columns + 1;
        int screen = (int)Math.Min(MaxScreenRows, Math.Max(1, estimate));
        screen = Math.Min((int)BitOperations.RoundUpToPowerOf2((uint)screen), MaxScreenRows);
        var engine = Prepare(columns, screen);
        engine.Write(utf8);
        if (engine.Alternate)
            engine.Write(PrimaryScreen);
        if (engine.Columns != columns)
            engine.Resize(columns, screen, 8, 16);
        return Read(engine);
    }

    private TerminalEngine Prepare(int columns, int rows)
    {
        if (_engine is null)
        {
            _engine = new TerminalEngine(columns, rows, historyLines: int.MaxValue, imageBytes: 0);
        }
        else
        {
            _engine.Reset();
            if (_engine.Columns != columns || _engine.Rows != rows)
                _engine.Resize(columns, rows, 8, 16);
        }
        _engine.Write(LineFeedReturns);
        return _engine;
    }

    // Detach rows up to the last one with content. Blank rows between pages are kept until it is known whether
    // content follows them.
    private TerminalRow[] Read(TerminalEngine engine)
    {
        _rows.Clear();
        int history = engine.Grid.History, screen = engine.Rows, total = history + screen;
        int last = 0;
        for (int top = 0; top < total; top += screen)
        {
            engine.Capture(_frame, Math.Max(0, history - top), 0, force: true);
            var rows = _frame.Rows;
            int first = top - _frame.Top, pending = -1;
            for (int y = first; y < rows.Length; y++)
            {
                var row = rows[y];
                bool content = HasContent(row);
                if (!content && !(top == 0 && y == first))
                {
                    if (pending < 0)
                        pending = y;
                    continue;
                }
                for (int p = pending < 0 ? y : pending; p < y; p++)
                    _rows.Add(Detach(rows[p]));
                pending = -1;
                _rows.Add(Detach(row));
                if (content)
                    last = _rows.Count - 1;
            }
            if (pending >= 0 && top + screen < total)
                for (int p = pending; p < rows.Length; p++)
                    _rows.Add(Detach(rows[p]));
        }
        var result = new TerminalRow[last + 1];
        for (int i = 0; i < result.Length; i++)
            result[i] = _rows[i];
        _rows.Clear();
        return result;
    }

    private static bool HasContent(EngineRow row)
    {
        foreach (ref readonly var cell in row.Cells)
            if ((cell.Scalar != 0 && !cell.IsImagePlaceholder) || cell.Background != 0 ||
                (cell.Style & (EngineStyle.Inverse | EngineStyle.Overline | EngineStyle.Strikethrough)) != 0 ||
                cell.Underline != EngineUnderline.None)
                return true;
        return false;
    }

    private static TerminalRow Detach(EngineRow row)
    {
        var cells = row.Cells.ToArray();
        int start = cells[0].First, end = cells[^1].First + cells[^1].Count;
        for (int x = 0; x < cells.Length; x++)
        {
            cells[x].Detach();
            cells[x].First -= start;
        }
        return new TerminalRow(cells, row.Scalars[start..end].ToArray(), row.Continuation);
    }
}

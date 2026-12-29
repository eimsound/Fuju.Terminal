namespace Fuju.Terminal;

// All colors are opaque ARGB. Zero means inherit the terminal default, or the
// text color for an underline. Apply inverse and invisible when composing.
internal partial struct EngineCell
{
    internal readonly bool HasHyperlink => (_metadata & EngineNative.LinkMask) != 0;
    internal readonly int ForegroundIndex => PaletteIndex(EngineNative.FgShift);
    internal readonly int BackgroundIndex => PaletteIndex(EngineNative.BgShift);
    internal readonly int UnderlineIndex => PaletteIndex(EngineNative.UlShift);
    internal readonly bool IsImagePlaceholder => Scalar == 0x10EEEE;
    internal readonly EngineStyle Style => (EngineStyle)(_flags & EngineNative.StyleMask);
    internal readonly EngineUnderline Underline =>
        (EngineUnderline)((_flags & EngineNative.UnderlineMask) >> EngineNative.UnderlineShift);

    private readonly int PaletteIndex(int shift) =>
        (int)((_metadata >> shift) & EngineNative.IndexMask) - EngineNative.PaletteBias;

    internal readonly TerminalAttributes Attributes => new()
    {
        Foreground = TerminalColor.FromEngine(Foreground, ForegroundIndex),
        Background = TerminalColor.FromEngine(Background, BackgroundIndex),
        UnderlineColor = TerminalColor.FromEngine(UnderlineColor, UnderlineIndex),
        Style = (TerminalTextStyle)Style,
        Underline = (TerminalUnderline)Underline
    };

    // A cell of a row built outside the engine. Grapheme scalars live out of line from first.
    internal static EngineCell Create(uint scalar, int first, int count, EngineWidth width, in TerminalAttributes attributes)
    {
        var cell = new EngineCell { Scalar = scalar, First = first, Count = count, Width = width };
        cell.SetAttributes(attributes);
        return cell;
    }

    // Keep what a row shows: drop links, prompts and image placeholders, and give palette entries
    // their xterm colours so a palette the output redefined does not apply.
    internal void Detach()
    {
        if (IsImagePlaceholder)
        {
            Scalar = 0;
            Count = 0;
        }
        Semantic = EngineSemantic.Output;
        SetAttributes(Attributes);
    }

    internal void SetAttributes(in TerminalAttributes attributes)
    {
        Foreground = attributes.Foreground.Argb;
        Background = attributes.Background.Argb;
        UnderlineColor = attributes.UnderlineColor.Argb;
        _flags = ((uint)attributes.Style & EngineNative.StyleMask) |
            (((uint)attributes.Underline << EngineNative.UnderlineShift) & EngineNative.UnderlineMask);
        _metadata = Index(attributes.Foreground, EngineNative.FgShift) | Index(attributes.Background, EngineNative.BgShift) |
            Index(attributes.UnderlineColor, EngineNative.UlShift);
    }

    private static uint Index(TerminalColor color, int shift) =>
        color.PaletteIndex < 0 ? 0 : (uint)(color.PaletteIndex + EngineNative.PaletteBias) << shift;
}

internal readonly struct EngineCursor(int x, int y, bool visible, bool blink, EngineCursorShape shape,
    bool wideTail, bool password, uint color)
{
    internal readonly int X = x, Y = y;
    internal readonly bool Visible = visible, Blink = blink, WideTail = wideTail, Password = password;
    internal readonly EngineCursorShape Shape = shape;
    internal readonly uint Color = color;
}

internal sealed class EngineRow
{
    private EngineCell[] _cells = [];
    private uint[] _scalars = [];
    internal ReadOnlySpan<EngineCell> Cells => _cells;
    internal ReadOnlySpan<uint> Scalars => _scalars;
    internal bool Wrap { get; private set; }
    internal bool Continuation { get; private set; }
    internal int Prompt { get; private set; }

    // Empty for single codepoints. Otherwise includes the base scalar.
    internal ReadOnlySpan<uint> Grapheme(int column)
    {
        ref readonly var cell = ref _cells[column];
        return _scalars.AsSpan(cell.First, cell.Count);
    }

    internal unsafe void Copy(in EngineNative.Row row, EngineCell* cells, uint* scalars, int columns)
    {
        Wrap = row.Wrap != 0;
        Continuation = row.Continuation != 0;
        Prompt = row.Prompt;
        if (_cells.Length != columns)
            _cells = new EngineCell[columns];
        new ReadOnlySpan<EngineCell>(cells, columns).CopyTo(_cells);
        int start = _cells[0].First;
        int length = _cells[^1].First + _cells[^1].Count - start;
        if (_scalars.Length < length)
            _scalars = new uint[Math.Max(length, _scalars.Length * 2)];
        if (length != 0)
            new ReadOnlySpan<uint>(scalars + start, length).CopyTo(_scalars);
        if (start != 0)
            foreach (ref var cell in _cells.AsSpan())
                cell.First -= start;
    }
}

// Each viewer owns a frame. A capture updates it in place. No native
// pointer escapes and other viewers keep their last captured content.
internal sealed class EngineFrame
{
    private EngineRow[] _rows = [];
    private int[] _dirty = [];
    private EnginePlacement[] _images = [];
    private int _dirtyCount, _imageCount;
    internal ReadOnlySpan<EngineRow> Rows => _rows;
    internal ReadOnlySpan<int> DirtyRows => _dirty.AsSpan(0, _dirtyCount);
    internal ReadOnlySpan<EnginePlacement> Images => _images.AsSpan(0, _imageCount);
    internal uint PaletteOverrides { get; private set; }
    internal bool ForegroundOverride { get; private set; }
    internal bool BackgroundOverride { get; private set; }
    internal bool CursorOverride { get; private set; }
    internal ulong? NextAnimationMs { get; private set; }
    internal ulong PlacementsGeneration { get; private set; }
    internal int Columns { get; private set; }
    internal int History { get; private set; }
    internal int Top { get; private set; }
    internal bool Alternate { get; private set; }
    internal bool MouseTracking { get; private set; }
    internal uint Foreground { get; private set; }
    internal uint Background { get; private set; }
    internal EngineCursor Cursor { get; private set; }

    internal unsafe void Copy(EngineNative.Frame* f, int columns, int rows)
    {
        if (_rows.Length != rows)
        {
            _rows = new EngineRow[rows];
            _dirty = new int[rows];
            for (int i = 0; i < rows; i++)
                _rows[i] = new EngineRow();
        }
        Columns = columns;
        History = f->History;
        Top = f->Top;
        Alternate = f->Alternate != 0;
        MouseTracking = f->Mouse != 0;
        Foreground = f->Foreground;
        Background = f->Background;
        Cursor = new(f->X, f->Y, f->Visible != 0, f->Blink != 0, f->Shape, f->Tail != 0, f->Password != 0, f->CursorColor);
        PaletteOverrides = f->PaletteOverrides;
        ForegroundOverride = f->ForegroundOverride != 0;
        BackgroundOverride = f->BackgroundOverride != 0;
        CursorOverride = f->CursorOverride != 0;
        NextAnimationMs = f->Animated != 0 ? f->NextMs : null;
        PlacementsGeneration = f->Generation;
        _dirtyCount = f->Dirty;
        for (int i = 0; i < _dirtyCount; i++)
        {
            ref readonly var row = ref f->Rows[i];
            _dirty[i] = row.Y;
            _rows[row.Y].Copy(in row, f->Cells + i * columns, f->Scalars, columns);
        }
        _imageCount = f->Count;
        if (_images.Length < _imageCount)
            _images = new EnginePlacement[Math.Max(_imageCount, _images.Length * 2)];
        new ReadOnlySpan<EnginePlacement>(f->Images, _imageCount).CopyTo(_images);
    }
}

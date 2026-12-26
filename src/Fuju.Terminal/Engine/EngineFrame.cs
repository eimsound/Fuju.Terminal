using System.Runtime.InteropServices;

namespace Fuju.Terminal;

[Flags]
internal enum EngineStyle : uint
{
    Bold = 1, Italic = 2, Faint = 4, Blink = 8, Inverse = 16, Invisible = 32, Strikethrough = 64, Overline = 128
}

internal enum EngineUnderline { None, Single, Double, Curly, Dotted, Dashed }
internal enum EngineWidth { Narrow, Wide, SpacerTail, SpacerHead }
internal enum EngineSemantic { Output, Input, Prompt }
internal enum EngineCursorShape { Bar, Block, Underline, Hollow }
internal enum EngineImageKind { Virtual, Relative, Fixed }
internal enum EngineLayer { BelowBackground, BelowText, AboveText }
internal enum EnginePixelFormat { Rgb, Rgba, Png, GrayAlpha, Gray }

// All colors are opaque ARGB. Zero means inherit the terminal default, or the
// text color for an underline. Apply inverse and invisible when composing.
[StructLayout(LayoutKind.Sequential)]
internal struct EngineCell
{
    internal uint Scalar;
    internal int First, Count;
    internal uint Foreground, Background, UnderlineColor;
    private uint _flags;
    internal EngineWidth Width;
    internal EngineSemantic Semantic;
    private uint _metadata;

    internal readonly bool HasHyperlink => (_metadata & 1) != 0;
    internal readonly int ForegroundIndex => (int)((_metadata >> 1) & 511) - 1;
    internal readonly int BackgroundIndex => (int)((_metadata >> 10) & 511) - 1;
    internal readonly int UnderlineIndex => (int)((_metadata >> 19) & 511) - 1;
    internal readonly bool IsImagePlaceholder => Scalar == 0x10EEEE;
    internal readonly EngineStyle Style => (EngineStyle)(_flags & 255);
    internal readonly EngineUnderline Underline => (EngineUnderline)((_flags >> 8) & 7);
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct EnginePlacement
{
    internal readonly ulong Generation;
    internal readonly uint ImageId, PlacementId;
    internal readonly EngineImageKind Kind;
    internal readonly EngineLayer Layer;
    internal readonly int Z, Column, Row;
    internal readonly uint Columns, Rows, OffsetX, OffsetY, Width, Height;
    internal readonly uint SourceX, SourceY, SourceWidth, SourceHeight;
    private readonly uint _reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct EngineImage
{
    internal readonly ulong Generation;
    internal readonly uint Width, Height;
    internal readonly EnginePixelFormat Format;
    internal readonly int ByteCount;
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
    internal (ulong, ulong) Identity { get; private set; }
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
        Identity = (row.Id, row.Serial);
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
        NextAnimationMs = f->NextMs == ulong.MaxValue ? null : f->NextMs;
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

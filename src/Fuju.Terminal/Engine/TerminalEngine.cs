using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Fuju.Terminal;

internal enum EngineEvent
{
    Writeback, Bell, Title, WorkingDirectory, RenderHold, Reset, PromptStart, InputStart, OutputStart, CommandEnd,
    UnknownApc, UnknownOsc, ClipboardWrite, ClipboardRead, Notification, Progress, Resize, ProgramStatus
}

internal readonly struct EngineReply(bool allowed, ReadOnlyMemory<byte> text = default)
{
    internal readonly bool Allowed = allowed;
    internal readonly ReadOnlyMemory<byte> Text = text;
}

internal delegate EngineReply EngineCallback(int kind, int a, int b, ReadOnlySpan<byte> data, ReadOnlySpan<byte> extra);

// Serialize all access on the session executor. Effects run inline and must
// copy any bytes they retain. Never call the engine from an effect.
internal sealed unsafe partial class TerminalEngine : IDisposable
{
    private const int NoValue = -4, OutOfSpace = -3;
    private nint _handle;
    private GCHandle _context;
    private readonly EngineCallback? _callback;
    private ExceptionDispatchInfo? _error;
    private bool _busy;
    private EngineFrame? _last;
    private int _offset;
    private byte[] _buffer = new byte[256];

    internal int Columns { get; private set; }
    internal int Rows { get; private set; }
    internal bool Held { get; private set; }

    internal TerminalEngine(int columns, int rows, int cellWidth = 8, int cellHeight = 16,
        int historyLines = 10000, int historyBytes = 64 << 20, int imageBytes = 10_000_000,
        EngineCallback? callback = null)
    {
        ValidateSize(columns, rows, cellWidth, cellHeight);
        ArgumentOutOfRangeException.ThrowIfNegative(historyLines);
        ArgumentOutOfRangeException.ThrowIfNegative(historyBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(imageBytes);
        _callback = callback;
        _context = GCHandle.Alloc(this, GCHandleType.Weak);
        Check(EngineNative.New(out _handle, &Dispatch, GCHandle.ToIntPtr(_context),
            (ushort)columns, (ushort)rows, (uint)cellWidth, (uint)cellHeight, (nuint)historyLines,
            (nuint)historyBytes, (ulong)imageBytes));
        Columns = columns;
        Rows = rows;
    }

    ~TerminalEngine() => Release();

    public void Dispose()
    {
        if (_busy)
            throw new InvalidOperationException("Cannot dispose a terminal during a callback.");
        Release();
        GC.SuppressFinalize(this);
    }

    private void Release()
    {
        if (_handle != 0)
        {
            EngineNative.Free(_handle);
            _handle = 0;
        }
        if (_context.IsAllocated)
            _context.Free();
    }

    // Keep the owner alive even while native code only holds its weak handle.
    private readonly ref struct Call
    {
        private readonly TerminalEngine _owner;

        internal Call(TerminalEngine owner)
        {
            ObjectDisposedException.ThrowIf(owner._handle == 0, owner);
            if (owner._busy)
                throw new InvalidOperationException("Terminal callbacks cannot reenter the engine.");
            _owner = owner;
            owner._busy = true;
        }

        public void Dispose()
        {
            _owner._busy = false;
            var error = _owner._error;
            _owner._error = null;
            error?.Throw();
        }
    }

    [UnmanagedCallersOnly]
    private static int Dispatch(nint context, EngineEvent kind, int a, int b, byte* data, nuint size,
        byte* extra, nuint extraSize, nint request)
    {
        var engine = (TerminalEngine?)GCHandle.FromIntPtr(context).Target;
        if (engine is null)
            return 0;
        try
        {
            if (kind == EngineEvent.RenderHold)
                engine.Held = a != 0;
            if (engine._callback is null || engine._error is not null)
                return 0;
            var reply = engine._callback((int)kind, a, b, new(data, checked((int)size)), new(extra, checked((int)extraSize)));
            if (!reply.Allowed)
                return 0;
            if (kind == EngineEvent.ClipboardRead)
                fixed (byte* p = reply.Text.Span)
                    EngineNative.Reply(request, p, (nuint)reply.Text.Length);
            return 1;
        }
        catch (Exception error)
        {
            engine._error = ExceptionDispatchInfo.Capture(error);
            return 0;
        }
    }

    private static void Check(int result)
    {
        if (result == -1)
            throw new OutOfMemoryException();
        if (result != 0)
            throw new InvalidOperationException($"libghostty-vt returned {result}.");
    }

    private static void ValidateSize(int columns, int rows, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, int.MaxValue / columns);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, int.MaxValue / rows);
    }

    internal void Write(ReadOnlySpan<byte> bytes)
    {
        using var call = new Call(this);
        fixed (byte* data = bytes)
            EngineNative.Write(_handle, data, (nuint)bytes.Length);
    }

    internal void Reset()
    {
        using var call = new Call(this);
        EngineNative.Reset(_handle);
        _last = null;
    }

    internal void Resize(int columns, int rows, int cellWidth, int cellHeight)
    {
        using var call = new Call(this);
        ValidateSize(columns, rows, cellWidth, cellHeight);
        Check(EngineNative.Resize(_handle, (ushort)columns, (ushort)rows, (uint)cellWidth, (uint)cellHeight));
        Columns = columns;
        Rows = rows;
        _last = null;
    }

    internal void SetColors(uint foreground, uint background, uint cursor, bool dark, ReadOnlySpan<uint> palette = default)
    {
        using var call = new Call(this);
        if (!palette.IsEmpty && palette.Length != 256)
            throw new ArgumentException("A terminal palette contains 256 colors.", nameof(palette));
        fixed (uint* p = palette)
            Check(EngineNative.Colors(_handle, foreground, background, cursor, dark ? 1 : 0, p));
        _last = null;
    }

    internal bool Mode(ushort number, bool ansi = false)
    {
        using var call = new Call(this);
        return EngineNative.Mode(_handle, number, ansi ? 1 : 0) != 0;
    }

    // The session owns the synchronized-output timeout. On timeout it can
    // request one forced snapshot without resetting the program's mode.
    internal bool Capture(EngineFrame frame, int offsetFromBottom, ulong nowMs, bool force = false)
    {
        using var call = new Call(this);
        ArgumentOutOfRangeException.ThrowIfNegative(offsetFromBottom);
        bool full = _last != frame || _offset != offsetFromBottom;
        _last = null;
        Check(EngineNative.Capture(_handle, offsetFromBottom, nowMs, full ? 1 : 0, force ? 1 : 0, out var f));
        if (f == null)
            return false;
        frame.Copy(f, Columns, Rows);
        _last = frame;
        _offset = offsetFromBottom;
        return true;
    }

    // A short destination returns false with ByteCount set. A stale
    // generation returns false with an empty descriptor.
    internal bool CopyPixels(in EnginePlacement placement, Span<byte> destination, out EngineImage image)
    {
        using var call = new Call(this);
        fixed (byte* data = destination)
        {
            int result = EngineNative.Pixels(_handle, placement.ImageId, placement.Generation,
                out image, data, (nuint)destination.Length);
            if (result == NoValue)
                image = default;
            else if (result != OutOfSpace)
                Check(result);
            return result == 0;
        }
    }

    internal string ScreenText(bool includeHistory = false, bool unwrap = true) =>
        Extract(includeHistory ? 2 : 1, 0, 0, 0, 0, false, unwrap);

    // Selection endpoints are inclusive, with row zero at the start of history.
    internal string SelectText(int x, int y, int endX, int endY, bool rectangle = false, bool unwrap = true) =>
        Extract(0, x, y, endX, endY, rectangle, unwrap);

    internal string? Hyperlink(int x, int y)
    {
        string value = Extract(3, x, y, 0, 0, false, false);
        return value.Length == 0 ? null : value;
    }

    private string Extract(int area, int x, int y, int x2, int y2, bool rect, bool unwrap)
    {
        using var call = new Call(this);
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(x, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfNegative(x2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(x2, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegative(y2);
        while (true)
        {
            fixed (byte* data = _buffer)
            {
                nuint len;
                int result = area == 3
                    ? EngineNative.Hyperlink(_handle, (ushort)x, y, data, (nuint)_buffer.Length, out len)
                    : EngineNative.Text(_handle, area, (ushort)x, y, (ushort)x2, y2, rect ? 1 : 0,
                        unwrap ? 1 : 0, data, (nuint)_buffer.Length, out len);
                if (result == NoValue)
                    return string.Empty;
                if (!Retry(result, len))
                    return Encoding.UTF8.GetString(data, checked((int)len));
            }
        }
    }

    private bool Retry(int result, nuint length)
    {
        if (result == OutOfSpace && length > (nuint)_buffer.Length)
        {
            _buffer = new byte[checked((int)length)];
            return true;
        }
        Check(result);
        return false;
    }
}

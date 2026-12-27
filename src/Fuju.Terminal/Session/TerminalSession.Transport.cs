namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    /// <summary>Read a stream to EOF. Writable duplex streams also receive input unless readOnly is set.</summary>
    /// <remarks>The stream must support concurrent asynchronous reads and writes for duplex operation.
    /// EOF has status zero. The session disposes the stream unless leaveOpen is set.</remarks>
    public static TerminalSession FromStream(Stream stream, TerminalSessionOptions? options = null,
        bool readOnly = false, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("The stream must support reading.", nameof(stream));
        return new(new StreamTransport(stream, !readOnly && stream.CanWrite, leaveOpen), options);
    }

    /// <summary>Launch a local process. The PTY's grid and any specified cell dimensions take precedence.</summary>
    public static TerminalSession StartLocal(LocalPtyOptions? process = null, TerminalSessionOptions? options = null)
    {
        options ??= new();
        process ??= new()
        {
            Columns = options.Columns, Rows = options.Rows,
            CellWidth = options.CellWidth, CellHeight = options.CellHeight
        };
        var size = new Size(process.Columns, process.Rows,
            process.CellWidth != ITerminalTransport.UnknownPixels ? process.CellWidth : options.CellWidth,
            process.CellHeight != ITerminalTransport.UnknownPixels ? process.CellHeight : options.CellHeight);
        size.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(options.HistoryLines);
        ArgumentOutOfRangeException.ThrowIfNegative(options.HistoryBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.ImageBytes);
        var pty = LocalPty.Start(process);
        try
        {
            return new(pty, options, size);
        }
        catch
        {
            _ = ObserveCompletionAsync(pty.DisposeAsync().AsTask());
            throw;
        }
    }

    private sealed class StreamTransport(Stream stream, bool writable, bool leaveOpen) : ITerminalTransport
    {
        public bool CanWrite { get; } = writable;
        public Task<int> ExitCode => Task.FromResult(0);

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            stream.ReadAsync(buffer, cancellationToken);

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public ValueTask ResizeAsync(int cols, int rows, int cellWidth, int cellHeight,
            CancellationToken cancellationToken) => default;

        public ValueTask DisposeAsync() => leaveOpen ? default : stream.DisposeAsync();
    }
}

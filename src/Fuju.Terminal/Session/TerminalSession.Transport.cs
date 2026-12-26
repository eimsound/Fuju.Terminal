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
        process ??= new();
        options ??= new();
        var pty = LocalPty.Start(process);
        try
        {
            return new(pty, options, new(process.Columns, process.Rows,
                process.CellWidth > 0 ? process.CellWidth : options.CellWidth,
                process.CellHeight > 0 ? process.CellHeight : options.CellHeight));
        }
        catch
        {
            _ = pty.DisposeAsync();
            throw;
        }
    }

    private sealed class StreamTransport(Stream stream, bool writable, bool leaveOpen) : ITerminalTransport
    {
        internal bool Writable { get; } = writable;
        public Task<int> ExitCode => Task.FromResult(0);

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            await stream.ReadAsync(buffer, cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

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

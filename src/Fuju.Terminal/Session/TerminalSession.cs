using System.Threading.Channels;

namespace Fuju.Terminal;

/// <summary>A host-owned terminal that continues running without any attached views.</summary>
/// <remarks>Dispose starts shutdown. Await DisposeAsync to join the pumps and release the transport.</remarks>
public sealed partial class TerminalSession : Observable, IDisposable, IAsyncDisposable
{
    private readonly TerminalSessionOptions _options;
    private readonly ITerminalTransport? _transport;
    private readonly TerminalEngine _engine;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<Job> _jobs = Channel.CreateBounded<Job>(new BoundedChannelOptions(32)
    {
        SingleReader = true
    });
    private readonly Channel<Output> _output = Channel.CreateBounded<Output>(new BoundedChannelOptions(16)
    {
        SingleReader = true, SingleWriter = true
    });
    private readonly Task _executor, _writer, _reader;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile int _disposed;
    private Size _size;

    internal readonly struct Size(int columns, int rows, int cellWidth, int cellHeight)
    {
        internal int Columns { get; init; } = columns;
        internal int Rows { get; init; } = rows;
        internal int CellWidth { get; } = cellWidth;
        internal int CellHeight { get; } = cellHeight;
        internal bool Same(Size other) => Columns == other.Columns && Rows == other.Rows &&
            CellWidth == other.CellWidth && CellHeight == other.CellHeight;

        internal void Validate()
        {
            if (Columns is < 1 or > 32767 || Rows is < 1 or > 32767 || Columns * Rows > 1_000_000 ||
                CellWidth < 1 || CellHeight < 1 || CellWidth > int.MaxValue / Columns || CellHeight > int.MaxValue / Rows)
                throw new ArgumentOutOfRangeException(nameof(Size));
        }
    }

    private sealed record Job(Func<Output?> Run, CancellationToken Token, bool Paged)
    {
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Output(byte[]? Data, Size Size = default, Job? Job = null);

    /// <summary>Create a feed-only terminal.</summary>
    public TerminalSession(TerminalSessionOptions? options = null) : this(null, options) { }

    /// <summary>Start reading from a transport. The session assumes ownership on successful construction.</summary>
    public TerminalSession(ITerminalTransport? transport, TerminalSessionOptions? options = null)
        : this(transport, options ?? new(), null) { }

    private TerminalSession(ITerminalTransport? transport, TerminalSessionOptions options, Size? initial)
    {
        _options = options;
        _size = initial ?? new(_options.Columns, _options.Rows, _options.CellWidth, _options.CellHeight);
        _size.Validate();
        _transport = transport;
        _engine = new(_size.Columns, _size.Rows, _size.CellWidth, _size.CellHeight,
            _options.HistoryLines, _options.HistoryBytes, _options.ImageBytes, Effect);
        _running = transport != null;
        if (transport is LocalPty { ShellIntegrationState: ShellIntegrationState.Injected })
            _confidence = ShellIntegrationConfidence.Injected;
        _executor = Start(ExecuteAsync);
        _writer = Start(WriteAsync);
        _reader = transport == null ? Task.CompletedTask : Start(PumpAsync);
    }

    private static Task Start(Func<Task> run) => OperatingSystem.IsBrowser() ? YieldAsync(run) : Task.Run(run);

    private static async Task YieldAsync(Func<Task> run)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await run().ConfigureAwait(false);
    }

    /// <summary>Whether program input is accepted.</summary>
    public bool CanWrite => _running && _transport is not StreamTransport { Writable: false } && _disposed == 0;

    /// <summary>Completes after output has been drained and exit observed. Faults on read failure.</summary>
    public Task Completion => _reader;

    /// <summary>Current grid width.</summary>
    public int Columns { get { lock (_gate) return _size.Columns; } }

    /// <summary>Current grid height.</summary>
    public int Rows { get { lock (_gate) return _size.Rows; } }

    /// <summary>Feed UTF-8 or VT data. Keep the input stable until completion.</summary>
    public async Task FeedAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        do
        {
            var chunk = data[..Math.Min(data.Length, 16384)];
            await QueueAsync(() =>
            {
                Feed(chunk.Span);
                return null;
            }, cancellationToken).ConfigureAwait(false);
            data = data[chunk.Length..];
        } while (!data.IsEmpty);
    }

    /// <summary>Feed a string containing text or VT escape sequences.</summary>
    public Task FeedAsync(string text, CancellationToken cancellationToken = default) =>
        FeedAsync(System.Text.Encoding.UTF8.GetBytes(text), cancellationToken);

    /// <summary>Set the grid and cell dimensions explicitly.</summary>
    public Task ResizeAsync(int columns, int rows, int cellWidth = 8, int cellHeight = 16,
        CancellationToken cancellationToken = default) =>
        QueueAsync(() => Resize(new(columns, rows, cellWidth, cellHeight)), cancellationToken);

    private Output? Resize(Size size)
    {
        if (size.Same(_size))
            return null;
        size.Validate();
        _engine.Resize(size.Columns, size.Rows, size.CellWidth, size.CellHeight);
        _size = size;
        Invalidate();
        return _running ? new(null, size) : null;
    }

    private Task SendAsync(Func<byte[]> encode, CancellationToken token) => QueueAsync(() =>
    {
        if (!CanWrite)
            throw new InvalidOperationException("This terminal has no writable connection.");
        return new(encode());
    }, token);

    private async Task QueueAsync(Func<Output?> run, CancellationToken token, bool paged = false)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        token.ThrowIfCancellationRequested();
        var job = new Job(run, token, paged);
        try
        {
            await _jobs.Writer.WriteAsync(job, token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(TerminalSession));
        }
        await job.Done.Task.ConfigureAwait(false);
    }

    private async Task ExecuteAsync()
    {
        await foreach (var job in _jobs.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                _stop.Token.ThrowIfCancellationRequested();
                job.Token.ThrowIfCancellationRequested();
                Output? output;
                _replies.Clear();
                if (job.Paged)
                    output = job.Run();
                else
                {
                    lock (_gate)
                    {
                        output = job.Run();
                        Publish();
                    }
                }
                if (_replies.WrittenCount != 0)
                    await _output.Writer.WriteAsync(new(_replies.WrittenSpan.ToArray()), _stop.Token).ConfigureAwait(false);
                if (output is { Data.Length: not 0 } or { Data: null })
                    await _output.Writer.WriteAsync(output with { Job = job }, _stop.Token).ConfigureAwait(false);
                else
                    job.Done.TrySetResult();
            }
            catch (OperationCanceledException e) { job.Done.TrySetCanceled(e.CancellationToken); }
            catch (Exception e) { job.Done.TrySetException(e); }
            if (OperatingSystem.IsBrowser())
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        _output.Writer.TryComplete();
    }

    private async Task WriteAsync()
    {
        await foreach (var output in _output.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var job = output.Job;
            try
            {
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job?.Token ?? default);
                pending.Token.ThrowIfCancellationRequested();
                if (output.Data is { } data)
                    await _transport!.WriteAsync(data, pending.Token).ConfigureAwait(false);
                else
                {
                    var s = output.Size;
                    await _transport!.ResizeAsync(s.Columns, s.Rows, s.CellWidth, s.CellHeight, pending.Token)
                        .ConfigureAwait(false);
                }
                job?.Done.TrySetResult();
            }
            catch (OperationCanceledException e) { job?.Done.TrySetCanceled(e.CancellationToken); }
            catch (Exception e) { job?.Done.TrySetException(e); }
        }
    }

    private async Task PumpAsync()
    {
        var buffer = new byte[16384];
        try
        {
            int count;
            while ((count = await _transport!.ReadAsync(buffer, _stop.Token).ConfigureAwait(false)) != 0)
                await FeedAsync(buffer.AsMemory(0, count), _stop.Token).ConfigureAwait(false);
            int code = await _transport.ExitCode.WaitAsync(_stop.Token).ConfigureAwait(false);
            lock (_gate)
                _exitCode = code;
        }
        catch (Exception) when (_disposed != 0) { }
        finally
        {
            lock (_gate)
            {
                _running = false;
                _nextPrompt?.TrySetException(new EndOfStreamException());
                _nextPrompt = null;
                FinishCommand(null);
                _dirty = true;
                Publish();
                Invalidate();
            }
        }
    }

    /// <summary>Request shutdown without blocking the calling thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _jobs.Writer.TryComplete();
        _ = Start(CloseAsync);
    }

    /// <summary>Cancel pending work and wait for transport and engine teardown.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return new(_closed.Task);
    }

    private async Task CloseAsync()
    {
        try
        {
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                if (_transport != null)
                    await _transport.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await Task.WhenAll(_executor, _writer, _reader).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                lock (_gate)
                {
                    _nextPrompt?.TrySetCanceled();
                    _clipboard = null;
                    _unknown.Writer.TryComplete();
                    _writes.Writer.TryComplete();
                    _views.Clear();
                    _engine.Dispose();
                    _dirty = true;
                    Publish();
                }
                _stop.Dispose();
            }
            _closed.TrySetResult();
        }
        catch (Exception e) { _closed.TrySetException(e); }
    }
}

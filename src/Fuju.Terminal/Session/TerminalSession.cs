using System.Text;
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
    // Admit operations that can write before they reach the executor. The
    // other half of the queue is for optional replies from the read pump.
    private const int OutputSlots = 8;
    private readonly SemaphoreSlim _inputs = new(OutputSlots, OutputSlots);
    private int _pendingReplies;
    private readonly Channel<Output> _output = Channel.CreateBounded<Output>(new BoundedChannelOptions(2 * OutputSlots)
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

    private sealed class Job(Func<Output?>? run, CancellationToken token, Func<Task>? pages, bool reserve = false)
    {
        internal readonly bool ReservesOutput = reserve;
        internal readonly Func<Output?>? Run = run;
        internal readonly Func<Task>? Pages = pages;
        internal readonly CancellationToken Token = token;
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _claimed;

        // Once claimed, the executor owns any borrowed feed buffer until
        // completion. Earlier cancellation can safely release it immediately.
        internal bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        internal void Cancel()
        {
            if (Claim())
                Done.TrySetCanceled(Token);
        }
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
    public bool CanWrite => IsRunning && Writable;

    private bool Writable => _running && _transport is not StreamTransport { Writable: false } && _disposed == 0;

    /// <summary>Completes after output has been drained and exit observed. Faults on read failure.</summary>
    public Task Completion => _reader;

    /// <summary>Current grid width.</summary>
    public int Columns => Observe(ref _size).Columns;

    /// <summary>Current grid height.</summary>
    public int Rows => Observe(ref _size).Rows;

    /// <summary>Feed UTF-8 or VT data. Keep the input stable until completion.</summary>
    public Task FeedAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        QueuePagesAsync(async () =>
        {
            while (!data.IsEmpty)
            {
                int length = Math.Min(data.Length, 16384);
                await FeedPageAsync(data[..length], cancellationToken).ConfigureAwait(false);
                data = data[length..];
            }
        }, cancellationToken);

    /// <summary>Feed a string containing text or VT escape sequences.</summary>
    public Task FeedAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return QueuePagesAsync(async () =>
        {
            for (int start = 0; start < text.Length;)
            {
                int length = Math.Min(4096, text.Length - start);
                if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
                    length--;
                await FeedPageAsync(Encoding.UTF8.GetBytes(text, start, length), cancellationToken)
                    .ConfigureAwait(false);
                start += length;
            }
        }, cancellationToken);
    }

    private async Task FeedPageAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _stop.Token.ThrowIfCancellationRequested();
        _replies.Clear();
        lock (_gate)
        {
            Feed(bytes.Span);
            Publish();
        }
        if (_replies.WrittenCount != 0 && Volatile.Read(ref _pendingReplies) < OutputSlots)
        {
            Interlocked.Increment(ref _pendingReplies);
            _output.Writer.TryWrite(new(_replies.WrittenSpan.ToArray()));
        }
        if (OperatingSystem.IsBrowser())
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }

    /// <summary>Set the grid and cell dimensions explicitly.</summary>
    public Task ResizeAsync(int columns, int rows, int cellWidth = 8, int cellHeight = 16,
        CancellationToken cancellationToken = default) =>
        QueueOutputAsync(() => Resize(new(columns, rows, cellWidth, cellHeight)), cancellationToken);

    private Output? Resize(Size size)
    {
        if (size.Same(_size))
            return null;
        size.Validate();
        Reflow(size);
        _dirty = true;
        Invalidate();
        return _running ? new(null, size) : null;
    }

    private Task SendAsync(Func<byte[]> encode, CancellationToken token) =>
        QueueOutputAsync(() =>
        {
            if (!Writable)
                throw new InvalidOperationException("This terminal has no writable connection.");
            return new(encode());
        }, token);

    private Task QueueOutputAsync(Func<Output?> run, CancellationToken token) =>
        EnqueueAsync(new(run, token, null, reserve: true));

    private Task QueuePagesAsync(Func<Task> pages, CancellationToken token) =>
        EnqueueAsync(new(null, token, pages));

    private Task QueueAsync(Func<Output?> run, CancellationToken token) =>
        EnqueueAsync(new(run, token, null));

    private async Task EnqueueAsync(Job job)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var token = job.Token;
        token.ThrowIfCancellationRequested();
        using var registration = token.UnsafeRegister(static j => ((Job)j!).Cancel(), job);
        if (job.ReservesOutput)
            await _inputs.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _jobs.Writer.WriteAsync(job, token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (job.ReservesOutput)
                _inputs.Release();
            if (e is ChannelClosedException)
                throw new ObjectDisposedException(nameof(TerminalSession));
            throw;
        }
        if (job.Pages == null)
            await WaitOrCancelAsync(job.Done.Task, token).ConfigureAwait(false);
        else
            await job.Done.Task.ConfigureAwait(false);
    }

    private async Task ExecuteAsync()
    {
        await foreach (var job in _jobs.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            bool reserved = job.ReservesOutput;
            try
            {
                if (!job.Claim())
                    continue;
                _stop.Token.ThrowIfCancellationRequested();
                job.Token.ThrowIfCancellationRequested();
                if (job.Pages != null)
                {
                    await job.Pages().ConfigureAwait(false);
                    job.Done.TrySetResult();
                    continue;
                }
                Output? output;
                lock (_gate)
                {
                    output = job.Run!();
                    Publish();
                }
                if (output is { Data.Length: not 0 } or { Data: null })
                {
                    if (!reserved || !_output.Writer.TryWrite(output with { Job = job }))
                        throw new InvalidOperationException("Missing terminal output reservation.");
                    reserved = false;
                }
                else
                    job.Done.TrySetResult();
            }
            catch (OperationCanceledException e) { job.Done.TrySetCanceled(e.CancellationToken); }
            catch (Exception e) { job.Done.TrySetException(e); }
            finally
            {
                if (reserved)
                    _inputs.Release();
            }
            if (OperatingSystem.IsBrowser())
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        _output.Writer.TryComplete();
    }

    // A borrowed stream can ignore cancellation or report a late I/O
    // failure. Stop waiting immediately but still observe its completion.
    private static async ValueTask WaitOrCancelAsync(Task operation, CancellationToken token)
    {
        try
        {
            await operation.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = ObserveCompletionAsync(operation);
            throw;
        }
    }

    private static async ValueTask<int> WaitOrCancelAsync(Task<int> operation, CancellationToken token)
    {
        await WaitOrCancelAsync((Task)operation, token).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    private static async Task ObserveCompletionAsync(Task operation) =>
        await operation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private async Task WriteAsync()
    {
        await foreach (var output in _output.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var job = output.Job;
            if (job == null)
                Interlocked.Decrement(ref _pendingReplies);
            else
                _inputs.Release();
            try
            {
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job?.Token ?? default);
                pending.Token.ThrowIfCancellationRequested();
                if (output.Data is { } data)
                    await WaitOrCancelAsync(_transport!.WriteAsync(data, pending.Token).AsTask(), _stop.Token)
                        .ConfigureAwait(false);
                else
                {
                    var s = output.Size;
                    var resize = _transport!.ResizeAsync(s.Columns, s.Rows, s.CellWidth, s.CellHeight, pending.Token);
                    await WaitOrCancelAsync(resize.AsTask(), _stop.Token).ConfigureAwait(false);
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
            while ((count = await WaitOrCancelAsync(_transport!.ReadAsync(buffer, _stop.Token).AsTask(),
                _stop.Token).ConfigureAwait(false)) != 0)
                await FeedAsync(buffer.AsMemory(0, count), _stop.Token).ConfigureAwait(false);
            int code = await WaitOrCancelAsync(_transport.ExitCode, _stop.Token).ConfigureAwait(false);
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

    private async Task StopTransportAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_transport != null)
                await _transport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task CloseAsync()
    {
        try
        {
            try
            {
                await StopTransportAsync().ConfigureAwait(false);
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
                    foreach (var registration in _observers.Values)
                        registration.Unregister();
                    _observers.Clear();
                }
                _stop.Dispose();
            }
            _closed.TrySetResult();
        }
        catch (Exception e) { _closed.TrySetException(e); }
    }
}

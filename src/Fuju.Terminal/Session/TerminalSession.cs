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
    private readonly bool _allowQueries;
    private readonly byte[]? _integrationToken;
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
    // The newest focus report that the writer has not taken. A newer one takes its place
    // unless input or a reply was queued behind it, which must not see a later focus state.
    // Every report but the last thus has another output behind it, which bounds the queue.
    private Output? _pendingFocus;
    private bool _focusIsLast;
    private readonly Channel<Output> _output = Channel.CreateBounded<Output>(new BoundedChannelOptions(4 * OutputSlots + 1)
    {
        SingleReader = true, SingleWriter = true
    });
    private readonly Task _executor, _writer, _reader;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile int _disposed;
    private Size _size, _transportSize;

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

    private sealed class Output(byte[]? data, Size size = default)
    {
        internal readonly Size Size = size;

        // Those of a focus report change under the gate until the writer takes it.
        internal byte[]? Data = data;
        internal Job? Job;
        internal bool IsFocus;
    }

    /// <summary>Create a feed-only terminal.</summary>
    public TerminalSession(TerminalSessionOptions? options = null) : this(null, options) { }

    /// <summary>Start reading from a transport. The session assumes ownership on successful construction.</summary>
    public TerminalSession(ITerminalTransport? transport, TerminalSessionOptions? options = null)
        : this(transport, options ?? new(), null) { }

    private TerminalSession(ITerminalTransport? transport, TerminalSessionOptions options, Size? initial)
    {
        _options = options;
        _allowQueries = options.QueryPermission ?? initial.HasValue;
        _size = initial ?? new(_options.Columns, _options.Rows, _options.CellWidth, _options.CellHeight);
        _size.Validate();
        _transportSize = _size;
        _transport = transport;
        _engine = new(_size.Columns, _size.Rows, _size.CellWidth, _size.CellHeight,
            _options.HistoryLines, _options.HistoryBytes, _options.ImageBytes, Effect);
        _running = transport != null;
        if (transport?.RedrawsOnResize == true)
            _engine.SetPullHistory(false);
        if (transport?.ShellIntegrationState == ShellIntegrationState.Injected)
            _confidence = ShellIntegrationConfidence.Injected;
        if (transport?.ShellIntegrationToken is { Length: > 0 } token)
            _integrationToken = Encoding.UTF8.GetBytes(token);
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

    private bool Writable => _running && _transport?.CanWrite == true && _disposed == 0;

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
            Enqueue(new(_replies.WrittenSpan.ToArray()));
        }
        if (_replies.Capacity > 65536)
            _replies = new();
        if (OperatingSystem.IsBrowser())
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }

    /// <summary>Set the grid and cell dimensions explicitly.</summary>
    public Task ResizeAsync(int columns, int rows, int cellWidth = 8, int cellHeight = 16,
        CancellationToken cancellationToken = default) =>
        QueueAsync(() => Resize(new(columns, rows, cellWidth, cellHeight)), cancellationToken);

    private Output? Resize(Size size)
    {
        if (!size.Same(_size))
        {
            size.Validate();
            Reflow(size);
            _dirty = true;
            Invalidate();
        }
        return _running && !size.Same(_transportSize) ? new(null, size) : null;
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

    private void ThrowIfStopping()
    {
        if (_disposed != 0)
            throw new OperationCanceledException();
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
                ThrowIfStopping();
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
                    ThrowIfStopping();
                    output = job.Run!();
                    Publish();
                }
                if (output is { Data: null })
                {
                    var size = output.Size;
                    // Resize is transport control, independent of the ordered byte stream.
                    using var pending = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Token);
                    ThrowIfStopping();
                    _transportSize = default;
                    var resize = _transport!.ResizeAsync(size.Columns, size.Rows, size.CellWidth, size.CellHeight, pending.Token);
                    await WaitOrCancelAsync(resize.AsTask(), _stop.Token).ConfigureAwait(false);
                    _transportSize = size;
                    job.Done.TrySetResult();
                }
                else if (!reserved && output is { Data: not null })
                {
                    ReportFocus(output, job);
                }
                else if (output is { Data.Length: not 0 })
                {
                    output.Job = job;
                    Enqueue(output);
                    reserved = false;
                }
                else
                    job.Done.TrySetResult();
            }
            catch (OperationCanceledException) { job.Done.TrySetCanceled(job.Token.IsCancellationRequested ? job.Token : default); }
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

    private void Enqueue(Output output)
    {
        lock (_gate)
        {
            if (!_output.Writer.TryWrite(output))
                throw new InvalidOperationException("Missing terminal output reservation.");
            _focusIsLast = output.IsFocus;
        }
    }

    // Commit local focus even while a paste blocks the writer. Only the final caller
    // waits for its report and observes any error from delivering it.
    private void ReportFocus(Output output, Job job)
    {
        lock (_gate)
        {
            if (_pendingFocus is { } earlier)
            {
                earlier.Job?.Done.TrySetResult();
                earlier.Job = null;
                if (_focusIsLast)
                {
                    earlier.Data = output.Data;
                    earlier.Job = job;
                    return;
                }
            }
            if (output.Data!.Length == 0)
            {
                job.Done.TrySetResult();
                return;
            }
            output.Job = job;
            output.IsFocus = true;
            Enqueue(output);
            _pendingFocus = output;
        }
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
            Job? job = output.Job;
            byte[]? data = output.Data;
            if (output.IsFocus)
            {
                lock (_gate)
                {
                    data = output.Data;
                    job = output.Job;
                    if (_pendingFocus == output)
                        _pendingFocus = null;
                }
            }
            else if (job == null)
                Interlocked.Decrement(ref _pendingReplies);
            else
                _inputs.Release();
            try
            {
                ThrowIfStopping();
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job?.Token ?? default);
                pending.Token.ThrowIfCancellationRequested();
                if (data is { Length: > 0 })
                    await WaitOrCancelAsync(_transport!.WriteAsync(data, pending.Token).AsTask(), _stop.Token)
                        .ConfigureAwait(false);
                job?.Done.TrySetResult();
            }
            catch (OperationCanceledException) { job?.Done.TrySetCanceled(job.Token.IsCancellationRequested ? job.Token : default); }
            catch (Exception e) { job?.Done.TrySetException(e); }
        }
    }

    private async Task PumpAsync()
    {
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var reader = DrainAsync(drain);
        try
        {
            var exit = _transport!.ExitCode;
            if (!_transport.ReportsProcessExit || await Task.WhenAny(exit, reader).ConfigureAwait(false) == reader)
                await reader.ConfigureAwait(false);
            int code = await WaitOrCancelAsync(exit, _stop.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _exitCode = code;
                _running = false;
                _dirty = true;
                Publish();
                Invalidate();
                // Descendants can keep the slave open. Count only time waiting for data.
                if (!_feedingOutput && !reader.IsCompleted && !drain.IsCancellationRequested)
                    drain.CancelAfter(DrainIdle);
            }
            await reader.ConfigureAwait(false);
        }
        catch (Exception) when (_disposed != 0) { }
        finally
        {
            if (!reader.IsCompleted)
                await drain.CancelAsync().ConfigureAwait(false);
            await ObserveCompletionAsync(reader).ConfigureAwait(false);
            lock (_gate)
            {
                _running = false;
                _drained = true;
                if (_disposed != 0)
                    _nextPrompt?.TrySetCanceled();
                else
                    _nextPrompt?.TrySetException(new EndOfStreamException());
                _nextPrompt = null;
                FinishCommand(null);
                _dirty = true;
                Publish();
                Invalidate();
            }
        }
    }

    // Ours: allow queued PTY output to arrive without waiting forever for disowned descendants.
    private static readonly TimeSpan DrainIdle = TimeSpan.FromMilliseconds(150);
    private bool _feedingOutput, _drained;

    private async Task DrainAsync(CancellationTokenSource drain)
    {
        byte[] buffer = new byte[16384];
        while (true)
        {
            int count;
            try
            {
                count = await WaitOrCancelAsync(_transport!.ReadAsync(buffer, drain.Token).AsTask(),
                    drain.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (drain.IsCancellationRequested) { return; }
            if (count == 0)
                return;
            lock (_gate)
            {
                _feedingOutput = true;
                if (!drain.IsCancellationRequested)
                    drain.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            await FeedAsync(buffer.AsMemory(0, count), _stop.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _feedingOutput = false;
                if (!_running && !drain.IsCancellationRequested)
                    drain.CancelAfter(DrainIdle);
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
                    _colorSource = null;
                    _engine.Dispose();
                    _dirty = true;
                    Publish();
                    CloseObservers();
                }
                _stop.Dispose();
            }
            _closed.TrySetResult();
        }
        catch (Exception e) { _closed.TrySetException(e); }
    }
}

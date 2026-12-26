using System.Buffers;
using System.Text;
using System.Threading.Channels;

namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private volatile bool _running;
    private int? _exitCode;
    private string _title = "", _workingDirectory = "";
    private long _bellCount, _notificationCount;
    private TerminalNotification? _notification;
    private TerminalProgress? _progress;
    private bool _unread;
    private byte[]? _clipboard;
    private readonly ArrayBufferWriter<byte> _replies = new();
    private readonly Channel<TerminalSequence> _unknown = Channel.CreateBounded<TerminalSequence>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<string> _writes = Channel.CreateBounded<string>(8);

    private readonly Dictionary<SynchronizationContext, CancellationTokenRegistration> _observers = [];
    private WeakReference<SynchronizationContext>? _posted;
    private bool _dirty;
    private int _revision;

    private T Observe<T>(ref T field)
    {
        lock (_gate)
        {
            // CurrentScope is process-wide. Only Fuju installs its own scope
            // context on the UI thread. A host worker can have a context too.
            if (SynchronizationContext.Current is { } context &&
                context.GetType().Assembly == typeof(Scope).Assembly &&
                Scope.CurrentScope is { IsDisposed: false } scope)
            {
                Track(ref _revision);
                if (_disposed == 0 && !_observers.ContainsKey(context))
                    _observers.Add(context, scope.CancellationToken.UnsafeRegister(_ => Unsubscribe(context), null));
            }
            return field;
        }
    }

    private void Unsubscribe(SynchronizationContext context)
    {
        lock (_gate)
        {
            _observers.Remove(context);
            if (_posted != null && _posted.TryGetTarget(out var target) && target == context)
            {
                // A closing dispatcher can drop a pending delivery.
                _posted = null;
                _dirty = true;
                Publish();
            }
        }
    }

    private void Publish()
    {
        if (!_dirty)
            return;
        _dirty = false;
        if (_posted != null || _observers.Count == 0)
            return;
        var context = _observers.Keys.First();
        var delivery = _posted = new(context);
        context.Post(_ =>
        {
            lock (_gate)
            {
                if (_posted != delivery)
                    return;
                _posted = null;
            }
            Changed(ref _revision);
        }, null);
    }

    /// <summary>Whether the transport is still running or draining output.</summary>
    public bool IsRunning { get { Observe(ref _revision); return _running; } }
    /// <summary>Process exit status once all output has been consumed.</summary>
    public int? ExitCode => Observe(ref _exitCode);
    /// <summary>Most recent window title.</summary>
    public string Title => Observe(ref _title);
    /// <summary>Working directory reported by the application.</summary>
    public string WorkingDirectory => Observe(ref _workingDirectory);
    /// <summary>Number of bell events.</summary>
    public long BellCount => Observe(ref _bellCount);
    /// <summary>Latest notification from the application.</summary>
    public TerminalNotification? Notification => Observe(ref _notification);
    /// <summary>Number of notifications, including repeats.</summary>
    public long NotificationCount => Observe(ref _notificationCount);
    /// <summary>Progress reported by the application, or null when cleared.</summary>
    public TerminalProgress? Progress => Observe(ref _progress);
    /// <summary>Output has arrived since the session was last read.</summary>
    public bool HasUnreadOutput => Observe(ref _unread);

    /// <summary>Clear the unread indicator. Focusing an attached view also clears it.</summary>
    public void MarkRead()
    {
        lock (_gate)
        {
            SetUnread(false);
            Publish();
        }
    }

    private void SetUnread(bool value)
    {
        _dirty |= _unread != value;
        _unread = value;
    }

    /// <summary>Supply text for standard clipboard queries, or null to deny. No system clipboard is accessed.</summary>
    public void SetClipboardReadSnapshot(string? text)
    {
        byte[]? snapshot = text == null ? null : Encode(text);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _clipboard = snapshot;
        }
    }

    /// <summary>Consume permitted clipboard writes. Requests are denied when eight deliveries are pending.</summary>
    public IAsyncEnumerable<string> ReadClipboardWritesAsync(CancellationToken cancellationToken = default) =>
        _writes.Reader.ReadAllAsync(cancellationToken);

    /// <summary>Consume unknown sequences. The newest 64 are buffered for a slow host.</summary>
    public IAsyncEnumerable<TerminalSequence> ReadUnknownSequencesAsync(CancellationToken cancellationToken = default) =>
        _unknown.Reader.ReadAllAsync(cancellationToken);

    private EngineReply Effect(int eventCode, int a, int b, ReadOnlySpan<byte> data, ReadOnlySpan<byte> extra)
    {
        var kind = (EngineEvent)eventCode;
        switch (kind)
        {
            case EngineEvent.Writeback:
                bool clipboard = data.StartsWith("\e]52;"u8) || data.StartsWith("\e]5522;"u8);
                if (Writable && (clipboard ? _clipboard != null : _options.AllowQueries) &&
                    data.Length <= (2 << 20) - _replies.WrittenCount)
                    _replies.Write(data);
                return default;
            case EngineEvent.ClipboardRead:
                return a == 0 && _clipboard != null && (data.IsEmpty || data.SequenceEqual("text/plain"u8))
                    ? new(true, _clipboard) : default;
            case EngineEvent.ClipboardWrite:
                return new(_options.AllowClipboardWrite && a == 0 && data.Length <= 1 << 20 &&
                    (extra.IsEmpty || extra.SequenceEqual("text/plain"u8)) &&
                    _writes.Writer.TryWrite(Encoding.UTF8.GetString(data)));
            case EngineEvent.UnknownOsc or EngineEvent.UnknownApc:
                _unknown.Writer.TryWrite(new(kind == EngineEvent.UnknownOsc, data.ToArray(), a != 0, b != 0));
                return default;
            case EngineEvent.Title: _title = Encoding.UTF8.GetString(data); break;
            case EngineEvent.WorkingDirectory: _workingDirectory = Encoding.UTF8.GetString(data); break;
            case EngineEvent.Bell: _bellCount++; break;
            case EngineEvent.Notification or EngineEvent.ProgramStatus:
                _notificationCount++;
                _notification = new(Encoding.UTF8.GetString(data), Encoding.UTF8.GetString(extra));
                break;
            case EngineEvent.Progress: _progress = a == 0 ? null : new(a, b); break;
            case EngineEvent.RenderHold:
                if (a == 0)
                    _forceCapture = false;
                return default;
            case EngineEvent.Reset:
                _title = _workingDirectory = "";
                _progress = null;
                _active = null;
                _atPrompt = false;
                _input = _outputStart = null;
                break;
            case EngineEvent.PromptStart when a == 0:
            case EngineEvent.InputStart or EngineEvent.OutputStart or EngineEvent.CommandEnd:
                _marker = kind;
                _argument = kind == EngineEvent.OutputStart ? Encoding.UTF8.GetString(data) : "";
                _status = b == 0 ? null : a;
                break;
            default: return default;
        }
        _dirty = true;
        return default;
    }
}

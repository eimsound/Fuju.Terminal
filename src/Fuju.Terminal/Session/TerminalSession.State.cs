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
    private bool _replyingToClipboard;
    private ArrayBufferWriter<byte> _replies = new();
    private readonly Channel<TerminalSequence> _unknown = Channel.CreateBounded<TerminalSequence>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<string> _writes = Channel.CreateBounded<string>(8);

    private sealed class StateObserver(TerminalSession owner, Scope scope)
    {
        internal Inbox<bool> Inbox { get; } = new(_ => owner.Flush(scope));
        internal CancellationTokenRegistration Registration { get; set; }
    }

    private readonly Dictionary<Scope, StateObserver> _observers = [];
    private Scope? _pending;
    private bool _dirty, _closingObservers;
    private int _revision;

    private T Observe<T>(ref T field)
    {
        lock (_gate)
        {
            // Fuju 0.1.0-preview.32 keeps Scope.CurrentScope in a process-wide static;
            // keep the context check until Fuju ships thread-local scope state.
            if (Scope.CurrentScope is { IsDisposed: false } scope &&
                SynchronizationContext.Current is { } context &&
                context.GetType().Assembly == typeof(Scope).Assembly)
            {
                Track(ref _revision);
                if (!_closingObservers && !_observers.ContainsKey(scope))
                {
                    var observer = new StateObserver(this, scope);
                    _observers.Add(scope, observer);
                    observer.Registration = scope.CancellationToken.UnsafeRegister(_ => Unsubscribe(scope), null);
                }
            }
            return field;
        }
    }

    private void Unsubscribe(Scope scope)
    {
        lock (_gate)
        {
            if (!_observers.Remove(scope, out var observer))
                return;
            observer.Inbox.Dispose();
            if (_pending == scope)
            {
                // A closing scope drops its pending inbox delivery.
                _pending = null;
                _dirty = true;
                Publish();
                if (_closingObservers)
                    CloseObservers();
            }
        }
    }

    private void Flush(Scope scope)
    {
        lock (_gate)
        {
            if (_pending != scope)
                return;
            _pending = null;
            if (_closingObservers)
                CloseObservers();
        }
        Changed(ref _revision);
    }

    // Teardown publishes a final change; observers stay open until it is delivered.
    private void CloseObservers()
    {
        _closingObservers = true;
        if (_pending != null)
            return;
        foreach (var observer in _observers.Values)
        {
            observer.Inbox.Dispose();
            observer.Registration.Unregister();
        }
        _observers.Clear();
    }

    private void Publish()
    {
        if (!_dirty)
            return;
        _dirty = false;
        if (_pending != null || _observers.Count == 0)
            return;
        foreach (var (scope, observer) in _observers)
        {
            if (observer.Inbox.Send(true))
            {
                _pending = scope;
                return;
            }
        }
    }

    /// <summary>Whether the peer is still running. Completion also waits for trailing output.</summary>
    public bool IsRunning { get { Observe(ref _revision); return _running; } }
    /// <summary>Process exit status, which can arrive before the final output.</summary>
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

    /// <summary>Supply text for one standard clipboard query, or null to deny. No system clipboard is accessed.</summary>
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
                if (Writable && (clipboard ? _replyingToClipboard : _allowQueries) &&
                    data.Length <= (2 << 20) - _replies.WrittenCount)
                    _replies.Write(data);
                return default;
            case EngineEvent.ClipboardRead:
                if (!Writable || Volatile.Read(ref _pendingReplies) >= OutputSlots ||
                    (EngineClipboard)a != EngineClipboard.Standard || _clipboard == null ||
                    (!data.IsEmpty && !data.SequenceEqual("text/plain"u8)))
                    return default;
                var snapshot = _clipboard;
                _clipboard = null;
                _replyingToClipboard = true;
                return new(true, snapshot);
            case EngineEvent.ClipboardWrite:
                return new(_options.AllowClipboardWrite && (EngineClipboard)a == EngineClipboard.Standard && data.Length <= 1 << 20 &&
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
            case EngineEvent.Progress: _progress = (EngineProgress)a == EngineProgress.Remove ? null : new((TerminalProgressState)a, b); break;
            case EngineEvent.RenderHold:
                _holdDeadlineMs = a == 0 ? 0 : Environment.TickCount64 + 150;
                _forceCapture = false;
                return default;
            case EngineEvent.Reset:
                _title = _workingDirectory = "";
                _progress = null;
                _active = _beforeAlternate = null;
                _atPrompt = false;
                _resetPins = true;
                break;
            case EngineEvent.PromptStart when (EnginePrompt)a == EnginePrompt.Primary:
            case EngineEvent.InputStart or EngineEvent.OutputStart or EngineEvent.CommandEnd:
                if (_integrationToken != null && !extra.SequenceEqual(_integrationToken))
                    return default;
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

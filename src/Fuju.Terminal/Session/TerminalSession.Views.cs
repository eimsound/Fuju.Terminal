namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private readonly List<Attachment> _views = [];
    private bool _focused;
    private bool _timerPending, _forceCapture;

    private void CheckHold()
    {
        if (!_engine.Held)
        {
            _forceCapture = false;
            return;
        }
        if (_forceCapture || _timerPending)
            return;
        _timerPending = true;
        _ = ReleaseFramesAsync();
    }

    private async Task ReleaseFramesAsync()
    {
        try
        {
            await Task.Delay(150, _stop.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _timerPending = false;
                if (_disposed == 0 && _engine.Held)
                {
                    _forceCapture = true;
                    Invalidate();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // The callback is a wake-up on a worker. Post to the UI and pull a frame there.
    internal Attachment Attach(Action invalidate)
    {
        ArgumentNullException.ThrowIfNull(invalidate);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var view = new Attachment(this, invalidate);
            _views.Add(view);
            return view;
        }
    }

    private void Invalidate()
    {
        foreach (var view in _views)
            view.Wake();
    }

    private Output? Measure()
    {
        if (_options.ResizePolicy == TerminalResizePolicy.Manual)
            return null;
        Size? size = null;
        foreach (var view in _views)
        {
            if (view.Measured is not { } next)
                continue;
            size = size is { } first ? first with
            {
                Columns = Math.Min(first.Columns, next.Columns),
                Rows = Math.Min(first.Rows, next.Rows)
            } : next;
            if (_options.ResizePolicy == TerminalResizePolicy.Primary)
                break;
        }
        return size is { } grid ? Resize(grid) : null;
    }

    private Output? UpdateFocus()
    {
        bool focused = _views.Exists(v => v.Focused);
        if (_focused == focused)
            return null;
        _focused = focused;
        if (focused)
            SetUnread(false);
        return Writable ? new(_engine.EncodeFocus(focused).ToArray()) : null;
    }

    internal sealed class Attachment(TerminalSession owner, Action invalidate) : IDisposable
    {
        private int _pending;
        private volatile bool _detached;
        internal Anchor? Top, First, Last;
        private bool _rectangle;
        internal Size? Measured;
        internal bool Focused;
        internal EngineFrame Frame { get; } = new();
        internal int CellWidth { get; private set; }
        internal int CellHeight { get; private set; }

        internal void Wake()
        {
            if (Interlocked.Exchange(ref _pending, 1) == 0)
                _ = Start(() =>
                {
                    if (!_detached && owner._disposed == 0)
                        invalidate();
                    return Task.CompletedTask;
                });
        }

        // Positive offset scrolls toward history. Omit it to preserve the current anchor.
        internal bool Capture(int? offsetFromBottom = null)
        {
            lock (owner._gate)
            {
                _pending = 0;
                if (_detached || owner._disposed != 0)
                    return false;
                if (owner._engine.Held && !owner._forceCapture)
                    return false;
                int offset = Math.Max(0, offsetFromBottom ?? 0);
                if (offsetFromBottom == null && Top != null)
                {
                    var current = owner.Inspect(0);
                    if (current.Alternate == Top.Alternate)
                        offset = owner.Locate(Top, current.History) ? current.History - Top.Point.Row : current.History;
                }
                if (!owner._engine.Capture(Frame, Math.Max(0, offset), (ulong)Environment.TickCount64, owner._forceCapture))
                    return false;
                CellWidth = owner._size.CellWidth;
                CellHeight = owner._size.CellHeight;
                if (!Frame.Alternate)
                    Top = Frame.Top == Frame.History ? null : new(Frame, new(0, Frame.Top));
                return true;
            }
        }

        internal TerminalSelection? Selection
        {
            get
            {
                lock (owner._gate)
                {
                    if (_detached || owner._disposed != 0 || First == null || Last == null)
                        return null;
                    var frame = owner.Inspect(0);
                    if (frame.Alternate != First.Alternate)
                        return null;
                    int history = frame.History;
                    if (owner.Locate(First, history) && owner.Locate(Last, history))
                        return new(First.Point, Last.Point, _rectangle);
                    First = Last = null;
                    return null;
                }
            }
            set
            {
                lock (owner._gate)
                {
                    if (value == null || _detached || owner._disposed != 0)
                    {
                        First = Last = null;
                        return;
                    }
                    First = Pin(value.Start);
                    Last = Pin(value.End);
                    _rectangle = value.Rectangle;
                }
            }
        }

        private Anchor? Pin(TerminalPoint point)
        {
            if ((uint)point.Column >= Frame.Columns || point.Row < 0)
                return null;
            if ((uint)(point.Row - Frame.Top) < Frame.Rows.Length)
                return new(Frame, point);
            var current = owner.Inspect(0);
            if (point.Row >= current.History + current.Rows.Length || point.Column >= current.Columns)
                return null;
            return new(owner.Inspect(Math.Max(0, current.History - point.Row)), point);
        }

        internal string SelectedText(bool unwrap = true)
        {
            lock (owner._gate)
                return Selection is { } s ? owner.Select(s, unwrap) : "";
        }

        internal string? Hyperlink(int column, int row)
        {
            lock (owner._gate)
            {
                if (_detached || owner._disposed != 0 || Pin(new(column, row)) is not { } anchor)
                    return null;
                return owner.Locate(anchor, owner.Inspect(0).History)
                    ? owner._engine.Hyperlink(column, anchor.Point.Row) : null;
            }
        }

        internal bool CopyPixels(in EnginePlacement placement, Span<byte> destination, out EngineImage image)
        {
            image = default;
            lock (owner._gate)
                return !_detached && owner._disposed == 0 && owner._engine.CopyPixels(placement, destination, out image);
        }

        internal bool Mode(ushort number, bool ansi = false)
        {
            lock (owner._gate)
                return !_detached && owner._disposed == 0 && owner._engine.Mode(number, ansi);
        }

        internal Task SetSizeAsync(int columns, int rows, int cellWidth, int cellHeight) =>
            owner.QueueOutputAsync(() =>
            {
                if (_detached)
                    return null;
                var size = new Size(columns, rows, cellWidth, cellHeight);
                size.Validate();
                Measured = size;
                return owner.Measure();
            }, default);

        internal Task SetFocusAsync(bool focused) => owner.QueueOutputAsync(() =>
        {
            if (_detached)
                return null;
            Focused = focused;
            return owner.UpdateFocus();
        }, default);

        // Detach is synchronous. Observe failures from best-effort transport
        // updates, including shutdown racing the enqueue.
        private async Task ReconcileAsync(Func<Output?> update) =>
            await owner.QueueOutputAsync(update, default).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_detached)
                    return;
                _detached = true;
                owner._views.Remove(this);
                if (owner._disposed == 0)
                {
                    _ = ReconcileAsync(owner.UpdateFocus);
                    _ = ReconcileAsync(owner.Measure);
                }
            }
        }
    }
}

namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private readonly List<Attachment> _views = [];
    private Attachment? _colorSource;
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
    internal Attachment Attach(Action invalidate) =>
        TryAttach(invalidate) ?? throw new ObjectDisposedException(nameof(TerminalSession));

    internal Attachment? TryAttach(Action invalidate)
    {
        ArgumentNullException.ThrowIfNull(invalidate);
        lock (_gate)
        {
            if (_disposed != 0)
                return null;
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
        private TerminalEngine.Pin _top, _drag;
        private Range _selection, _match;

        private struct Range
        {
            internal TerminalEngine.Pin First, Last;
            internal bool Rectangle;
        }
        internal Size? Measured;
        internal bool Focused;
        internal EngineFrame Frame { get; } = new();
        internal int CellWidth { get; private set; }
        internal int CellHeight { get; private set; }

        // OSC queries have one reply per session. The first painted view
        // supplies it until detached. Other views keep their own theme.
        private uint[]? _palette;
        private uint _foreground, _background, _cursor;
        private bool _dark;

        internal void SetColors(uint foreground, uint background, uint cursor, bool dark, ReadOnlySpan<uint> palette)
        {
            lock (owner._gate)
            {
                if (_detached || owner._disposed != 0)
                    return;
                _foreground = foreground;
                _background = background;
                _cursor = cursor;
                _dark = dark;
                palette.CopyTo(_palette ??= new uint[16]);
                owner._colorSource ??= this;
                if (owner._colorSource == this)
                    ApplyColors();
            }
        }

        private void ApplyColors() => owner._engine.SetColors(_foreground, _background, _cursor, _dark, _palette);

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
                if (offsetFromBottom == null && _top.IsSet && !owner._engine.Alternate)
                    offset = owner._engine.Grid.History - (owner.Locate(_top)?.Row ?? 0);
                if (!owner._engine.Capture(Frame, Math.Max(0, offset), (ulong)Environment.TickCount64, owner._forceCapture))
                    return false;
                CellWidth = owner._size.CellWidth;
                CellHeight = owner._size.CellHeight;
                if (!Frame.Alternate)
                {
                    if (Frame.Top == Frame.History)
                        owner._engine.Clear(ref _top);
                    else if (owner.Locate(_top)?.Row != Frame.Top)
                        owner._engine.Track(ref _top, 0, Frame.Top);
                }
                return true;
            }
        }

        internal bool CaptureRow(int row)
        {
            lock (owner._gate)
                return Capture(Math.Max(0, owner._engine.Grid.History - row));
        }

        internal TerminalSelection? Selection
        {
            get => ReadRange(in _selection);
            set => SetRange(ref _selection, value);
        }

        internal TerminalSelection? Match
        {
            get => ReadRange(in _match);
            set => SetRange(ref _match, value);
        }

        internal TerminalPoint? Drag
        {
            get
            {
                lock (owner._gate)
                    return _detached || owner._disposed != 0 ? null : owner.Locate(_drag);
            }
            set
            {
                lock (owner._gate)
                    Pin(ref _drag, value);
            }
        }

        private TerminalSelection? ReadRange(in Range range)
        {
            lock (owner._gate)
            {
                if (!_detached && owner._disposed == 0 && range.First.IsSet &&
                    owner.Locate(range.First) is { } start && owner.Locate(range.Last) is { } end)
                    return new(start, end, range.Rectangle);
                return null;
            }
        }

        private void SetRange(ref Range range, TerminalSelection? value)
        {
            lock (owner._gate)
            {
                Pin(ref range.First, value?.Start);
                Pin(ref range.Last, value?.End);
                range.Rectangle = value?.Rectangle == true;
            }
        }

        private void Pin(ref TerminalEngine.Pin pin, TerminalPoint? point)
        {
            if (_detached || owner._disposed != 0)
                return;
            if (point is { } p && Frame.Alternate == owner._engine.Alternate)
                owner._engine.Track(ref pin, p.Column, p.Row);
            else
                owner._engine.Clear(ref pin);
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
                if (_detached || owner._disposed != 0 || Frame.Alternate != owner._engine.Alternate ||
                    (uint)column >= owner._engine.Columns || row < 0)
                    return null;
                return owner._engine.Hyperlink(column, row);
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
            UpdateViewAsync(() =>
            {
                if (_detached)
                    return null;
                var size = new Size(columns, rows, cellWidth, cellHeight);
                size.Validate();
                Measured = size;
                return owner.Measure();
            });

        internal Task SetFocusAsync(bool focused) => UpdateViewAsync(() =>
        {
            if (_detached)
                return null;
            Focused = focused;
            return owner.UpdateFocus();
        });

        private async Task UpdateViewAsync(Func<Output?> update)
        {
            if (_detached || owner._disposed != 0)
                return;
            try
            {
                await owner.QueueAsync(update, default).ConfigureAwait(false);
            }
            // Teardown cancels queued and running updates as well as rejecting new ones.
            catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException &&
                                      (_detached || owner._disposed != 0)) { }
        }

        // Detach is synchronous. Observe failures from best-effort transport
        // updates, including shutdown racing the enqueue.
        private Task ReconcileAsync(Func<Output?> update) =>
            ObserveCompletionAsync(owner.QueueAsync(update, default));

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_detached)
                    return;
                if (owner._disposed == 0)
                {
                    Selection = Match = null;
                    Drag = null;
                    owner._engine.Clear(ref _top);
                }
                _detached = true;
                owner._views.Remove(this);
                if (owner._disposed == 0)
                {
                    if (owner._colorSource == this)
                    {
                        owner._colorSource = owner._views.Find(static view => view._palette != null);
                        owner._colorSource?.ApplyColors();
                    }
                    _ = ReconcileAsync(owner.UpdateFocus);
                    _ = ReconcileAsync(owner.Measure);
                }
            }
        }
    }
}

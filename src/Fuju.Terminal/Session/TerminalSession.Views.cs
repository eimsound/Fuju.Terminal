namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private readonly List<Attachment> _views = [];
    private bool _focused;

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
        return CanWrite ? new(_engine.EncodeFocus(focused).ToArray()) : null;
    }

    internal sealed class Attachment(TerminalSession owner, Action invalidate) : IDisposable
    {
        private int _pending;
        private volatile bool _detached;
        private int _offset;
        private TerminalSelection? _selection;
        internal Size? Measured;
        internal bool Focused;
        internal EngineFrame Frame { get; } = new();

        internal void Wake()
        {
            if (Interlocked.Exchange(ref _pending, 1) == 0)
                _ = Start(() =>
                {
                    if (!_detached)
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
                if (!owner._engine.Capture(Frame, Math.Max(0, offsetFromBottom ?? _offset),
                    (ulong)Environment.TickCount64))
                    return false;
                _offset = Frame.History - Frame.Top;
                return true;
            }
        }

        internal TerminalSelection? Selection
        {
            get { lock (owner._gate) return _selection; }
            set { lock (owner._gate) _selection = value; }
        }

        internal string SelectedText(bool unwrap = true)
        {
            lock (owner._gate)
                return !_detached && owner._disposed == 0 && _selection is { } s
                    ? owner._engine.SelectText(s.Start.Column, s.Start.Row, s.End.Column, s.End.Row, s.Rectangle, unwrap)
                    : "";
        }

        internal string? Hyperlink(int column, int row)
        {
            lock (owner._gate)
                return !_detached && owner._disposed == 0 ? owner._engine.Hyperlink(column, row) : null;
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
            owner.QueueAsync(() =>
            {
                if (_detached)
                    return null;
                var size = new Size(columns, rows, cellWidth, cellHeight);
                size.Validate();
                Measured = size;
                return owner.Measure();
            }, default);

        internal Task SetFocusAsync(bool focused) => owner.QueueAsync(() =>
        {
            if (_detached)
                return null;
            Focused = focused;
            return owner.UpdateFocus();
        }, default);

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
                    _ = owner.QueueAsync(owner.UpdateFocus, default);
                    _ = owner.QueueAsync(owner.Measure, default);
                }
            }
        }
    }
}

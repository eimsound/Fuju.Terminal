using Fuju.Platform;
using Fuju.Styling;
using Fuju.Theming;

namespace Fuju.Terminal;

/// <summary>Factories for terminal views.</summary>
public static class TerminalUI
{
    /// <summary>Creates a view of a host-owned session. The session can outlive this view.</summary>
    public static TerminalNode Terminal(TerminalSession session) => new(session);

    /// <summary>Creates a view of fixed rows of terminal cells.</summary>
    /// <param name="rows">The rows, from the top.</param>
    public static TerminalRowsNode Rows(IReadOnlyList<TerminalRow> rows) => new(rows);

    /// <summary>Creates a view of rows of terminal cells laid out for the width it is given.</summary>
    /// <param name="layout">Returns the rows for a number of columns, as
    /// <c>columns =&gt; TerminalRow.FromOutput(text, columns)</c>; see
    /// <see cref="TerminalRowsNode(Func{int, IReadOnlyList{TerminalRow}})"/>.</param>
    public static TerminalRowsNode Rows(Func<int, IReadOnlyList<TerminalRow>> layout) => new(layout);
}

/// <summary>A focusable terminal viewport with independent selection and scrollback.</summary>
public sealed partial class TerminalNode : Node, ICellRows
{
    private static readonly Style s_style = new Style().TextStyle(ThemeTextStyles.Code)
        .Background(TerminalTheme.Background).Foreground(TerminalTheme.Foreground)
        .Disabled(static style => style.Opacity(0.6f));

    private TerminalSession.Attachment? _view;
    private Inbox<bool>? _inbox;
    private TerminalSelection? _selection;
    private bool _readOnly, _copyOnSelect;
    private Func<KeyEvent, bool>? _reserve;
    private Action<string>? _link;
    private Action<Exception>? _error;
    private int _pasteVersion;
    private TerminalCursorShape _shape;
    private bool? _blink;

    /// <summary>Creates a view. Mounting attaches it to the session and unmounting releases the attachment.</summary>
    public TerminalNode(TerminalSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
        var layers = new CellLayers(this, _grid);
        _backgrounds = new(context => layers.PaintBackgrounds(context));
        _text = new(this);
        _symbols = new(context => layers.PaintSymbols(context, _lit));
        _overlay = new(this);
        AddChild(new ImagePlane(this, EngineLayer.BelowBackground));
        AddChild(_backgrounds);
        AddChild(new ImagePlane(this, EngineLayer.BelowText));
        AddChild(_symbols);
        AddChild(_text);
        AddChild(new ImagePlane(this, EngineLayer.AboveText));
        AddChild(_overlay);
        this.Style(s_style).Clip().Focusable().AccessibleName("Terminal");
        foreach (var child in Children)
            child.Clip();
        ConfigureInput();
    }

    /// <summary>The host-owned terminal displayed here.</summary>
    public TerminalSession Session { get; }

    /// <summary>Prevent input to the program while retaining local navigation and copying.</summary>
    public TerminalNode ReadOnly(bool value = true)
    {
        if (_readOnly == value)
            return this;
        _readOnly = value;
        if (value)
        {
            _pasteVersion++;
            ClearInput(ignoreComposition: true);
            if (_observer?.Pressed == this && _button != EngineButton.None)
                _observer.Pressed = null;
            _overlay.InvalidatePaint();
        }
        InvalidateSemantics();
        return this;
    }

    /// <summary>Handle failures of input, clipboard, focus and resize operations started by the view.</summary>
    /// <remarks>Without a handler the exception propagates on the UI thread. Calls the host awaits directly
    /// report errors through their returned tasks.</remarks>
    public TerminalNode OnError(Action<Exception>? handler)
    {
        _error = handler;
        return this;
    }

    // Event callbacks cannot return the task to Fuju. Keep the original handler across detach.
    private void Observe(Task operation)
    {
        if (operation.IsCompletedSuccessfully)
            return;
        if (Scope.CurrentScope == null && WindowHost is { } host)
            host.RootScope.Run(() => AwaitOperation(operation, _error));
        else
            AwaitOperation(operation, _error);
    }

    private static async void AwaitOperation(Task operation, Action<Exception>? handler)
    {
        try
        {
            await operation;
        }
        catch (Exception error) when (handler != null)
        {
            handler(error);
        }
    }

    /// <summary>Copy completed pointer selections to the clipboard.</summary>
    public TerminalNode CopyOnSelect(bool value = true)
    {
        _copyOnSelect = value;
        return this;
    }

    /// <summary>Leave matching key events to the host before checking local shortcuts or sending input.</summary>
    public TerminalNode ReserveKey(Func<KeyEvent, bool>? predicate)
    {
        _reserve = predicate;
        return this;
    }

    /// <summary>Request host confirmation on Ctrl or Command click. The target is untrusted and never opened by the control.</summary>
    public TerminalNode OnHyperlinkRequested(Action<string>? confirm)
    {
        _link = confirm;
        return this;
    }

    /// <summary>Override the cursor shape and optionally the program's blink setting.</summary>
    public TerminalNode CursorShape(TerminalCursorShape shape, bool? blink = null)
    {
        _shape = shape;
        _blink = blink;
        ResetBlink();
        return this;
    }

    /// <summary>Distance from the live screen in rows.</summary>
    public int ScrollOffset => _view is { Frame: var f } ? f.History - f.Top : 0;

    /// <summary>Scroll towards history by a positive number of rows, or towards the bottom by a negative number.</summary>
    public void ScrollBy(int rows) => Refresh(delta: rows);

    /// <summary>Follow new output.</summary>
    public void ScrollToBottom() => Refresh(0);

    /// <summary>Selection in absolute buffer coordinates, or null to clear it.</summary>
    public TerminalSelection? Selection
    {
        get => _selection;
        set
        {
            if (_view is not { } view)
                return;
            if (value != null && (!InBuffer(value.Start) || !InBuffer(value.End)))
                throw new ArgumentOutOfRangeException(nameof(value));
            view.Selection = value;
            _selection = view.Selection;
            _overlay.InvalidatePaint();
            InvalidateSemantics();
        }
    }

    private bool InBuffer(TerminalPoint point) => (uint)point.Column < Frame.Columns &&
        (uint)point.Row < Frame.History + Frame.Rows.Length;

    /// <summary>Selected text with soft wraps joined.</summary>
    public string SelectedText => _view?.SelectedText() ?? "";

    /// <summary>Copy the selection, returning whether the clipboard accepted it.</summary>
    public async Task<bool> CopyAsync() =>
        WindowHost?.Clipboard is { } clipboard && SelectedText is { Length: > 0 } text &&
        await clipboard.SetTextAsync(text);

    private bool CanWrite => _view != null && !_readOnly && IsEffectivelyEnabled && Session.CanWrite;

    /// <summary>Paste clipboard text using the program's current paste mode.</summary>
    public Task PasteAsync() => WindowHost?.RootScope.Run(PasteCoreAsync) ?? Task.CompletedTask;

    private async Task PasteCoreAsync()
    {
        int version = _pasteVersion;
        if (CanWrite && WindowHost?.Clipboard is { } clipboard &&
            await clipboard.GetTextAsync() is { Length: > 0 } text && version == _pasteVersion && CanWrite)
        {
            BeginInput();
            await Session.PasteAsync(text);
        }
    }

    /// <inheritdoc/>
    protected override void OnMount()
    {
        _text.SetCount(0);
        var inbox = new Inbox<bool>(_ => Refresh());
        _view = Session.TryAttach(() => inbox.Send(true));
        if (_view != null)
            _inbox = inbox;
        else
            inbox.Dispose();
        MountInput();
        Refresh();
    }

    /// <inheritdoc/>
    protected override void OnUnmount()
    {
        _pasteVersion++;
        UnmountInput();
        StopTimers();
        ClearImages();
        _measured = null;
        _accessible = null;
        _semanticsDirty = false;
        _paintedTheme = null;
        _selection = null;
        _dragged = false;
        StopSearch();
        _match = null;
        _query = "";
        _wheelX = _wheelY = 0;
        _inbox?.Dispose();
        _inbox = null;
        _view?.Dispose();
        _view = null;
    }
}

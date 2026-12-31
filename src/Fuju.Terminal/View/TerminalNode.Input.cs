using System.Text;
using Fuju.Editing;
using Fuju.Input;
using Fuju.Platform;

namespace Fuju.Terminal;

public sealed partial class TerminalNode : ITextInputTarget
{
    private readonly HashSet<ushort> _sentKeys = [];
    private KeyEvent? _pendingKey;
    private enum CompositionState { None, Active, Ignored }
    private CompositionState _ime;
    private string _composition = "";
    private int _imeStart, _imeLength;
    private float _imeX, _imeWidth;
    private readonly Typography.GlyphBuffer _preedit = new();
    private float PreeditLeft => Math.Max(0, Math.Min(CursorCell.X, _viewport.Width - _preedit.RunWidths[0]));
    private static readonly WindowExtensionSlot<InputObserver> s_observer = new();
    private InputObserver? _observer;

    private void ConfigureInput()
    {
        this.OnFocusChanged(FocusChanged).OnControlKeyDown(KeyDown).OnKeyUp(KeyUp)
            .OnPointerPressed(Press).OnPointerMoved(Hover).OnScroll(Scroll);
    }

    private void MountInput()
    {
        _observer = WindowHost!.GetOrCreateExtension(s_observer, static () => new InputObserver());
    }

    private void UnmountInput()
    {
        if (_observer?.Active == this)
            _observer.Active = null;
        if (_observer?.Pressed == this)
            _observer.Pressed = null;
        _observer = null;
        ClearInput();
    }

    private sealed class InputObserver : WindowInputObserver
    {
        internal TerminalNode? Active;
        internal TerminalNode? Pressed;

        public override void OnFocusChanged(bool focused) => Active?.ReportFocus(focused);

        public override void OnPointer(in PointerEvent pointerEvent)
        {
            if (Pressed is { } view && pointerEvent.PointerId == view._pointerId)
                view.Track(pointerEvent);
        }
    }

    private void FocusChanged(bool focused)
    {
        if (_observer == null)
            return;
        if (focused)
            _observer.Active = this;
        else if (_observer.Active == this)
            _observer.Active = null;
        ReportFocus(focused && WindowHost!.IsFocused);
    }

    private void ReportFocus(bool focused)
    {
        if (!focused)
            ClearInput();
        if (_view != null)
            Observe(_view.SetFocusAsync(focused));
        ResetBlink();
    }

    private void ClearInput(bool ignoreComposition = false)
    {
        _sentKeys.Clear();
        _pendingKey = null;
        _ime = ignoreComposition && _ime != CompositionState.None ? CompositionState.Ignored : CompositionState.None;
        _composition = "";
        _imeStart = _imeLength = 0;
        _imeX = _imeWidth = 0;
    }

    private const KeyModifiers ControlAlt = KeyModifiers.Control | KeyModifiers.Alt;

    // AltGr and macOS Option can be followed by committed text. Only fall
    // back to the physical chord if the input method never claimed it.
    private void FlushPendingKey()
    {
        var key = _pendingKey;
        _pendingKey = null;
        if (key is { } pending && (pending.Modifiers & KeyModifiers.Alt) != 0 &&
            _ime == CompositionState.None && CanWrite)
            // No text was committed, so Option acts as Alt here, as it does on other platforms.
            SendKey(pending, char.ConvertFromUtf32(pending.Key.CodePoint), optionAsAlt: true);
    }

    private void KeyDown(KeyEventArgs args)
    {
        FlushPendingKey();
        if (_reserve?.Invoke(args.Event) == true || _ime != CompositionState.None ||
            args.Key.Named is NamedKey.Dead or NamedKey.Process)
            return;
        var mods = args.Modifiers & (ControlAlt | KeyModifiers.Shift | KeyModifiers.Meta);
        if (Shortcut(args.Key, mods))
        {
            args.Handled = true;
            return;
        }
        if (!CanWrite)
            return;

        // The encoder decides whether Kitty reports modifiers. Leave both events
        // available to the host and keep the current viewport until actual input.
        if (IsModifier(args.Key.Named))
        {
            SendKey(args.Event, "");
            return;
        }
        if ((mods & KeyModifiers.Meta) != 0)
            return;

        // Printable keys belong to the input method until the platform commits
        // text. Keep the physical key so Kitty can still encode that commit.
        if (args.Key.IsCharacter && ((mods & ~KeyModifiers.Shift) == 0 ||
            (mods & ControlAlt) == ControlAlt ||
            (args.EditingConvention == TextEditingConvention.Mac && (mods & ~KeyModifiers.Shift) == KeyModifiers.Alt)))
        {
            _pendingKey = args.Event;
            return;
        }

        SendKey(args.Event, args.Key.IsCharacter ? char.ConvertFromUtf32(args.Key.CodePoint) : "");
        args.Handled = true;
    }

    private static bool IsModifier(NamedKey key) => key is NamedKey.Control or NamedKey.Shift or
        NamedKey.Alt or NamedKey.AltGraph or NamedKey.Meta or NamedKey.CapsLock or NamedKey.NumLock or
        NamedKey.ScrollLock or NamedKey.Fn;

    private bool Shortcut(Key key, KeyModifiers mods)
    {
        if (_view == null)
            return false;
        var command = WindowHost!.EditingConvention == TextEditingConvention.Mac ?
            KeyModifiers.Meta : KeyModifiers.Control | KeyModifiers.Shift;
        if ((mods == command && key.EqualsIgnoringCase('c')) ||
            (mods == KeyModifiers.Control && key.Named == NamedKey.Insert))
        {
            Observe(CopyAsync());
            return true;
        }
        if ((mods == command && key.EqualsIgnoringCase('v')) ||
            (mods == KeyModifiers.Shift && key.Named == NamedKey.Insert))
        {
            return this.RequestPaste(Paste);
        }
        if (mods == command && key.EqualsIgnoringCase('a'))
        {
            SelectAll();
            return true;
        }
        if (mods == KeyModifiers.Shift)
        {
            switch (key.Named)
            {
                case NamedKey.PageUp: ScrollBy(Frame.Rows.Length); return true;
                case NamedKey.PageDown: ScrollBy(-Frame.Rows.Length); return true;
                case NamedKey.Home: ScrollBy(Frame.History); return true;
                case NamedKey.End: ScrollToBottom(); return true;
            }
        }
        if (key == Key.Escape && mods == 0 && (Selection != null || _match != null || _search != null))
        {
            Selection = null;
            Search("");
            return !CanWrite;
        }
        return false;
    }

    private void SelectAll()
    {
        if (_view != null && Frame.Columns > 0)
            Selection = new(new(0, 0), new(Frame.Columns - 1, Frame.History + Frame.Rows.Length - 1));
    }

    private void BeginInput()
    {
        if (ScrollOffset != 0)
            ScrollToBottom();
        if (Selection != null)
            Selection = null;
        ResetBlink();
    }

    private void SendKey(KeyEvent key, string text, KeyModifiers consumed = default, bool optionAsAlt = false)
    {
        if (!IsModifier(key.Key.Named))
            BeginInput();
        _sentKeys.Add((ushort)key.Code);
        // Ghostty still applies the legacy Ctrl translation to committed
        // AltGr text even with the consumed flags (for example @ becomes NUL).
        var modifiers = (consumed & ControlAlt) == ControlAlt ? key.Modifiers & ~ControlAlt : key.Modifiers;
        Observe(Session.KeyAsync(key.Code, modifiers, text,
            key.IsRepeat ? EngineKeyAction.Repeat : EngineKeyAction.Press, Unshifted(key), consumed, false,
            optionAsAlt));
    }

    private static uint Unshifted(KeyEvent key) => key.Key.IsCharacter ?
        (uint)Rune.ToLowerInvariant(new Rune(key.Key.CodePoint)).Value : 0;

    private void KeyUp(KeyEventArgs args)
    {
        if (_pendingKey?.Code == args.Code)
            FlushPendingKey();
        if (!_sentKeys.Remove((ushort)args.Code) || !CanWrite)
            return;
        Observe(Session.KeyAsync(args.Code, args.Modifiers, "", EngineKeyAction.Release, Unshifted(args.Event), default, false));
        args.Handled = !IsModifier(args.Key.Named);
    }

    TextInputPurpose ITextInputTarget.Purpose =>
        _view?.Frame.Cursor.Password == true ? TextInputPurpose.Password : TextInputPurpose.MultilineText;

    Rect ITextInputTarget.CaretBounds => _composition.Length == 0 ? CursorCell.Offset(_origin.X, _origin.Y) :
        new(_origin.X + PreeditLeft + _imeX, _origin.Y + CursorCell.Y, _grid.Width, _grid.Height);

    void ITextInputTarget.OnTextInput(ReadOnlySpan<char> text)
    {
        var key = _pendingKey;
        _pendingKey = null;
        if (!CanWrite || text.IsEmpty || _ime == CompositionState.Ignored)
            return;
        if (_ime == CompositionState.None && key is { } pressed)
            SendKey(pressed, text.ToString(), pressed.Modifiers & (KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt));
        else
        {
            BeginInput();
            Observe(Session.SendTextAsync(text.ToString()));
        }
    }

    void ITextInputTarget.OnCompositionStart()
    {
        _pendingKey = null;
        _ime = CanWrite ? CompositionState.Active : CompositionState.Ignored;
        if (_ime == CompositionState.Active)
            BeginInput();
    }

    void ITextInputTarget.OnCompositionUpdate(ReadOnlySpan<char> text, int selectionStart, int selectionLength)
    {
        if (_ime != CompositionState.Active || !CanWrite || WindowHost == null)
            return;
        if (ScrollOffset != 0 || Selection != null)
            BeginInput();
        // Keep the input method's UTF-16 offsets without shaping image placeholders.
        bool changed = !text.SequenceEqual(_composition);
        if (changed)
        {
            _composition = text.ToString().Replace("\U0010EEEE", "  ", StringComparison.Ordinal);
            if (_composition.Length != 0)
                _grid.Shape(WindowHost.TextSystem, _composition, 0, _preedit);
        }
        text = _composition;
        int start = Math.Clamp(selectionStart, 0, text.Length);
        int length = Math.Clamp(selectionLength, 0, text.Length - start);
        if (!changed && _imeStart == start && _imeLength == length)
            return;
        _imeStart = start;
        _imeLength = length;
        MeasurePreedit();
        _overlay.InvalidatePaint();
    }

    private void MeasurePreedit()
    {
        _imeX = Advance(_composition.AsSpan(0, _imeStart));
        _imeWidth = Advance(_composition.AsSpan(_imeStart, _imeLength));
    }

    private float Advance(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
            return 0;
        _grid.Shape(WindowHost!.TextSystem, text, 0);
        return _grid.Buffer.RunWidths[0];
    }

    void ITextInputTarget.OnCompositionEnd()
    {
        _ime = CompositionState.None;
        _composition = "";
        _imeStart = _imeLength = 0;
        _imeX = _imeWidth = 0;
        _overlay.InvalidatePaint();
    }

    private bool Paste()
    {
        Observe(PasteAsync());
        return true;
    }

    bool ITextInputTarget.OnTextCommand(TextCommand command, bool extendSelection)
    {
        if (_view == null)
            return false;
        switch (command)
        {
            case TextCommand.Copy: Observe(CopyAsync()); return true;
            case TextCommand.Paste: return Paste();
            case TextCommand.SelectAll: SelectAll(); return true;
            default: return false;
        }
    }
}

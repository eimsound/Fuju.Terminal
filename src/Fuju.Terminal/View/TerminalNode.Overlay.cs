using Fuju.Animation;
using Fuju.Graphics;

namespace Fuju.Terminal;

public sealed partial class TerminalNode : IAnimator
{
    // Ours: a little over half a second per cursor phase.
    private static readonly TimeSpan BlinkInterval = TimeSpan.FromMilliseconds(530);
    private TimeSpan _animationAt, _blinkAt, _semanticsAt;
    private bool _lit = true;
    private bool Focused => IsFocused && WindowHost?.IsFocused == true;

    private ulong NowMs => (ulong)Math.Max(0, (long)WindowHost!.Clock.Now.TotalMilliseconds);

    private void UpdateTimers(bool changed)
    {
        var now = WindowHost!.Clock.Now;
        _animationAt = default;
        if (Frame.NextAnimationMs is { } next)
        {
            ulong ticks = NowMs;
            // Source: the absolute deadline from the Kitty animation clock.
            _animationAt = now + TimeSpan.FromMilliseconds(next <= ticks ? 1 : Math.Min(next - ticks, 86_400_000));
        }
        if (changed && _semanticsDirty && _semanticsAt == default)
            // Ours: expose at most ten viewport changes per second during a burst.
            _semanticsAt = now + TimeSpan.FromMilliseconds(100);
        Schedule();
    }

    private void ResetBlink()
    {
        _overlay.InvalidatePaint();
        if (!_lit)
            ToggleBlink();
        _blinkAt = default;
        if (_view != null)
            Schedule();
    }

    private void ToggleBlink()
    {
        _lit = !_lit;
        _overlay.InvalidatePaint();
        foreach (RowNode row in _text.Children)
            if (row.Blinks)
            {
                row.InvalidatePaint();
                if (row.HasSymbols)
                    _symbols.InvalidatePaint();
            }
    }

    private void Schedule()
    {
        if (_view == null)
            return;
        var host = WindowHost!;
        bool blink = Focused && Frame.Cursor.Visible && (_blink ?? Frame.Cursor.Blink);
        if (!blink)
            foreach (RowNode row in _text.Children)
                if (row.Blinks)
                {
                    blink = true;
                    break;
                }

        if (blink && !host.Clock.ReducesMotion)
        {
            if (_blinkAt == default)
                _blinkAt = host.Clock.Now + BlinkInterval;
        }
        else
        {
            _blinkAt = default;
            if (!_lit)
                ToggleBlink();
        }

        var due = _blinkAt;
        if (_animationAt != default && !host.Clock.ReducesMotion && (due == default || _animationAt < due))
            due = _animationAt;
        if (_semanticsAt != default && (due == default || _semanticsAt < due))
            due = _semanticsAt;
        if (due != default)
            host.WakeAt(this, due);
        else
            host.CancelWake(this);
    }

    bool IAnimator.Tick(TimeSpan now, bool reduceMotion)
    {
        if (_view == null)
            return false;
        if (_blinkAt != default && now >= _blinkAt)
        {
            _blinkAt = default;
            ToggleBlink();
        }
        if (_semanticsAt != default && now >= _semanticsAt)
            UpdateSemantics();
        if (_animationAt != default && now >= _animationAt && !reduceMotion)
        {
            _animationAt = default;
            Refresh();
        }
        Schedule();
        return false;
    }

    private void StopTimers()
    {
        WindowHost!.CancelWake(this);
        WindowHost.Clock.Remove(this);
        _blinkAt = _animationAt = _semanticsAt = default;
        _lit = true;
    }

    private Rect CursorCell
    {
        get
        {
            if (_view == null)
                return default;
            var cursor = Frame.Cursor;
            int x = Math.Max(0, cursor.X - (cursor.WideTail ? 1 : 0));
            bool wide = (uint)cursor.Y < Frame.Rows.Length && (uint)x < Frame.Columns &&
                Frame.Rows[cursor.Y].Cells[x].Width == EngineWidth.Wide;
            return new Rect(x * _grid.Width, cursor.Y * _grid.Height, wide ? 2 * _grid.Width : _grid.Width, _grid.Height);
        }
    }

    private sealed class Overlay(TerminalNode owner) : Node
    {
        private readonly PathBuilder _path = new();

        protected override void PaintContent(PaintContext context)
        {
            if (owner._view == null)
                return;
            Highlight(context, owner._match, context.Theme.Get(TerminalTheme.Search).WithAlpha(0.48f));
            Highlight(context, owner.Selection, context.Theme.Get(TerminalTheme.Selection).WithAlpha(0.4f));
            var cursor = owner.Frame.Cursor;
            var cell = owner.CursorCell;
            float pixel = 1 / owner._grid.Scale;
            var color = !owner.Frame.CursorOverride || context.Theme.Variant == Theming.ThemeVariant.HighContrast
                ? context.Theme.Get(TerminalTheme.Cursor) : Color.Argb(cursor.Color);
            if (owner.ScrollOffset == 0 && owner._composition.Length > 0)
            {
                float width = owner._preedit.RunWidths[0], x = owner.PreeditLeft;
                context.FillRect(new Rect(x, cell.Y, width, cell.Height), owner._grid.DefaultColor(context, true));
                context.DrawGlyphs(owner._preedit.Glyphs, new Point(x, cell.Y + owner._grid.Baseline),
                    owner._grid.Font.Size, owner._grid.DefaultColor(context, false));
                context.FillRect(new Rect(x, cell.Bottom - pixel, width, pixel), color);
                context.FillRect(new Rect(x + owner._imeX, cell.Y, Math.Max(pixel, owner._imeWidth), cell.Height),
                    color.WithAlpha(0.5f));
                return;
            }
            if (!cursor.Visible || (owner.Focused && !owner._lit && (owner._blink ?? cursor.Blink)))
                return;
            var shape = !owner.Focused ? TerminalCursorShape.Hollow : owner._shape;
            if (shape == TerminalCursorShape.Automatic)
                shape = cursor.Shape switch
                {
                    EngineCursorShape.Bar => TerminalCursorShape.Bar,
                    EngineCursorShape.Underline => TerminalCursorShape.Underline,
                    EngineCursorShape.Hollow => TerminalCursorShape.Hollow,
                    _ => TerminalCursorShape.Block
                };
            switch (shape)
            {
                case TerminalCursorShape.Bar:
                    context.FillRect(new Rect(cell.X, cell.Y, 2 * pixel, cell.Height), color);
                    break;
                case TerminalCursorShape.Underline:
                    context.FillRect(new Rect(cell.X, cell.Bottom - 2 * pixel, cell.Width, 2 * pixel), color);
                    break;
                case TerminalCursorShape.Hollow:
                    context.FillQuad(cell, default, color, new Edges(pixel, pixel, pixel, pixel), default);
                    break;
                default:
                    context.FillRect(cell, color.WithAlpha(0.55f));
                    break;
            }
        }

        private void Highlight(PaintContext context, TerminalSelection? selection, Color tint)
        {
            if (selection == null)
                return;
            var a = selection.Start;
            var b = selection.End;
            if (a.Row > b.Row || (a.Row == b.Row && a.Column > b.Column))
                (a, b) = (b, a);
            var frame = owner.Frame;
            // One shape, so that the tint is even where rows meet.
            _path.Clear();
            float width = owner._grid.Width, height = owner._grid.Height;
            int last = Math.Min(b.Row - frame.Top, frame.Rows.Length - 1);
            for (int y = Math.Max(0, a.Row - frame.Top); y <= last; y++)
            {
                int left = selection.Rectangle ? Math.Min(a.Column, b.Column) : y + frame.Top == a.Row ? a.Column : 0;
                int right = selection.Rectangle ? Math.Max(a.Column, b.Column) : y + frame.Top == b.Row ? b.Column : frame.Columns - 1;
                var cells = frame.Rows[y].Cells;
                if (left > 0 && left < cells.Length && cells[left].Width == EngineWidth.SpacerTail) left--;
                if (right >= 0 && right + 1 < cells.Length && cells[right].Width == EngineWidth.Wide) right++;
                TerminalSymbols.AddRect(_path, left * width, y * height, (right + 1) * width, (y + 1) * height);
            }
            context.FillPath(_path, default, 1, tint);
        }
    }
}

using System.Text;
using Fuju.Input;
using Fuju.Platform;

namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    private uint _pointerId;
    private EngineButton _button;
    private bool _rectangle;
    private bool _dragged;
    private float _wheelX, _wheelY;

    private TerminalPoint CellAt(Point local) => new(
        Math.Clamp((int)((local.X - _origin.X) / _grid.Width), 0, Frame.Columns - 1),
        Frame.Top + Math.Clamp((int)((local.Y - _origin.Y) / _grid.Height), 0, Frame.Rows.Length - 1));

    private bool ReportsMouse(KeyModifiers mods) =>
        _view is { Frame.MouseTracking: true } && ScrollOffset == 0 && (mods & KeyModifiers.Shift) == 0;

    private void Mouse(EngineMouseAction action, EngineButton button, Point local, KeyModifiers mods)
    {
        if (!CanWrite)
            return;
        Observe(Session.MouseAsync(action, button,
            Math.Max(0, (local.X - _origin.X) * _cellWidth / _grid.Width), Math.Max(0, (local.Y - _origin.Y) * _cellHeight / _grid.Height),
            mods, action == EngineMouseAction.Motion && button != EngineButton.None));
    }

    private string? Hyperlink(TerminalPoint point)
    {
        int column = point.Column;
        if (column > 0 && Frame.Rows[point.Row - Frame.Top].Cells[column].Width == EngineWidth.SpacerTail)
            column--;
        return _view!.Hyperlink(column, point.Row);
    }

    private void Press(PointerEventArgs args)
    {
        if (_view == null || Frame.Columns == 0)
            return;
        _dragged = false;
        Focus();
        var point = CellAt(args.Position);
        if (args.Button == PointerButton.Primary && (args.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 &&
            args.Position.X >= _origin.X && args.Position.X < _origin.X + Frame.Columns * _grid.Width &&
            args.Position.Y >= _origin.Y && args.Position.Y < _origin.Y + Frame.Rows.Length * _grid.Height &&
            _link != null && Hyperlink(point) is { } target)
        {
            args.Handled = true;
            _link(target);
            return;
        }
        if (ReportsMouse(args.Modifiers) && CanWrite)
        {
            _button = args.Button switch
            {
                PointerButton.Secondary => EngineButton.Right,
                PointerButton.Middle => EngineButton.Middle,
                PointerButton.Primary => EngineButton.Left,
                _ => EngineButton.None
            };
            if (_button == EngineButton.None)
                return;
            Mouse(EngineMouseAction.Press, _button, args.Position, args.Modifiers);
        }
        else if (args.Button == PointerButton.Primary)
        {
            _button = EngineButton.None;
            _view!.Drag = args.ClickCount >= 2 ? null : point;
            _rectangle = (args.Modifiers & KeyModifiers.Alt) != 0;
            Selection = args.ClickCount switch
            {
                >= 3 => new(new(0, point.Row), new(Frame.Columns - 1, point.Row)),
                2 => Word(point),
                _ => null
            };
        }
        else
            return;

        _pointerId = args.Event.PointerId;
        _observer!.Pressed = this;
        args.Handled = true;
    }

    private TerminalSelection Word(TerminalPoint point)
    {
        var cells = Frame.Rows[point.Row - Frame.Top].Cells;
        int left = point.Column;
        if (left > 0 && cells[left].Width == EngineWidth.SpacerTail)
            left--;
        int right = left;
        int kind = Kind(cells[left].Scalar);
        while (left > 0 && (cells[left - 1].Width == EngineWidth.SpacerTail || Kind(cells[left - 1].Scalar) == kind))
            left--;
        while (right + 1 < cells.Length && (cells[right + 1].Width == EngineWidth.SpacerTail || Kind(cells[right + 1].Scalar) == kind))
            right++;
        return new(new(left, point.Row), new(right, point.Row));

        static int Kind(uint code) => code is 0 or 32 ? 0 : code == '_' ||
            (Rune.TryCreate(code, out var rune) && Rune.IsLetterOrDigit(rune)) ? 1 : 2;
    }

    private void Hover(PointerEventArgs args)
    {
        if (_observer?.Pressed == null && ReportsMouse(args.Modifiers) && _view!.Mode(1003))
            Mouse(EngineMouseAction.Motion, EngineButton.None, args.Position, args.Modifiers);
    }

    private void Track(in PointerEvent e)
    {
        bool released = e.Kind is PointerEventKind.Up or PointerEventKind.Cancel;
        if (!released && e.Kind != PointerEventKind.Move)
            return;
        if (released)
            _observer!.Pressed = null;
        if (e.Kind == PointerEventKind.Cancel)
        {
            _dragged = false;
            if (_view != null)
                _view.Drag = null;
        }
        if (!IsEffectivelyEnabled || _view == null || Frame.Columns == 0)
            return;
        var point = PointFromWindow(e.Position);
        if (_button != EngineButton.None)
        {
            Mouse(released ? EngineMouseAction.Release : EngineMouseAction.Motion, _button, point, e.Modifiers);
            return;
        }
        if (e.Kind == PointerEventKind.Cancel)
            return;
        if (!released && (point.Y < _origin.Y || point.Y > _origin.Y + _viewport.Height))
            ScrollBy(point.Y < _origin.Y ? 1 : -1);
        var end = CellAt(point);
        // Trimmed history can carry the anchor out of the buffer before the next capture.
        if (_view!.Drag is { } anchor && InBuffer(anchor) && InBuffer(end))
        {
            _dragged |= !anchor.Equals(end);
            if (_dragged)
                Selection = new(anchor, end, _rectangle);
        }
        if (released)
            _view.Drag = null;
        if (released && _copyOnSelect && Selection != null)
            Observe(CopyAsync());
    }

    private void Scroll(ScrollEventArgs args)
    {
        if (_view == null || Frame.Columns == 0)
            return;
        _wheelY += args.DeltaY / _grid.Height;
        _wheelX += args.DeltaX / _grid.Width;
        int vertical = Math.Clamp((int)_wheelY, -32, 32);
        int horizontal = Math.Clamp((int)_wheelX, -32, 32);
        _wheelY %= 1;
        _wheelX %= 1;
        if (ReportsMouse(args.Modifiers) && CanWrite)
        {
            var local = PointFromWindow(args.Position);
            for (int i = 0; i < Math.Abs(vertical); i++)
                Mouse(EngineMouseAction.Press, vertical < 0 ? EngineButton.WheelUp : EngineButton.WheelDown, local, args.Modifiers);
            for (int i = 0; i < Math.Abs(horizontal); i++)
                Mouse(EngineMouseAction.Press, horizontal < 0 ? EngineButton.WheelLeft : EngineButton.WheelRight, local, args.Modifiers);
        }
        else if (vertical == 0)
        {
            args.Handled = args.DeltaY != 0;
            return;
        }
        else if (Frame.Alternate && CanWrite && _view!.Mode(1007))
        {
            for (int i = 0; i < Math.Abs(vertical); i++)
                Observe(Session.SendKeyAsync(vertical < 0 ? KeyCode.ArrowUp : KeyCode.ArrowDown));
        }
        else
            ScrollBy(-vertical);
        args.Handled = true;
    }
}

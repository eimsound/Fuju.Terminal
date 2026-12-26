namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private TerminalPoint? Locate(in TerminalEngine.Pin pin) =>
        _engine.Locate(pin, out int x, out int y) ? new(x, y) : null;

    private void TrackCursor(ref TerminalEngine.Pin pin)
    {
        var grid = _engine.Grid;
        _engine.Track(ref pin, grid.X, grid.History + grid.Y);
    }

    private void Reflow(Size size)
    {
        _engine.Resize(size.Columns, size.Rows, size.CellWidth, size.CellHeight);
        _size = size;
    }
}

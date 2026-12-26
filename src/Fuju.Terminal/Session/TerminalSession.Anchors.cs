namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private readonly EngineFrame _scratch = new();

    private EngineFrame Inspect(int offset)
    {
        _engine.Capture(_scratch, offset, (ulong)Environment.TickCount64, force: true);
        return _scratch;
    }

    internal sealed class Anchor(EngineFrame frame, TerminalPoint point)
    {
        internal TerminalPoint Point = point;
        internal (ulong, ulong) Identity = frame.Rows[point.Row - frame.Top].Identity;
        internal bool Alternate = frame.Alternate;
    }

    // Row ids survive scrolling. Eviction shifts retained rows toward zero.
    // A missing id must never silently select the row that replaced it.
    private bool Locate(Anchor anchor, int history)
    {
        int row = Math.Min(history + _size.Rows - 1, anchor.Point.Row);
        while (row >= 0)
        {
            var frame = Inspect(Math.Max(0, history - row + _size.Rows - 1));
            if (anchor.Alternate != frame.Alternate)
                return false;
            for (int i = frame.Rows.Length - 1; i >= 0; --i)
                if (frame.Rows[i].Identity == anchor.Identity)
                {
                    anchor.Point = new(anchor.Point.Column, frame.Top + i);
                    return true;
                }
            row = frame.Top - 1;
        }
        return false;
    }
}

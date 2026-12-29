using System.Runtime.InteropServices;
using Fuju.Graphics;

namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    private readonly CellGrid _grid = new();

    private sealed class RowNode(TerminalNode owner, int y, bool background) : Node
    {
        // A synchronized release or another attachment's capture can give us
        // every row. Compare the cells and their out-of-line combining marks
        // before invalidating either plane.
        private EngineCell[] _cells = [];
        private uint[] _marks = [];
        private readonly CellLine _line = new();
        private bool _dirty = true;
        internal bool Blinks { get; private set; }

        internal void Dirty()
        {
            _dirty = true;
            InvalidatePaint();
        }

        protected override void PaintContent(PaintContext context)
        {
            var row = owner.Frame.Rows[y];
            if (background)
            {
                _line.PaintBackground(owner._grid, context, row.Cells);
                return;
            }
            if (_dirty)
            {
                _line.Shape(owner._grid, WindowHost!.TextSystem, row.Cells, row.Scalars);
                _dirty = false;
            }
            _line.PaintText(owner._grid, context, row.Cells, owner._lit, owner._viewport.Width);
        }

        internal bool Changed(EngineRow row)
        {
            var cells = row.Cells;
            bool same = MemoryMarshal.AsBytes(cells).SequenceEqual(MemoryMarshal.AsBytes(_cells.AsSpan()));
            if (same)
            {
                int x = 0;
                for (; x < cells.Length; x++)
                {
                    ref readonly var cell = ref cells[x];
                    if (cell.Count != 0 && !row.Grapheme(x).SequenceEqual(_marks.AsSpan(cell.First, cell.Count)))
                        break;
                }
                if (x == cells.Length)
                    return false;
            }

            if (_cells.Length != cells.Length)
                _cells = new EngineCell[cells.Length];
            cells.CopyTo(_cells);
            int length = cells[^1].First + cells[^1].Count;
            if (_marks.Length < length)
                _marks = new uint[length];
            Blinks = false;
            for (int x = 0; x < cells.Length; x++)
            {
                ref readonly var cell = ref cells[x];
                Blinks |= (cell.Style & EngineStyle.Blink) != 0;
                if (cell.Count != 0)
                    row.Grapheme(x).CopyTo(_marks.AsSpan(cell.First));
            }
            return true;
        }
    }
}

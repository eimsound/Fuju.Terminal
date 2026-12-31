using Fuju.Graphics;
using Fuju.Typography;

namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    private readonly PaintPlane _backgrounds, _symbols;
    private readonly RowPlane _text;
    private readonly Overlay _overlay;
    private (int Columns, int Rows, int CellWidth, int CellHeight)? _measured;
    private bool _unboundedWidth, _unboundedHeight;
    private Point _origin;
    private Size _viewport;
    private int _cellWidth = 8, _cellHeight = 16;
    private EngineFrame Frame => _view!.Frame;

    /// <inheritdoc/>
    protected override void OnInheritedTextChanged() => InvalidateLayout();

    /// <inheritdoc/>
    protected override TextLine GetFirstLine() =>
        new(_origin.Y + _grid.Baseline, _origin.Y + _grid.Height / 2);

    /// <inheritdoc/>
    protected override Size MeasureContent(LayoutPass pass, in Constraints constraints, in Edges padding)
    {
        var previousLayout = (_viewport, _origin, _grid.Baseline);
        _unboundedWidth = !constraints.HasBoundedWidth;
        _unboundedHeight = !constraints.HasBoundedHeight;
        _origin = new(padding.Left, padding.Top);
        bool reflow = _grid.Measure(pass, ResolveInheritedFont(pass.TextSystem));
        _viewport = constraints.Constrain(new Size(
            constraints.HasBoundedWidth ? constraints.MaxWidth : Session.Columns * _grid.Width,
            constraints.HasBoundedHeight ? constraints.MaxHeight : Session.Rows * _grid.Height));

        ReportSize();

        bool repaint = reflow || previousLayout != (_viewport, _origin, _grid.Baseline);
        if (reflow && _composition.Length != 0)
        {
            _grid.Shape(pass.TextSystem, _composition, 0, _preedit);
            MeasurePreedit();
        }
        foreach (Node child in Children)
        {
            if (reflow && child is RowPlane plane)
                plane.ResetRows();
            child.Measure(pass, Constraints.Tight(_viewport));
            child.SetPosition(_origin);
            if (repaint)
                child.InvalidatePaint();
        }
        return _viewport;
    }

    // Programs are told the size of a cell in whole device pixels.
    private void ReportSize()
    {
        float scale = WindowHost!.Scale;
        int columns = Math.Clamp((int)MathF.Floor(_viewport.Width / _grid.Width + 0.001f), 1, 32767);
        int rows = Math.Clamp((int)MathF.Floor(_viewport.Height / _grid.Height + 0.001f), 1, Math.Min(32767, 1_000_000 / columns));
        int cellWidth = (int)MathF.Round(_grid.Width * scale), cellHeight = (int)MathF.Round(_grid.Height * scale);
        var measured = (columns, rows, cellWidth, cellHeight);
        if (_view != null && _viewport.Width > 0 && _viewport.Height > 0 && _measured != measured)
        {
            _measured = measured;
            Observe(_view.SetSizeAsync(columns, rows, cellWidth, cellHeight));
        }
    }

    /// <inheritdoc/>
    protected override Node? HitTestChildren(float lx, float ly) => null;

    /// <inheritdoc/>
    protected override void PaintContent(PaintContext context)
    {
        if (_view == null)
            return;
        if (_grid.Scale != context.Scale)
        {
            // The window moved to another screen, which lays nothing out.
            _grid.Scale = context.Scale;
            ReportSize();
        }
        if (_paintedTheme != context.Theme || _paintedForeground != context.Foreground)
        {
            _paintedTheme = context.Theme;
            _paintedForeground = context.Foreground;
            var bg = context.Theme.Get(TerminalTheme.Background);
            Span<uint> palette = stackalloc uint[16];
            for (int i = 0; i < palette.Length; i++)
                palette[i] = Pack(context.Theme.Get(TerminalTheme.Ansi(i)));
            _view.SetColors(Pack(context.Foreground), Pack(bg), Pack(context.Theme.Get(TerminalTheme.Cursor)),
                bg.R * 0.2126f + bg.G * 0.7152f + bg.B * 0.0722f < 0.5f, palette);
        }
        if (Frame.BackgroundOverride && context.Theme.Variant != Theming.ThemeVariant.HighContrast)
            context.FillRect(new Rect(default, Bounds.Size), Color.Argb(Frame.Background));
    }

    private Theming.Theme? _paintedTheme;
    private Color _paintedForeground;

    private static uint Pack(Color color)
    {
        static uint Channel(float value) => (uint)Math.Clamp(MathF.Round(value * 255), 0, 255);
        return 0xff000000u | (Channel(color.R) << 16) | (Channel(color.G) << 8) | Channel(color.B);
    }

    private void Refresh(int? offset = null, int? delta = null, int? reveal = null)
    {
        if (_view == null)
            return;
        var frame = Frame;
        var previous = (frame.Foreground, frame.Background, frame.ForegroundOverride, frame.BackgroundOverride, frame.PaletteOverrides);
        var viewport = (frame.Top, frame.Columns, Rows: frame.Rows.Length, frame.Alternate);
        var caret = (frame.Cursor.X, frame.Cursor.Y, frame.Cursor.Visible, frame.History);
        bool canWrite = CanWrite;
        if (_lastCanWrite != canWrite)
        {
            _lastCanWrite = canWrite;
            InvalidateSemantics();
        }
        bool captured = delta is int rows ? _view.CaptureRelative(rows, NowMs) :
            reveal is int spare ? _view.RevealMatch(spare, NowMs) : _view.Capture(offset, NowMs);
        if (!captured)
            return;

        if ((_unboundedWidth && viewport.Columns != frame.Columns) ||
            (_unboundedHeight && viewport.Rows != frame.Rows.Length))
            InvalidateLayout();
        var selection = _selection;
        _selection = _view.Selection;
        _match = _view.Match;
        if (_cellWidth != _view.CellWidth || _cellHeight != _view.CellHeight)
            foreach (var child in Children)
                if (child is ImagePlane)
                    child.InvalidatePaint();
        _cellWidth = _view.CellWidth;
        _cellHeight = _view.CellHeight;
        _grid.PaletteOverrides = frame.PaletteOverrides;
        _grid.Foreground = frame.ForegroundOverride ? frame.Foreground : null;
        _grid.Background = frame.BackgroundOverride ? frame.Background : null;
        _text.SetCount(frame.Rows.Length);
        if (previous != (frame.Foreground, frame.Background, frame.ForegroundOverride, frame.BackgroundOverride, frame.PaletteOverrides))
        {
            InvalidatePaint();
            _backgrounds.InvalidatePaint();
            _symbols.InvalidatePaint();
            foreach (var row in _text.Children)
                row.InvalidatePaint();
        }
        bool changed = false, layers = viewport.Rows != frame.Rows.Length;
        foreach (int y in frame.DirtyRows)
        {
            var text = (RowNode)_text.Children[y];
            if (!text.Changed(frame.Rows[y], ref layers))
                continue;
            text.Dirty();
            changed = true;
        }
        if (layers)
        {
            _backgrounds.InvalidatePaint();
            _symbols.InvalidatePaint();
        }
        UpdateImages();
        _semanticsDirty |= changed && _accessible != null;
        if (_accessible != null && viewport != (frame.Top, frame.Columns, frame.Rows.Length, frame.Alternate))
            UpdateSemantics();
        else if (selection != _selection || caret != (frame.Cursor.X, frame.Cursor.Y, frame.Cursor.Visible, frame.History))
            InvalidateSemantics();
        UpdateTimers(changed);
        _overlay.InvalidatePaint();
    }

    private sealed class RowPlane(TerminalNode owner) : Node
    {
        internal void SetCount(int count)
        {
            while (Children.Length > count)
                RemoveChildAt(Children.Length - 1);
            while (Children.Length < count)
                AddChild(new RowNode(owner, Children.Length));
        }

        internal void ResetRows()
        {
            foreach (RowNode child in Children)
                child.Dirty();
            if (Children.Length > 0 && Children[0].Bounds.Height != owner._grid.Height)
                InvalidateLayout();
        }

        protected override Size MeasureContent(LayoutPass pass, in Constraints constraints, in Edges padding)
        {
            var row = Constraints.Tight(new Size(constraints.MaxWidth, owner._grid.Height));
            int y = 0;
            foreach (var child in Children)
            {
                child.Measure(pass, row);
                child.SetPosition(new(0, y++ * owner._grid.Height));
            }
            return constraints.Max;
        }
    }
}

using Fuju.Graphics;

namespace Fuju.Terminal;

public sealed partial class TerminalNode
{
    private const int PixelBudget = 64 << 20;
    private readonly Dictionary<uint, Texture> _textures = [];
    private EnginePlacement[] _placements = [];
    private int _placementCount;
    private readonly Dictionary<uint, ulong> _unavailable = [];
    private ulong _generation;
    private int _imageTop;
    private byte[] _pixels = [];

    private sealed class Texture(Bitmap bitmap, ulong generation)
    {
        internal readonly Bitmap Bitmap = bitmap;
        internal ulong Generation = generation;
        internal bool Visible;
    }

    private void ClearImages()
    {
        foreach (var texture in _textures.Values)
            texture.Bitmap.Dispose();
        _textures.Clear();
        _unavailable.Clear();
        _placements = [];
        _pixels = [];
        _placementCount = 0;
    }

    private void UpdateImages()
    {
        var images = Frame.Images;
        if (_placementCount == 0 && images.IsEmpty)
            return;
        if (_generation == Frame.PlacementsGeneration && _imageTop == Frame.Top && images.Length == _placementCount)
        {
            bool current = true;
            foreach (ref readonly var p in images)
                if ((!_textures.TryGetValue(p.ImageId, out var cached) || cached.Generation != p.Generation) &&
                    (!_unavailable.TryGetValue(p.ImageId, out var failed) || failed != p.Generation))
                {
                    current = false;
                    break;
                }
            if (current)
                return;
        }

        _unavailable.Clear();
        _generation = Frame.PlacementsGeneration;
        _imageTop = Frame.Top;
        _placementCount = images.Length;
        if (_placements.Length < images.Length)
            _placements = new EnginePlacement[images.Length];
        var sorted = _placements.AsSpan(0, images.Length);
        images.CopyTo(sorted);
        sorted.Sort(static (a, b) => a.Z != b.Z ? a.Z.CompareTo(b.Z) :
            a.ImageId != b.ImageId ? a.ImageId.CompareTo(b.ImageId) :
            a.PlacementId != b.PlacementId ? a.PlacementId.CompareTo(b.PlacementId) :
            a.Column != b.Column ? a.Column.CompareTo(b.Column) : a.Row.CompareTo(b.Row));

        foreach (var texture in _textures.Values)
            texture.Visible = false;
        int available = PixelBudget;
        foreach (ref readonly var p in sorted)
        {
            _textures.TryGetValue(p.ImageId, out var texture);
            if (texture?.Visible == true || (_unavailable.TryGetValue(p.ImageId, out var failed) && failed == p.Generation))
                continue;
            if (texture?.Generation != p.Generation)
            {
                if (!LoadPixels(p, available, out int width, out int height, out var pixels))
                {
                    _unavailable[p.ImageId] = p.Generation;
                    continue;
                }
                var bytes = pixels.AsSpan(0, width * height * 4);
                if (texture != null && texture.Bitmap.Width == width && texture.Bitmap.Height == height)
                {
                    texture.Bitmap.Update(bytes);
                    texture.Generation = p.Generation;
                }
                else
                {
                    texture?.Bitmap.Dispose();
                    _textures[p.ImageId] = texture = new(new Bitmap(width, height, bytes), p.Generation);
                }
            }
            int size = texture.Bitmap.Pixels.Length;
            if (size <= available)
            {
                available -= size;
                texture.Visible = true;
            }
            else
                _unavailable[p.ImageId] = p.Generation;
        }
        foreach (var pair in _textures)
            if (!pair.Value.Visible)
            {
                pair.Value.Bitmap.Dispose();
                _textures.Remove(pair.Key);
            }

        foreach (Node child in Children)
            if (child is ImagePlane)
                child.InvalidatePaint();
    }

    // Ghostty stores decoded samples. Expand in reverse so the same scratch
    // array can hold a short source and its premultiplied RGBA result.
    private bool LoadPixels(in EnginePlacement placement, int available, out int width, out int height, out byte[] pixels)
    {
        pixels = _pixels;
        width = height = 0;
        bool copied = _view!.CopyPixels(placement, _pixels, out var image);
        int channels = image.Format switch
        {
            EnginePixelFormat.Gray => 1,
            EnginePixelFormat.GrayAlpha => 2,
            EnginePixelFormat.Rgb => 3,
            EnginePixelFormat.Rgba => 4,
            _ => 0
        };
        ulong count = (ulong)image.Width * image.Height;
        var window = WindowHost!.Window;
        int limit = window.PaintSink?.MaxImageSize ?? window.Renderer.MaxTextureSize;
        if (image.Width > limit || image.Height > limit || channels == 0 || count == 0 ||
            count > (uint)available / 4 || image.ByteCount != (int)count * channels)
            return false;
        width = (int)image.Width;
        height = (int)image.Height;
        if (pixels.Length < (int)count * 4)
        {
            Array.Resize(ref pixels, (int)count * 4);
            if (pixels.Length <= 64 * 1024)
                _pixels = pixels;
        }
        if (!copied && !_view.CopyPixels(placement, pixels, out _))
            return false;
        for (int i = (int)count - 1; i >= 0; i--)
        {
            int src = i * channels;
            int alpha = channels is 2 or 4 ? pixels[src + channels - 1] : 255;
            int r = pixels[src], g = channels > 2 ? pixels[src + 1] : r, b = channels > 2 ? pixels[src + 2] : r;
            pixels[4 * i] = (byte)((r * alpha + 127) / 255);
            pixels[4 * i + 1] = (byte)((g * alpha + 127) / 255);
            pixels[4 * i + 2] = (byte)((b * alpha + 127) / 255);
            pixels[4 * i + 3] = (byte)alpha;
        }
        return true;
    }

    private sealed class ImagePlane(TerminalNode owner, EngineLayer layer) : Node
    {
        protected override void PaintContent(PaintContext context)
        {
            float sx = owner._grid.Width / owner._cellWidth, sy = owner._grid.Height / owner._cellHeight;
            var placements = owner._placements.AsSpan(0, owner._placementCount);
            for (int i = 0; i < placements.Length;)
            {
                ref readonly var p = ref placements[i++];
                if (p.Layer != layer || !owner._textures.TryGetValue(p.ImageId, out var texture))
                    continue;
                // Virtual placements already describe a cropped run of U+10EEEE cells. Runs that show one part of
                // the picture below another are drawn as one, so that no line shows where they meet.
                int last = i - 1;
                while (i < placements.Length && ContinuesBelow(placements[last], placements[i]))
                    last = i++;
                ref readonly var end = ref placements[last];
                float top = p.Row * owner._grid.Height + p.OffsetY * sy;
                var source = new Rect(p.SourceX, p.SourceY, p.SourceWidth, end.SourceY + end.SourceHeight - p.SourceY);
                var bounds = new Rect(p.Column * owner._grid.Width + p.OffsetX * sx, top, p.Width * sx,
                    end.Row * owner._grid.Height + (end.OffsetY + end.Height) * sy - top);
                context.DrawImage(texture.Bitmap, source, bounds, default, Color.White);
            }
        }

        private bool ContinuesBelow(in EnginePlacement above, in EnginePlacement below) =>
            above.Kind == EngineImageKind.Virtual && below.Kind == above.Kind && above.Layer == below.Layer &&
            above.Z == below.Z && above.ImageId == below.ImageId && above.PlacementId == below.PlacementId &&
            above.Column == below.Column && above.OffsetX == below.OffsetX && above.Width == below.Width &&
            above.SourceX == below.SourceX && above.SourceWidth == below.SourceWidth &&
            above.Row * owner._cellHeight + above.OffsetY + above.Height == below.Row * owner._cellHeight + below.OffsetY &&
            // The engine gives each run whole pixels of the picture.
            Math.Abs((long)above.SourceY + above.SourceHeight - below.SourceY) <= 1;
    }
}

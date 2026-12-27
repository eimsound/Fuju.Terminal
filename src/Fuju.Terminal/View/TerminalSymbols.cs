using Fuju.Graphics;

namespace Fuju.Terminal;

// All stroke widths and shared edges are computed in device pixels.
internal sealed class TerminalSymbols
{
    private readonly PathBuilder _path = new();

    internal static bool Contains(uint scalar) => scalar is >= 0x2500 and <= 0x259F or
        >= 0x2800 and <= 0x28FF or >= 0xE0B0 and <= 0xE0BF;

    // U+2500..257F: two bits per arm in left, right, up, down order.
    // 0 absent, 1 light, 2 heavy, 3 double. Dashes and diagonals are separate.
    private static ReadOnlySpan<byte> Arms =>
    [
        0x05, 0x0A, 0x50, 0xA0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x44, 0x48, 0x84, 0x88,
        0x41, 0x42, 0x81, 0x82, 0x14, 0x18, 0x24, 0x28, 0x11, 0x12, 0x21, 0x22, 0x54, 0x58, 0x64, 0x94,
        0xA4, 0x68, 0x98, 0xA8, 0x51, 0x52, 0x61, 0x91, 0xA1, 0x62, 0x92, 0xA2, 0x45, 0x46, 0x49, 0x4A,
        0x85, 0x86, 0x89, 0x8A, 0x15, 0x16, 0x19, 0x1A, 0x25, 0x26, 0x29, 0x2A, 0x55, 0x56, 0x59, 0x5A,
        0x65, 0x95, 0xA5, 0x66, 0x69, 0x96, 0x99, 0x6A, 0x9A, 0xA6, 0xA9, 0xAA, 0x00, 0x00, 0x00, 0x00,
        0x0F, 0xF0, 0x4C, 0xC4, 0xCC, 0x43, 0xC1, 0xC3, 0x1C, 0x34, 0x3C, 0x13, 0x31, 0x33, 0x5C, 0xF4,
        0xFC, 0x53, 0xF1, 0xF3, 0x4F, 0xC5, 0xCF, 0x1F, 0x35, 0x3F, 0x5F, 0xF5, 0xFF, 0x44, 0x41, 0x11,
        0x14, 0x00, 0x00, 0x00, 0x01, 0x10, 0x04, 0x40, 0x02, 0x20, 0x08, 0x80, 0x09, 0x90, 0x06, 0x60
    ];

    internal void Paint(PaintContext context, uint scalar, float left, float width, float height, Color color)
    {
        float scale = context.Scale;
        int w = (int)MathF.Round(width * scale), h = (int)MathF.Round(height * scale);
        int t = Math.Max(1, (int)MathF.Round(h / 18f));
        int cx = (w - t) / 2, cy = (h - t) / 2;
        var origin = new Point(left, 0);
        void Fill(int x, int y, int right, int bottom)
        {
            if (right > x && bottom > y)
                context.FillRect(new Rect(left + x / scale, y / scale, (right - x) / scale, (bottom - y) / scale), color);
        }

        if (scalar >= 0xE0B0)
        {
            float start = (scalar & 2) == 0 ? 0 : width, end = width - start;
            _path.Clear().MoveTo(start, 0);
            if (scalar < 0xE0B4)
                _path.LineTo(end, height / 2).LineTo(start, height);
            else if (scalar < 0xE0B8)
                _path.CubicTo(end, 0, end, height, start, height);
            else
            {
                bool top = scalar >= 0xE0BC;
                _path.Clear().MoveTo(start, top ? height : 0).LineTo(end, top ? 0 : height);
                if ((scalar & 1) == 0)
                    _path.LineTo(start, top ? 0 : height);
            }
            if ((scalar & 1) == 0)
                context.FillPath(_path.Close(), origin, 1, color);
            else
                context.StrokePath(_path, origin, 1, color, t / scale);
            return;
        }

        if (scalar >= 0x2800)
        {
            ReadOnlySpan<byte> bits = [1, 8, 2, 16, 4, 32, 64, 128];
            int size = Math.Max(1, Math.Min(w / 3, h / 6));
            for (int i = 0; i < bits.Length; i++)
            {
                if ((scalar & bits[i]) == 0)
                    continue;
                int x = ((2 * (i % 2) + 1) * w - 2 * size + 2) / 4;
                int y = ((2 * (i / 2) + 1) * h - 4 * size + 4) / 8;
                Fill(x, y, x + size, y + size);
            }
            return;
        }

        if (scalar >= 0x2580)
        {
            int block = (int)scalar - 0x2580;
            if (block == 0) Fill(0, 0, w, h / 2);
            else if (block <= 8) Fill(0, h * (8 - block) / 8, w, h);
            else if (block <= 15) Fill(0, 0, w * (16 - block) / 8, h);
            else if (block == 16) Fill(w / 2, 0, w, h);
            else if (block <= 19) context.FillRect(new Rect(left, 0, width, height), color.WithAlpha(color.A * (block - 16) / 4));
            else if (block == 20) Fill(0, 0, w, Math.Max(1, h / 8));
            else if (block == 21) Fill(w - Math.Max(1, w / 8), 0, w, h);
            else
            {
                ReadOnlySpan<byte> quadrants = [4, 8, 1, 13, 9, 7, 11, 2, 6, 14];
                int mask = quadrants[block - 22];
                if ((mask & 1) != 0) Fill(0, 0, w / 2, h / 2);
                if ((mask & 2) != 0) Fill(w / 2, 0, w, h / 2);
                if ((mask & 4) != 0) Fill(0, h / 2, w / 2, h);
                if ((mask & 8) != 0) Fill(w / 2, h / 2, w, h);
            }
            return;
        }

        int code = (int)scalar - 0x2500;
        if (code is >= 4 and < 12 or >= 76 and < 80)
        {
            int count = code >= 76 ? 2 : code < 8 ? 3 : 4;
            int thick = (1 + (code & 1)) * t;
            for (int i = 0; i < count; i++)
            {
                if ((code & 2) == 0)
                    Fill(w * i / count, (h - thick) / 2, w * (i + 1) / count - 1, (h - thick) / 2 + thick);
                else
                    Fill((w - thick) / 2, h * i / count, (w - thick) / 2 + thick, h * (i + 1) / count - 1);
            }
            return;
        }

        if (code is >= 0x6D and <= 0x73)
        {
            _path.Clear();
            if (code >= 0x71)
            {
                if (code != 0x72) _path.MoveTo(0, height).LineTo(width, 0);
                if (code != 0x71) _path.MoveTo(0, 0).LineTo(width, height);
            }
            else
            {
                float x = (cx + t / 2f) / scale, y = (cy + t / 2f) / scale;
                float edge = code is 0x6D or 0x70 ? width : 0;
                float bottom = code <= 0x6E ? height : 0;
                _path.MoveTo(edge, y).QuadTo(x, y, x, (bottom + y) / 2).LineTo(x, bottom);
            }
            context.StrokePath(_path, origin, 1, color, t / scale);
            return;
        }

        int arms = Arms[code];
        for (int arm = 0; arm < 4; arm++)
        {
            int weight = (arms >> (arm * 2)) & 3;
            if (weight == 0)
                continue;
            bool horizontal = arm < 2;
            int thickness = weight == 2 ? 2 * t : t;
            int pos = ((horizontal ? h : w) - thickness) / 2;
            int cross = horizontal ? arms >> 4 : arms & 15;
            int extent = horizontal ? w : h;
            bool positive = (arm & 1) != 0;
            int joint = (cross & 3) == 2 || (cross >> 2) == 2 ? 2 * t : t;
            int center = (extent - joint) / 2;
            for (int i = weight == 3 ? -1 : 0; i <= 1; i += 2)
            {
                int p = pos + i * t;
                int end = positive ? center : center + joint;
                if (weight == 3 && cross is 3 or 12 or 15)
                {
                    // Inner strokes turn at the near rail. Only outer corners
                    // extend across the gap to the far rail.
                    int adjacent = i < 0 ? cross & 3 : cross >> 2;
                    if (adjacent == 3)
                        end = positive ? center + t : center;
                    else if (adjacent == 0 && ((arms >> (2 * (arm ^ 1))) & 3) == 0)
                        end += positive ? -t : t;
                }
                int start = positive ? end : 0, stop = positive ? extent : end;
                if (horizontal)
                    Fill(start, p, stop, p + thickness);
                else
                    Fill(p, start, p + thickness, stop);
            }
        }
    }
}

using Fuju.Graphics;

namespace Fuju.Terminal;

// The box-drawing, block, braille and Powerline characters, drawn to fill their cells so that they join.
internal static class TerminalSymbols
{
    // The most rectangles a character is made of: two rails on each of four arms.
    internal const int MaxParts = 8;

    // A filled part of a cell. Its edges are the cell's own values where it reaches them.
    internal readonly struct Part(float left, float top, float right, float bottom)
    {
        internal readonly float Left = left, Top = top, Right = right, Bottom = bottom;
    }

    internal static bool Contains(uint scalar) => scalar is >= 0x2500 and <= 0x259F or
        >= 0x2800 and <= 0x28FF or >= 0xE0B0 and <= 0xE0BF;

    internal static bool IsArc(uint scalar) => scalar is >= 0x256D and <= 0x2570;

    internal static bool IsDiagonal(uint scalar) => scalar is >= 0x2571 and <= 0x2573;

    internal static bool IsBraille(uint scalar) => scalar is >= 0x2800 and <= 0x28FF;

    internal static bool IsPowerline(uint scalar) => scalar >= 0xE0B0;

    // Whether the character is not made of rectangles.
    internal static bool IsOutline(uint scalar) => IsArc(scalar) || IsDiagonal(scalar) || IsPowerline(scalar);

    // Powerline comes in pairs: a filled shape and its outline.
    internal static bool IsPowerlineOutline(uint scalar) => IsPowerline(scalar) && (scalar & 1) != 0;

    // How much of the cell's colour a shade lets through.
    internal static float Opacity(uint scalar) => scalar is >= 0x2591 and <= 0x2593 ? (scalar - 0x2590) / 4f : 1;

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

    // The width of a light line.
    internal static float Stroke(CellGrid grid) => MathF.Max(1 / grid.Scale, grid.Height / 18);

    // The rectangles of a character of lines, blocks or dots, in the cell's coordinates. They may overlap. An arc gives
    // the two ends at which it leaves the cell and a filled Powerline shape its straight side, which have no area:
    // they tell where the character touches the next one.
    internal static int GetParts(CellGrid grid, uint scalar, Span<Part> parts)
    {
        float w = grid.Width, h = grid.Height, t = Stroke(grid);
        if (IsPowerline(scalar))
        {
            if (IsPowerlineOutline(scalar))
                return 0;
            float side = IsFlatOnTheRight(scalar) ? w : 0;
            parts[0] = new(side, 0, side, h);
            return 1;
        }

        if (IsBraille(scalar))
            return Braille(scalar, w, h, MathF.Max(1 / grid.Scale, MathF.Min(w / 3, h / 6)), parts);
        if (scalar >= 0x2580)
            return Block((int)scalar - 0x2580, w, h, parts);

        int code = (int)scalar - 0x2500;
        if (code is >= 4 and < 12 or >= 76 and < 80)
        {
            int count = code >= 76 ? 2 : code < 8 ? 3 : 4;
            float thick = (1 + (code & 1)) * t;
            for (int i = 0; i < count; i++)
                parts[i] = (code & 2) == 0
                    ? new(w * i / count, (h - thick) / 2, w * (i + 1) / count - t, (h + thick) / 2)
                    : new((w - thick) / 2, h * i / count, (w + thick) / 2, h * (i + 1) / count - t);
            return count;
        }

        if (IsArc(scalar))
        {
            float x = scalar is 0x256D or 0x2570 ? w : 0, y = scalar <= 0x256E ? h : 0;
            parts[0] = new(x, (h - t) / 2, x, (h + t) / 2);
            parts[1] = new((w - t) / 2, y, (w + t) / 2, y);
            return 2;
        }

        return Lines(Arms[code], w, h, t, parts);
    }

    private static int Braille(uint scalar, float w, float h, float size, Span<Part> parts)
    {
        ReadOnlySpan<byte> bits = [1, 8, 2, 16, 4, 32, 64, 128];
        int count = 0;
        for (int i = 0; i < bits.Length; i++)
        {
            if ((scalar & bits[i]) == 0)
                continue;
            float x = (2 * (i % 2) + 1) * w / 4 - size / 2, y = (2 * (i / 2) + 1) * h / 8 - size / 2;
            parts[count++] = new(x, y, x + size, y + size);
        }
        return count;
    }

    private static int Block(int block, float w, float h, Span<Part> parts)
    {
        // The upper, lower, left and right halves.
        Part up = new(0, 0, w, h / 2), down = new(0, h / 2, w, h), left = new(0, 0, w / 2, h), right = new(w / 2, 0, w, h);
        switch (block)
        {
            case 0: parts[0] = up; return 1;
            case <= 8: parts[0] = new(0, h * (8 - block) / 8, w, h); return 1;
            case <= 15: parts[0] = new(0, 0, w * (16 - block) / 8, h); return 1;
            case 16: parts[0] = right; return 1;
            case <= 19: parts[0] = new(0, 0, w, h); return 1;
            case 20: parts[0] = new(0, 0, w, h / 8); return 1;
            case 21: parts[0] = new(w * 7 / 8, 0, w, h); return 1;
            case 22: parts[0] = Both(left, down); return 1;
            case 23: parts[0] = Both(right, down); return 1;
            case 24: parts[0] = Both(left, up); return 1;
            case 25: (parts[0], parts[1]) = (left, down); return 2;
            case 26: (parts[0], parts[1]) = (Both(left, up), Both(right, down)); return 2;
            case 27: (parts[0], parts[1]) = (left, up); return 2;
            case 28: (parts[0], parts[1]) = (up, right); return 2;
            case 29: parts[0] = Both(right, up); return 1;
            case 30: (parts[0], parts[1]) = (Both(right, up), Both(left, down)); return 2;
            default: (parts[0], parts[1]) = (right, down); return 2;
        }

        static Part Both(Part side, Part half) => new(side.Left, half.Top, side.Right, half.Bottom);
    }

    private static int Lines(int arms, float w, float h, float t, Span<Part> parts)
    {
        int count = 0;
        for (int arm = 0; arm < 4; arm++)
        {
            int weight = (arms >> (arm * 2)) & 3;
            if (weight == 0)
                continue;
            bool horizontal = arm < 2;
            float thickness = weight == 2 ? 2 * t : t;
            float position = ((horizontal ? h : w) - thickness) / 2;
            int cross = horizontal ? arms >> 4 : arms & 15;
            float extent = horizontal ? w : h;
            bool positive = (arm & 1) != 0;
            float joint = (cross & 3) == 2 || (cross >> 2) == 2 ? 2 * t : t;
            float center = (extent - joint) / 2;
            for (int i = weight == 3 ? -1 : 0; i <= 1; i += 2)
            {
                float p = position + i * t;
                float end = positive ? center : center + joint;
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
                float start = positive ? end : 0, stop = positive ? extent : end;
                parts[count++] = horizontal ? new(start, p, stop, p + thickness) : new(p, start, p + thickness, stop);
            }
        }
        return count;
    }

    // Every contour runs clockwise, so that shapes in one path add up where they overlap.
    internal static void AddRect(PathBuilder path, float left, float top, float right, float bottom) =>
        path.MoveTo(left, top).LineTo(right, top).LineTo(right, bottom).LineTo(left, bottom).Close();

    // An arc from the side of the cell to its top or bottom.
    internal static void AddArc(PathBuilder path, CellGrid grid, uint scalar, float left, float top)
    {
        const float K = 0.5522847f; // The control distance, as a share of the radius, of a cubic close to a quarter circle.
        float w = grid.Width, h = grid.Height, t = Stroke(grid);
        bool right = scalar is 0x256D or 0x2570, down = scalar <= 0x256E;
        // Along the arc's own axes, from the middle of the cell towards the sides it leaves by.
        float r = MathF.Min(w, h) / 2, outer = r + t / 2, inner = MathF.Max(0, r - t / 2), half = t / 2;
        Span<Point> p =
        [
            new(w / 2, -half), new(r, -half),
            new(r - outer * K, -half), new(-half, r - outer * K), new(-half, r),
            new(-half, h / 2), new(half, h / 2), new(half, r),
            new(half, r - inner * K), new(r - inner * K, half), new(r, half),
            new(w / 2, half)
        ];
        foreach (ref var point in p)
            point = new(left + w / 2 + (right ? point.X : -point.X), top + h / 2 + (down ? point.Y : -point.Y));
        if (right != down)
            path.MoveTo(p[0].X, p[0].Y).LineTo(p[1].X, p[1].Y).CubicTo(p[2].X, p[2].Y, p[3].X, p[3].Y, p[4].X, p[4].Y)
                .LineTo(p[5].X, p[5].Y).LineTo(p[6].X, p[6].Y).LineTo(p[7].X, p[7].Y)
                .CubicTo(p[8].X, p[8].Y, p[9].X, p[9].Y, p[10].X, p[10].Y).LineTo(p[11].X, p[11].Y).Close();
        else
            path.MoveTo(p[11].X, p[11].Y).LineTo(p[10].X, p[10].Y).CubicTo(p[9].X, p[9].Y, p[8].X, p[8].Y, p[7].X, p[7].Y)
                .LineTo(p[6].X, p[6].Y).LineTo(p[5].X, p[5].Y).LineTo(p[4].X, p[4].Y)
                .CubicTo(p[3].X, p[3].Y, p[2].X, p[2].Y, p[1].X, p[1].Y).LineTo(p[0].X, p[0].Y).Close();
    }

    // Lines from corner to corner.
    internal static void AddDiagonals(PathBuilder path, CellGrid grid, uint scalar, float left, float top)
    {
        float w = grid.Width, h = grid.Height, length = MathF.Sqrt(w * w + h * h);
        float dx = w / length, dy = h / length, half = Stroke(grid) / 2;
        if (scalar != 0x2572)
            Add(left, top + h, dx, -dy);
        if (scalar != 0x2571)
            Add(left, top, dx, dy);

        void Add(float x, float y, float ux, float uy)
        {
            float nx = -uy * half, ny = ux * half;
            path.MoveTo(x - nx, y - ny).LineTo(x + ux * length - nx, y + uy * length - ny)
                .LineTo(x + ux * length + nx, y + uy * length + ny).LineTo(x + nx, y + ny).Close();
        }
    }

    internal static bool IsFlatOnTheRight(uint scalar) => (scalar & 2) != 0;

    // A filled Powerline shape, or the line of an outlined one.
    internal static void AddPowerline(PathBuilder path, CellGrid grid, uint scalar, float left, float top)
    {
        float w = grid.Width, h = grid.Height;
        bool flatOnTheRight = IsFlatOnTheRight(scalar);
        float start = flatOnTheRight ? left + w : left, end = flatOnTheRight ? left : left + w;
        float bottom = top + h;
        if (IsPowerlineOutline(scalar))
        {
            if (scalar < 0xE0B4)
                path.MoveTo(start, top).LineTo(end, top + h / 2).LineTo(start, bottom);
            else if (scalar < 0xE0B8)
                path.MoveTo(start, top).CubicTo(end, top, end, bottom, start, bottom);
            else if (scalar >= 0xE0BC)
                path.MoveTo(start, bottom).LineTo(end, top);
            else
                path.MoveTo(start, top).LineTo(end, bottom);
            return;
        }

        // Clockwise from the upper end of the straight side when that is on the left, else from its lower end.
        float first = flatOnTheRight ? bottom : top, last = flatOnTheRight ? top : bottom;
        path.MoveTo(start, first);
        if (scalar < 0xE0B4)
            path.LineTo(end, top + h / 2);
        else if (scalar < 0xE0B8)
            path.CubicTo(end, first, end, last, start, last);
        else
            path.LineTo(end, scalar >= 0xE0BC ? top : bottom);
        if (scalar is < 0xE0B4 or >= 0xE0B8)
            path.LineTo(start, last);
        path.Close();
    }
}

namespace HistoricRosterPlugin;

/// <summary>Resizes part of a 32-bit image (any channel order).</summary>
public static class PixelResize
{
    /// <summary>
    /// The part (x, y, w, h) of the source, in source pixels, as a dw x dh image. Smaller: every source pixel counts
    /// (no flicker in fine lines). Larger: bilinear.
    /// </summary>
    public static byte[] Resize(byte[] src, int sw, int sh, double x, double y, double w, double h, int dw, int dh)
    {
        if (src.Length < sw * sh * 4) throw new ArgumentException("The image is shorter than its size says.", nameof(src));
        var cols = Weights(sw, x, w, dw);
        var rows = Weights(sh, y, h, dh);
        // Columns first, only for the source rows that are used.
        var first = rows.Min(r => r.Start);
        var last = rows.Max(r => r.Start + r.W.Length);
        var mid = new float[(last - first) * dw * 4];
        Parallel.For(first, last, sy =>
        {
            for (var dx = 0; dx < dw; dx++)
            {
                var (start, weights) = cols[dx];
                float a = 0, b = 0, c = 0, d = 0;
                for (var k = 0; k < weights.Length; k++)
                {
                    var s = (sy * sw + start + k) * 4;
                    var f = weights[k];
                    a += src[s] * f; b += src[s + 1] * f; c += src[s + 2] * f; d += src[s + 3] * f;
                }
                var o = ((sy - first) * dw + dx) * 4;
                mid[o] = a; mid[o + 1] = b; mid[o + 2] = c; mid[o + 3] = d;
            }
        });
        var dst = new byte[dw * dh * 4];
        Parallel.For(0, dh, dy =>
        {
            var (start, weights) = rows[dy];
            for (var i = 0; i < dw * 4; i++)
            {
                float v = 0;
                for (var k = 0; k < weights.Length; k++) v += mid[(start - first + k) * dw * 4 + i] * weights[k];
                dst[dy * dw * 4 + i] = (byte)Math.Clamp(v + 0.5f, 0, 255);
            }
        });
        return dst;
    }

    private static (int Start, float[] W)[] Weights(int size, double from, double length, int count)
    {
        var step = length / count;
        var reach = Math.Max(1, step); // half the width of the triangle filter
        // Only pixels of the part itself: what is cut off must not shine through at the edge.
        var low = Math.Clamp((int)Math.Floor(from + 0.5), 0, size - 1);
        var high = Math.Clamp((int)Math.Ceiling(from + length - 0.5) - 1, low, size - 1);
        var all = new (int, float[])[count];
        for (var i = 0; i < count; i++)
        {
            var center = from + (i + 0.5) * step - 0.5;
            var start = Math.Clamp((int)Math.Ceiling(center - reach), low, high);
            var end = Math.Clamp((int)Math.Floor(center + reach), start, high);
            var w = new float[end - start + 1];
            float sum = 0;
            for (var k = 0; k < w.Length; k++) sum += w[k] = (float)Math.Max(0, 1 - Math.Abs(start + k - center) / reach);
            if (sum <= 0) { w[0] = 1; sum = 1; }
            for (var k = 0; k < w.Length; k++) w[k] /= sum;
            all[i] = (start, w);
        }
        return all;
    }
}

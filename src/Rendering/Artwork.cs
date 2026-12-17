namespace CodexCursor;

/// <summary>Premultiplied BGRA bitmap plus the bounding box of its non-transparent pixels.</summary>
internal sealed class Layer
{
    public readonly int W, H;
    public readonly byte[] P;
    public int MinX, MinY, MaxX, MaxY; // [Min, Max) bounds of alpha > 0

    public Layer(int w, int h) { W = w; H = h; P = new byte[w * h * 4]; }

    public void ComputeBounds()
    {
        MinX = W; MinY = H; MaxX = 0; MaxY = 0;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                if (P[(y * W + x) * 4 + 3] != 0)
                {
                    if (x < MinX) MinX = x;
                    if (x >= MaxX) MaxX = x + 1;
                    if (y < MinY) MinY = y;
                    if (y >= MaxY) MaxY = y + 1;
                }
        if (MaxX <= MinX) { MinX = MinY = 0; MaxX = MaxY = 0; }
    }
}

/// <summary>
/// Reproduces the Codex Computer Use cursor raster (recovered from
/// codex-computer-use-swift.exe): a 126-unit canvas, an 18-unit rounded
/// arrowhead drawn with a 0.8-alpha white stroke over a near-black translucent
/// fill, and an accent-coloured "fog" glow.
/// </summary>
internal static class Artwork
{
    public const double Canvas = 126;       // CursorArtworkGeometry canvas size
    public const double PathScale = 18;     // unit path -> canvas units
    public const double PathOffset = 58.5;  // unit path origin in canvas units
    public const double HotspotUnit = 0.1;  // pointer position in unit path space (0.1, 0.1)
    public const double FogCenterX = 64.5, FogCenterY = 65.5, FogRadius = 7, FogSigma = 5, FogPeak = 0.42;
    // The binary stores radius 21 / sigma 12 / peak 0.5, but Codex applies an unrecovered
    // composition opacity/scale on top; at face value the halo is far larger than on screen,
    // so it is tightened here to hug the arrow (about 2.5x the arrow's size overall).
    public const double StrokeAlpha = 0.8, FillGrey = 0.03, StrokeHalfWidth = 1.0;
    public const double MotionBlurRadius = 7;

    public static double HotspotCanvas => HotspotUnit * PathScale + PathOffset; // 60.3

    // move, curve(end, c1, c2), line ... exactly as stored in the Codex binary.
    private static readonly double[][] Path =
    {
        new[] { 0, 0.00599, 0.15864 },
        new[] { 2, 0.15158, 0.00627, -0.02364, 0.06456, 0.06169, -0.02474 },
        new[] { 1, 0.87634, 0.25652 },
        new[] { 2, 0.88794, 0.48095, 0.97594, 0.29096, 0.9834, 0.43547 },
        new[] { 1, 0.59343, 0.62108 },
        new[] { 1, 0.45955, 0.92925 },
        new[] { 2, 0.2451, 0.91717, 0.41611, 1.02925, 0.27801, 1.02146 },
        new[] { 1, 0.00599, 0.15864 },
    };

    /// <summary>Flattened polygon in canvas pixels for the given pixels-per-canvas-unit scale.</summary>
    public static (double[] xs, double[] ys) Flatten(double s)
    {
        var xs = new List<double>(); var ys = new List<double>();
        double k = PathScale * s, o = PathOffset * s;
        double cx = 0, cy = 0;
        foreach (var e in Path)
        {
            switch ((int)e[0])
            {
                case 0:
                case 1:
                    cx = e[1]; cy = e[2];
                    xs.Add(cx * k + o); ys.Add(cy * k + o);
                    break;
                case 2:
                    double ex = e[1], ey = e[2], c1x = e[3], c1y = e[4], c2x = e[5], c2y = e[6];
                    for (int i = 1; i <= 32; i++)
                    {
                        double t = i * 0.03125, u = 1 - t;
                        double b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
                        double px = b0 * cx + b1 * c1x + b2 * c2x + b3 * ex;
                        double py = b0 * cy + b1 * c1y + b2 * c2y + b3 * ey;
                        xs.Add(px * k + o); ys.Add(py * k + o);
                    }
                    cx = ex; cy = ey;
                    break;
            }
        }
        return (xs.ToArray(), ys.ToArray());
    }

    /// <summary>The arrow: white stroke (alpha 0.8) + near-black translucent fill, 4x4 supersampled.</summary>
    public static Layer RenderArrow(int size, double s, double fillOpacity)
    {
        var (xs, ys) = Flatten(s);
        return RenderShape(size, s, xs, ys, fillOpacity);
    }

    // Non-arrow shapes Codex itself never shows (it only has the arrow). They are drawn in the same
    // language: white 0.8 edge, translucent near-black body, accent fog, centred on the hotspot.
    // Coordinates are canvas units relative to the hotspot.
    private static readonly double[] IBeamPts =
        { -4, -9.5, 4, -9.5, 4, -6.7, 1.9, -6.7, 1.9, 6.7, 4, 6.7, 4, 9.5, -4, 9.5, -4, 6.7, -1.9, 6.7, -1.9, -6.7, -4, -6.7 };
    private static readonly double[] DoubleArrowPts =   // along +x, rotated for the four resize directions
        { -10.5, 0, -4.6, -5.4, -4.6, -1.9, 4.6, -1.9, 4.6, -5.4, 10.5, 0, 4.6, 5.4, 4.6, 1.9, -4.6, 1.9, -4.6, 5.4 };
    private static readonly double[] MovePts =
    {
        0, -11, 4.8, -6, 1.9, -6, 1.9, -1.9, 6, -1.9, 6, -4.8, 11, 0, 6, 4.8, 6, 1.9, 1.9, 1.9, 1.9, 6, 4.8, 6,
        0, 11, -4.8, 6, -1.9, 6, -1.9, 1.9, -6, 1.9, -6, 4.8, -11, 0, -6, -4.8, -6, -1.9, -1.9, -1.9, -1.9, -6, -4.8, -6,
    };
    private static readonly double[] CrossPts =
        { -1.9, -10, 1.9, -10, 1.9, -1.9, 10, -1.9, 10, 1.9, 1.9, 1.9, 1.9, 10, -1.9, 10, -1.9, 1.9, -10, 1.9, -10, -1.9, -1.9, -1.9 };

    // Pointing hand: index finger up (hotspot at its tip), three folded fingers, thumb on the left.
    private static readonly double[] HandPts =
    {
        0, 0, 1.3, 0.4, 1.8, 1.5,                       // fingertip
        1.8, 7.2, 2.4, 6.4, 3.4, 6.1, 4.3, 6.5, 4.6, 7.2, // middle finger
        5.0, 6.8, 6.0, 6.6, 6.8, 7.1, 7.0, 7.8,           // ring finger
        7.4, 7.6, 8.3, 7.7, 8.9, 8.4, 9.0, 9.3,           // little finger
        9.0, 12.5, 8.3, 14.8, 7.2, 16.2, 7.2, 18.0,       // outer palm, wrist
        -1.6, 18.0, -1.6, 16.4, -3.2, 14.6,               // wrist, heel of the hand
        -5.6, 11.8, -5.9, 10.8, -5.3, 10.0, -4.3, 10.0, -1.8, 12.0, // thumb
        -1.8, 1.5, -1.3, 0.4,                             // back up the index finger
    };
    /// <summary>Where the hand's body (not its hotspot) is, for centring the glow.</summary>
    public const double HandBodyX = 1.6, HandBodyY = 9.5;

    /// <summary>Codex-style glyph for a non-arrow cursor kind, centred on the hotspot.</summary>
    public static Layer RenderGlyph(CursorKind kind, int size, double s, double fillOpacity)
    {
        (double[] pts, double rot) = kind switch
        {
            CursorKind.IBeam => (IBeamPts, 0.0),
            CursorKind.SizeWE => (DoubleArrowPts, 0.0),
            CursorKind.SizeNS => (DoubleArrowPts, 90.0),
            CursorKind.SizeNWSE => (DoubleArrowPts, 45.0),
            CursorKind.SizeNESW => (DoubleArrowPts, -45.0),
            CursorKind.SizeAll => (MovePts, 0.0),
            CursorKind.Hand => (HandPts, 0.0),
            _ => (CrossPts, 0.0),
        };
        double r = rot * Math.PI / 180, c = Math.Cos(r), sn = Math.Sin(r), h = HotspotCanvas;
        int n = pts.Length / 2;
        var xs = new double[n]; var ys = new double[n];
        for (int i = 0; i < n; i++)
        {
            double x = pts[2 * i], y = pts[2 * i + 1];
            xs[i] = (x * c - y * sn + h) * s;
            ys[i] = (x * sn + y * c + h) * s;
        }
        return RenderShape(size, s, xs, ys, fillOpacity);
    }

    /// <summary>Any closed polygon (canvas pixels): white stroke band + near-black translucent fill, 4x4 supersampled.</summary>
    public static Layer RenderShape(int size, double s, double[] xs, double[] ys, double fillOpacity)
    {
        var layer = new Layer(size, size);
        int n = xs.Length;
        double half = StrokeHalfWidth * s;
        double minx = xs.Min() - half - 1, maxx = xs.Max() + half + 1, miny = ys.Min() - half - 1, maxy = ys.Max() + half + 1;
        int x0 = Math.Max(0, (int)minx), x1 = Math.Min(size, (int)Math.Ceiling(maxx));
        int y0 = Math.Max(0, (int)miny), y1 = Math.Min(size, (int)Math.Ceiling(maxy));

        for (int py = y0; py < y1; py++)
        {
            for (int px = x0; px < x1; px++)
            {
                double accA = 0, accC = 0;
                for (int sy = 0; sy < 4; sy++)
                {
                    double y = py + (sy + 0.5) * 0.25;
                    for (int sx = 0; sx < 4; sx++)
                    {
                        double x = px + (sx + 0.5) * 0.25;
                        bool inside = false;
                        double best = double.MaxValue;
                        for (int i = 0, j = n - 1; i < n; j = i++)
                        {
                            double xi = xs[i], yi = ys[i], xj = xs[j], yj = ys[j];
                            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
                            double dx = xi - xj, dy = yi - yj, len2 = dx * dx + dy * dy;
                            double t = len2 > 0 ? Math.Clamp(((x - xj) * dx + (y - yj) * dy) / len2, 0, 1) : 0;
                            double qx = xj + t * dx - x, qy = yj + t * dy - y;
                            double d2 = qx * qx + qy * qy;
                            if (d2 < best) best = d2;
                        }
                        double stroke = Math.Sqrt(best) <= half ? StrokeAlpha : 0;
                        double fill = inside ? fillOpacity : 0;
                        accA += stroke + (1 - stroke) * fill;
                        accC += stroke + (1 - stroke) * fill * FillGrey;
                    }
                }
                int idx = (py * size + px) * 4;
                byte c = (byte)Math.Clamp(Math.Round(accC * 0.0625 * 255), 0, 255);
                layer.P[idx] = c; layer.P[idx + 1] = c; layer.P[idx + 2] = c;
                layer.P[idx + 3] = (byte)Math.Clamp(Math.Round(accA * 0.0625 * 255), 0, 255);
            }
        }
        layer.ComputeBounds();
        return layer;
    }

    /// <summary>The accent "fog": flat to FogRadius then Gaussian (FogSigma) falloff, peak FogPeak.</summary>
    public static Layer RenderFog(int size, double s, byte r, byte g, byte b)
    {
        var layer = new Layer(size, size);
        double cx = FogCenterX * s, cy = FogCenterY * s, rad = FogRadius * s, sig = FogSigma * s;
        double inv = 1.0 / (sig * sig);
        for (int y = 0; y < size; y++)
        {
            double dy = y + 0.5 - cy;
            for (int x = 0; x < size; x++)
            {
                double dx = x + 0.5 - cx;
                double d = Math.Max(0, Math.Sqrt(dx * dx + dy * dy) - rad);
                double a = FogPeak * Math.Exp(-0.5 * d * d * inv);
                if (a < 1.0 / 255) a = 0; // trim the invisible tail so the layer's bounds stay tight
                int idx = (y * size + x) * 4;
                layer.P[idx] = (byte)Math.Round(b * a);
                layer.P[idx + 1] = (byte)Math.Round(g * a);
                layer.P[idx + 2] = (byte)Math.Round(r * a);
                layer.P[idx + 3] = (byte)Math.Round(255 * a);
            }
        }
        layer.ComputeBounds();
        return layer;
    }

    /// <summary>Separable box blur, two passes (close to Gaussian), on premultiplied data.</summary>
    public static Layer Blur(Layer src, int radius)
    {
        radius = Math.Max(1, radius);
        var a = new Layer(src.W, src.H);
        Buffer.BlockCopy(src.P, 0, a.P, 0, src.P.Length);
        var tmp = new byte[src.P.Length];
        for (int pass = 0; pass < 2; pass++)
        {
            BoxPass(a.P, tmp, src.W, src.H, radius, true);
            BoxPass(tmp, a.P, src.W, src.H, radius, false);
        }
        a.ComputeBounds();
        return a;
    }

    private static void BoxPass(byte[] s, byte[] d, int w, int h, int r, bool horizontal)
    {
        int lines = horizontal ? h : w, len = horizontal ? w : h;
        int div = 2 * r + 1;
        var sum = new int[4];
        for (int l = 0; l < lines; l++)
        {
            Array.Clear(sum);
            int Idx(int i) => horizontal ? (l * w + i) * 4 : (i * w + l) * 4;
            for (int i = -r; i <= r; i++)
                if (i >= 0 && i < len) { int k = Idx(i); for (int c = 0; c < 4; c++) sum[c] += s[k + c]; }
            for (int i = 0; i < len; i++)
            {
                int k = Idx(i);
                for (int c = 0; c < 4; c++) d[k + c] = (byte)(sum[c] / div);
                int add = i + r + 1, rem = i - r;
                if (add < len) { int ka = Idx(add); for (int c = 0; c < 4; c++) sum[c] += s[ka + c]; }
                if (rem >= 0) { int kr = Idx(rem); for (int c = 0; c < 4; c++) sum[c] -= s[kr + c]; }
            }
        }
    }
}

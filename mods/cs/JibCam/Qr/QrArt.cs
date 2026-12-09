namespace JibCam.Qr;

/// <summary>
/// Draws a QR code as a styled card: a white rounded card, round dots, rounded corner "eyes",
/// a teal-to-indigo gradient, and a camera badge in the middle (level H error correction absorbs
/// the covered modules). Smooth edges from signed distances. RGBA, rows top-down. No game calls.
/// </summary>
internal static class QrArt
{
    const int Quiet = 4; // modules of white around the code: scanners want it

    // The gradient, top left to bottom right: dark enough against white for any scanner.
    static readonly (float R, float G, float B) From = (0.03f, 0.42f, 0.37f), To = (0.17f, 0.16f, 0.52f);

    static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;

    /// <summary>Signed distance (pixels) from a rounded box: centre, half size, corner radius.</summary>
    static float Box(float px, float py, float cx, float cy, float hw, float hh, float r)
    {
        float qx = MathF.Abs(px - cx) - hw + r, qy = MathF.Abs(py - cy) - hh + r;
        float ox = MathF.Max(qx, 0), oy = MathF.Max(qy, 0);
        return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0) - r;
    }

    static float Circle(float px, float py, float cx, float cy, float r) => MathF.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) - r;

    static float Cover(float sdf) => Clamp01(0.5f - sdf);

    /// <summary>The modules (in module units) the middle badge hides, or none when the code is too small or big for one.</summary>
    public static (int From, int To) LogoArea(int n)
    {
        // Versions 2 to 6 (25 to 41 modules): their alignment patterns sit away from the middle.
        if (n < 25 || n > 41) return (0, -1);
        var l = (int)MathF.Round(n * 0.2f);
        if (l % 2 == 0) l++;
        var from = (n - l) / 2;
        return (from, from + l - 1);
    }

    /// <summary>
    /// The rounded style (round dots, rounded eyes), no badge, in one ink colour on transparent, with
    /// <paramref name="margin"/> modules of empty border: for a code on a light panel the game draws.
    /// </summary>
    public static byte[] Draw(bool[,] qr, int size, float margin, (byte R, byte G, byte B) ink)
    {
        var n = qr.GetLength(0);
        var m = size / (n + margin * 2); // pixels per module
        var rgba = new byte[size * size * 4];
        for (var py = 0; py < size; py++)
            for (var px = 0; px < size; px++)
            {
                float x = px + 0.5f, y = py + 0.5f;
                float u = x / m - margin, v = y / m - margin;
                int col = (int)MathF.Floor(u), row = (int)MathF.Floor(v);
                var cover = 0f;
                var eye = false;
                foreach (var (ex, ey) in new[] { (0, 0), (n - 7, 0), (0, n - 7) })
                {
                    if (u < ex - 0.5f || u > ex + 7.5f || v < ey - 0.5f || v > ey + 7.5f) continue;
                    eye = true;
                    float cx = (margin + ex + 3.5f) * m, cy = (margin + ey + 3.5f) * m;
                    var ring = MathF.Max(Box(x, y, cx, cy, 3.5f * m, 3.5f * m, 2.0f * m), -Box(x, y, cx, cy, 2.5f * m, 2.5f * m, 1.3f * m));
                    var dot = Box(x, y, cx, cy, 1.5f * m, 1.5f * m, 0.75f * m);
                    cover = MathF.Max(Cover(ring), Cover(dot));
                }
                if (!eye && col >= 0 && row >= 0 && col < n && row < n && qr[row, col])
                    cover = Cover(Circle(x, y, (margin + col + 0.5f) * m, (margin + row + 0.5f) * m, 0.47f * m));
                if (cover <= 0) continue;
                var i = (py * size + px) * 4;
                rgba[i] = ink.R; rgba[i + 1] = ink.G; rgba[i + 2] = ink.B;
                rgba[i + 3] = (byte)(Clamp01(cover) * 255 + 0.5f);
            }
        return rgba;
    }

    /// <summary>
    /// The joined style: neighbouring modules run together into smooth shapes (outer corners
    /// rounded, inner corners filled with a small curve), rounded-square eyes. One ink colour on
    /// transparent, <paramref name="margin"/> modules of empty border. Smooth edges from 4x4 samples.
    /// </summary>
    public static byte[] DrawJoined(bool[,] qr, int size, float margin, (byte R, byte G, byte B) ink)
    {
        const float Round = 0.5f, Fillet = 0.35f; // radii, in modules
        const int S = 4; // samples a side
        var n = qr.GetLength(0);
        var m = size / (n + margin * 2);
        bool IsEye(int c, int r) => (c < 7 && r < 7) || (c >= n - 7 && r < 7) || (c < 7 && r >= n - 7);
        bool Dark(int c, int r) => c >= 0 && r >= 0 && c < n && r < n && qr[r, c] && !IsEye(c, r);

        bool Inside(float u, float v)
        {
            int col = (int)MathF.Floor(u), row = (int)MathF.Floor(v);
            if (col < 0 || row < 0 || col >= n || row >= n) return false;
            if (IsEye(col, row))
            {
                foreach (var (ex, ey) in new[] { (0, 0), (n - 7, 0), (0, n - 7) })
                {
                    if (col < ex || col >= ex + 7 || row < ey || row >= ey + 7) continue;
                    float cx = ex + 3.5f, cy = ey + 3.5f;
                    if (Box(u, v, cx, cy, 3.5f, 3.5f, 1.6f) <= 0 && Box(u, v, cx, cy, 2.5f, 2.5f, 1.0f) > 0) return true; // the ring
                    return Box(u, v, cx, cy, 1.5f, 1.5f, 0.9f) <= 0; // the middle
                }
                return false;
            }
            float fx = u - col, fy = v - row;
            int sx = fx < 0.5f ? -1 : 1, sy = fy < 0.5f ? -1 : 1;
            // The corner of the module this sample is nearest, and the modules beside it there.
            float px = sx < 0 ? 0 : 1, py = sy < 0 ? 0 : 1;
            bool h = Dark(col + sx, row), vv = Dark(col, row + sy);
            if (qr[row, col])
            {
                if (h || vv) return true;
                // A free corner: rounded.
                float cx = px - sx * Round, cy = py - sy * Round;
                if ((fx - cx) * sx <= 0 || (fy - cy) * sy <= 0) return true;
                return (fx - cx) * (fx - cx) + (fy - cy) * (fy - cy) <= Round * Round;
            }
            if (!(h && vv)) return false;
            // A light module's corner between two dark ones: filled in with a small curve.
            float qx = px - sx * Fillet, qy = py - sy * Fillet;
            if ((fx - qx) * sx <= 0 || (fy - qy) * sy <= 0) return false;
            return (fx - qx) * (fx - qx) + (fy - qy) * (fy - qy) > Fillet * Fillet;
        }

        var rgba = new byte[size * size * 4];
        for (var py = 0; py < size; py++)
            for (var px = 0; px < size; px++)
            {
                var hits = 0;
                for (var j = 0; j < S; j++)
                    for (var i = 0; i < S; i++)
                        if (Inside((px + (i + 0.5f) / S) / m - margin, (py + (j + 0.5f) / S) / m - margin)) hits++;
                if (hits == 0) continue;
                var k = (py * size + px) * 4;
                rgba[k] = ink.R; rgba[k + 1] = ink.G; rgba[k + 2] = ink.B;
                rgba[k + 3] = (byte)(hits * 255 / (S * S));
            }
        return rgba;
    }

    public static byte[] Draw(bool[,] qr, int size)
    {
        var n = qr.GetLength(0);
        var units = n + Quiet * 2;
        var m = (float)size / units; // pixels per module
        var (logoFrom, logoTo) = LogoArea(n);
        var hasLogo = logoTo >= logoFrom;
        // Logo box in pixels (a little smaller than the cleared modules: a white margin around it).
        var lc = (Quiet + (logoFrom + logoTo + 1) / 2f) * m;
        var lh = (logoTo - logoFrom + 1) / 2f * m;

        var rgba = new byte[size * size * 4];
        for (var py = 0; py < size; py++)
            for (var px = 0; px < size; px++)
            {
                float x = px + 0.5f, y = py + 0.5f;
                var card = Cover(Box(x, y, size / 2f, size / 2f, size / 2f - 0.5f, size / 2f - 0.5f, m * 2.2f));
                if (card <= 0) continue;

                var ink = 0f;
                float u = x / m - Quiet, v = y / m - Quiet; // module coordinates
                int col = (int)MathF.Floor(u), row = (int)MathF.Floor(v);

                // The three eyes: rounded ring + rounded centre.
                var eye = false;
                foreach (var (ex, ey) in new[] { (0, 0), (n - 7, 0), (0, n - 7) })
                {
                    if (u < ex - 0.5f || u > ex + 7.5f || v < ey - 0.5f || v > ey + 7.5f) continue;
                    eye = true;
                    float cx = (Quiet + ex + 3.5f) * m, cy = (Quiet + ey + 3.5f) * m;
                    var ring = MathF.Max(Box(x, y, cx, cy, 3.5f * m, 3.5f * m, 2.0f * m), -Box(x, y, cx, cy, 2.5f * m, 2.5f * m, 1.3f * m));
                    var dot = Box(x, y, cx, cy, 1.5f * m, 1.5f * m, 0.75f * m);
                    ink = MathF.Max(Cover(ring), Cover(dot));
                }

                if (!eye && col >= 0 && row >= 0 && col < n && row < n)
                {
                    var hidden = hasLogo && col >= logoFrom && col <= logoTo && row >= logoFrom && row <= logoTo;
                    if (!hidden && qr[row, col])
                        ink = Cover(Circle(x, y, (Quiet + col + 0.5f) * m, (Quiet + row + 0.5f) * m, 0.47f * m));
                }

                // The badge: a gradient rounded square with a white camera on it.
                var white = 0f;
                if (hasLogo && MathF.Abs(x - lc) < lh + 2 && MathF.Abs(y - lc) < lh + 2)
                {
                    var s = lh * 0.86f;
                    ink = MathF.Max(ink, Cover(Box(x, y, lc, lc, s, s, s * 0.32f)));
                    var body = Box(x, y, lc, lc + s * 0.08f, s * 0.62f, s * 0.42f, s * 0.12f);
                    var bump = Box(x, y, lc - s * 0.22f, lc - s * 0.38f, s * 0.2f, s * 0.12f, s * 0.06f);
                    var lensRing = Circle(x, y, lc, lc + s * 0.1f, s * 0.27f);
                    var lens = Circle(x, y, lc, lc + s * 0.1f, s * 0.17f);
                    var flash = Circle(x, y, lc + s * 0.42f, lc - s * 0.14f, s * 0.06f);
                    // White camera body, its lens cut out to show the gradient, then a white lens centre.
                    var camera = MathF.Min(body, bump);
                    white = Cover(camera) * (1 - Cover(lensRing)) + Cover(lens);
                    white = Clamp01(white * (1 - Cover(flash)));
                }

                var t = Clamp01((x + y) / (2f * size));
                float ir = From.R + (To.R - From.R) * t, ig = From.G + (To.G - From.G) * t, ib = From.B + (To.B - From.B) * t;
                // White card, ink over it, white camera over the ink.
                float r = 1 + (ir - 1) * ink, g = 1 + (ig - 1) * ink, b = 1 + (ib - 1) * ink;
                r += (1 - r) * white; g += (1 - g) * white; b += (1 - b) * white;
                var i = (py * size + px) * 4;
                rgba[i] = (byte)(Clamp01(r) * 255 + 0.5f);
                rgba[i + 1] = (byte)(Clamp01(g) * 255 + 0.5f);
                rgba[i + 2] = (byte)(Clamp01(b) * 255 + 0.5f);
                rgba[i + 3] = (byte)(card * 255 + 0.5f);
            }
        return rgba;
    }
}

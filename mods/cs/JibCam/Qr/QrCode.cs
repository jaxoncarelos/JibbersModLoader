using System.Text;

namespace JibCam.Qr;

/// <summary>
/// A small QR code encoder: byte mode at error correction level H (30%, so a logo can cover the
/// middle), or <see cref="EncodeCompact"/>: alphanumeric mode at level M (15%), for the smallest
/// code; versions 1 to 9. Follows ISO/IEC 18004 the way Project Nayuki's reference encoder lays it
/// out. No game calls.
/// </summary>
internal static class QrCode
{
    // Versions 1..9: error-correction codewords per block and blocks, for levels H and M; all codewords.
    static readonly int[] EccPerBlockH = { 17, 28, 22, 16, 22, 28, 26, 26, 24 };
    static readonly int[] BlocksH = { 1, 1, 2, 4, 4, 4, 5, 6, 8 };
    static readonly int[] EccPerBlockM = { 10, 16, 26, 18, 24, 16, 18, 22, 22 };
    static readonly int[] BlocksM = { 1, 1, 1, 2, 2, 4, 4, 4, 5 };
    static readonly int[] RawCodewords = { 26, 44, 70, 100, 134, 172, 196, 242, 292 };
    static readonly int[][] Alignment =
    {
        Array.Empty<int>(), new[] { 6, 18 }, new[] { 6, 22 }, new[] { 6, 26 }, new[] { 6, 30 },
        new[] { 6, 34 }, new[] { 6, 22, 38 }, new[] { 6, 24, 42 }, new[] { 6, 26, 46 },
    };
    const int LevelHBits = 2, LevelMBits = 0;
    const string Alphanumeric = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

    sealed record Level(int[] EccPerBlock, int[] Blocks, int FormatBits);
    static readonly Level H = new(EccPerBlockH, BlocksH, LevelHBits), M = new(EccPerBlockM, BlocksM, LevelMBits);

    public static int DataCodewords(int version) => DataCodewords(H, version);
    static int DataCodewords(Level l, int version) => RawCodewords[version - 1] - l.Blocks[version - 1] * l.EccPerBlock[version - 1];

    /// <summary>The modules, [row, column], true = dark. Throws if the text is too long.</summary>
    public static bool[,] Encode(string text) => Encode(Encoding.UTF8.GetBytes(text), out _);

    public static bool[,] Encode(byte[] data, out int version)
    {
        var bits = new List<bool>();
        void Put(int value, int count) { for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0); }
        // Bits: byte mode, the length, the bytes.
        Put(0b0100, 4);
        Put(data.Length, 8);
        foreach (var b in data) Put(b, 8);
        return Build(H, bits, out version);
    }

    /// <summary>
    /// The smallest code for <paramref name="text"/>: alphanumeric mode (5.5 bits a character) when
    /// every character is one of its 45 (digits, capitals, space and $%*+-./:), else bytes; level M.
    /// </summary>
    public static bool[,] EncodeCompact(string text, out int version)
    {
        if (!text.All(c => Alphanumeric.Contains(c)))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var b8 = new List<bool>();
            void P8(int value, int count) { for (var i = count - 1; i >= 0; i--) b8.Add(((value >> i) & 1) != 0); }
            P8(0b0100, 4);
            P8(bytes.Length, 8);
            foreach (var b in bytes) P8(b, 8);
            return Build(M, b8, out version);
        }
        var bits = new List<bool>();
        void Put(int value, int count) { for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0); }
        Put(0b0010, 4);
        Put(text.Length, 9); // versions 1..9
        for (var i = 0; i < text.Length; i += 2)
        {
            var a = Alphanumeric.IndexOf(text[i]);
            if (i + 1 < text.Length) Put(a * 45 + Alphanumeric.IndexOf(text[i + 1]), 11);
            else Put(a, 6);
        }
        return Build(M, bits, out version);
    }

    static bool[,] Build(Level level, List<bool> bits, out int version)
    {
        version = 0;
        for (var v = 1; v <= 9; v++)
            if (bits.Count <= DataCodewords(level, v) * 8) { version = v; break; }
        if (version == 0) throw new ArgumentException($"too long for a QR code here ({bits.Count / 8} bytes, at most {DataCodewords(level, 9)})");

        // Then a terminator and padding.
        void Put(int value, int count) { for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0); }
        var capacity = DataCodewords(level, version) * 8;
        Put(0, Math.Min(4, capacity - bits.Count));
        Put(0, (8 - bits.Count % 8) % 8);
        for (var pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Put(pad, 8);
        var codewords = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++) if (bits[i]) codewords[i >> 3] |= (byte)(0x80 >> (i & 7));

        var all = Interleave(level, version, codewords);
        var size = version * 4 + 17;
        var modules = new bool[size, size];
        var function = new bool[size, size];
        DrawFunctionPatterns(level, version, modules, function);
        DrawCodewords(all, modules, function);

        // The mask with the lowest penalty.
        bool[,]? best = null;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            var m = (bool[,])modules.Clone();
            ApplyMask(mask, m, function);
            DrawFormatBits(level, mask, m, function);
            var p = Penalty(m);
            if (p < bestPenalty) { bestPenalty = p; best = m; }
        }
        return best!;
    }

    // ---- error correction ----

    static byte Mul(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    static byte[] Divisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = Mul(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = Mul(root, 2);
        }
        return result;
    }

    static byte[] Remainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < result.Length; i++) result[i] ^= Mul(divisor[i], factor);
        }
        return result;
    }

    static byte[] Interleave(Level level, int version, byte[] data)
    {
        int blocks = level.Blocks[version - 1], ecc = level.EccPerBlock[version - 1], raw = RawCodewords[version - 1];
        var shortBlocks = blocks - raw % blocks;
        var shortLen = raw / blocks;
        var divisor = Divisor(ecc);
        var all = new List<byte[]>();
        for (int i = 0, k = 0; i < blocks; i++)
        {
            var len = shortLen - ecc + (i < shortBlocks ? 0 : 1);
            var dat = data.AsSpan(k, len).ToArray();
            k += len;
            var block = new byte[shortLen + 1];
            dat.CopyTo(block, 0);
            // Short blocks keep a gap where the long ones have their extra data codeword.
            Remainder(dat, divisor).CopyTo(block, i < shortBlocks ? len + 1 : len);
            all.Add(block);
        }
        var result = new List<byte>(raw);
        for (var i = 0; i < shortLen + 1; i++)
            for (var j = 0; j < blocks; j++)
                if (i != shortLen - ecc || j >= shortBlocks) result.Add(all[j][i]);
        return result.ToArray();
    }

    // ---- the matrix ----

    static void Set(bool[,] m, bool[,] f, int x, int y, bool dark)
    {
        m[y, x] = dark;
        f[y, x] = true;
    }

    static void DrawFunctionPatterns(Level level, int version, bool[,] m, bool[,] f)
    {
        var size = m.GetLength(0);
        for (var i = 0; i < size; i++)
        {
            Set(m, f, 6, i, i % 2 == 0);
            Set(m, f, i, 6, i % 2 == 0);
        }
        foreach (var (cx, cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            for (var dy = -4; dy <= 4; dy++)
                for (var dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x >= size || y >= size) continue;
                    var d = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    Set(m, f, x, y, d != 2 && d != 4);
                }
        var pos = Alignment[version - 1];
        for (var i = 0; i < pos.Length; i++)
            for (var j = 0; j < pos.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == pos.Length - 1) || (i == pos.Length - 1 && j == 0)) continue;
                for (var dy = -2; dy <= 2; dy++)
                    for (var dx = -2; dx <= 2; dx++)
                        Set(m, f, pos[i] + dx, pos[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        DrawFormatBits(level, 0, m, f); // reserves the format areas
        if (version >= 7)
        {
            var rem = version;
            for (var i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            var bits = (version << 12) | rem;
            for (var i = 0; i < 18; i++)
            {
                var bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + i % 3, b = i / 3;
                Set(m, f, a, b, bit);
                Set(m, f, b, a, bit);
            }
        }
    }

    static void DrawFormatBits(Level level, int mask, bool[,] m, bool[,] f)
    {
        var size = m.GetLength(0);
        var data = (level.FormatBits << 3) | mask;
        var rem = data;
        for (var i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        var bits = ((data << 10) | rem) ^ 0x5412;
        bool Bit(int i) => ((bits >> i) & 1) != 0;
        for (var i = 0; i <= 5; i++) Set(m, f, 8, i, Bit(i));
        Set(m, f, 8, 7, Bit(6));
        Set(m, f, 8, 8, Bit(7));
        Set(m, f, 7, 8, Bit(8));
        for (var i = 9; i < 15; i++) Set(m, f, 14 - i, 8, Bit(i));
        for (var i = 0; i < 8; i++) Set(m, f, size - 1 - i, 8, Bit(i));
        for (var i = 8; i < 15; i++) Set(m, f, 8, size - 15 + i, Bit(i));
        Set(m, f, 8, size - 8, true); // the dark module
    }

    static void DrawCodewords(byte[] data, bool[,] m, bool[,] f)
    {
        var size = m.GetLength(0);
        var i = 0;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vert = 0; vert < size; vert++)
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (f[y, x] || i >= data.Length * 8) continue;
                    m[y, x] = ((data[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                    i++;
                }
        }
    }

    static void ApplyMask(int mask, bool[,] m, bool[,] f)
    {
        var size = m.GetLength(0);
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                if (f[y, x]) continue;
                var flip = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (flip) m[y, x] = !m[y, x];
            }
    }

    /// <summary>The standard's mask penalty: long runs, 2x2 blocks, finder look-alikes, and dark/light balance.</summary>
    static int Penalty(bool[,] m)
    {
        var size = m.GetLength(0);
        var p = 0;
        for (var pass = 0; pass < 2; pass++)
            for (var a = 0; a < size; a++)
            {
                var run = 1;
                for (var b = 1; b <= size; b++)
                {
                    var same = b < size && (pass == 0 ? m[a, b] == m[a, b - 1] : m[b, a] == m[b - 1, a]);
                    if (same) { run++; continue; }
                    if (run >= 5) p += 3 + run - 5;
                    run = 1;
                }
                for (var b = 0; b + 7 <= size; b++)
                {
                    bool At(int k) => pass == 0 ? m[a, b + k] : m[b + k, a];
                    if (!(At(0) && !At(1) && At(2) && At(3) && At(4) && !At(5) && At(6))) continue;
                    bool Light(int from) { for (var k = from; k < from + 4; k++) { if (k < 0 || k >= size) continue; if (pass == 0 ? m[a, k] : m[k, a]) return false; } return true; }
                    if (Light(b - 4) || Light(b + 7)) p += 40;
                }
            }
        var dark = 0;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                if (m[y, x]) dark++;
                if (x + 1 < size && y + 1 < size && m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1]) p += 3;
            }
        p += Math.Abs(dark * 20 - size * size * 10) / (size * size) * 10;
        return p;
    }
}

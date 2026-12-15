using System.Text;

namespace Whales2.Other.PhoneRemote
{
    /// <summary>
    /// QR codes (ISO/IEC 18004) for the phone remote's pairing link: byte mode, error correction level M, versions 1-10
    /// (up to 213 bytes of UTF-8). Pure code with no drawing; <see cref="Encode"/> returns the modules.
    /// </summary>
    internal static class QrCode
    {
        // Level M, versions 1-10: error correction codewords per block and number of blocks
        private static readonly int[] EccPerBlock = { 0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
        private static readonly int[] Blocks = { 0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };
        private const int MaxVersion = 10;
        private const int FormatBitsM = 0;   // L = 1, M = 0, Q = 3, H = 2

        /// <summary>The modules of the smallest code that holds <paramref name="text"/> ([row, column], true = dark),
        /// without the quiet zone. Throws when the text is too long for version 10.</summary>
        public static bool[,] Encode(string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            int version = 1;
            while (version <= MaxVersion && 4 + CountBits(version) + 8 * payload.Length > DataCodewords(version) * 8) version++;
            if (version > MaxVersion)
                throw new ArgumentException($"Too long for a version {MaxVersion} QR code ({payload.Length} bytes)", nameof(text));

            byte[] codewords = AddErrorCorrection(DataBytes(payload, version), version);
            var qr = new Matrix(version);
            qr.DrawFunctionPatterns();
            qr.DrawCodewords(codewords);

            // The mask with the lowest penalty (any mask decodes; this one is easiest to scan)
            int bestMask = 0;
            long bestPenalty = long.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                qr.ApplyMask(mask);
                qr.DrawFormatBits(mask);
                long penalty = qr.Penalty();
                if (penalty < bestPenalty) { bestPenalty = penalty; bestMask = mask; }
                qr.ApplyMask(mask);   // XOR again to undo
            }
            qr.ApplyMask(bestMask);
            qr.DrawFormatBits(bestMask);
            return qr.Modules;
        }

        private static int CountBits(int version) => version <= 9 ? 8 : 16;

        private static int RawDataModules(int version)
        {
            int result = (16 * version + 128) * version + 64;
            if (version >= 2)
            {
                int numAlign = version / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (version >= 7) result -= 36;
            }
            return result;
        }

        private static int DataCodewords(int version) => RawDataModules(version) / 8 - EccPerBlock[version] * Blocks[version];

        private static byte[] DataBytes(byte[] payload, int version)
        {
            var bits = new List<bool>();
            void Append(int value, int length)
            {
                for (int i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
            }

            Append(0b0100, 4);                       // byte mode
            Append(payload.Length, CountBits(version));
            foreach (byte b in payload) Append(b, 8);

            int capacity = DataCodewords(version) * 8;
            Append(0, Math.Min(4, capacity - bits.Count));   // terminator
            Append(0, (8 - bits.Count % 8) % 8);
            for (int pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11)
                Append(pad, 8);

            var bytes = new byte[bits.Count / 8];
            for (int i = 0; i < bits.Count; i++)
                if (bits[i]) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            return bytes;
        }

        private static byte[] AddErrorCorrection(byte[] data, int version)
        {
            int numBlocks = Blocks[version];
            int eccLen = EccPerBlock[version];
            int raw = RawDataModules(version) / 8;
            int numShort = numBlocks - raw % numBlocks;
            int shortLen = raw / numBlocks;   // data + ecc of a short block

            byte[] divisor = RsDivisor(eccLen);
            var blocks = new List<byte[]>();
            for (int i = 0, k = 0; i < numBlocks; i++)
            {
                int dataLen = shortLen - eccLen + (i < numShort ? 0 : 1);
                byte[] dat = data.AsSpan(k, dataLen).ToArray();
                k += dataLen;
                byte[] ecc = RsRemainder(dat, divisor);
                // Short blocks get a placeholder byte so every block has the same length while interleaving
                var block = new byte[shortLen + 1];
                Array.Copy(dat, block, dataLen);
                Array.Copy(ecc, 0, block, shortLen + 1 - eccLen, eccLen);
                blocks.Add(block);
            }

            var result = new List<byte>(raw);
            for (int i = 0; i < shortLen + 1; i++)
                for (int j = 0; j < numBlocks; j++)
                    if (i != shortLen - eccLen || j >= numShort)
                        result.Add(blocks[j][i]);
            return result.ToArray();
        }

        private static byte[] RsDivisor(int degree)
        {
            var result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = RsMultiply(result[j], root);
                    if (j + 1 < degree) result[j] ^= result[j + 1];
                }
                root = RsMultiply(root, 0x02);
            }
            return result;
        }

        private static byte[] RsRemainder(byte[] data, byte[] divisor)
        {
            var result = new byte[divisor.Length];
            foreach (byte b in data)
            {
                int factor = b ^ result[0];
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[^1] = 0;
                for (int i = 0; i < result.Length; i++)
                    result[i] ^= RsMultiply(divisor[i], factor);
            }
            return result;
        }

        // GF(2^8) with the QR polynomial x^8 + x^4 + x^3 + x^2 + 1
        private static byte RsMultiply(int x, int y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private sealed class Matrix
        {
            private readonly int _version;
            private readonly int _size;
            private readonly bool[,] _function;
            public bool[,] Modules { get; }

            public Matrix(int version)
            {
                _version = version;
                _size = version * 4 + 17;
                Modules = new bool[_size, _size];
                _function = new bool[_size, _size];
            }

            private void Set(int x, int y, bool dark)
            {
                Modules[y, x] = dark;
                _function[y, x] = true;
            }

            public void DrawFunctionPatterns()
            {
                for (int i = 0; i < _size; i++)
                {
                    Set(6, i, i % 2 == 0);
                    Set(i, 6, i % 2 == 0);
                }

                DrawFinder(3, 3);
                DrawFinder(_size - 4, 3);
                DrawFinder(3, _size - 4);

                int[] align = AlignmentPositions();
                int last = align.Length - 1;
                for (int i = 0; i < align.Length; i++)
                    for (int j = 0; j < align.Length; j++)
                        if (!(i == 0 && j == 0 || i == 0 && j == last || i == last && j == 0))
                            DrawAlignment(align[i], align[j]);

                DrawFormatBits(0);   // reserves the format areas
                DrawVersion();
            }

            private void DrawFinder(int x, int y)
            {
                for (int dy = -4; dy <= 4; dy++)
                    for (int dx = -4; dx <= 4; dx++)
                    {
                        int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        int xx = x + dx, yy = y + dy;
                        if (xx >= 0 && xx < _size && yy >= 0 && yy < _size)
                            Set(xx, yy, dist != 2 && dist != 4);
                    }
            }

            private void DrawAlignment(int x, int y)
            {
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        Set(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }

            private int[] AlignmentPositions()
            {
                if (_version == 1) return Array.Empty<int>();
                int numAlign = _version / 7 + 2;
                int step = (_version * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;
                var result = new int[numAlign];
                result[0] = 6;
                for (int i = numAlign - 1, pos = _size - 7; i >= 1; i--, pos -= step)
                    result[i] = pos;
                return result;
            }

            public void DrawFormatBits(int mask)
            {
                int data = FormatBitsM << 3 | mask;
                int rem = data;
                for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
                int bits = (data << 10 | rem) ^ 0x5412;
                bool Bit(int i) => ((bits >> i) & 1) != 0;

                for (int i = 0; i <= 5; i++) Set(8, i, Bit(i));
                Set(8, 7, Bit(6));
                Set(8, 8, Bit(7));
                Set(7, 8, Bit(8));
                for (int i = 9; i < 15; i++) Set(14 - i, 8, Bit(i));

                for (int i = 0; i < 8; i++) Set(_size - 1 - i, 8, Bit(i));
                for (int i = 8; i < 15; i++) Set(8, _size - 15 + i, Bit(i));
                Set(8, _size - 8, true);   // always dark
            }

            private void DrawVersion()
            {
                if (_version < 7) return;
                int rem = _version;
                for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
                int bits = _version << 12 | rem;
                for (int i = 0; i < 18; i++)
                {
                    bool bit = ((bits >> i) & 1) != 0;
                    int a = _size - 11 + i % 3, b = i / 3;
                    Set(a, b, bit);
                    Set(b, a, bit);
                }
            }

            public void DrawCodewords(byte[] data)
            {
                int i = 0;
                for (int right = _size - 1; right >= 1; right -= 2)
                {
                    if (right == 6) right = 5;   // skip the vertical timing column
                    for (int vert = 0; vert < _size; vert++)
                        for (int j = 0; j < 2; j++)
                        {
                            int x = right - j;
                            bool upward = ((right + 1) & 2) == 0;
                            int y = upward ? _size - 1 - vert : vert;
                            if (!_function[y, x] && i < data.Length * 8)
                            {
                                Modules[y, x] = ((data[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                                i++;
                            }
                        }
                }
            }

            public void ApplyMask(int mask)
            {
                for (int y = 0; y < _size; y++)
                    for (int x = 0; x < _size; x++)
                    {
                        if (_function[y, x]) continue;
                        bool invert = mask switch
                        {
                            0 => (x + y) % 2 == 0,
                            1 => y % 2 == 0,
                            2 => x % 3 == 0,
                            3 => (x + y) % 3 == 0,
                            4 => (x / 3 + y / 2) % 2 == 0,
                            5 => x * y % 2 + x * y % 3 == 0,
                            6 => (x * y % 2 + x * y % 3) % 2 == 0,
                            _ => ((x + y) % 2 + x * y % 3) % 2 == 0
                        };
                        if (invert) Modules[y, x] = !Modules[y, x];
                    }
            }

            /// <summary>The standard penalty: runs of 5+, 2x2 blocks, finder-like patterns and dark/light balance.</summary>
            public long Penalty()
            {
                long penalty = 0;
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int a = 0; a < _size; a++)
                    {
                        int run = 0;
                        bool previous = false;
                        for (int b = 0; b < _size; b++)
                        {
                            bool dark = pass == 0 ? Modules[a, b] : Modules[b, a];
                            if (b > 0 && dark == previous) run++;
                            else
                            {
                                if (run >= 5) penalty += 3 + (run - 5);
                                run = 1;
                            }
                            previous = dark;

                            // 1:1:3:1:1 finder look-alike with 4 light modules on either side
                            if (b >= 10)
                            {
                                bool M(int k) => pass == 0 ? Modules[a, k] : Modules[k, a];
                                bool p1 = M(b - 10) && !M(b - 9) && M(b - 8) && M(b - 7) && M(b - 6) && !M(b - 5) && M(b - 4)
                                          && !M(b - 3) && !M(b - 2) && !M(b - 1) && !M(b);
                                bool p2 = !M(b - 10) && !M(b - 9) && !M(b - 8) && !M(b - 7) && M(b - 6) && !M(b - 5) && M(b - 4)
                                          && M(b - 3) && M(b - 2) && !M(b - 1) && M(b);
                                if (p1 || p2) penalty += 40;
                            }
                        }
                        if (run >= 5) penalty += 3 + (run - 5);
                    }
                }

                int darkCount = 0;
                for (int y = 0; y < _size; y++)
                    for (int x = 0; x < _size; x++)
                    {
                        if (Modules[y, x]) darkCount++;
                        if (y + 1 < _size && x + 1 < _size)
                        {
                            bool c = Modules[y, x];
                            if (c == Modules[y, x + 1] && c == Modules[y + 1, x] && c == Modules[y + 1, x + 1]) penalty += 3;
                        }
                    }
                int total = _size * _size;
                int k2 = (int)((Math.Abs(darkCount * 20L - total * 10L) + total - 1) / total) - 1;
                penalty += Math.Max(0, k2) * 10;
                return penalty;
            }
        }
    }
}

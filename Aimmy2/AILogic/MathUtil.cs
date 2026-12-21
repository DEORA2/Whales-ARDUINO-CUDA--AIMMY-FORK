using Whales2.AILogic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

namespace AILogic
{
    public static class MathUtil
    {
        public static Func<double[], double[], double> L2Norm_Squared_Double = (x, y) =>
        {
            double dist = 0f;
            for (int i = 0; i < x.Length; i++)
            {
                dist += (x[i] - y[i]) * (x[i] - y[i]);
            }

            return dist;
        };
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Distance(Prediction a, Prediction b)
        {
            float dx = a.ScreenCenterX - b.ScreenCenterX;
            float dy = a.ScreenCenterY - b.ScreenCenterY;
            return dx * dx + dy * dy;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float CalculateTargetScore(
            Prediction candidate,
            Prediction? currentTarget,
            float predictedX,
            float predictedY,
            float currentLockScore,
            float maxLockScore,
            float threshold)
        {
            // Base score from distance to predicted position (where we expect current target to be)
            float dx = candidate.ScreenCenterX - predictedX;
            float dy = candidate.ScreenCenterY - predictedY;
            float distSq = dx * dx + dy * dy;

            // Normalize distance score (0 = far, 1 = close)
            float thresholdSq = threshold * threshold;
            float distanceScore = Math.Max(0f, 1f - (distSq / thresholdSq));

            // Confidence bonus (0-0.3 range)
            float confidenceBonus = candidate.Confidence * 0.3f;

            // Size bonus - larger targets are more stable (0-0.2 range)
            float area = candidate.Rectangle.Width * candidate.Rectangle.Height;
            float sizeBonus = Math.Min(0.2f, area / 50000f);

            // Lock bonus for current target (0-0.5 range based on accumulated score)
            float lockBonus = (currentTarget != null && distanceScore > 0.3f)
                ? (currentLockScore / maxLockScore) * 0.5f
                : 0f;

            return distanceScore + confidenceBonus + sizeBonus + lockBonus;
        }
        public static int CalculateNumDetections(int imageSize)
        {
            // YOLOv8 detection calculation: (size/8)² + (size/16)² + (size/32)²
            int stride8 = imageSize / 8;
            int stride16 = imageSize / 16;
            int stride32 = imageSize / 32;

            return (stride8 * stride8) + (stride16 * stride16) + (stride32 * stride32);
        }
        // LUT = look up table
        // REFERENCE: https://stackoverflow.com/questions/1089235/where-can-i-find-a-byte-to-float-lookup-table
        // "In this case, the lookup table should be faster than using direct calculation. The more complex the math (trigonometry, etc.), the bigger the performance gain."
        // although we used small calculations, something is better than nothing.
        private static readonly float[] _byteToFloatLut = CreateByteToFloatLut();

        /// <summary>A copy of the byte-to-float table the conversions use (for the GPU capture, so it gives the same numbers).</summary>
        internal static float[] ByteToFloatTable() => (float[])_byteToFloatLut.Clone();
        private static float[] CreateByteToFloatLut()
        {
            var lut = new float[256];
            for (int i = 0; i < 256; i++)
                lut[i] = i / 255f;
            return lut;
        }

        /// <summary>Converts a locked 32bpp BGRA bitmap into planar RGB floats (0-1).</summary>
        public static unsafe void BitmapToFloatArrayInPlace(Bitmap image, Span<float> result, int IMAGE_SIZE)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));

            var bmpData = image.LockBits(new Rectangle(0, 0, IMAGE_SIZE, IMAGE_SIZE), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                BgraToPlanarRgb((byte*)bmpData.Scan0, Math.Abs(bmpData.Stride), IMAGE_SIZE, result, maskThirdPerson: false);
            }
            finally
            {
                image.UnlockBits(bmpData);
            }
        }

        /// <summary>
        /// Converts size x size BGRA pixels (any row stride, e.g. a mapped GPU texture) into the model's planar
        /// RGB float input (0-1), written straight into <paramref name="result"/>: no intermediate bitmap or copy.
        /// </summary>
        /// <param name="maskThirdPerson">Blacks out the bottom-left quarter, where a third-person character stands.</param>
        public static unsafe void BgraToPlanarRgb(byte* src, int srcStride, int size, Span<float> result, bool maskThirdPerson)
        {
            int totalPixels = size * size;
            if (result.Length != 3 * totalPixels)
                throw new ArgumentException($"result must be length {3 * totalPixels}", nameof(result));

            int maskStartY = size - size / 2;
            int maskWidth = size / 2;

            // prevent gc from moving the array while we are using it
            fixed (float* dest = result)
            {
                float* rPtr = dest;                    // planar layout: all R, then all G, then all B
                float* gPtr = dest + totalPixels;
                float* bPtr = dest + totalPixels * 2;
                float[] lut = _byteToFloatLut;

                // process rows in parallel (avoid creating one task per row)
                Parallel.For(0, size, new ParallelOptions { MaxDegreeOfParallelism = 4 }, y =>
                {
                    byte* p = src + (long)y * srcStride;
                    int rowStart = y * size;

                    // pixels are B, G, R, A; alpha is ignored
                    for (int x = 0; x < size; x++, p += 4)
                    {
                        int idx = rowStart + x;
                        bPtr[idx] = lut[p[0]];
                        gPtr[idx] = lut[p[1]];
                        rPtr[idx] = lut[p[2]];
                    }

                    if (maskThirdPerson && y >= maskStartY)
                    {
                        new Span<float>(rPtr + rowStart, maskWidth).Clear();
                        new Span<float>(gPtr + rowStart, maskWidth).Clear();
                        new Span<float>(bPtr + rowStart, maskWidth).Clear();
                    }
                });
            }
        }
            /// <summary>
        /// <see cref="BgraToPlanarRgb"/> for a capture of a different size than the model's input (the scan size):
        /// <paramref name="srcSize"/> x srcSize BGRA pixels resized to <paramref name="dstSize"/> x dstSize planar RGB.
        /// Enlarging uses bilinear filtering; shrinking averages every source pixel that falls in an output pixel (so
        /// fine detail isn't skipped). The third-person mask covers the same bottom-left quarter of the picture.
        /// </summary>
        public static unsafe void BgraToPlanarRgbScaled(byte* src, int srcStride, int srcSize, int dstSize, Span<float> result, bool maskThirdPerson)
        {
            if (srcSize == dstSize)
            {
                BgraToPlanarRgb(src, srcStride, srcSize, result, maskThirdPerson);
                return;
            }
            int totalPixels = dstSize * dstSize;
            if (srcSize < 1 || dstSize < 1 || result.Length != 3 * totalPixels)
                throw new ArgumentException($"result must be length {3 * totalPixels}", nameof(result));

            var map = ResampleMap.For(srcSize, dstSize);
            int maskStartY = dstSize - dstSize / 2;
            int maskWidth = dstSize / 2;

            fixed (float* dest = result)
            fixed (int* startPtr = map.Start, endPtr = map.End, weightPtr = map.Weight)
            {
                // Plain pointers for the workers (a fixed local can't be used in a lambda)
                float* rPtr = dest, gPtr = dest + totalPixels, bPtr = dest + totalPixels * 2;
                int* start = startPtr, end = endPtr, weight = weightPtr;
                bool shrinks = map.Shrinks;

                Parallel.For(0, dstSize, new ParallelOptions { MaxDegreeOfParallelism = ScaledParallelism }, y =>
                {
                    int rowStart = y * dstSize;
                    if (shrinks)
                    {
                        // Area average: sum the source rows of this output row per output column, then divide
                        int sy0 = start[y], sy1 = end[y];
                        int* sums = stackalloc int[dstSize * 3];
                        new Span<int>(sums, dstSize * 3).Clear();
                        for (int sy = sy0; sy < sy1; sy++)
                        {
                            byte* row = src + (long)sy * srcStride;
                            int* acc = sums;
                            for (int x = 0; x < dstSize; x++, acc += 3)
                            {
                                byte* p = row + start[x] * 4;
                                int n = end[x] - start[x];
                                int b = p[0], g = p[1], r = p[2];
                                for (int j = 1; j < n; j++)
                                {
                                    p += 4;
                                    b += p[0]; g += p[1]; r += p[2];
                                }
                                acc[0] += b; acc[1] += g; acc[2] += r;
                            }
                        }
                        float rowScale = 1f / (255f * (sy1 - sy0));
                        int* sum = sums;
                        for (int x = 0; x < dstSize; x++, sum += 3)
                        {
                            float scale = rowScale / (end[x] - start[x]);
                            int idx = rowStart + x;
                            bPtr[idx] = sum[0] * scale;
                            gPtr[idx] = sum[1] * scale;
                            rPtr[idx] = sum[2] * scale;
                        }
                    }
                    else
                    {
                        // Bilinear in fixed point: weights out of 128 on each axis
                        byte* row0 = src + (long)start[y] * srcStride;
                        byte* row1 = src + (long)end[y] * srcStride;
                        int wy = weight[y], vy = 128 - wy;
                        const float toFloat = 1f / (255f * 128f * 128f);
                        for (int x = 0; x < dstSize; x++)
                        {
                            int x0 = start[x] * 4, x1 = end[x] * 4;
                            int wx = weight[x], vx = 128 - wx;
                            byte* a0 = row0 + x0; byte* a1 = row0 + x1; byte* c0 = row1 + x0; byte* c1 = row1 + x1;
                            int idx = rowStart + x;
                            bPtr[idx] = ((a0[0] * vx + a1[0] * wx) * vy + (c0[0] * vx + c1[0] * wx) * wy) * toFloat;
                            gPtr[idx] = ((a0[1] * vx + a1[1] * wx) * vy + (c0[1] * vx + c1[1] * wx) * wy) * toFloat;
                            rPtr[idx] = ((a0[2] * vx + a1[2] * wx) * vy + (c0[2] * vx + c1[2] * wx) * wy) * toFloat;
                        }
                    }

                    if (maskThirdPerson && y >= maskStartY)
                    {
                        new Span<float>(rPtr + rowStart, maskWidth).Clear();
                        new Span<float>(gPtr + rowStart, maskWidth).Clear();
                        new Span<float>(bPtr + rowStart, maskWidth).Clear();
                    }
                });
            }
        }

        // The resized path does more work per pixel than the plain one, so it may use more cores (it runs for ~1 ms)
        private static readonly int ScaledParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

        /// <summary>
        /// Which source pixels make each output pixel, for one source size and output size (the same for rows and
        /// columns, the picture being square). Shrinking: output pixel i averages source [Start[i], End[i]). Enlarging:
        /// it blends source Start[i] and End[i] (the next one) by Weight[i]. Built once per size pair and reused.
        /// </summary>
        internal sealed class ResampleMap
        {
            public int SrcSize { get; }
            public int DstSize { get; }
            public bool Shrinks { get; }
            public int[] Start { get; }
            public int[] End { get; }
            /// <summary>Enlarging: the next pixel's share, out of 128.</summary>
            public int[] Weight { get; }

            private static volatile ResampleMap? _last;

            private ResampleMap(int srcSize, int dstSize)
            {
                SrcSize = srcSize;
                DstSize = dstSize;
                Shrinks = srcSize > dstSize;
                Start = new int[dstSize];
                End = new int[dstSize];
                Weight = new int[dstSize];
                double k = (double)srcSize / dstSize;
                for (int i = 0; i < dstSize; i++)
                {
                    if (Shrinks)
                    {
                        int s0 = (int)Math.Floor(i * k);
                        int s1 = (int)Math.Floor((i + 1) * k);
                        s0 = Math.Clamp(s0, 0, srcSize - 1);
                        s1 = Math.Clamp(Math.Max(s1, s0 + 1), s0 + 1, srcSize);
                        Start[i] = s0;
                        End[i] = s1;
                    }
                    else
                    {
                        // Centre of output pixel i in source pixels (pixel centres at .5)
                        double centre = Math.Clamp((i + 0.5) * k - 0.5, 0, srcSize - 1);
                        int s0 = (int)Math.Floor(centre);
                        Start[i] = s0;
                        End[i] = Math.Min(s0 + 1, srcSize - 1);
                        Weight[i] = (int)Math.Round((centre - s0) * 128);
                    }
                }
            }

            public static ResampleMap For(int srcSize, int dstSize)
            {
                var last = _last;
                if (last != null && last.SrcSize == srcSize && last.DstSize == dstSize) return last;
                var map = new ResampleMap(srcSize, dstSize);
                _last = map;
                return map;
            }
        }
    }
}

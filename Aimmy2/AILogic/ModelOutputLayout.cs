using System.Runtime.CompilerServices;
using static AILogic.MathUtil;

namespace Whales2.AILogic
{
    internal enum OutputFormat
    {
        // YOLOv5u/v8/v9/v11/v12/v13 and YOLO26 exported with NMS left outside (nms=None, Ultralytics' default
        // since 8.4): x, y, w, h, class scores, then task values (mask coefficients, keypoints or the OBB angle)
        AnchorFree,
        // YOLOv5/v7 anchor-based: x, y, w, h, objectness, class scores...
        Objectness,
        // YOLOv10, YOLO26 NMS-free (nms=False) and NMS-baked (nms=True) exports: x1, y1, x2, y2, score, class,
        // then the same task values; OBB boxes are cx, cy, w, h instead of corners
        EndToEnd
    }

    /// <summary>One decoded box in model-input pixels: centre, size (upright), confidence and class.</summary>
    internal readonly struct DecodedBox
    {
        public readonly float CenterX, CenterY, Width, Height, Confidence;
        public readonly int ClassId;

        public DecodedBox(float centerX, float centerY, float width, float height, float confidence, int classId)
        {
            CenterX = centerX; CenterY = centerY; Width = width; Height = height; Confidence = confidence; ClassId = classId;
        }
    }

    internal sealed class ModelOutputLayout
    {
        private const int EndToEndValues = 6;
        // End-to-end exports keep a fixed top-K (Ultralytics' export default max_det is 1000; 300 in older
        // releases and YOLOv10); dense heads emit thousands. Metadata that says end2end overrides this.
        private const int MaxEndToEndBoxes = 1000;

        public OutputFormat Format { get; private init; }
        public bool ChannelsFirst { get; private init; }
        public int Channels { get; private init; }
        public int NumClasses { get; private init; }
        public int Rank { get; private init; }
        /// <summary>Per-box index of an OBB rotation angle (radians), or -1 when the boxes are upright.</summary>
        public int AngleIndex { get; private init; } = -1;

        public int ClassStart => Format == OutputFormat.Objectness ? 5 : 4;

        public int BoxCount(ReadOnlySpan<int> dims)
        {
            var (a, b) = Axes(dims);
            return ChannelsFirst ? b : a;
        }

        public bool Matches(ReadOnlySpan<int> dims)
        {
            if (dims.Length != Rank) return false;
            var (a, b) = Axes(dims);
            return (ChannelsFirst ? a : b) == Channels;
        }

        public string Describe()
        {
            string format = Format switch
            {
                OutputFormat.Objectness => "YOLOv5/v7 (objectness)",
                OutputFormat.EndToEnd => "end-to-end / NMS",
                _ => "YOLOv8-style (anchor-free)"
            };
            string extra = Channels - (Format == OutputFormat.EndToEnd ? EndToEndValues : ClassStart + NumClasses) is int n and > 0
                ? $", {n} extra value(s) per box" : "";
            string rotated = AngleIndex >= 0 ? ", rotated boxes" : "";
            return $"{format}, {NumClasses} class(es){extra}{rotated}, {(ChannelsFirst ? "channels-first" : "channels-last")}";
        }

        /// <summary>
        /// For a model whose metadata doesn't say what task it is: the layout with its classes cut to the channels
        /// that really hold class scores. Class scores are always 0..1, while keypoint coordinates and OBB angles
        /// aren't (keypoint x/y are input pixels on every frame, even a black one; an angle, -0.79..2.36 rad, leaves
        /// 0..1 on most frames but not necessarily all), so the first channel with a value outside 0..1 starts the
        /// task values. A single value left over can only be an OBB angle (keypoints are 2 or 3 values each).
        /// Returns null when there's nothing to change: every class channel looks like a score, or not even the
        /// first one does (then this check can't tell anything).
        /// </summary>
        public ModelOutputLayout? WithClassesFromScores(ReadOnlySpan<float> data, int boxCount)
        {
            if (Format == OutputFormat.EndToEnd || NumClasses < 2 || boxCount <= 0) return null;
            if (data.Length < (long)boxCount * Channels) return null;

            int boxStride = ChannelsFirst ? 1 : Channels;
            for (int classId = 0; classId < NumClasses; classId++)
            {
                int channel = ClassStart + classId;
                int start = ChannelsFirst ? channel * boxCount : channel;
                for (int i = 0; i < boxCount; i++)
                {
                    float value = data[start + i * boxStride];
                    // NaN fails both tests and is skipped: it says nothing about what the channel holds
                    if (!(value < -ScoreTolerance || value > 1f + ScoreTolerance)) continue;
                    if (classId == 0) return null;
                    return new ModelOutputLayout
                    {
                        Format = Format,
                        ChannelsFirst = ChannelsFirst,
                        Channels = Channels,
                        NumClasses = classId,
                        Rank = Rank,
                        AngleIndex = Channels - channel == 1 ? channel : AngleIndex
                    };
                }
            }
            return null;
        }

        // Sigmoid scores are 0..1 exactly; the margin only absorbs rounding in FP16 exports
        private const float ScoreTolerance = 1e-3f;

        // Rank-2 outputs are the same layouts with the batch axis dropped.
        private static (int a, int b) Axes(ReadOnlySpan<int> dims) =>
            dims.Length == 3 ? (dims[1], dims[2]) : (dims[0], dims[1]);

        /// <summary>
        /// Works out how to read a detection head's output. Returns false with a null
        /// error when the shape is too dynamic to decide yet (decide again from the
        /// first real output tensor), or false with an error when it can't be a detector.
        /// </summary>
        /// <param name="extraChannels">Task values per box after the classes: mask coefficients, keypoint values or 1 OBB angle.</param>
        /// <param name="orientedBoxes">The model is an OBB model (its last task value is the rotation angle).</param>
        /// <param name="end2endHint">The export's "end2end" metadata, when it has one.</param>
        public static bool TryResolve(
            ReadOnlySpan<int> dims,
            int imageSize,
            int metadataClassCount,
            int extraChannels,
            bool orientedBoxes,
            bool? end2endHint,
            out ModelOutputLayout? layout,
            out string? error)
        {
            layout = null;
            error = null;

            if (dims.Length != 2 && dims.Length != 3)
            {
                error = $"expected a 2D or 3D detection output but got {dims.Length}D";
                return false;
            }

            var (a, b) = Axes(dims);
            int cells = imageSize > 0 ? CalculateNumDetections(imageSize) : 0;
            int endToEndValues = EndToEndValues + Math.Max(extraChannels, 0);

            if (b == endToEndValues)
            {
                // [1, K, 6 + extra] can also be a transposed dense head with 2 classes; dense heads have exactly
                // one box (or three, anchor-based) per grid cell. Ultralytics 8.4+ writes "end2end" into the
                // metadata, which settles it (NMS-baked exports say false but are never cell-sized).
                bool cellSized = a == cells || a == 3 * cells;
                if (end2endHint == true || (a > 0 && a <= MaxEndToEndBoxes && !cellSized))
                {
                    layout = new ModelOutputLayout
                    {
                        Format = OutputFormat.EndToEnd,
                        ChannelsFirst = false,
                        Channels = endToEndValues,
                        NumClasses = Math.Max(metadataClassCount, 1),
                        Rank = dims.Length,
                        AngleIndex = orientedBoxes ? EndToEndValues : -1
                    };
                    return true;
                }
                if (a <= 0) return false;
            }

            // Without metadata the task values aren't counted in, so an end-to-end pose or OBB head ([1, K, 6 + n])
            // misses the test above. It still shows itself: a top-K box count along the first axis, not one box per
            // grid cell, and more than 6 values per box. Dense heads are channels-first, or cell-sized when they
            // aren't. One value left over is an OBB angle (those boxes are centre and size); more are keypoints.
            if (extraChannels == 0 && cells > 0 && b > EndToEndValues && a > b && a <= MaxEndToEndBoxes
                && a != cells && a != 3 * cells)
            {
                layout = new ModelOutputLayout
                {
                    Format = OutputFormat.EndToEnd,
                    ChannelsFirst = false,
                    Channels = b,
                    NumClasses = Math.Max(metadataClassCount, 1),
                    Rank = dims.Length,
                    AngleIndex = b - EndToEndValues == 1 ? EndToEndValues : -1
                };
                return true;
            }

            bool channelsFirst;
            int channels;
            int boxes;
            if (a > 0 && b > 0)
            {
                channelsFirst = a <= b;
                channels = channelsFirst ? a : b;
                boxes = channelsFirst ? b : a;
            }
            else if (a > 0)
            {
                channelsFirst = true;
                channels = a;
                boxes = -1;
            }
            else if (b > 0)
            {
                channelsFirst = false;
                channels = b;
                boxes = -1;
            }
            else
            {
                return false;
            }

            int payload = channels - extraChannels;
            bool objectness;
            if (boxes > 0 && cells > 0 && boxes == 3 * cells)
                objectness = true;
            else if (boxes > 0 && cells > 0 && boxes == cells)
                objectness = false;
            else if (metadataClassCount > 0 && payload == 5 + metadataClassCount)
                objectness = true;
            else
                objectness = false;

            int numClasses = payload - (objectness ? 5 : 4);
            if (numClasses < 1)
            {
                error = $"{channels} values per box is too few for a box plus class scores";
                return false;
            }

            layout = new ModelOutputLayout
            {
                Format = objectness ? OutputFormat.Objectness : OutputFormat.AnchorFree,
                ChannelsFirst = channelsFirst,
                Channels = channels,
                NumClasses = numClasses,
                Rank = dims.Length,
                // Dense OBB heads end each box with the angle
                AngleIndex = orientedBoxes && extraChannels > 0 ? channels - 1 : -1
            };
            return true;
        }

        /// <summary>
        /// Reads box <paramref name="index"/> of a flat output buffer (batch 0 first). Returns false when it is under
        /// <paramref name="minConfidence"/> or not <paramref name="selectedClassId"/> (-1 = any class). The box comes
        /// back in model-input pixels; rotated boxes are turned into the upright box around them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryReadBox(ReadOnlySpan<float> data, int index, int boxCount, float minConfidence, int selectedClassId,
            int imageSize, out DecodedBox box)
        {
            int channelStride = ChannelsFirst ? boxCount : 1;
            int b = ChannelsFirst ? index : index * Channels;

            int bestClassId = 0;
            float bestConfidence = 0f;
            float x_center, y_center, width, height;

            if (Format == OutputFormat.EndToEnd)
            {
                bestConfidence = data[b + 4 * channelStride];
                if (!(bestConfidence >= minConfidence)) { box = default; return false; }

                bestClassId = (int)data[b + 5 * channelStride];
                if (selectedClassId >= 0 && bestClassId != selectedClassId) { box = default; return false; }

                float v0 = data[b];
                float v1 = data[b + channelStride];
                float v2 = data[b + 2 * channelStride];
                float v3 = data[b + 3 * channelStride];
                if (AngleIndex >= 0)
                {
                    // OBB heads decode to centre, size and angle even in end-to-end exports
                    x_center = v0; y_center = v1; width = v2; height = v3;
                }
                else
                {
                    x_center = (v0 + v2) / 2;
                    y_center = (v1 + v3) / 2;
                    width = v2 - v0;
                    height = v3 - v1;
                }
            }
            else
            {
                int classStart = ClassStart;
                int numClasses = NumClasses;
                float objectness = 1f;
                if (Format == OutputFormat.Objectness)
                {
                    objectness = data[b + 4 * channelStride];
                    if (!(objectness >= minConfidence)) { box = default; return false; }
                }

                if (numClasses == 1)
                {
                    bestConfidence = data[b + classStart * channelStride];
                }
                else if (selectedClassId >= 0)
                {
                    bestConfidence = selectedClassId < numClasses ? data[b + (classStart + selectedClassId) * channelStride] : 0f;
                    bestClassId = selectedClassId;
                }
                else
                {
                    for (int classId = 0; classId < numClasses; classId++)
                    {
                        float classConfidence = data[b + (classStart + classId) * channelStride];
                        if (classConfidence > bestConfidence)
                        {
                            bestConfidence = classConfidence;
                            bestClassId = classId;
                        }
                    }
                }

                bestConfidence *= objectness;
                if (!(bestConfidence >= minConfidence)) { box = default; return false; }

                x_center = data[b];
                y_center = data[b + channelStride];
                width = data[b + 2 * channelStride];
                height = data[b + 3 * channelStride];
            }

            // Some exports emit boxes normalized to 0..1 instead of input pixels;
            // a real box can't be under a pixel wide, so this can't misfire.
            if (width <= 1f && height <= 1f && x_center <= 1f && y_center <= 1f)
            {
                x_center *= imageSize;
                y_center *= imageSize;
                width *= imageSize;
                height *= imageSize;
            }

            if (AngleIndex >= 0)
            {
                // The upright box around a w x h box rotated by the angle (radians, any range)
                float angle = data[b + AngleIndex * channelStride];
                float cos = MathF.Abs(MathF.Cos(angle)), sin = MathF.Abs(MathF.Sin(angle));
                float rotatedWidth = width * cos + height * sin;
                float rotatedHeight = width * sin + height * cos;
                width = rotatedWidth;
                height = rotatedHeight;
            }

            box = new DecodedBox(x_center, y_center, width, height, bestConfidence, bestClassId);
            return true;
        }
    }
}

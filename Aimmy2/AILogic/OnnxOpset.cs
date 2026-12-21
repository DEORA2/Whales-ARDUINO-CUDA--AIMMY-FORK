using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Whales2.AILogic
{
    /// <summary>
    /// Runs models exported at ONNX opset 22 to 24 on the graphics card. ONNX Runtime has no GPU code yet for the newer
    /// versions of some layers, so it puts them on the CPU: measured 2026-12-21 on an RTX 4080 Laptop GPU, ORT 1.32 CUDA
    /// runs opset 22-24's MaxPool on the CPU (no CUDA graphs then), ORT 1.23 DirectML runs every opset 22 Conv and MaxPool
    /// there (2.8 ms per run became 175 ms) and won't load opset 24 at all. Opsets 22-24 mostly only added number types
    /// (bfloat16, float4, float8) to existing layers, so a model whose layers didn't change in any other way is the same
    /// model at opset 21: Whales then runs a copy of it with only the opset stamp changed, kept in
    /// %LOCALAPPDATA%\Whales\opset-copies. Anything it can't prove unchanged runs as exported.
    ///
    /// The file is read as protobuf directly (no ONNX library), seeking past the weights, so checking a model costs
    /// milliseconds.
    /// </summary>
    internal static class OnnxOpset
    {
        /// <summary>
        /// The newest opset whose layers both builds' engines run on the graphics card: ORT 1.32 CUDA and ORT 1.23
        /// DirectML put every layer of opset 21 YOLO models on the GPU (and both put some of opset 22's on the CPU).
        /// </summary>
        public const int GpuOpset = 21;

        /// <summary>The newest opset <see cref="Changes"/> knows: ONNX 1.19.0's operator schemas.</summary>
        public const int NewestKnownOpset = 24;

        /// <summary>The first TensorProto.DataType opsets 22-24 added to layers (BFLOAT16 = 16; then float8, int4, float4...).</summary>
        private const long FirstNewElementType = 16;

        /// <summary>The newest ONNX IR version Whales knows (onnx 1.19.0's onnx.proto): newer files run as exported.</summary>
        public const long NewestKnownIrVersion = 12;

        /// <summary>
        /// The newest ONNX IR version a copy carries. IR 12 only added the FLOAT8E8M0 type (onnx.proto), which a model
        /// that can be relabelled never uses, and ORT 1.23 (DirectML build) refuses it ("max supported IR version: 11"),
        /// so a copy of an IR 12 model says 11.
        /// </summary>
        internal const long MaxCopyIrVersion = 11;

        /// <summary>Bump when the copy's format changes, so old copies are made again.</summary>
        private const int CopyFormat = 1;

        private const int MaxDepth = 32;
        private const int MaxStringBytes = 64 * 1024;

        internal enum Change
        {
            /// <summary>Only new tensor types: a model using none of them is the same at the older version.</summary>
            TypesOnly,
            /// <summary>MaxPool / AveragePool / LpPool 22: also define ceil_mode's last window ("windows that would start
            /// in the right padded region are ignored"; LpPool's description didn't change, but its shape inference did:
            /// 5x5, kernel 2, stride 2, pads 1, ceil_mode gives 4x4 at opset 21 and 3x3 at 22), so only models without
            /// ceil_mode are known to be unchanged.</summary>
            CeilModeOff,
            /// <summary>Cast / CastLike 24: new round_mode attribute (float8e8m0 only) and new float8 saturation rules.</summary>
            NoRoundMode,
            /// <summary>Inputs, attributes or meaning changed: a model using it can't be relabelled.</summary>
            Changed,
        }

        internal sealed record OpHistory(int First, params (int Version, Change Change)[] Versions);

        /// <summary>
        /// Every ai.onnx layer with a version newer than opset 21, generated from ONNX 1.19.0's schemas
        /// (onnx.defs.get_all_schemas_with_history): each newer version compared with the one before it (attributes,
        /// inputs, outputs, type constraints, description). A layer that isn't listed has no version after 21.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, OpHistory> Changes = new Dictionary<string, OpHistory>(StringComparer.Ordinal)
        {
            ["Acos"] = new(7, (22, Change.TypesOnly)),
            ["Acosh"] = new(9, (22, Change.TypesOnly)),
            ["Asin"] = new(7, (22, Change.TypesOnly)),
            ["Asinh"] = new(9, (22, Change.TypesOnly)),
            ["Atan"] = new(7, (22, Change.TypesOnly)),
            ["Atanh"] = new(9, (22, Change.TypesOnly)),
            ["Attention"] = new(23, (24, Change.Changed)),
            ["AveragePool"] = new(1, (22, Change.CeilModeOff)),
            ["Bernoulli"] = new(15, (22, Change.TypesOnly)),
            ["Cast"] = new(1, (23, Change.TypesOnly), (24, Change.NoRoundMode)),
            ["CastLike"] = new(15, (23, Change.TypesOnly), (24, Change.NoRoundMode)),
            ["Constant"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["ConstantOfShape"] = new(9, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["Conv"] = new(1, (22, Change.TypesOnly)),
            ["ConvTranspose"] = new(1, (22, Change.TypesOnly)),
            ["Cos"] = new(7, (22, Change.TypesOnly)),
            ["Cosh"] = new(9, (22, Change.TypesOnly)),
            ["DeformConv"] = new(19, (22, Change.TypesOnly)),
            ["DequantizeLinear"] = new(10, (23, Change.Changed), (24, Change.TypesOnly)),
            ["Det"] = new(11, (22, Change.TypesOnly)),
            ["Dropout"] = new(1, (22, Change.TypesOnly)),
            ["Elu"] = new(1, (22, Change.TypesOnly)),
            ["EyeLike"] = new(9, (22, Change.TypesOnly)),
            ["Flatten"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["GRU"] = new(1, (22, Change.TypesOnly)),
            ["GlobalAveragePool"] = new(1, (22, Change.TypesOnly)),
            ["GlobalLpPool"] = new(1, (22, Change.TypesOnly)),
            ["GlobalMaxPool"] = new(1, (22, Change.TypesOnly)),
            ["GridSample"] = new(16, (22, Change.TypesOnly)),
            ["HardSigmoid"] = new(1, (22, Change.TypesOnly)),
            ["HardSwish"] = new(14, (22, Change.TypesOnly)),
            ["Identity"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["If"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["InstanceNormalization"] = new(1, (22, Change.TypesOnly)),
            ["LSTM"] = new(1, (22, Change.TypesOnly)),
            ["Loop"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["LpNormalization"] = new(1, (22, Change.TypesOnly)),
            ["LpPool"] = new(1, (22, Change.CeilModeOff)),
            ["MaxPool"] = new(1, (22, Change.CeilModeOff)),
            ["MaxRoiPool"] = new(1, (22, Change.TypesOnly)),
            ["MaxUnpool"] = new(9, (22, Change.TypesOnly)),
            ["Mish"] = new(18, (22, Change.TypesOnly)),
            ["Multinomial"] = new(7, (22, Change.TypesOnly)),
            ["NegativeLogLikelihoodLoss"] = new(12, (22, Change.TypesOnly)),
            ["Pad"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["QuantizeLinear"] = new(10, (23, Change.Changed), (24, Change.TypesOnly)),
            ["RMSNormalization"] = new(23),
            ["RNN"] = new(1, (22, Change.TypesOnly)),
            ["RandomNormal"] = new(1, (22, Change.TypesOnly)),
            ["RandomNormalLike"] = new(1, (22, Change.TypesOnly)),
            ["RandomUniform"] = new(1, (22, Change.TypesOnly)),
            ["RandomUniformLike"] = new(1, (22, Change.TypesOnly)),
            ["Reshape"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["RoiAlign"] = new(10, (22, Change.TypesOnly)),
            ["RotaryEmbedding"] = new(23),
            ["Round"] = new(11, (22, Change.TypesOnly)),
            ["Scan"] = new(8, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["Selu"] = new(1, (22, Change.TypesOnly)),
            ["Shape"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["Sin"] = new(7, (22, Change.TypesOnly)),
            ["Sinh"] = new(9, (22, Change.TypesOnly)),
            ["Size"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["Softplus"] = new(1, (22, Change.TypesOnly)),
            ["Softsign"] = new(1, (22, Change.TypesOnly)),
            ["SplitToSequence"] = new(11, (24, Change.TypesOnly)),
            ["Squeeze"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["Swish"] = new(24),
            ["Tan"] = new(7, (22, Change.TypesOnly)),
            ["TensorScatter"] = new(24),
            ["ThresholdedRelu"] = new(10, (22, Change.TypesOnly)),
            ["TopK"] = new(1, (24, Change.TypesOnly)),
            ["Transpose"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
            ["Unsqueeze"] = new(1, (23, Change.TypesOnly), (24, Change.TypesOnly)),
        };

        #region Reading

        /// <summary>How one ai.onnx layer type is used in a model (subgraphs included).</summary>
        internal sealed class OpUse
        {
            public int Count;
            /// <summary>Some node sets ceil_mode to something other than 0.</summary>
            public bool CeilModeOn;
            /// <summary>Some node sets round_mode.</summary>
            public bool RoundMode;
        }

        /// <summary>What decides whether a model can be relabelled, read from its file.</summary>
        internal sealed class ModelScan
        {
            public long IrVersion = -1;
            /// <summary>The ai.onnx opset, -1 when the model doesn't say.</summary>
            public long Opset = -1;
            public int DefaultOpsetEntries;
            public bool HasFunctions, HasTrainingInfo, HasExternalData;
            /// <summary>Some tensor, input, output or type attribute uses a type opsets 22-24 added (bfloat16 or newer).</summary>
            public bool UsesNewTypes;
            public readonly Dictionary<string, OpUse> Ops = new(StringComparer.Ordinal);
        }

        /// <summary>Reads <paramref name="path"/>. Throws InvalidDataException when it isn't a well-formed ONNX file.</summary>
        internal static ModelScan Scan(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            return Scan(stream);
        }

        internal static ModelScan Scan(Stream stream)
        {
            var scan = new ModelScan();
            var r = new Reader(stream);
            long end = stream.Length;
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (wire != 2)
                {
                    if (field == 1 && wire == 0) scan.IrVersion = (long)r.Varint();
                    else r.Skip(wire, end);
                    continue;
                }
                long stop = r.MessageEnd(end);
                switch (field)
                {
                    case 7: ReadGraph(r, stop, scan, 0); break;
                    case 8:
                        var (domain, version) = ReadOpsetId(r, stop);
                        if (IsDefaultDomain(domain))
                        {
                            scan.DefaultOpsetEntries++;
                            scan.Opset = version;
                        }
                        break;
                    case 20: scan.HasTrainingInfo = true; break;
                    case 25: scan.HasFunctions = true; break;
                }
                r.SeekTo(stop);
            }
            return scan;
        }

        private static bool IsDefaultDomain(string domain) => domain.Length == 0 || domain == "ai.onnx";

        /// <summary>
        /// A TensorProto.DataType opsets 22-24 added (or one Whales doesn't know). Type fields are int32, which protobuf
        /// reads as the low 32 bits of the number, as ONNX Runtime does.
        /// </summary>
        private static bool IsNewElementType(ulong raw)
        {
            int type = unchecked((int)raw);
            return type < 0 || type >= FirstNewElementType;
        }

        private static (string Domain, long Version) ReadOpsetId(Reader r, long end)
        {
            string domain = "";
            long version = -1;
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (field == 1 && wire == 2) domain = r.String(end);
                else if (field == 2 && wire == 0) version = (long)r.Varint();
                else r.Skip(wire, end);
            }
            return (domain, version);
        }

        private static void ReadGraph(Reader r, long end, ModelScan scan, int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException("subgraphs are nested too deep");
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (wire != 2)
                {
                    r.Skip(wire, end);
                    continue;
                }
                long stop = r.MessageEnd(end);
                switch (field)
                {
                    case 1: ReadNode(r, stop, scan, depth); break;
                    case 5: ReadTensor(r, stop, scan); break;                       // initializer
                    case 11: case 12: case 13: ReadValueInfo(r, stop, scan, depth); break;   // input, output, value_info
                    case 15: ReadSparseTensor(r, stop, scan); break;                // sparse_initializer
                }
                r.SeekTo(stop);
            }
        }

        private static void ReadNode(Reader r, long end, ModelScan scan, int depth)
        {
            string opType = "", domain = "";
            bool ceilModeOn = false, roundMode = false;
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (wire != 2)
                {
                    r.Skip(wire, end);
                    continue;
                }
                long length = r.Length(end);
                long stop = r.Position + length;
                switch (field)
                {
                    case 4: opType = r.String(end, length); break;
                    case 7: domain = r.String(end, length); break;
                    case 5:
                        var (name, value) = ReadAttribute(r, stop, scan, depth);
                        if (name == "ceil_mode" && value is not (null or 0)) ceilModeOn = true;
                        if (name == "round_mode") roundMode = true;
                        if (name is "to" or "dtype" or "output_dtype" or "output_datatype" or "stash_type" && value is { } type &&
                            IsNewElementType((ulong)type)) scan.UsesNewTypes = true;
                        break;
                }
                r.SeekTo(stop);
            }
            if (!IsDefaultDomain(domain) || opType.Length == 0) return;
            if (!scan.Ops.TryGetValue(opType, out var use)) scan.Ops[opType] = use = new OpUse();
            use.Count++;
            use.CeilModeOn |= ceilModeOn;
            use.RoundMode |= roundMode;
        }

        /// <summary>The attribute's name and its integer value (null when it has none).</summary>
        private static (string Name, long? Value) ReadAttribute(Reader r, long end, ModelScan scan, int depth)
        {
            string name = "";
            long? value = null;
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (field == 3 && wire == 0)
                {
                    value = (long)r.Varint();
                    continue;
                }
                if (wire != 2)
                {
                    r.Skip(wire, end);
                    continue;
                }
                long length = r.Length(end);
                long stop = r.Position + length;
                switch (field)
                {
                    case 1: name = r.String(end, length); break;
                    case 5: case 10: ReadTensor(r, stop, scan); break;                  // t, tensors
                    case 6: case 11: ReadGraph(r, stop, scan, depth + 1); break;         // g, graphs
                    case 14: case 15: ReadType(r, stop, scan, depth + 1); break;         // tp, type_protos
                    case 22: case 23: ReadSparseTensor(r, stop, scan); break;            // sparse_tensor(s)
                }
                r.SeekTo(stop);
            }
            return (name, value);
        }

        private static void ReadTensor(Reader r, long end, ModelScan scan)
        {
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (field == 2 && wire == 0)
                {
                    if (IsNewElementType(r.Varint())) scan.UsesNewTypes = true;   // data_type
                }
                else if (field == 14 && wire == 0)
                {
                    if (r.Varint() == 1) scan.HasExternalData = true;                         // data_location EXTERNAL
                }
                else
                {
                    if (field == 13) scan.HasExternalData = true;                               // external_data
                    r.Skip(wire, end);                                                          // raw_data is skipped, not read
                }
            }
        }

        private static void ReadSparseTensor(Reader r, long end, ModelScan scan)
        {
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if ((field == 1 || field == 2) && wire == 2)
                {
                    long stop = r.MessageEnd(end);
                    ReadTensor(r, stop, scan);
                    r.SeekTo(stop);
                }
                else r.Skip(wire, end);
            }
        }

        private static void ReadValueInfo(Reader r, long end, ModelScan scan, int depth)
        {
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (field == 2 && wire == 2)
                {
                    long stop = r.MessageEnd(end);
                    ReadType(r, stop, scan, depth + 1);
                    r.SeekTo(stop);
                }
                else r.Skip(wire, end);
            }
        }

        /// <summary>TypeProto: tensor and sparse tensor element types, through sequences, maps and optionals.</summary>
        private static void ReadType(Reader r, long end, ModelScan scan, int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException("types are nested too deep");
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (wire != 2)
                {
                    r.Skip(wire, end);
                    continue;
                }
                long stop = r.MessageEnd(end);
                switch (field)
                {
                    case 1: case 8: ReadInner(r, stop, scan, depth, typeField: 0); break;   // tensor_type, sparse_tensor_type
                    case 4: case 9: ReadInner(r, stop, scan, depth, typeField: 1); break;   // sequence_type, optional_type
                    case 5: ReadInner(r, stop, scan, depth, typeField: 2); break;           // map_type
                }
                r.SeekTo(stop);
            }
        }

        /// <summary>
        /// A TypeProto member: field 1 as a number is an element type (tensor and sparse tensor elem_type, map key_type),
        /// and <paramref name="typeField"/> as a message is a nested TypeProto (0 = none: a tensor's field 2 is its shape).
        /// </summary>
        private static void ReadInner(Reader r, long end, ModelScan scan, int depth, int typeField)
        {
            while (r.Position < end)
            {
                var (field, wire) = r.Tag();
                if (field == 1 && wire == 0)
                {
                    if (IsNewElementType(r.Varint())) scan.UsesNewTypes = true;
                }
                else if (typeField != 0 && field == typeField && wire == 2)
                {
                    long stop = r.MessageEnd(end);
                    ReadType(r, stop, scan, depth + 1);
                    r.SeekTo(stop);
                }
                else r.Skip(wire, end);
            }
        }

        #endregion Reading

        #region Deciding

        /// <summary>
        /// Null when the model at <paramref name="scan"/>'s opset is the same model at <paramref name="target"/> (every
        /// layer it uses either has no version between them or only gained types it doesn't use), else why not.
        /// </summary>
        internal static string? WhyNotRelabel(ModelScan scan, int target)
        {
            if (scan.Opset < 0 || scan.DefaultOpsetEntries != 1) return "its opset entry couldn't be read";
            if (scan.Opset <= target) return $"it is already at opset {scan.Opset}";
            if (scan.Opset > NewestKnownOpset) return $"opset {scan.Opset} is newer than the opsets Whales knows (up to {NewestKnownOpset})";
            if (scan.IrVersion > NewestKnownIrVersion)
                return $"its file format (ONNX IR {scan.IrVersion}) is newer than Whales knows (up to IR {NewestKnownIrVersion})";
            if (scan.HasFunctions) return "it has its own functions, which carry their own opsets";
            if (scan.HasTrainingInfo) return "it has training information";
            if (scan.HasExternalData) return "its weights are in a separate file";
            if (scan.UsesNewTypes) return "it uses number types (bfloat16 or newer) that opset 21 layers don't take";

            var blocked = new List<string>();
            foreach (var (op, use) in scan.Ops.OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                if (!Changes.TryGetValue(op, out var history)) continue;
                if (history.First > target)
                {
                    blocked.Add($"{op} (new in opset {history.First})");
                    continue;
                }
                foreach (var (version, change) in history.Versions)
                {
                    if (version <= target || version > scan.Opset) continue;
                    string? why = change switch
                    {
                        Change.TypesOnly => null,
                        Change.CeilModeOff when !use.CeilModeOn => null,
                        Change.CeilModeOff => $"{op} with ceil_mode (its last window changed in opset {version})",
                        Change.NoRoundMode when !use.RoundMode => null,
                        Change.NoRoundMode => $"{op} with round_mode (new in opset {version})",
                        _ => $"{op} (changed in opset {version})",
                    };
                    if (why != null)
                    {
                        blocked.Add(why);
                        break;
                    }
                }
            }
            return blocked.Count == 0 ? null : $"these layers aren't the same at opset {target}: {string.Join(", ", blocked)}";
        }

        #endregion Deciding

        #region Copy

        private static readonly object Gate = new();

        /// <summary>Where the copies are kept: %LOCALAPPDATA%\Whales\opset-copies. Settable so tests never touch it.</summary>
        internal static string CopyRoot { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "opset-copies");

        /// <summary>Copies kept at most (each is as big as its model); the least recently used go first.</summary>
        private const int KeepCopies = 12;

        /// <summary>Marks a copy that didn't load in this build (ORT 1.32 CUDA and ORT 1.23 DirectML can differ).</summary>
#if WHALES_DIRECTML
        private const string RejectedFile = "rejected-directml.txt";
#else
        private const string RejectedFile = "rejected-cuda.txt";
#endif

        /// <summary>The file sessions open for a model, and what was done to get it.</summary>
        /// <param name="ModelPath">The model as exported.</param>
        /// <param name="Path">The opset copy, or the model itself.</param>
        /// <param name="Opset">The model's ai.onnx opset as exported (-1 when unread).</param>
        /// <param name="Note">What was done and why, for the log (null for models at opset 21 or lower: nearly all).</param>
        /// <param name="Blocked">Why a model newer than <see cref="GpuOpset"/> runs as exported (null when it doesn't).</param>
        internal sealed record SessionModel(string ModelPath, string Path, long Opset, bool Relabelled, string? Note, string? Blocked)
        {
            /// <summary>
            /// What TensorRT engine caches are keyed on: the model as exported, not the copy (a pruned copy made again has
            /// a new write time but the same bytes, and its engine is still good), plus a tag so an engine built from the
            /// copy never mixes with one built from the model as exported.
            /// </summary>
            public (FileInfo File, string Tag) EngineCacheKey => (new FileInfo(ModelPath), Relabelled ? $"|opset {GpuOpset} copy" : "");
        }

        /// <summary>
        /// The file to open sessions from: an opset <see cref="GpuOpset"/> copy of a model exported at opset 22-24 whose
        /// layers are unchanged there, else <paramref name="modelPath"/> itself. Never throws.
        /// </summary>
        public static SessionModel ForSession(string modelPath)
        {
            string name = Path.GetFileName(modelPath);
            ModelScan scan;
            try { scan = Scan(modelPath); }
            catch (Exception ex)
            {
                return new(modelPath, modelPath, -1, false, $"Whales couldn't read the ONNX opset of {name}: {ex.Message}", null);
            }
            // At opset 21 or lower (nearly every model), or with no ai.onnx layers at all: nothing to do
            if ((scan.Opset >= 0 && scan.Opset <= GpuOpset) || scan.DefaultOpsetEntries == 0)
                return new(modelPath, modelPath, scan.Opset, false, null, null);

            SessionModel AsExported(string why) => new(modelPath, modelPath, scan.Opset, false,
                $"{name} is exported at ONNX opset {scan.Opset} and runs as exported, so some of its layers may run on the CPU: " +
                $"Whales can't run it as opset {GpuOpset} ({why}).", why);

            string? blocked = WhyNotRelabel(scan, GpuOpset);
            if (blocked != null) return AsExported(blocked);

            try
            {
                lock (Gate)
                {
                    string folder = CopyFolder(modelPath);
                    string copy = Path.Combine(folder, name);
                    if (File.Exists(Path.Combine(folder, RejectedFile)))
                        return AsExported($"its opset {GpuOpset} copy didn't load before");
                    if (!IsGoodCopy(copy, scan))
                    {
                        Directory.CreateDirectory(folder);
                        string temp = Path.Combine(folder, $"{name}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                        try
                        {
                            using (var source = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                            using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                                WriteWithOpset(source, target, GpuOpset, MaxCopyIrVersion);
                            if (!IsGoodCopy(temp, scan)) throw new InvalidDataException("the copy didn't read back the same");
                            File.Move(temp, copy, overwrite: true);
                        }
                        finally
                        {
                            try { File.Delete(temp); } catch { }
                        }
                    }
                    try { Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow); } catch { }
                    Prune(folder);
                    return new(modelPath, copy, scan.Opset, true,
                        $"{name} is exported at ONNX opset {scan.Opset}, newer than ONNX Runtime's GPU code covers. Its layers are the " +
                        $"same at opset {GpuOpset} (the newer opsets only added number types it doesn't use), so Whales runs it as " +
                        $"opset {GpuOpset} (a copy in opset-copies\\{Path.GetFileName(folder)}).", null);
                }
            }
            catch (Exception ex)
            {
                return AsExported($"its opset {GpuOpset} copy couldn't be made: {ex.Message}");
            }
        }

        /// <summary>What a session error from a copy says about the copy.</summary>
        internal enum CopyFailure
        {
            /// <summary>Not the file's fault (graphics memory, a driver reset, a missing DLL): the model as exported would fail too.</summary>
            Unrelated,
            /// <summary>The copy's file went missing or couldn't be opened (another Whales pruned it): try the model as exported.</summary>
            FileGone,
            /// <summary>ONNX Runtime refused the copy's graph (a type, shape or validation error): the copy may be at fault.</summary>
            Graph,
        }

        /// <summary>
        /// Sorts a session error from a copy. ONNX Runtime starts its messages with the error code ("[ErrorCode:...]", the
        /// code itself isn't public) and reports anything wrong with the file as "Load model from ... failed".
        /// </summary>
        public static CopyFailure Classify(Exception ex)
        {
            string text = ex.Message;
            if (ex is IOException or UnauthorizedAccessException ||
                text.Contains("[ErrorCode:NoSuchFile]", StringComparison.Ordinal) ||
                text.Contains("[ErrorCode:NoModel]", StringComparison.Ordinal))
                return CopyFailure.FileGone;
            if (text.Contains("Load model from", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("[ErrorCode:InvalidGraph]", StringComparison.Ordinal) ||
                text.Contains("[ErrorCode:InvalidProtobuf]", StringComparison.Ordinal) ||
                text.Contains("[ErrorCode:NotImplemented]", StringComparison.Ordinal) ||
                text.Contains("Type Error", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("ShapeInferenceError", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("TypeInferenceError", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("Could not find an implementation", StringComparison.OrdinalIgnoreCase))
                return CopyFailure.Graph;
            return CopyFailure.Unrelated;
        }

        /// <summary>
        /// The copy made for <paramref name="modelPath"/> didn't load although the model itself does: later loads in
        /// this build use the model as exported (the reason is kept next to the copy).
        /// </summary>
        public static void Reject(string modelPath, string reason)
        {
            try
            {
                lock (Gate)
                {
                    string folder = CopyFolder(modelPath);
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, RejectedFile), reason);
                    try { File.Delete(Path.Combine(folder, Path.GetFileName(modelPath))); } catch { }
                }
            }
            catch { }
        }

        /// <summary>One folder per model file version: its full path, size, write time and the copy's opset and format.</summary>
        private static string CopyFolder(string modelPath)
        {
            var file = new FileInfo(modelPath);
            string key = string.Join("|", Path.GetFullPath(modelPath).ToUpperInvariant(), file.Length,
                file.LastWriteTimeUtc.Ticks, GpuOpset, CopyFormat);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 6).ToLowerInvariant();
            return Path.Combine(CopyRoot, $"{Path.GetFileNameWithoutExtension(modelPath)}-{hash}");
        }

        /// <summary>The copy exists and reads back as the original model at <see cref="GpuOpset"/>, layer for layer.</summary>
        private static bool IsGoodCopy(string copyPath, ModelScan original)
        {
            if (!File.Exists(copyPath)) return false;
            ModelScan copy;
            try { copy = Scan(copyPath); }
            catch { return false; }
            return copy.Opset == GpuOpset && copy.DefaultOpsetEntries == 1 && copy.IrVersion == Math.Min(original.IrVersion, MaxCopyIrVersion) &&
                   copy.HasFunctions == original.HasFunctions && copy.HasExternalData == original.HasExternalData &&
                   copy.UsesNewTypes == original.UsesNewTypes && copy.Ops.Count == original.Ops.Count &&
                   copy.Ops.All(o => original.Ops.TryGetValue(o.Key, out var use) && use.Count == o.Value.Count &&
                                     use.CeilModeOn == o.Value.CeilModeOn && use.RoundMode == o.Value.RoundMode);
        }

        /// <summary>
        /// Keeps the <see cref="KeepCopies"/> most recently used copies, <paramref name="keep"/> and any used in the last
        /// hour (a session or CUDA graph of this run may open it again).
        /// </summary>
        private static void Prune(string keep)
        {
            try
            {
                string kept = Path.GetFullPath(keep).TrimEnd('\\');
                var recent = DateTime.UtcNow.AddHours(-1);
                var old = new DirectoryInfo(CopyRoot).GetDirectories()
                    .Where(d => !string.Equals(d.FullName.TrimEnd('\\'), kept, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(d => d.LastWriteTimeUtc)
                    .Skip(KeepCopies - 1)
                    .Where(d => d.LastWriteTimeUtc < recent);
                foreach (var dir in old)
                {
                    try { dir.Delete(recursive: true); } catch { }   // a copy another Whales has open stays
                }
            }
            catch { }
        }

        /// <summary>
        /// Copies a model with its ai.onnx opset entry set to <paramref name="opset"/> and its IR version lowered to
        /// <paramref name="maxIrVersion"/> if newer; every other byte is copied as it is (the entry keeps its place and
        /// its domain spelling).
        /// </summary>
        internal static void WriteWithOpset(Stream source, Stream target, long opset, long maxIrVersion)
        {
            var r = new Reader(source);
            long end = source.Length;
            int replaced = 0;
            var buffer = new byte[1 << 16];
            while (r.Position < end)
            {
                long start = r.Position;
                var (field, wire) = r.Tag();
                if (field == 1 && wire == 0)
                {
                    long ir = (long)r.Varint();
                    if (ir > maxIrVersion)
                    {
                        WriteVarint(target, (1 << 3) | 0);
                        WriteVarint(target, (ulong)maxIrVersion);
                        continue;
                    }
                }
                else if (field == 8 && wire == 2)
                {
                    long stop = r.MessageEnd(end);
                    var (domain, _) = ReadOpsetId(r, stop);
                    r.SeekTo(stop);
                    if (IsDefaultDomain(domain))
                    {
                        var entry = new MemoryStream();
                        if (domain.Length > 0)
                        {
                            byte[] text = Encoding.UTF8.GetBytes(domain);
                            WriteVarint(entry, (1 << 3) | 2);
                            WriteVarint(entry, (ulong)text.Length);
                            entry.Write(text);
                        }
                        WriteVarint(entry, (2 << 3) | 0);
                        WriteVarint(entry, (ulong)opset);
                        WriteVarint(target, (8 << 3) | 2);
                        WriteVarint(target, (ulong)entry.Length);
                        entry.WriteTo(target);
                        replaced++;
                        continue;
                    }
                }
                else r.Skip(wire, end);

                long stopAt = r.Position;
                source.Position = start;
                for (long left = stopAt - start; left > 0;)
                {
                    int n = source.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (n <= 0) throw new EndOfStreamException();
                    target.Write(buffer, 0, n);
                    left -= n;
                }
            }
            if (replaced != 1) throw new InvalidDataException($"the model has {replaced} ai.onnx opset entries");
        }

        private static void WriteVarint(Stream s, ulong value)
        {
            while (value >= 0x80)
            {
                s.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }
            s.WriteByte((byte)value);
        }

        #endregion Copy

        /// <summary>Protobuf wire reading over a seekable stream, every length checked against its message.</summary>
        private sealed class Reader
        {
            private readonly Stream _s;
            public Reader(Stream s) => _s = s;
            public long Position => _s.Position;

            public ulong Varint()
            {
                ulong result = 0;
                for (int shift = 0; shift < 64; shift += 7)
                {
                    int b = _s.ReadByte();
                    if (b < 0) throw new InvalidDataException("the file ends inside a number");
                    result |= (ulong)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) return result;
                }
                throw new InvalidDataException("a number is too long");
            }

            public (int Field, int Wire) Tag()
            {
                ulong tag = Varint();
                ulong field = tag >> 3;
                if (field == 0 || field > int.MaxValue) throw new InvalidDataException("a field number is invalid");
                return ((int)field, (int)(tag & 7));
            }

            /// <summary>A length-delimited field's length; the stream is then at its first byte.</summary>
            public long Length(long end)
            {
                ulong length = Varint();
                if (length > (ulong)Math.Max(0, end - _s.Position)) throw new InvalidDataException("a field runs past the end of its message");
                return (long)length;
            }

            /// <summary>Reads a length-delimited field's length and returns where the field ends (the length has to be
            /// read before the position is taken: it moves the position).</summary>
            public long MessageEnd(long end)
            {
                long length = Length(end);
                return _s.Position + length;
            }

            public void Skip(int wire, long end)
            {
                switch (wire)
                {
                    case 0: Varint(); break;
                    case 1: SeekTo(_s.Position + 8, end); break;
                    case 2: SeekTo(MessageEnd(end), end); break;
                    case 5: SeekTo(_s.Position + 4, end); break;
                    default: throw new InvalidDataException($"wire type {wire} isn't used by ONNX files");
                }
            }

            public void SeekTo(long position) => SeekTo(position, position);

            private void SeekTo(long position, long end)
            {
                if (position > end || position > _s.Length) throw new InvalidDataException("a field runs past the end of its message");
                _s.Position = position;
            }

            public string String(long end) => String(end, Length(end));

            public string String(long end, long length)
            {
                if (length > MaxStringBytes || length > end - _s.Position) throw new InvalidDataException("a name is too long");
                var bytes = new byte[length];
                _s.ReadExactly(bytes);
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }
}

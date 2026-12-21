using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace Whales2.Other
{
    /// <summary>
    /// Which CUDA major version an NVIDIA library was built for, when its file name doesn't say: cuDNN 9's CUDA 12 and
    /// CUDA 13 builds have the same file names and version numbers, and so do TensorRT 10's. Each build names the CUDA
    /// libraries it loads at run time (cuDNN: cublasLt64_13.dll; TensorRT: nvrtc64_130_0.dll), and those names sit in
    /// the DLL's .rdata section, so only that section is read (about 1 MB for cuDNN, 50 MB for nvinfer), once per file.
    /// </summary>
    internal static class CudaBuildOfDll
    {
        private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, int? Major)> Cache =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The CUDA major cudnn_adv64_9.dll in this folder was built for; null when it's missing, unreadable or doesn't say.</summary>
        public static int? Cudnn(string dir) => TryCudnn(dir, out int? major) ? major : null;

        /// <summary>
        /// False when cudnn_adv64_9.dll couldn't be read (missing, or locked, e.g. by an antivirus scan right after it was
        /// written: not cached, so the next check reads it again). True with null when it was read but names no CUDA build.
        /// </summary>
        public static bool TryCudnn(string dir, out int? major) => TryFind(Path.Combine(dir, "cudnn_adv64_9.dll"), "cublasLt64_", 2, out major);

        /// <summary>The CUDA major nvinfer_10.dll in this folder was built for; null when it's missing, unreadable or doesn't say.</summary>
        public static int? TensorRt(string dir) => TryFind(Path.Combine(dir, "nvinfer_10.dll"), "nvrtc64_", 3, out int? major) ? major : null;

        /// <summary>
        /// Finds "<paramref name="prefix"/>NN.dll" (or NNN_0.dll for nvrtc, <paramref name="digits"/> = 3) in the DLL's
        /// .rdata section and gives the CUDA major it names (12 for cublasLt64_12 and nvrtc64_120_0). Only finished reads
        /// are cached.
        /// </summary>
        private static bool TryFind(string path, string prefix, int digits, out int? major)
        {
            major = null;
            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists) return false;
            }
            catch { return false; }

            if (Cache.TryGetValue(path, out var hit) && hit.Length == info.Length && hit.Written == info.LastWriteTimeUtc)
            {
                major = hit.Major;
                return true;
            }
            try { major = Scan(path, Encoding.ASCII.GetBytes(prefix), digits); }
            catch { return false; }
            Cache[path] = (info.Length, info.LastWriteTimeUtc, major);
            return true;
        }

        private static int? Scan(string path, byte[] prefix, int digits)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            if (RdataSection(file) is not var (offset, size)) return null;

            // In 4 MB pieces, stopping at the first hit (a few MB in, for NVIDIA's DLLs). Each piece starts with the last
            // few bytes of the one before, so a name split across two pieces is still found.
            const int Piece = 4 << 20;
            int overlap = prefix.Length + digits;
            var buffer = new byte[Piece + overlap];
            int carried = 0;
            long left = size;
            file.Position = offset;
            while (left > 0)
            {
                int want = (int)Math.Min(Piece, left);
                file.ReadExactly(buffer, carried, want);
                left -= want;
                int length = carried + want;
                if (FindIn(buffer.AsSpan(0, length), prefix, digits) is int major) return major;
                carried = Math.Min(overlap, length);
                Array.Copy(buffer, length - carried, buffer, 0, carried);
            }
            return null;
        }

        private static int? FindIn(ReadOnlySpan<byte> data, byte[] prefix, int digits)
        {
            int at = 0;
            while (true)
            {
                int i = data[at..].IndexOf(prefix.AsSpan());
                if (i < 0) return null;
                int start = at + i + prefix.Length;
                if (start + digits > data.Length) return null;
                var tail = data.Slice(start, digits);
                bool numeric = true;
                foreach (byte b in tail) numeric &= b is >= (byte)'0' and <= (byte)'9';
                if (numeric)
                {
                    // "12" (cublasLt64_12.dll) or "120" (nvrtc64_120_0.dll): the first two digits are the major
                    int major = (tail[0] - '0') * 10 + (tail[1] - '0');
                    if (major >= 10) return major;
                }
                at = start;
            }
        }

        /// <summary>File offset and size of the .rdata section; null when the file isn't a PE image or has none.</summary>
        private static (long Offset, int Size)? RdataSection(FileStream file)
        {
            var header = new byte[4096];
            int read = file.Read(header, 0, header.Length);
            if (read < 0x40 || header[0] != 'M' || header[1] != 'Z') return null;
            int pe = BitConverter.ToInt32(header, 0x3C);
            if (pe < 0 || pe + 24 > read || header[pe] != 'P' || header[pe + 1] != 'E') return null;
            int sections = BitConverter.ToUInt16(header, pe + 6);
            int optional = BitConverter.ToUInt16(header, pe + 20);
            int table = pe + 24 + optional;
            for (int s = 0; s < sections && table + (s + 1) * 40 <= read; s++)
            {
                int entry = table + s * 40;
                string name = Encoding.ASCII.GetString(header, entry, 8).TrimEnd('\0');
                if (!name.Equals(".rdata", StringComparison.Ordinal)) continue;
                uint rawSize = BitConverter.ToUInt32(header, entry + 16);
                uint rawOffset = BitConverter.ToUInt32(header, entry + 20);
                // A bounded read: NVIDIA's largest (nvinfer_10.dll) is about 50 MB
                if (rawSize == 0 || rawSize > 256u << 20 || rawOffset + (long)rawSize > file.Length) return null;
                return (rawOffset, (int)rawSize);
            }
            return null;
        }
    }
}

using System.Text.RegularExpressions;
using Whales2.AILogic;

namespace Whales2.Other
{
    /// <summary>
    /// One TensorRT DLL as Whales downloads it: a GitHub release asset (a zip holding only the DLL, at its root) and the
    /// DLL itself, each with its exact size and SHA-256.
    /// </summary>
    internal sealed record TensorRtPackageFile(string Dll, long DllSize, string DllSha256, string Asset, long AssetSize, string AssetSha256)
    {
        /// <summary>"sm89", "ptx"... for a builder resource DLL; null for the core DLLs.</summary>
        public string? Arch => TensorRtPackage.ArchOf(Dll);
    }

    /// <summary>A graphics card as the TensorRT setup sees it: its compute capability and the builder resource it needs (null: TensorRT 10 can't use it, or the driver didn't say).</summary>
    internal sealed record TensorRtCard(string Name, ComputeCapability? Compute, string? Arch);

    /// <summary>What the cards on this PC need from the package. No files when none of them can use TensorRT 10.</summary>
    internal sealed record TensorRtCardPlan(IReadOnlyList<TensorRtPackageFile> Files, IReadOnlyList<TensorRtCard> Cards)
    {
        public long DownloadBytes => Files.Sum(f => f.AssetSize);
        public long DiskBytes => Files.Sum(f => f.DllSize);
    }

    /// <summary>
    /// NVIDIA's TensorRT runtime DLLs as Whales downloads them from its own GitHub release. NVIDIA's licence lets an
    /// application distribute TensorRT's runtime DLLs as part of it, for its own use only, so they go into Whales' own
    /// folder and only Whales loads them. Every file is pinned here; a download that doesn't match is never used.
    /// </summary>
    internal sealed class TensorRtPackage
    {
        public const string LicenceUrl = "https://docs.nvidia.com/deeplearning/tensorrt/latest/reference/sla.html";

        private static readonly Regex BuilderResource = new(@"^nvinfer_builder_resource_([a-z0-9]+)_10\.dll$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public TensorRtPackage(string version, string releaseTag, IReadOnlyList<TensorRtPackageFile> files)
        {
            Version = version;
            ReleaseTag = releaseTag;
            Files = files;
        }

        /// <summary>The TensorRT version of every file, e.g. "10.16.1.11".</summary>
        public string Version { get; }

        /// <summary>The GitHub release (a pre-release on Whales' repository) the assets belong to.</summary>
        public string ReleaseTag { get; }

        public IReadOnlyList<TensorRtPackageFile> Files { get; }

        /// <summary>What whales-tensorrt.json says the files came from.</summary>
        public string Source => "GitHub " + ReleaseTag;

        /// <summary>"10.16".</summary>
        public string ShortVersion => string.Join('.', Version.Split('.').Take(2));

        public Uri AssetUrl(TensorRtPackageFile file) =>
            new($"{AppInfo.RepoUrl}/releases/download/{Uri.EscapeDataString(ReleaseTag)}/{Uri.EscapeDataString(file.Asset)}");

        public TensorRtPackageFile? Find(string dll) =>
            Files.FirstOrDefault(f => f.Dll.Equals(dll, StringComparison.OrdinalIgnoreCase));

        // From manifest.json, written by the packaging script for NVIDIA's TensorRT-10.16.1.11.Windows.amd64.cuda-13.2
        // zip (its bin folder; the CUDA 13 build, which ONNX Runtime 1.32's CUDA 13 provider needs). Each asset is a zip
        // holding only its DLL, published on the GitHub pre-release tensorrt-10.16.1.11-cuda13 of Whales' repository.
        public static readonly TensorRtPackage Pinned = new("10.16.1.11", "tensorrt-10.16.1.11-cuda13", new TensorRtPackageFile[]
        {
            new("nvinfer_10.dll", 375812208, "856f4ddd776fba599600ebc5f3a9b21edca7aa9d41202cea5fc089ffa2e5f194",
                "nvinfer_10.dll.zip", 192830197, "71fd1f406aeee354f8c5d5c228f3efda16b06ed945b64693e54ca83361c5407a"),
            new("nvinfer_plugin_10.dll", 43440240, "18b5fe1424f73c27ccfed5d3925097ba04710484428f6e634aaefbbd27be73b5",
                "nvinfer_plugin_10.dll.zip", 16152046, "1f05e677808361382a5665f27105a1c4abe24d5ad962ab3cb9695824eff21881"),
            new("nvonnxparser_10.dll", 3268208, "e2f39c1d5ab7349fe853149a9494f6d3af5598b74ea9f7f39f46632869122935",
                "nvonnxparser_10.dll.zip", 1346791, "2f0fd42eb1bcbf3e994eed7024a1fec8b8ef9da6359b6f2bb80097276eed6cdc"),
            new("nvinfer_builder_resource_sm75_10.dll", 116075120, "79c7746f9a915c884acd3617c179664b0a217d0eed8c2f4fe851a5846de81c45",
                "nvinfer_builder_resource_sm75_10.dll.zip", 93903826, "b2015b8e66667953ee3558fd1ba190a47531796463eea020b9c39fdc7ca6c164"),
            new("nvinfer_builder_resource_sm80_10.dll", 186690160, "982d16c4acf0826c13602f2c4a8ffa38ef2acd97b6fd269d5f1d63cbeced354f",
                "nvinfer_builder_resource_sm80_10.dll.zip", 162348841, "c0aad3e1a6243e1ef529c83dbd364ac290a7e179afbaa44502a1571075dadf59"),
            new("nvinfer_builder_resource_sm86_10.dll", 176011888, "c3efe296b526377ab144e762c79dac436f977a910d9d5196024b7f21199cb467",
                "nvinfer_builder_resource_sm86_10.dll.zip", 151838763, "fc54f1d28d8873601b25806190c4da25c1cef9c23ae4199f55f3cc7f6c1dbdb7"),
            new("nvinfer_builder_resource_sm89_10.dll", 185069168, "ad22af761831fb1470a242beeb78da77bc0214ed75b931d9c3e3df2a9cd51aac",
                "nvinfer_builder_resource_sm89_10.dll.zip", 160627890, "a39ca7ae88eb9c04e6edfebdedebd90d32fb0458bf3940eab129217f86d16ba0"),
            new("nvinfer_builder_resource_sm90_10.dll", 453921904, "27b7e118ed6bd1073d71f24f6eead0187fe9485f67b03bd7fd6b6d7243001da1",
                "nvinfer_builder_resource_sm90_10.dll.zip", 425282598, "f3d05d47a8754327d7902b6742d54ae58c2ed41695017c5673e9c36e0ccefa58"),
            new("nvinfer_builder_resource_sm100_10.dll", 282830960, "403e6685d0b42db300c6d0255f3788bffc0655a393fffb6fd3eaaa98de0a8d74",
                "nvinfer_builder_resource_sm100_10.dll.zip", 255896245, "d7d12d54a089e5ff7dacd02742452dc620614c7e183724ea880d8735517aea95"),
            new("nvinfer_builder_resource_sm120_10.dll", 262017136, "a410c0be6be24bc2ade5343e976cfba0cbdab14c7ebf547516316e51d77f0400",
                "nvinfer_builder_resource_sm120_10.dll.zip", 234987446, "af3fd4fd737d69f504aa4d33a1109e2da9a979a3b465faf9c018e4359f01e726"),
            new("nvinfer_builder_resource_ptx_10.dll", 241134192, "8151a4e4bef32d27ad65745409db2de565f8c0bf96cd5100063d29973c0cf9c9",
                "nvinfer_builder_resource_ptx_10.dll.zip", 215941019, "af78a5ad37732b00e83732dead829db8155e6a1c1dc7a0284a162362d886a25f"),
        });

        /// <summary>The builder resource for a compute capability; null below 7.5, which TensorRT 10 doesn't support.</summary>
        public static string? ArchFor(ComputeCapability compute) => (compute.Major, compute.Minor) switch
        {
            var (major, minor) when major < 7 || (major == 7 && minor < 5) => null,
            (7, 5) => "sm75",
            (8, 0) => "sm80",
            (8, 6) or (8, 7) => "sm86",
            (8, 9) => "sm89",
            (9, 0) => "sm90",
            (10, _) => "sm100",
            (12, _) => "sm120",
            _ => "ptx"
        };

        /// <summary>"sm89" for nvinfer_builder_resource_sm89_10.dll; null for any other name.</summary>
        public static string? ArchOf(string dll)
        {
            var match = BuilderResource.Match(dll);
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }

        /// <summary>
        /// The files the cards need: the core DLLs and one builder resource per architecture (every card's, so switching
        /// the Graphics card keeps working). Cards TensorRT 10 can't use, or whose compute capability is unknown, add nothing.
        /// </summary>
        public TensorRtCardPlan PlanFor(IEnumerable<(string Name, ComputeCapability? Compute)> cards)
        {
            var list = cards.Select(c => new TensorRtCard(c.Name, c.Compute, c.Compute is { } compute ? ArchFor(compute) : null)).ToList();
            var archs = list.Where(c => c.Arch != null).Select(c => c.Arch!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var files = archs.Count == 0
                ? new List<TensorRtPackageFile>()
                : Files.Where(f => f.Arch is not { } arch || archs.Contains(arch)).ToList();
            return new TensorRtCardPlan(files, list);
        }
    }
}

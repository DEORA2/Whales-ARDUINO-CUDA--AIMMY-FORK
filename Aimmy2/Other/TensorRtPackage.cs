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

        // From manifest.json, written by the packaging script for NVIDIA's TensorRT-10.16.1.11.Windows.amd64.cuda-12.9
        // zip (its bin folder; every DLL Authenticode-signed "NVIDIA Corporation"). Each asset is a zip holding only its
        // DLL, published on the GitHub pre-release tensorrt-10.16.1.11 of Whales' repository.
        public static readonly TensorRtPackage Pinned = new("10.16.1.11", "tensorrt-10.16.1.11", new TensorRtPackageFile[]
        {
            new("nvinfer_10.dll", 414579824, "8760df9f4591a7da50bffc12920c745a5efb16aaf603dc33e44ef67dba0b171d",
                "nvinfer_10.dll.zip", 210026097, "fd50956feed295e5b1a684073ed4e05162908b8f017060ca4dc0b03be48489db"),
            new("nvinfer_plugin_10.dll", 48430192, "4a848f437b735960516eebb5158df517e3829775b5802a1537ba942a17bd3923",
                "nvinfer_plugin_10.dll.zip", 17900779, "d32eb39bdc3af6c49b9d8ca63a0295a1e842d5dfd9d8bc6c7e2166baadaa9aa8"),
            new("nvonnxparser_10.dll", 3268208, "1fb85c875bb5f6eb27d22d211aac6b29eb4e2678fd699ce71decce813df9f3ac",
                "nvonnxparser_10.dll.zip", 1346807, "e4985935cdcec619ca4a9bda64b60550a61716d7821e923f25fec0f2489d717c"),
            new("nvinfer_builder_resource_sm75_10.dll", 165661808, "311a46a11029b1ee7e451237d70fd04963a8e552268529bb90654db8660e7094",
                "nvinfer_builder_resource_sm75_10.dll.zip", 103824994, "a0bc2929ca2afe33c3be35902ee52e336a1520cda28e599cdccbb6d1b4633b3c"),
            new("nvinfer_builder_resource_sm80_10.dll", 264855664, "5d848745cb4891154831eedf4105c25d4469f47a0db89f1939b991ac4e6dfb28",
                "nvinfer_builder_resource_sm80_10.dll.zip", 177626406, "33a019bfc3c10d5fec0a110e61a3e18df1ff34b13fa766e42c291a3f8ea9a5d8"),
            new("nvinfer_builder_resource_sm86_10.dll", 249851504, "a571c968f39ac1c000432a5855f67bf28e160091c25c3c61d97d1e54071148a7",
                "nvinfer_builder_resource_sm86_10.dll.zip", 165270607, "2cc4161bcabff7e26119a5c0f5e77f3403625fd123beab28a54a857dd68abe97"),
            new("nvinfer_builder_resource_sm89_10.dll", 262510192, "7c37d60cd328baa0340bb8c711ce7dd3c14a80f6cb26f8a7e5bc2a56abc0aa01",
                "nvinfer_builder_resource_sm89_10.dll.zip", 175013057, "4635c964815f15afbf0d51fb704d8c91c322aa47193ffde9c2b44fef777731ea"),
            new("nvinfer_builder_resource_sm90_10.dll", 670116976, "cfc069d0420333f7189a67f3f0e0803e214133f1f9bd90d2f074bbd6950b0df2",
                "nvinfer_builder_resource_sm90_10.dll.zip", 498462007, "cc200a941b61211f38f0c240099f0cd9d53bc3a7ae6ac424bc5801a0b194a425"),
            new("nvinfer_builder_resource_sm100_10.dll", 424997488, "7a21572d9293ad5608b1e58d9af0e6a8deb8fa88d170fa1fdc1fba49b3e69aad",
                "nvinfer_builder_resource_sm100_10.dll.zip", 295848830, "e4688246cdc596ab8b1fa34fa9e76475dd37db98201ee2fbe5689abcf608bdec"),
            new("nvinfer_builder_resource_sm120_10.dll", 389793392, "d1babe2c61a220c8b0b7c1d459f12800c1ffe03ac8fe5d0596fe7942f1ab09e2",
                "nvinfer_builder_resource_sm120_10.dll.zip", 267836024, "2886cd26b3f4aa87c35aad1263f4001d52ab5aa8df6e3605517abdd9fa57c86b"),
            new("nvinfer_builder_resource_ptx_10.dll", 498070128, "f4ee4e8746a3aa8082da0870e86294f552fee658b8d8656cae0e9f51b3ffc7ed",
                "nvinfer_builder_resource_ptx_10.dll.zip", 292891628, "abe2b6e733290809511820f2243507f8ef66756734b1c71397cc6ae63b31bd69"),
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

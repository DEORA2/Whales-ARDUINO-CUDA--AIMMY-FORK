using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    /// <summary>A file attached to a GitHub release. <see cref="Digest"/> is GitHub's "sha256:&lt;hex&gt;" when it gives one.</summary>
    public record ReleaseAsset(string Name, string Url, long Size, string? Digest = null);

    /// <summary>What to download to install one build of a release.</summary>
    /// <param name="Build">"CUDA" or "DirectML".</param>
    /// <param name="AppOnly">The small zip without the ONNX Runtime files (only for the installed build when its ONNX Runtime matches).</param>
    public sealed record BuildDownload(string Build, ReleaseAsset Asset, bool AppOnly);

    /// <summary>
    /// The zips of a release, by build. Every release has, for each build, a full zip and an app-only zip without the
    /// ONNX Runtime native files (they are large and rarely change):
    ///   CUDA:     Whales-v{version}-Debug-x64.zip           Whales-v{version}-app-only-ort{onnxruntime}.zip
    ///   DirectML: Whales-v{version}-DirectML-Debug-x64.zip  Whales-v{version}-DirectML-app-only-ort{onnxruntime}.zip
    /// The CUDA names are the ones releases have always used, so updaters from before the DirectML build (v2.5.8 to
    /// v2.6.2) keep finding the CUDA zips: they take the app-only zip whose ONNX Runtime version matches theirs, else
    /// the first full zip in the list, and GitHub lists files by name, so "-Debug-x64.zip" comes before "-DirectML-".
    /// </summary>
    public static class ReleaseBuilds
    {
        public const string Cuda = "CUDA";
        public const string DirectML = "DirectML";
        public static readonly string[] All = { Cuda, DirectML };

        private static readonly Regex AppOnlyName =
            new(@"-app-only-ort(?<ort>\d+(?:\.\d+)+)\.zip$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string BuildOf(string assetName) =>
            assetName.Contains("-DirectML-", StringComparison.OrdinalIgnoreCase) ? DirectML : Cuda;

        public static bool IsZip(string assetName) => assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        /// <summary>The ONNX Runtime version in an app-only zip's name, or null when it isn't an app-only zip.</summary>
        public static string? AppOnlyOrt(string assetName)
        {
            var match = AppOnlyName.Match(assetName);
            return match.Success ? match.Groups["ort"].Value : null;
        }

        /// <summary>
        /// The zip to download for <paramref name="build"/>: its app-only zip when that build is the installed one and
        /// the app-only zip was made for the installed ONNX Runtime, otherwise its full zip. Null when the release
        /// doesn't have that build.
        /// </summary>
        public static BuildDownload? Choose(IReadOnlyList<ReleaseAsset> assets, string build, string installedBuild, string? installedOrt)
        {
            var mine = assets.Where(a => IsZip(a.Name) && BuildOf(a.Name) == build && a.Size > 0 && Uri.TryCreate(a.Url, UriKind.Absolute, out _)).ToList();

            if (build == installedBuild && installedOrt != null)
            {
                var appOnly = mine.FirstOrDefault(a => AppOnlyOrt(a.Name) == installedOrt);
                if (appOnly != null) return new BuildDownload(build, appOnly, AppOnly: true);
            }

            var full = mine.FirstOrDefault(a => AppOnlyOrt(a.Name) == null);
            return full == null ? null : new BuildDownload(build, full, AppOnly: false);
        }

        /// <summary>
        /// "1.23.20251021.3.a83fc4d" becomes "1.23.20251021.3". Four parts at most, because the commit hash at the end
        /// can start with a digit ("1.23.20250926.7.0b2c4ac"). Make-Release.ps1 names the app-only zips the same way.
        /// </summary>
        public static string? NormalizeOrtVersion(string? version)
        {
            if (string.IsNullOrWhiteSpace(version)) return null;
            var match = Regex.Match(version, @"^\d+(?:\.\d+){0,3}");
            return match.Success ? match.Value : null;
        }

        /// <summary>GitHub's "sha256:&lt;64 hex&gt;" as lowercase hex, or null when it isn't one.</summary>
        public static string? Sha256FromDigest(string? digest)
        {
            if (digest == null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) return null;
            string hex = digest[7..].Trim().ToLowerInvariant();
            return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex : null;
        }

        public static async Task<string> Sha256OfFileAsync(string path, CancellationToken token)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
        }

        private const string NativeDir = @"runtimes\win-x64\native";

        /// <summary>
        /// Which build an unpacked full zip (or an install folder) is, from its ONNX Runtime files: the CUDA provider
        /// DLL means CUDA, DirectML.dll next to the exe means DirectML. Null when it has neither.
        /// </summary>
        public static string? BuildInFolder(string folder)
        {
            if (File.Exists(Path.Combine(folder, NativeDir, "onnxruntime_providers_cuda.dll"))) return Cuda;
            if (File.Exists(Path.Combine(folder, "DirectML.dll"))) return DirectML;
            return null;
        }

        /// <summary>
        /// Files of the installed build's ONNX Runtime that the new build doesn't have, to delete when switching
        /// builds (e.g. the 330 MB CUDA provider DLL after switching to DirectML, or DirectML.dll after switching to
        /// CUDA). Only looks at the ONNX Runtime native folder and the ONNX Runtime / DirectML DLLs next to the exe,
        /// never at models, configs or anything else. Paths are relative to the app folder.
        /// </summary>
        public static List<string> StaleOnSwitch(string appDir, string newDir)
        {
            var stale = new List<string>();

            string oldNative = Path.Combine(appDir, NativeDir), newNative = Path.Combine(newDir, NativeDir);
            if (Directory.Exists(oldNative))
                foreach (var file in Directory.GetFiles(oldNative, "onnxruntime*"))
                {
                    // Only ONNX Runtime's own files: people sometimes drop NVIDIA DLLs in this folder too
                    string name = Path.GetFileName(file);
                    if (!File.Exists(Path.Combine(newNative, name))) stale.Add(Path.Combine(NativeDir, name));
                }

            foreach (var pattern in new[] { "onnxruntime*.dll", "DirectML*.dll", "DirectML*.pdb" })
                foreach (var file in Directory.GetFiles(appDir, pattern))
                {
                    string name = Path.GetFileName(file);
                    if (!File.Exists(Path.Combine(newDir, name))) stale.Add(name);
                }

            return stale;
        }
    }
}

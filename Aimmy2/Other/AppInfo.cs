using System.Reflection;

namespace Whales2.Other
{
    /// <summary>Where this build comes from: its version (from the project's Version) and its GitHub repository.</summary>
    internal static class AppInfo
    {
        public const string RepoOwner = "DEORA2";
        // Renamed from AIMMY-2.5.0-ARDUINO-CUDA; builds up to v2.6.0 still reach it through GitHub's redirect
        public const string RepoName = "Whales-ARDUINO-CUDA--AIMMY-FORK";
        public const string RepoUrl = "https://github.com/" + RepoOwner + "/" + RepoName;

        /// <summary>Version as "major.minor.build", e.g. "2.5.5".</summary>
        public static string Version { get; } =
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

        /// <summary>Which ONNX Runtime this build runs the model with: "CUDA" or "DirectML" (project property WhalesBuild).</summary>
#if WHALES_DIRECTML
        public const string Build = "DirectML";
#else
        public const string Build = "CUDA";
#endif
        public static bool IsDirectML => Build == "DirectML";

        public static string ReleaseUrl(string version) => $"{RepoUrl}/releases/tag/v{version.TrimStart('v', 'V')}";

        // The Aimmy Models / Aimmy Configs tabs come from Aimmy's repository. The list and the downloads both use this
        // repository and branch, so they can't point at different places.
        public const string AimmyRepo = "Babyhamsta/Aimmy";
        public const string AimmyBranch = "Aimmy-V2";

        /// <summary>GitHub contents API listing of a folder ("models" or "configs").</summary>
        public static string AimmyListUrl(string folder) =>
            $"https://api.github.com/repos/{AimmyRepo}/contents/{folder}?ref={AimmyBranch}";

        /// <summary>Direct download of one file from that folder.</summary>
        public static string AimmyFileUrl(string folder, string fileName) =>
            $"https://raw.githubusercontent.com/{AimmyRepo}/{AimmyBranch}/{folder}/{Uri.EscapeDataString(fileName)}";
    }
}

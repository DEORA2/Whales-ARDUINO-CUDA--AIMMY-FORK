using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace Whales2.Other
{
    internal enum TensorRtStep { Preparing, Downloading, Checking, Unpacking, Done }

    /// <summary>
    /// Progress of the automatic TensorRT setup. Bytes are downloaded bytes across all files to download; the counts
    /// are files checked and unpacked so far of <see cref="FileCount"/>; <see cref="Overall"/> is 0..1.
    /// </summary>
    internal sealed record TensorRtProgress(TensorRtStep Step, string File, long BytesDone, long BytesTotal, double BytesPerSecond,
        int FilesChecked, int FilesUnpacked, int FileCount, double Overall);

    /// <summary>
    /// The automatic TensorRT setup. Each file not already in Whales' folder with its pinned size and SHA-256 is
    /// downloaded from the package's GitHub release (GitHub hosts only, every redirect checked) to a .part file, which
    /// must have the pinned size and SHA-256; the one DLL in it is unpacked to a .partial file, which must have the DLL's
    /// pinned size and SHA-256 too, and only then moved into place. Anything that doesn't match is deleted and the setup
    /// stops with a plain message (thrown). Finally other TensorRT DLLs in the folder are removed and whales-tensorrt.json
    /// is written.
    /// </summary>
    internal sealed class TensorRtDownloader : IDisposable
    {
        private const long SpaceMargin = 200_000_000;

        private readonly TensorRtPackage package;
        private readonly GitHubDownloadClient http;

        /// <param name="handler">For tests; it must not follow redirects itself.</param>
        /// <param name="stallTimeout">For tests; 30 seconds when not given.</param>
        public TensorRtDownloader(TensorRtPackage package, HttpMessageHandler? handler = null, TimeSpan? stallTimeout = null)
        {
            this.package = package;
            http = new GitHubDownloadClient(handler, stallTimeout);
        }

        /// <summary>Free bytes on the drive of Whales' folder. Settable for tests.</summary>
        public Func<long> FreeSpace { get; init; } = TensorRtSetup.FreeSpace;

        public void Dispose() => http.Dispose();

        private static string DownloadDir => Path.Combine(TensorRtSetup.InstallRoot, "downloads");

        /// <summary>Bytes needed on the drive to set these files up: their downloads and the DLLs, plus a margin.</summary>
        public static long SpaceNeeded(IReadOnlyCollection<TensorRtPackageFile> files) =>
            files.Count == 0 ? 0 : files.Sum(f => f.AssetSize + f.DllSize) + SpaceMargin;

        /// <summary>The files that aren't in Whales' folder with their pinned size (a quick look; the setup hashes every file).</summary>
        public static List<TensorRtPackageFile> Missing(IEnumerable<TensorRtPackageFile> files) =>
            files.Where(f => TensorRtSetup.FileLength(Path.Combine(TensorRtSetup.InstallBin, f.Dll)) != f.DllSize).ToList();

        /// <summary>Sets up <paramref name="needed"/> (the core DLLs and the cards' builder resources). Throws when it can't.</summary>
        public async Task InstallAsync(IReadOnlyList<TensorRtPackageFile> needed, IProgress<TensorRtProgress>? progress, CancellationToken ct)
        {
            if (needed.Count == 0 || package.Files.Where(f => f.Arch == null).Any(core => !needed.Contains(core)))
                throw new ArgumentException("The core TensorRT DLLs must be part of the setup.", nameof(needed));
            foreach (var f in needed)
            {
                if (!package.Files.Contains(f) || !IsPlainName(f.Dll, ".dll") || !IsPlainName(f.Asset, ".zip"))
                    throw new ArgumentException($"{f.Dll} isn't a file of TensorRT {package.Version}.", nameof(needed));
            }

            string bin = TensorRtSetup.InstallBin;
            Directory.CreateDirectory(bin);
            Directory.CreateDirectory(DownloadDir);
            DeleteLeftovers();

            // Files already there with the pinned size and SHA-256 are kept (also other cards' builder resources)
            progress?.Report(new TensorRtProgress(TensorRtStep.Preparing, "", 0, 0, 0, 0, 0, 0, 0));
            var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in package.Files)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.Combine(bin, f.Dll);
                if (TensorRtSetup.FileLength(path) != f.DllSize) continue;
                try
                {
                    if (string.Equals(await TensorRtSetup.Sha256OfFileAsync(path, ct), f.DllSha256, StringComparison.OrdinalIgnoreCase))
                        verified.Add(f.Dll);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            var todo = needed.Distinct().Where(f => !verified.Contains(f.Dll)).ToList();

            long need = SpaceNeeded(todo), free = FreeSpace();
            if (free < need)
                throw new IOException($"Setting up TensorRT needs about {CudaSetup.Mb(need)} free on the drive of {TensorRtSetup.InstallRoot}, " +
                                      $"and it has {CudaSetup.Mb(free)}. Free some space and try again.");

            // A record of anything else (a copied folder, another package) stops vouching for the folder once it changes
            bool keepRecord = TensorRtSetup.ReadRecord()?.Source == package.Source;
            void BeforeChange()
            {
                if (keepRecord) return;
                TensorRtSetup.DeleteRecord();
                keepRecord = true;
            }
            void Place(string temp, string target, string dll)
            {
                if (keepRecord) { TensorRtSetup.MoveIntoPlace(temp, target, dll); return; }
                TensorRtSetup.MoveFirstIntoPlace(temp, target, dll);
                keepRecord = true;
            }

            long totalBytes = todo.Sum(f => f.AssetSize), totalDll = todo.Sum(f => f.DllSize);
            long downloaded = 0, unpacked = 0;
            int checkedFiles = 0, unpackedFiles = 0;
            // Downloading takes most of the time; checking and unpacking are local
            double Overall(long down, long unpackedBytes) =>
                todo.Count == 0 ? 1 : Math.Clamp(0.85 * down / Math.Max(1, totalBytes) + 0.15 * unpackedBytes / Math.Max(1, totalDll), 0, 1);

            foreach (var f in todo)
            {
                long before = downloaded;
                string zip = await DownloadAsync(f,
                    (got, speed) => progress?.Report(new TensorRtProgress(TensorRtStep.Downloading, f.Asset, before + got, totalBytes, speed,
                        checkedFiles, unpackedFiles, todo.Count, Overall(before + got, unpacked))),
                    () => progress?.Report(new TensorRtProgress(TensorRtStep.Checking, f.Asset, before + f.AssetSize, totalBytes, 0,
                        checkedFiles, unpackedFiles, todo.Count, Overall(before + f.AssetSize, unpacked))),
                    ct);
                downloaded += f.AssetSize;
                checkedFiles++;
                try
                {
                    long unpackedBefore = unpacked;
                    await Task.Run(() => Extract(f, zip,
                        got => progress?.Report(new TensorRtProgress(TensorRtStep.Unpacking, f.Dll, downloaded, totalBytes, 0,
                            checkedFiles, unpackedFiles, todo.Count, Overall(downloaded, unpackedBefore + got))),
                        Place, ct), ct);
                }
                finally
                {
                    TensorRtSetup.TryDelete(zip);
                }
                unpacked += f.DllSize;
                unpackedFiles++;
                verified.Add(f.Dll);
            }

            BeforeChange();
            TensorRtSetup.DeleteStrays(verified);
            TensorRtSetup.WriteRecord(package.Version, package.Source, null,
                package.Files.Where(f => verified.Contains(f.Dll)).Select(f => (f.Dll, f.DllSize, f.DllSha256)));
            try { if (!Directory.EnumerateFileSystemEntries(DownloadDir).Any()) Directory.Delete(DownloadDir); } catch { }
            progress?.Report(new TensorRtProgress(TensorRtStep.Done, "", totalBytes, totalBytes, 0, todo.Count, todo.Count, todo.Count, 1));
        }

        /// <summary>Downloads one asset to a .part file and checks its size and SHA-256. Returns the checked zip.</summary>
        private async Task<string> DownloadAsync(TensorRtPackageFile f, Action<long, double> report, Action checking, CancellationToken ct)
        {
            string part = Path.Combine(DownloadDir, f.Asset + ".part");
            string zip = Path.Combine(DownloadDir, f.Asset);
            try
            {
                report(0, 0);
                using var response = await http.GetAsync(package.AssetUrl(f), ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new InvalidDataException($"{f.Asset} isn't on Whales' GitHub (release {package.ReleaseTag}). Try again later, or use a TensorRT folder you downloaded.");
                if (!response.IsSuccessStatusCode)
                    throw new IOException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for {f.Asset}.");
                if (response.Content.Headers.ContentLength is long sent && sent != f.AssetSize)
                    throw new InvalidDataException($"GitHub is sending {sent:N0} bytes for {f.Asset}, but Whales expects {f.AssetSize:N0}, so it wasn't downloaded.");

                long got = 0;
                double speed = 0;
                await using (var body = await response.Content.ReadAsStreamAsync(ct))
                await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    var buffer = new byte[1 << 16];
                    var clock = Stopwatch.StartNew();
                    long windowStart = 0;
                    double windowTime = 0, lastReport = -1;
                    while (true)
                    {
                        int read;
                        try
                        {
                            read = await http.ReadAsync(body, buffer, ct);
                        }
                        catch (TimeoutException) when (!ct.IsCancellationRequested)
                        {
                            throw new IOException($"The download of {f.Asset} stopped for {http.StallTimeout.TotalSeconds:0} seconds. Check your internet connection and try again.");
                        }
                        // A connection reset or a body that ends early (HttpIOException is an IOException too)
                        catch (IOException) when (!ct.IsCancellationRequested)
                        {
                            throw new IOException($"The download of {f.Asset} was cut off. Check your internet connection and try again.");
                        }
                        if (read == 0) break;

                        got += read;
                        if (got > f.AssetSize)
                            throw new InvalidDataException($"GitHub sent more than {f.AssetSize:N0} bytes for {f.Asset}, so it wasn't used.");
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);

                        double now = clock.Elapsed.TotalSeconds;
                        if (now - windowTime >= 1)
                        {
                            double rate = (got - windowStart) / (now - windowTime);
                            speed = speed == 0 ? rate : speed * 0.6 + rate * 0.4;
                            windowStart = got;
                            windowTime = now;
                        }
                        if (now - lastReport >= 0.1)
                        {
                            report(got, speed);
                            lastReport = now;
                        }
                    }
                }
                if (got != f.AssetSize)
                    throw new InvalidDataException($"The download of {f.Asset} is {got:N0} bytes, but Whales expects {f.AssetSize:N0}. Try again.");
                report(got, speed);

                checking();
                if (!string.Equals(await TensorRtSetup.Sha256OfFileAsync(part, ct), f.AssetSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{f.Asset} doesn't match the SHA-256 checksum built into Whales, so it was deleted. Try again.");
                File.Move(part, zip, overwrite: true);
                return zip;
            }
            // Stopping can also surface as an IOException from the aborted connection
            catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                throw new OperationCanceledException(ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == null)
            {
                throw new IOException($"Couldn't reach GitHub for {f.Asset}. Check your internet connection.", ex);
            }
            finally
            {
                TensorRtSetup.TryDelete(part);
            }
        }

        /// <summary>
        /// Unpacks the DLL from a checked zip that must hold exactly that one file at its root, through a .partial file
        /// that must have the DLL's pinned size and SHA-256, then moves it into Whales' folder.
        /// </summary>
        private static void Extract(TensorRtPackageFile f, string zip, Action<long> report, Action<string, string, string> place, CancellationToken ct)
        {
            string target = Path.Combine(TensorRtSetup.InstallBin, f.Dll);
            string temp = target + ".partial";
            try
            {
                ZipArchive archive;
                try { archive = ZipFile.OpenRead(zip); }
                catch (InvalidDataException) { throw new InvalidDataException($"{f.Asset} isn't a zip Whales can read, so it wasn't used."); }
                using (archive)
                {
                    if (archive.Entries.Count != 1 || archive.Entries[0].FullName != f.Dll)
                    {
                        string holds = archive.Entries.Count == 1 ? $"\"{DownloadRules.Clean(archive.Entries[0].FullName, 80)}\"" : $"{archive.Entries.Count} entries";
                        throw new InvalidDataException($"{f.Asset} should hold only {f.Dll}, but it holds {holds}, so it wasn't used.");
                    }
                    var entry = archive.Entries[0];
                    if (entry.Length != f.DllSize)
                        throw new InvalidDataException($"{f.Dll} in {f.Asset} isn't the size Whales expects, so it wasn't used.");

                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long written = 0;
                    using (var input = entry.Open())
                    using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        var buffer = new byte[1 << 20];
                        long lastReport = 0;
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            written += read;
                            if (written > f.DllSize)
                                throw new InvalidDataException($"{f.Dll} in {f.Asset} is bigger than Whales expects, so it wasn't used.");
                            sha.AppendData(buffer, 0, read);
                            output.Write(buffer, 0, read);
                            if (written - lastReport >= 8_000_000)
                            {
                                report(written);
                                lastReport = written;
                            }
                        }
                    }
                    if (written != f.DllSize || !string.Equals(Convert.ToHexString(sha.GetHashAndReset()), f.DllSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"{f.Dll} doesn't match the size and SHA-256 built into Whales, so it wasn't used.");
                }
                ct.ThrowIfCancellationRequested();
                place(temp, target, f.Dll);
                report(f.DllSize);
            }
            finally
            {
                TensorRtSetup.TryDelete(temp);
            }
        }

        /// <summary>Downloads and .partial files from a setup that was stopped (Whales closed halfway).</summary>
        private static void DeleteLeftovers()
        {
            try
            {
                foreach (var file in Directory.GetFiles(DownloadDir))
                    if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        TensorRtSetup.TryDelete(file);
                foreach (var file in Directory.GetFiles(TensorRtSetup.InstallBin, "*.partial"))
                    TensorRtSetup.TryDelete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static bool IsPlainName(string name, string extension) =>
            DownloadRules.IsSafeFileName(name) && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }
}

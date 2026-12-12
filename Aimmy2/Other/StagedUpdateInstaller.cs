using Whales2.Other;
using System.Diagnostics;
using System.IO;

namespace Other
{
    /// <summary>What start-up does after looking at the update kept for later.</summary>
    internal enum StagedStart
    {
        /// <summary>Nothing to install now: open Whales.</summary>
        OpenWhales,
        /// <summary>Its install script was started: exit now, the script starts Whales again.</summary>
        Installing,
        /// <summary>
        /// Another Whales, or the script it started, is installing it right now: exit at once, as a Whales that's
        /// running holds the files the install replaces. Whales is started again when the install is done.
        /// </summary>
        InstallUnderWay
    }

    /// <summary>
    /// One install from a Whales folder's stage at a time, across Whales processes: a lock file next to the stage,
    /// taken before the stage is checked and unpacked. Once a script was started it's kept until this process exits
    /// (Windows lets go of it then); otherwise it's released straight away.
    /// </summary>
    internal static class StageLock
    {
        private static FileStream? _held;
        private static string? _heldPath;

        public static bool IsHeld => _held != null;

        /// <summary>Takes the lock for this Whales folder's stage; false when another Whales has it.</summary>
        public static bool TryTake(string appDir)
        {
            string path = StagedUpdate.LockFor(appDir);
            if (_held != null && string.Equals(_heldPath, path, StringComparison.OrdinalIgnoreCase)) return true;
            Release();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                _held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                _heldPath = path;
                return true;
            }
            catch
            {
                return false;   // another Whales has it open
            }
        }

        public static void Release()
        {
            try { _held?.Dispose(); } catch { }
            _held = null;
            _heldPath = null;
        }
    }

    /// <summary>
    /// Installs the update kept by "Install when I close Whales" (Other/StagedUpdate.cs): as Whales closes, or first
    /// thing at the next start when Whales was ended without closing normally. Both check the stage again (the zip
    /// is re-hashed), unpack it next to the zip and start UpdateManager's install script, which removes the stage
    /// once it has copied the files. A running Whales holds the files the script replaces, so nothing is installed
    /// while another Whales from the same folder is open, and a Whales opened while an install is under way closes
    /// again at once and is started when it's done.
    /// </summary>
    internal static class StagedUpdateInstaller
    {
        /// <summary>
        /// Counts the attempt, unpacks the kept zip and works out what a switch leaves behind. Returns the folder to
        /// copy over the app, the files to delete and the manifest as saved for this attempt.
        /// </summary>
        public static (string Source, List<string> Stale, StagedUpdateManifest Attempt) Prepare(string stageDir, StagedUpdateManifest manifest)
        {
            string appDir = UpdateManager.AppDir;
            // The script deletes the stage folder after copying: it must never hold the app
            if (StagedUpdate.IsSameOrInside(appDir, stageDir))
                throw new InvalidOperationException("The update folder holds the Whales folder, so it can't be used.");

            var attempt = manifest with
            {
                Attempts = manifest.Attempts + 1, LastAttemptUtc = DateTime.UtcNow, LastAttemptPid = Environment.ProcessId,
                ScriptPid = null, ScriptStartedUtc = null
            };
            StagedUpdate.Save(stageDir, attempt);
            string source = UpdateManager.Unpack(StagedUpdate.ZipIn(stageDir), StagedUpdate.FilesIn(stageDir), manifest.ToDownload());
            var stale = manifest.IsSwitch ? ReleaseBuilds.StaleOnSwitch(appDir, source) : new List<string>();
            return (source, stale, attempt);
        }

        /// <summary>
        /// Starts the install script for a prepared stage and notes its process in the manifest, so a Whales opened
        /// while it copies can tell. <paramref name="restart"/>: the script starts Whales again (otherwise only when a
        /// Whales opened meanwhile asked for it). Doesn't close Whales.
        /// </summary>
        public static void StartScript(string stageDir, StagedUpdateManifest attempt, string source, IReadOnlyList<string> stale, bool restart)
        {
            var script = UpdateManager.StartInstallScript(source, stale, StagedUpdate.ZipIn(stageDir), stageDir, restart, staged: true);
            try { StagedUpdate.Save(stageDir, attempt with { ScriptPid = script?.ProcessId, ScriptStartedUtc = script?.StartedUtc }); }
            catch { }
        }

        /// <summary>
        /// Another Whales started from this folder is running: it holds files an install would replace. One that
        /// can't be looked at (run as administrator) counts.
        /// </summary>
        public static bool OtherWhalesRunning()
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (exe == null) return false;
                string full = Path.GetFullPath(exe);
                int me = Environment.ProcessId;
                foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(full)))
                {
                    using (process)
                    {
                        if (process.Id == me) continue;
                        try
                        {
                            if (process.HasExited) continue;
                            string? path = process.MainModule?.FileName;
                            if (path == null || string.Equals(Path.GetFullPath(path), full, StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        catch (InvalidOperationException) { }   // it ended meanwhile
                        catch { return true; }
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// As Whales closes, after its settings are saved: starts installing a kept update that still fits, without
        /// starting Whales again. A stage that no longer fits is removed. Blocks while it hashes and unpacks the zip
        /// (Whales hides its window first). Never throws.
        /// </summary>
        public static void InstallOnExit(Action<string> log)
        {
            if (UpdateManager.InstallScriptStarted) return;   // an update is already being installed
            string appDir = UpdateManager.AppDir;
            bool started = false;
            try
            {
                string dir = StagedUpdate.DirFor(appDir);
                if (!File.Exists(StagedUpdate.ManifestIn(dir))) return;
                if (!StageLock.TryTake(appDir))
                {
                    log("Another Whales is installing the kept update right now");
                    return;
                }
                if (OtherWhalesRunning())
                {
                    log("Another Whales from this folder is still open, so the kept update installs when that one closes");
                    return;
                }

                var problem = StagedUpdate.Validate(dir, StagedUpdate.CurrentEnvironment(), hash: true, out var manifest);
                if (problem != StageProblem.None || manifest == null)
                {
                    Drop(dir, problem, log);
                    return;
                }
                var (source, stale, attempt) = Prepare(dir, manifest);
                StartScript(dir, attempt, source, stale, restart: false);
                started = true;
                log($"Installing the kept v{manifest.ToVersion}, {manifest.Build} build ({manifest.AssetName}) as Whales closes" +
                    (stale.Count > 0 ? $", removing {string.Join(", ", stale)}" : ""));
            }
            catch (Exception ex)
            {
                log($"Couldn't install the kept update as Whales closed: {ex.Message}");
            }
            finally
            {
                if (!started && StageLock.IsHeld)
                {
                    StageLock.Release();
                    StartIfAsked(appDir, log);
                }
            }
        }

        /// <summary>
        /// First thing at start, before any window. When a kept update still fits (Whales was ended without closing
        /// normally, so it wasn't installed), starts installing it: <see cref="StagedStart.Installing"/>, and the
        /// script starts Whales again. When another Whales or its script is installing it right now, asks for Whales
        /// to be started when that's done: <see cref="StagedStart.InstallUnderWay"/>. Either way Whales must exit at
        /// once. <paramref name="installing"/> is called before the zip is re-hashed and unpacked (a few seconds for a
        /// full zip). Removes stages that no longer fit. Never throws.
        /// </summary>
        public static async Task<StagedStart> InstallAtStartAsync(Action<string> log, Action? installing = null)
        {
            var result = await TryInstallAtStartAsync(log, installing);
            if (result != StagedStart.Installing) StageLock.Release();
            // This is the Whales that was asked for: an old request mustn't start another one later
            if (result == StagedStart.OpenWhales) StagedUpdate.TakeStartRequest(UpdateManager.AppDir);
            return result;
        }

        private static async Task<StagedStart> TryInstallAtStartAsync(Action<string> log, Action? installing)
        {
            try
            {
                string appDir = UpdateManager.AppDir;
                string dir = StagedUpdate.DirFor(appDir);
                CleanUp(dir, log);
                if (!File.Exists(StagedUpdate.ManifestIn(dir))) return StagedStart.OpenWhales;

                if (!StageLock.TryTake(appDir) || StagedUpdate.ScriptAlive(StagedUpdate.Load(dir)))
                {
                    StagedUpdate.RequestStart(appDir);
                    log("The kept update is being installed right now, so this Whales closes and starts again when it's done");
                    return StagedStart.InstallUnderWay;
                }
                if (OtherWhalesRunning())
                {
                    log("Another Whales from this folder is open, so the kept update installs when it closes");
                    return StagedStart.OpenWhales;
                }

                var env = StagedUpdate.CurrentEnvironment();
                var quick = StagedUpdate.Validate(dir, env, hash: false, out _);
                if (quick != StageProblem.None)
                {
                    Drop(dir, quick, log);
                    return StagedStart.OpenWhales;
                }

                installing?.Invoke();
                var (problem, manifest) = await Task.Run(() =>
                {
                    var p = StagedUpdate.Validate(dir, env, hash: true, out var m);
                    return (p, m);
                });
                if (problem != StageProblem.None || manifest == null)
                {
                    Drop(dir, problem, log);
                    return StagedStart.OpenWhales;
                }

                var (source, stale, attempt) = await Task.Run(() => Prepare(dir, manifest));
                StartScript(dir, attempt, source, stale, restart: true);
                log($"Installing the kept v{manifest.ToVersion}, {manifest.Build} build ({manifest.AssetName}) at start" +
                    (stale.Count > 0 ? $", removing {string.Join(", ", stale)}" : ""));
                return StagedStart.Installing;
            }
            catch (Exception ex)
            {
                log($"Couldn't install the kept update at start: {ex.Message}");
                return StagedStart.OpenWhales;
            }
        }

        private static void Drop(string dir, StageProblem problem, Action<string> log)
        {
            if (StagedUpdate.KeepsStage(problem)) return;
            StagedUpdate.Delete(dir);
            log($"Removed the update kept for later: {StagedUpdate.Describe(problem)}");
        }

        /// <summary>
        /// As this Whales closes without installing: a Whales that was opened meanwhile (and closed again for the
        /// install) asked to be started, so it's started now.
        /// </summary>
        private static void StartIfAsked(string appDir, Action<string> log)
        {
            if (!StagedUpdate.TakeStartRequest(appDir)) return;
            try
            {
                string? exe = Environment.ProcessPath;
                if (exe == null) return;
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = appDir });
                log("Starting Whales again: it was opened while this one was closing");
            }
            catch (Exception ex)
            {
                log($"Couldn't start Whales again: {ex.Message}");
            }
        }

        /// <summary>
        /// Removes what can't be installed any more: this folder's stage without a manifest (a download for later
        /// that was cut off), and other folders' stages whose Whales folder is gone.
        /// </summary>
        private static void CleanUp(string ownDir, Action<string> log)
        {
            try
            {
                if (Directory.Exists(ownDir) && !File.Exists(StagedUpdate.ManifestIn(ownDir)))
                    StagedUpdate.Delete(ownDir);

                if (!Directory.Exists(StagedUpdate.Root)) return;
                foreach (var dir in Directory.GetDirectories(StagedUpdate.Root))
                {
                    if (StagedUpdate.SameDir(dir, ownDir)) continue;
                    var manifest = StagedUpdate.Load(dir);
                    bool orphan = manifest == null
                        ? DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > TimeSpan.FromDays(2)
                        : !Directory.Exists(manifest.AppDir);
                    if (!orphan) continue;
                    StagedUpdate.Delete(dir);
                    log($"Removed an update kept for a Whales folder that's gone ({Path.GetFileName(dir)})");
                }
            }
            catch { }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace WarpIsh.Updates {
    internal sealed class WindowsHost : IUpdateHost {
        private readonly string installation, channel, profile;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly ReleaseFeed feed;
        private readonly RegistryKey user;
        private readonly Func<Environment.SpecialFolder, string> folderPath;
        internal WindowsHost(string directory, string cache, string profileName)
            : this(directory, cache, profileName, Registry.CurrentUser, Environment.GetFolderPath) { }
        internal WindowsHost(string directory, string cache, string profileName, RegistryKey userHive,
                Func<Environment.SpecialFolder, string> resolveFolder) {
            installation = directory;
            channel = cache;
            profile = profileName;
            feed = new ReleaseFeed(cache);
            user = userHive;
            folderPath = resolveFolder;
            if (profile != "" && !System.Text.RegularExpressions.Regex.IsMatch(profile, @"\A[a-z0-9][a-z0-9-]{0,47}\z"))
                throw new InvalidDataException("Invalid data profile");
        }

        internal const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\dev.warpish.WarpIsh_is1";

        internal string Installation(out string version) {
            using (RegistryKey key = user.OpenSubKey(Uninstall)) {
                if (key == null) throw new InvalidOperationException("No per-user warp-ish installation");
                string directory = Path.GetFullPath(Convert.ToString(key.GetValue("InstallLocation"))).TrimEnd('\\');
                if (!String.Equals(directory, Path.GetFullPath(installation).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Installer directory differs from the running application");
                version = Convert.ToString(key.GetValue("DisplayVersion"));
                UpdateTransaction.StableVersion(version);
                return directory;
            }
        }

        private string RegistryName { get { return "WarpIsh" + (profile == "" ? "" : "-" + profile); } }
        private string Receipts(string version) {
            UpdateTransaction.StableVersion(version);
            return Path.Combine(channel, "setup-" + version + ".protected");
        }
        private byte[] Purpose { get { return Encoding.UTF8.GetBytes("warp-ish verified Setup v1|" + installation.ToUpperInvariant()); } }
        public string Seal(string text) {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), Purpose, DataProtectionScope.CurrentUser));
        }
        public string Unseal(string text) {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), Purpose, DataProtectionScope.CurrentUser));
        }
        internal void Stage(string installed) {
            string checkedFile = Path.Combine(channel, "last-checked");
            if (File.Exists(checkedFile)) {
                TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(checkedFile);
                if (age >= TimeSpan.Zero && age < TimeSpan.FromHours(6)) return;
            }
            SetupAsset target = feed.Lookup(null);
            var transaction = new UpdateTransaction(this, Path.Combine(channel, "transaction.json"));
            if (!transaction.RequiresAction(installed, target.version)) {
                DurableFile.Write(checkedFile, target.version);
                return;
            }
            SetupAsset old = feed.Lookup(installed);
            foreach (SetupAsset release in new SetupAsset[] { old, target }) {
                feed.Stage(release);
                DurableFile.Write(Receipts(release.version), Seal(json.Serialize(release)));
            }
            DurableFile.Write(Path.Combine(channel, "installation.path"), installation);
            string recovery = Path.Combine(channel, "warp-ish-recover.exe");
            string current = Path.Combine(installation, "warp-ish-updater.exe");
            string partial = recovery + ".incomplete";
            if (File.Exists(partial)) File.Delete(partial);
            File.Copy(current, partial);
            using (var temp = new FileStream(partial, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) temp.Flush(true);
            if (ProfileSnapshot.Digest(partial) != ProfileSnapshot.Digest(current)) throw new IOException("Recovery worker copy changed");
            if (File.Exists(recovery)) File.Replace(partial, recovery, null);
            else File.Move(partial, recovery);
            DurableFile.Write(Path.Combine(channel, "candidate.json"), json.Serialize(target));
            DurableFile.Write(checkedFile, target.version);
            // Both the installed and new Setup now have durable verified receipts.
            foreach (string path in Directory.GetFiles(channel, "setup-*.protected")) {
                string name = Path.GetFileName(path);
                string version = name.Substring("setup-".Length, name.Length - "setup-".Length - ".protected".Length);
                if (version == installed || version == target.version) continue;
                SetupAsset obsolete;
                try { obsolete = Asset(version); }
                catch (Exception) { continue; }
                if (obsolete.sha256 != old.sha256 && obsolete.sha256 != target.sha256)
                    File.Delete(Path.Combine(channel, obsolete.sha256 + ".exe"));
                File.Delete(path);
            }
        }

        private SetupAsset Asset(string version) {
            SetupAsset asset = json.Deserialize<SetupAsset>(Unseal(File.ReadAllText(Receipts(version))));
            if (asset.version != version) throw new InvalidDataException("Staged installer version mismatch");
            asset.Validate();
            return asset;
        }
        public void VerifyRollback(string version) { feed.Verify(Asset(version)); }
        public void VerifyCandidate(string version) {
            // Stage obtained the publisher digest while the terminal remained open. Recheck
            // the sealed, installation-bound receipt and actual payload offline at cold start.
            feed.Verify(Asset(version));
        }
        public bool IsIdle() {
            string exe = Path.Combine(installation, "warp-ish.exe");
            foreach (Process process in Process.GetProcessesByName("warp-ish")) using (process) {
                try {
                    if (String.Equals(process.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return false;
                } catch (InvalidOperationException) { if (!process.HasExited) return false; }
                catch (System.ComponentModel.Win32Exception) { if (!process.HasExited) return false; }
            }
            return true;
        }
        private IList<string> Roots() {
            string local = folderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = folderPath(Environment.SpecialFolder.ApplicationData);
            string home = folderPath(Environment.SpecialFolder.UserProfile);
            if (String.IsNullOrEmpty(local) || String.IsNullOrEmpty(roaming) || String.IsNullOrEmpty(home))
                throw new IOException("Cannot locate user profile");
            var roots = new List<string> { Path.Combine(local, "warpish", RegistryName), Path.Combine(roaming, "warpish", RegistryName),
                Path.Combine(home, ".warp-ish" + (profile == "" ? "" : "-" + profile)) };
            if (profile != "") roots.Add(Path.Combine(local, "warpish", "WarpIsh", "config"));
            return roots;
        }
        private string SnapshotDir(string id) {
            Guid parsed;
            if (!Guid.TryParseExact(id, "N", out parsed)) throw new InvalidDataException("Invalid transaction id");
            string path = Path.Combine(channel, "backups", id);
            ProfileSnapshot.CheckParents(path);
            return path;
        }
        public void Snapshot(string id) {
            string snapshot = SnapshotDir(id);
            ProfileSnapshot.Capture(Roots(), snapshot);
            using (var registry = user.OpenSubKey(@"Software\Warp.dev"))
                RegistrySnapshot.Capture(registry, RegistryName, Path.Combine(snapshot, "preferences.json"));
            string[] receipt = { id, profile, ProfileSnapshot.Digest(Path.Combine(snapshot, "complete")),
                ProfileSnapshot.Digest(Path.Combine(snapshot, "preferences.json")) };
            DurableFile.Write(Path.Combine(snapshot, "snapshot.protected"), Seal(json.Serialize(receipt)));
        }
        public void Restore(string id) {
            string snapshot = SnapshotDir(id);
            string[] receipt = ReadSnapshot(id);
            string original = receipt[1];
            if (profile != original) {
                WithProfile(original).Restore(id);
                return;
            }
            ProfileSnapshot.Restore(Roots(), snapshot, id);
            RestoreSettings(snapshot, receipt);
        }
        private string[] ReadSnapshot(string id) {
            string snapshot = SnapshotDir(id);
            string[] receipt = json.Deserialize<string[]>(Unseal(File.ReadAllText(Path.Combine(snapshot, "snapshot.protected"))));
            if (receipt.Length != 4 || receipt[0] != id || receipt[2] != ProfileSnapshot.Digest(Path.Combine(snapshot, "complete"))
                || receipt[3] != ProfileSnapshot.Digest(Path.Combine(snapshot, "preferences.json")))
                throw new InvalidDataException("Original profile snapshot failed authentication");
            return receipt;
        }
        private void RestoreSettings(string snapshot, string[] receipt) {
            using (var registry = user.CreateSubKey(@"Software\Warp.dev")) {
                string registryCopy = Path.Combine(snapshot, "preferences.current");
                RegistrySnapshot.Capture(registry, RegistryName, registryCopy);
                string digest = ProfileSnapshot.Digest(registryCopy);
                if (receipt[3] != digest) {
                    string changes = Path.Combine(snapshot, "changed");
                    Directory.CreateDirectory(changes);
                    string archive = Path.Combine(changes, "preferences-" + digest + ".json");
                    if (!File.Exists(archive)) File.Move(registryCopy, archive);
                    if (ProfileSnapshot.Digest(archive) != digest) throw new IOException("Changed settings archive is damaged");
                }
                File.Delete(registryCopy);
                RegistrySnapshot.Restore(registry, RegistryName, Path.Combine(snapshot, "preferences.json"));
            }
        }
        public void Finished(string id, bool recovered) {
            string snapshot = SnapshotDir(id), changes = Path.Combine(snapshot, "changed");
            CleanupProbe(id);
            if (Directory.Exists(changes)) {
                string folder = Path.Combine(channel, "recovered-user-data");
                ProfileSnapshot.CheckParents(folder);
                Directory.CreateDirectory(folder);
                DurableFile.Write(Path.Combine(changes, "original-paths.json"), json.Serialize(Roots()));
                Directory.Move(changes, Path.Combine(folder, id));
            }
            ProfileSnapshot.RemoveCopy(snapshot);
        }
        private WindowsHost WithProfile(string name) { return new WindowsHost(installation, channel, name, user, folderPath); }
        private WindowsHost Probe(string id) { return WithProfile("update-" + id); }
        private void PrepareProbe(string id) {
            string snapshot = SnapshotDir(id);
            ReadSnapshot(id);
            string[] digests = json.Deserialize<string[]>(File.ReadAllText(Path.Combine(snapshot, "complete")));
            WindowsHost probe = Probe(id);
            var roots = probe.Roots();
            // Index 3 can be the real selector root (when a named profile is active). Never copy or remove it.
            for (int i = 0; i < 3; i++) {
                ProfileSnapshot.CheckParents(roots[i]);
                if (Directory.Exists(roots[i]) || File.Exists(roots[i])) throw new IOException("Probe profile already exists");
            }
            using (var existing = user.OpenSubKey(@"Software\Warp.dev\" + probe.RegistryName))
                if (existing != null) throw new IOException("Probe settings already exist");
            DurableFile.Write(Path.Combine(snapshot, "probe.claim"), Seal("probe|" + id));
            for (int i = 0; i < 3; i++) {
                string source = Path.Combine(snapshot, i.ToString());
                if (ProfileSnapshot.TreeDigest(source) != digests[i]) throw new IOException("Probe source changed");
                if (Directory.Exists(source)) ProfileSnapshot.CopyTree(source, roots[i]);
            }
            using (var registry = user.CreateSubKey(@"Software\Warp.dev"))
                RegistrySnapshot.Restore(registry, probe.RegistryName, Path.Combine(snapshot, "preferences.json"));
        }
        private void CleanupProbe(string id) {
            string claim = Path.Combine(SnapshotDir(id), "probe.claim");
            if (!File.Exists(claim)) return;
            if (Unseal(File.ReadAllText(claim)) != "probe|" + id) throw new InvalidDataException("Wrong health probe owner");
            WindowsHost probe = Probe(id);
            var roots = probe.Roots();
            for (int i = 0; i < 3; i++) ProfileSnapshot.RemoveCopy(roots[i]);
            using (var registry = user.OpenSubKey(@"Software\Warp.dev", true))
                if (registry != null) registry.DeleteSubKeyTree(probe.RegistryName, false);
            File.Delete(claim);
        }
        public void Install(string version) {
            string setup = feed.Verify(Asset(version));
            // Hold a denying-write handle across process creation and completion.
            using (var pinned = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                if (ProfileSnapshot.Digest(setup) != Asset(version).sha256)
                    throw new InvalidDataException("Setup changed before launch");
                var config = new ProcessStartInfo(setup, String.Format(
                    "/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTEXITCODE=3010 /NOCLOSEAPPLICATIONS /DIR=\"{0}\"", installation));
                config.UseShellExecute = false;
                using (var process = Process.Start(config)) {
                    process.WaitForExit();
                    if (process.ExitCode != 0) throw new IOException("Setup exited with " + process.ExitCode);
                }
            }
            string installed;
            Installation(out installed);
            if (installed != version) throw new IOException("Windows did not register the expected version");
        }
        private Process Launch(string id, string version) {
            var config = new ProcessStartInfo(Path.Combine(installation, "warp-ish.exe"), "--finish-update");
            config.UseShellExecute = false;
            config.EnvironmentVariables.Remove("WARP_ISH_UPDATE_HEALTH");
            config.EnvironmentVariables.Remove("WARP_ISH_EXPECTED_VERSION");
            if (id != null) {
                config.EnvironmentVariables["WARP_ISH_UPDATE_HEALTH"] = id;
                config.EnvironmentVariables["WARP_DATA_PROFILE"] = "update-" + id;
                config.EnvironmentVariables["WARP_ISH_EXPECTED_VERSION"] = version;
                config.WindowStyle = ProcessWindowStyle.Hidden;
            }
            return Process.Start(config);
        }
        internal void StartGui() { using (Process process = Launch(null, null)) { } }
        public bool BootHealthy(string version, string id) {
            PrepareProbe(id);
            try {
                using (Process process = Launch(id, version)) {
                    try {
                        // The private GUI confirms the built-in release version, SQLite migrations
                        // and ConPTY exit code, then exits before any saved panes can open.
                        return process.WaitForExit(120000) && process.ExitCode == 67;
                    } finally {
                        // This handle belongs only to our disposable profile and its own shell.
                        if (!process.HasExited && (!process.CloseMainWindow() || !process.WaitForExit(3000))) process.Kill();
                        process.WaitForExit();
                    }
                }
            } finally {
                CleanupProbe(id);
            }
        }
    }
}

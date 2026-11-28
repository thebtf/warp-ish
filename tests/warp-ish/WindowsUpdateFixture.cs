using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Runtime.InteropServices;
using WarpIsh.Updates;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal sealed class FixtureHost : IUpdateHost {
    private readonly string root;
    private readonly string profile;
    public bool healthy = true, idle = true, failCandidate, failRollback;
    public int installs;
    public string Seal(string text) { return text; }
    public string Unseal(string text) { return text; }
    public void Finished(string id, bool recovered) {}
    public FixtureHost(string root) {
        this.root = root;
        this.profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "warp.sqlite"), "prior database");
        File.WriteAllText(Path.Combine(profile, "warp.sqlite-wal"), "committed wal");
        File.WriteAllText(Path.Combine(root, "version"), "0.2.1");
    }
    private string Backups(string id) { return Path.Combine(root, "snapshots", id); }
    public void VerifyRollback(string version) {
        if (version != "0.2.1" || failRollback) throw new InvalidDataException("No usable rollback installer");
    }
    public void VerifyCandidate(string version) {
        if (version != "0.3.0" || failCandidate) throw new InvalidDataException("Invalid candidate installer");
    }
    public void Snapshot(string id) { ProfileSnapshot.Capture(Roots(), Backups(id)); }
    private IList<string> Roots() { return new string[] { profile, Path.Combine(root, "absent") }; }
    public void Install(string version) {
        installs++;
        File.WriteAllText(Path.Combine(root, "version"), version);
        if (version == "0.3.0") {
            File.WriteAllText(Path.Combine(profile, "warp.sqlite"), "candidate database");
            File.Delete(Path.Combine(profile, "warp.sqlite-wal"));
            File.WriteAllText(Path.Combine(profile, "candidate-only"), "new");
            Directory.CreateDirectory(Path.Combine(root, "absent"));
        }
    }
    public bool IsIdle() { return idle; }
    public bool BootHealthy(string version, string id) { return healthy; }
    public void Restore(string id) { ProfileSnapshot.Restore(Roots(), Backups(id), id); }
    public void CheckOriginal() {
        Check(File.ReadAllText(Path.Combine(profile, "warp.sqlite")) == "prior database");
        Check(File.ReadAllText(Path.Combine(profile, "warp.sqlite-wal")) == "committed wal");
        Check(!File.Exists(Path.Combine(profile, "candidate-only")));
        Check(!Directory.Exists(Path.Combine(root, "absent")));
        Check(File.ReadAllText(Path.Combine(root, "version")) == "0.2.1");
    }
    public static void Check(bool v) { if (!v) throw new Exception("Fixture assertion failed"); }
}

internal static class Fixture {
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegLoadAppKey(string path, out SafeRegistryHandle handle, int access, int options, int reserved);

    static RegistryKey PrivateHive(string path) {
        SafeRegistryHandle handle;
        int error = RegLoadAppKey(path, out handle, 0xF003F, 0, 0);
        if (error != 0) throw new System.ComponentModel.Win32Exception(error);
        return RegistryKey.FromHandle(handle);
    }

    static int Main(string[] args) {
        if (args[0] == "/SP-") {
            // Only this test binary acts as Setup. Limit all writes to its exact owning fixture.
            string cache = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string fixture = Directory.GetParent(cache).FullName;
            string dest = Path.Combine(fixture, "fixture-install");
            if (Path.GetFileName(cache) != "private-cache" || !File.Exists(Path.Combine(cache, "fixture-marker"))
                || !args.Contains("/DIR=" + dest)) return 13;
            File.WriteAllText(Path.Combine(dest,"warp-ish.exe"), "verified original program");
            using (var hive = PrivateHive(Path.Combine(cache,"registration.hiv")))
            using (var key = hive.CreateSubKey(WindowsHost.Uninstall)) {
                key.SetValue("InstallLocation",dest);
                key.SetValue("DisplayVersion","0.2.1");
                key.Flush();
            }
            return 0;
        }
        if (args.Length == 1 && args[0] == "--finish-update") {
            File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "opened"), "true");
            return 0;
        }
        if (args[0] == "dispatch") return Program.Run(args.Skip(2).ToArray(), args[1]);
        if (args[0] == "fake-parent") {
            string cache = args[1], nonce = Guid.NewGuid().ToString("N");
            string setupDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            using (var self = Process.GetCurrentProcess())
            using (var child = Process.Start(new ProcessStartInfo(args[2], String.Format(
                "dispatch \"{0}\" apply \"{1}\" \"\" {2} {3}", cache, setupDir, self.Id, nonce)) { UseShellExecute = false })) {
                string acknowledgement = Path.Combine(cache, "handoff-" + nonce);
                for (int i=0; i<100; i++) {
                    if (File.Exists(acknowledgement)) { File.Delete(acknowledgement); return 0; }
                    if (child.HasExited) break;
                    Thread.Sleep(50);
                }
            }
            return 11;
        }
        string root = args[0];
        string scenario = args[1];
        string journal = Path.Combine(root, "transaction.json");
        var host = new FixtureHost(root);
        var transaction = new UpdateTransaction(host, journal);
        if (scenario == "success") {
            FixtureHost.Check(transaction.Run("0.2.1", "0.3.0") == "healthy");
            FixtureHost.Check(transaction.Run("0.3.0", "0.3.0") == "healthy" && host.installs == 1);
        } else if (scenario == "rollback") {
            host.healthy = false;
            FixtureHost.Check(transaction.Run("0.2.1", "0.3.0") == "rolled_back");
            host.CheckOriginal();
            FixtureHost.Check(transaction.Run("0.2.1", "0.3.0") == "rolled_back" && host.installs == 2);
        } else if (scenario == "busy") {
            host.idle = false;
            FixtureHost.Check(transaction.Run("0.2.1", "0.3.0") == "busy" && host.installs == 0);
            host.CheckOriginal();
        } else if (scenario == "unverified") {
            host.failCandidate = true;
            try { transaction.Run("0.2.1", "0.3.0"); return 2; } catch (InvalidDataException) {}
            host.failCandidate = false;
            host.failRollback = true;
            try { transaction.Run("0.2.1", "0.3.0"); return 3; } catch (InvalidDataException) {}
            FixtureHost.Check(!File.Exists(journal) && host.installs == 0);
            host.CheckOriginal();
        } else if (scenario == "interrupted") {
            string id = Guid.NewGuid().ToString("N");
            host.Snapshot(id);
            host.Install("0.3.0");
            DurableFile.Write(journal, "{\"id\":\"" + id + "\",\"previous\":\"0.2.1\",\"target\":\"0.3.0\",\"phase\":\"installing\"}");
            host.idle = false;
            FixtureHost.Check(transaction.Run("0.3.0", "0.3.0") == "recovery_waits_for_exit");
            host.idle = true;
            host.failCandidate = true;
            FixtureHost.Check(transaction.Pending().target == "0.3.0");
            File.WriteAllText(Path.Combine(root, "candidate.json"), "broken");
            FixtureHost.Check(transaction.Run(null, null) == "rolled_back");
            host.CheckOriginal();
        } else if (scenario == "corrupt") {
            string id = Guid.NewGuid().ToString("N");
            host.Snapshot(id);
            File.WriteAllText(Path.Combine(root, "snapshots", id, "0", "warp.sqlite"), "changed backup");
            try { host.Restore(id); return 4; } catch (InvalidDataException) {}
            host.CheckOriginal();
        } else if (scenario == "restore_staging") {
            string id = Guid.NewGuid().ToString("N");
            host.Snapshot(id);
            host.Install("0.3.0");
            string profile = Path.Combine(root, "profile");
            string staged = profile + ".restore-" + id;
            Directory.CreateDirectory(staged);
            File.WriteAllText(Path.Combine(staged, "broken"), "interrupted copy");
            Directory.Move(profile, profile + ".before-rollback-" + id);
            host.Restore(id);
            FixtureHost.Check(!Directory.GetDirectories(root).Any(p => p.Contains(".restore-") || p.Contains(".before-rollback-")));
            string[] changed = Directory.GetFiles(Path.Combine(root, "snapshots", id, "changed"), "candidate-only", SearchOption.AllDirectories);
            FixtureHost.Check(changed.Length == 1 && File.ReadAllText(changed[0]) == "new");
        } else if (scenario == "private_registry") {
            SafeRegistryHandle handle;
            int code = RegLoadAppKey(Path.Combine(root, "settings.hiv"), out handle, 0xF003F, 1, 0);
            if (code != 0) throw new System.ComponentModel.Win32Exception(code);
            using (handle)
            using (var hive = RegistryKey.FromHandle(handle)) {
                string saved = Path.Combine(root, "registry.json");
                using (var key = hive.CreateSubKey("WarpIsh")) {
                    key.SetValue("literal", "%PATH%", RegistryValueKind.ExpandString);
                    using (var child = key.CreateSubKey("Nested")) child.SetValue("colors", new string[] {"blue", "red"});
                }
                RegistrySnapshot.Capture(hive, "WarpIsh", saved);
                using (var key = hive.OpenSubKey("WarpIsh", true)) key.SetValue("new", 7);
                using (var sibling = hive.CreateSubKey("Warp")) sibling.SetValue("untouched", "yes");
                RegistrySnapshot.Restore(hive, "WarpIsh", saved);
                using (var key = hive.OpenSubKey("WarpIsh")) {
                    FixtureHost.Check(key.GetValue("new") == null && key.GetValueKind("literal") == RegistryValueKind.ExpandString);
                    using (var nested = key.OpenSubKey("Nested")) FixtureHost.Check(((string[])nested.GetValue("colors"))[1] == "red");
                }
                using (var sibling = hive.OpenSubKey("Warp")) FixtureHost.Check((string)sibling.GetValue("untouched") == "yes");
            }
        } else if (scenario == "feed") {
            string sha = new string('a', 64);
            var asset = new GithubAsset { id=1, name="warp-ish-0.3.0-windows-x64-setup.exe", size=10, digest="sha256:" + sha, state="uploaded" };
            var release = new GithubRelease { tag_name="v0.3.0", draft=false, prerelease=false, assets=new[] {asset} };
            FixtureHost.Check(ReleaseFeed.Select(release,"0.3.0").sha256 == sha);
            release.assets = new[] {asset,asset};
            try { ReleaseFeed.Select(release,null); return 5; } catch (InvalidDataException) {}
            release.draft = true;
            try { ReleaseFeed.Select(release,null); return 6; } catch (InvalidDataException) {}
        } else if (scenario == "offline_apply") {
            var native = new WindowsHost(root, root, "");
            string bytes = Path.Combine(root, "fixture-payload");
            File.WriteAllText(bytes, "Synthetic payload, never executed.");
            string digest = ProfileSnapshot.Digest(bytes);
            File.Move(bytes, Path.Combine(root, digest + ".exe"));
            foreach (string version in new[] {"0.2.1", "0.3.0"}) {
                string data = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(
                    new SetupAsset {version=version, asset_id=1, size=new FileInfo(Path.Combine(root,digest+".exe")).Length, sha256=digest});
                DurableFile.Write(Path.Combine(root, "setup-" + version + ".protected"), native.Seal(data));
            }
            System.Net.WebRequest.DefaultWebProxy = new System.Net.WebProxy("http://127.0.0.1:1", false);
            native.VerifyRollback("0.2.1");
            native.VerifyCandidate("0.3.0");
            File.AppendAllText(Path.Combine(root, digest + ".exe"), "changed");
            try { native.VerifyCandidate("0.3.0"); return 12; } catch (InvalidDataException) {}
        } else if (scenario == "disabled_portable") {
            string scratch = Path.Combine(root, "cache");
            FixtureHost.Check(Program.Run(new[] {"stage", root, ""}, scratch) == 0 && !Directory.Exists(scratch));
            Directory.CreateDirectory(scratch);
            File.WriteAllText(Path.Combine(scratch, "automatic-updates"), "enabled");
            FixtureHost.Check(Program.Run(new[] {"stage", root, ""}, scratch) == 1 && !File.Exists(Path.Combine(scratch, "candidate.json")));
        } else if (scenario == "corrupt_staging_hint") {
            string cache = Path.Combine(root,"private-cache");
            Directory.CreateDirectory(cache);
            using (var hive = PrivateHive(Path.Combine(cache,"registration.hiv"))) {
                using (var key = hive.CreateSubKey(WindowsHost.Uninstall)) {
                    key.SetValue("InstallLocation",root);
                    key.SetValue("DisplayVersion","0.2.1");
                }
                Func<string,string,WindowsHost> create = (path,name) => new WindowsHost(path,cache,name,hive,
                    kind => Path.Combine(root,kind.ToString()));
                File.WriteAllText(Path.Combine(cache,"candidate.json"),"{broken");
                File.WriteAllText(Path.Combine(cache,"last-checked"),"0.3.0");
                File.WriteAllText(Path.Combine(cache,"automatic-updates"),"enabled");
                File.WriteAllText(Path.Combine(cache,"setup-0.2.1.protected"),"previous receipt");
                int code = Program.Run(new[] {"apply",root,"","999999",Guid.NewGuid().ToString("N")},cache,create);
                FixtureHost.Check(code==1 && !File.Exists(Path.Combine(cache,"candidate.json"))
                    && !File.Exists(Path.Combine(cache,"last-checked")) && File.Exists(Path.Combine(cache,"setup-0.2.1.protected")));
            }
        } else if (scenario == "headless_recovery") {
            string cache = Path.Combine(root,"private-cache"), app = Path.Combine(root,"fixture-install");
            Directory.CreateDirectory(cache);
            Directory.CreateDirectory(app);
            File.WriteAllText(Path.Combine(cache,"fixture-marker"), "yes");
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string sha = ProfileSnapshot.Digest(exe);
            File.Copy(exe,Path.Combine(cache,sha + ".exe"));
            string id = Guid.NewGuid().ToString("N");
            using (var hive = PrivateHive(Path.Combine(cache,"registration.hiv"))) {
                Func<Environment.SpecialFolder,string> folders = kind => Path.Combine(root, kind.ToString());
                Func<string,string,WindowsHost> create = (path,name) => new WindowsHost(path,cache,name,hive,folders);
                var native = create(app,"");
                string local = Path.Combine(folders(Environment.SpecialFolder.LocalApplicationData),"warpish","WarpIsh","data");
                Directory.CreateDirectory(local);
                File.WriteAllText(Path.Combine(local,"warp.sqlite"), "original data");
                using (var prefs = hive.CreateSubKey(@"Software\Warp.dev\WarpIsh")) prefs.SetValue("palette","blue");
                native.Snapshot(id);
                File.WriteAllText(Path.Combine(local,"warp.sqlite"), "changed data");
                using (var prefs = hive.OpenSubKey(@"Software\Warp.dev\WarpIsh",true)) prefs.SetValue("palette","red");
                File.WriteAllText(Path.Combine(cache,"installation.path"),app);
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                DurableFile.Write(Path.Combine(cache,"setup-0.2.1.protected"), native.Seal(serializer.Serialize(
                    new SetupAsset { version="0.2.1",asset_id=1,size=new FileInfo(exe).Length,sha256=sha })));
                DurableFile.Write(Path.Combine(cache,"transaction.json"), native.Seal(serializer.Serialize(
                    new Journal {id=id,previous="0.2.1",target="0.3.0",phase="installing"})));
                FixtureHost.Check(!File.Exists(Path.Combine(app,"warp-ish.exe")) && hive.OpenSubKey(WindowsHost.Uninstall)==null);
                System.Net.WebRequest.DefaultWebProxy = new System.Net.WebProxy("http://127.0.0.1:1", false);
                int result = Program.Run(new[] {"recover"}, cache, create);
                if (result != 0 && File.Exists(Path.Combine(cache,"last-error.txt"))) Console.Error.WriteLine(File.ReadAllText(Path.Combine(cache,"last-error.txt")));
                FixtureHost.Check(result==0 && File.ReadAllText(Path.Combine(app,"warp-ish.exe"))=="verified original program");
                FixtureHost.Check(File.ReadAllText(Path.Combine(local,"warp.sqlite"))=="original data");
                using (var prefs = hive.OpenSubKey(@"Software\Warp.dev\WarpIsh")) FixtureHost.Check((string)prefs.GetValue("palette")=="blue");
                string recovery = Path.Combine(cache,"recovered-user-data",id);
                FixtureHost.Check(Directory.GetFiles(recovery,"warp.sqlite",SearchOption.AllDirectories).Length==1);
                FixtureHost.Check(Directory.GetFiles(recovery,"preferences-*.json").Length==1);
                FixtureHost.Check(!Directory.Exists(Path.Combine(cache,"backups",id)));
                FixtureHost.Check(Program.Run(new[] {"recover"},cache,create)==0 && !File.Exists(Path.Combine(cache,"transaction.json")));
            }
        } else if (scenario == "handoff_missing" || scenario == "handoff_invalid") {
            string cache = Path.Combine(root, "private-cache");
            string install = Path.Combine(root, "fixture-install");
            Directory.CreateDirectory(cache);
            Directory.CreateDirectory(install);
            string runner = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string fakeApp = Path.Combine(install, "warp-ish.exe");
            File.Copy(runner, fakeApp);
            var native = new WindowsHost(install, cache, "");
            string state = "{\"id\":\"" + Guid.NewGuid().ToString("N") + "\",\"previous\":\"0.2.1\",\"target\":\"0.3.0\",\"phase\":\"preparing\"}";
            DurableFile.Write(Path.Combine(cache, "transaction.json"), native.Seal(state));
            if (scenario == "handoff_invalid") File.WriteAllText(Path.Combine(cache, "candidate.json"), "{invalid");
            using (var process = Process.Start(new ProcessStartInfo(fakeApp, String.Format("fake-parent \"{0}\" \"{1}\"", cache, runner)) { UseShellExecute = false })) {
                FixtureHost.Check(process.WaitForExit(15000) && process.ExitCode == 0);
            }
            for (int i=0; i<150 && !File.Exists(Path.Combine(install, "opened")); i++) Thread.Sleep(50);
            FixtureHost.Check(File.Exists(Path.Combine(install, "opened")) && !File.Exists(Path.Combine(cache, "transaction.json")));
        } else { return 1; }
        return 0;
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;

namespace WarpIsh.Updates {
    internal static class Program {
        internal static readonly string Channel = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "warpish", "warp-ish-staged-updates");

        static int Main(string[] args) {
            return Run(args, Channel);
        }

        internal static int Run(string[] args, string channel) {
            if (args.Length < 3) return 2;
            string command = args[0];
            string app = args[1], profile = args[2];
            string consent = Path.Combine(channel, "automatic-updates");
            string installed = null;
            bool takeover = false;
            WindowsHost host = null;
            string journal = Path.Combine(channel, "transaction.json");
            if (!File.Exists(consent) && !File.Exists(journal)) return 0;
            try {
                ProfileSnapshot.CheckParents(channel);
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                app = Path.GetFullPath(app).TrimEnd('\\');
                host = new WindowsHost(app, channel, profile);
                using (var channelLock = new FileStream(Path.Combine(channel, "automatic.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
                    var transaction = new UpdateTransaction(host, journal);
                    Journal recovering = transaction.Pending();
                    if (recovering == null) WindowsHost.Installation(app, out installed);
                    else installed = recovering.previous; // Authenticated and bound to this installation.
                    if (command == "stage" && args.Length == 3 && recovering == null && File.Exists(consent)) {
                        host.Stage(installed);
                        return 0;
                    }
                    Guid nonce;
                    int pid;
                    if (command != "apply" || args.Length != 5 || !Int32.TryParse(args[3], out pid)
                        || !Guid.TryParseExact(args[4], "N", out nonce)) return 2;
                    string pending = Path.Combine(channel, "candidate.json");
                    string target = recovering == null ? null : recovering.target;
                    if (recovering == null) {
                        if (!File.Exists(pending) || !File.Exists(consent)) return 0;
                        var candidate = new JavaScriptSerializer().Deserialize<SetupAsset>(File.ReadAllText(pending));
                        candidate.Validate();
                        target = candidate.version;
                        if (!transaction.RequiresAction(installed, target)) {
                            File.Delete(pending);
                            return 0;
                        }
                    }
                    string result;
                    using (var applying = new FileStream(Path.Combine(channel, "apply.lock"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
                        using (var parent = Process.GetProcessById(pid)) {
                            if (!String.Equals(parent.MainModule.FileName, Path.Combine(app, "warp-ish.exe"),
                                    StringComparison.OrdinalIgnoreCase)) return 2;
                            DurableFile.Write(Path.Combine(channel, "handoff-" + nonce.ToString("N")), "ready");
                            // A late handshake must never outlive a working terminal and attempt apply later.
                            if (!parent.WaitForExit(5000)) return 0;
                        }
                        takeover = true;
                        result = transaction.Run(installed, target);
                        if (result == "rolled_back" || result == "healthy") File.Delete(pending);
                    }
                    if (result == "rolled_back" || result == "healthy" || result == "busy" || result == "up_to_date") host.StartGui();
                }
                return 0;
            } catch (Exception e) {
                try { DurableFile.Write(Path.Combine(channel, "last-error.txt"), e.Message); } catch (IOException) {}
                if (takeover && host != null && host.IsIdle() && !File.Exists(journal))
                    host.StartGui();
                return 1;
            }
        }
    }
}

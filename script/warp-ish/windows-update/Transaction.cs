using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace WarpIsh.Updates {
    // A journal lives outside the profile being migrated. Only the worker holding the
    // per-installation lock may advance it. No executable or destination paths are read from it.
    internal sealed class Journal {
        public string id { get; set; }
        public string previous { get; set; }
        public string target { get; set; }
        public string phase { get; set; }
    }

    internal interface IUpdateHost {
        string Seal(string text);
        string Unseal(string text);
        void VerifyRollback(string version);
        void VerifyCandidate(string version);
        void Snapshot(string id);
        void Install(string version);
        bool BootHealthy(string version, string id);
        bool IsIdle();
        void Restore(string id);
        void Finished(string id, bool recovered);
    }

    internal static class DurableFile {
        internal static void Write(string path, string text) {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    byte[] data = new UTF8Encoding(false).GetBytes(text);
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            } finally {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    internal sealed class UpdateTransaction {
        private readonly IUpdateHost host;
        private readonly string journalPath;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();

        public UpdateTransaction(IUpdateHost host, string journalPath) {
            this.host = host;
            this.journalPath = journalPath;
        }

        internal static Version StableVersion(string value) {
            Version parsed;
            if (String.IsNullOrEmpty(value) || value.Length > 40 || !Version.TryParse(value, out parsed)
                || parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString(3) != value)
                throw new InvalidDataException("Expected a stable three-component version");
            return parsed;
        }

        private void Save(Journal journal, string phase) {
            journal.phase = phase;
            DurableFile.Write(journalPath, host.Seal(json.Serialize(journal)));
            if (phase == "healthy" || phase == "rolled_back") {
                host.Finished(journal.id, phase == "rolled_back");
                DurableFile.Write(journalPath + ".completed", host.Seal(json.Serialize(journal)));
                File.Delete(journalPath);
            }
        }

        private Journal Read() {
            string path = File.Exists(journalPath) ? journalPath : journalPath + ".completed";
            if (!File.Exists(path)) return null;
            Journal journal = json.Deserialize<Journal>(host.Unseal(File.ReadAllText(path)));
            Guid id;
            if (journal == null || !Guid.TryParseExact(journal.id, "N", out id)
                || StableVersion(journal.previous) >= StableVersion(journal.target))
                throw new InvalidDataException("Invalid update journal");
            return journal;
        }

        // A durable transaction takes precedence over candidate.json, which is only a staging hint.
        internal Journal Pending() {
            return File.Exists(journalPath) ? Read() : null;
        }

        internal bool RequiresAction(string installed, string target) {
            Version current = StableVersion(installed), next = StableVersion(target);
            Journal journal = Read();
            if (journal == null) return next > current;
            if (journal.phase == "preparing" || journal.phase == "installing" || journal.phase == "checking" || journal.phase == "recovering") return true;
            if (journal.phase != "rolled_back" && journal.phase != "healthy") throw new InvalidDataException("Unknown update phase");
            return journal.target != target && next > current;
        }

        private string Recover(Journal journal) {
            if (!host.IsIdle()) return "recovery_waits_for_exit";
            host.VerifyRollback(journal.previous);
            Save(journal, "recovering");
            host.Install(journal.previous);
            host.Restore(journal.id);
            Save(journal, "rolled_back");
            return journal.phase;
        }

        // The caller owns ordinary-start eligibility, local enablement and the installation lock.
        public string Run(string installed, string target) {
            Journal journal = Read();
            if (journal != null) {
                switch (journal.phase) {
                    case "preparing":
                        // Setup was never invoked, so the original application is still intact.
                        host.Finished(journal.id, false);
                        File.Delete(journalPath);
                        return "busy";
                    case "installing":
                    case "checking":
                    case "recovering":
                        return Recover(journal);
                    case "rolled_back":
                    case "healthy":
                        if (File.Exists(journalPath)) Save(journal, journal.phase);
                        if (target == null || journal.target == target) return journal.phase;
                        break;
                    default:
                        throw new InvalidDataException("Unknown update journal phase");
                }
            }
            if (StableVersion(target) <= StableVersion(installed)) return "up_to_date";
            if (!host.IsIdle()) return "busy";
            host.VerifyRollback(installed);
            host.VerifyCandidate(target);
            journal = new Journal { id = Guid.NewGuid().ToString("N"), previous = installed, target = target };
            Save(journal, "preparing");
            host.Snapshot(journal.id);
            Save(journal, "installing");
            try {
                host.Install(target);
                Save(journal, "checking");
                if (host.BootHealthy(target, journal.id)) {
                    Save(journal, "healthy");
                    return journal.phase;
                }
            } catch (Exception) {
                // A failed Setup can already have replaced files. The durable phase makes
                // rollback safe to retry even if the machine stops during recovery itself.
                Recover(journal);
                throw;
            }
            return Recover(journal);
        }
    }
}

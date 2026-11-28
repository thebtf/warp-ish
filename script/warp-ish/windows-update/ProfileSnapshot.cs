using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace WarpIsh.Updates {
    internal static class ProfileSnapshot {
        private static void RequirePlain(string path) {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The profile contains a redirected path: " + path);
        }
        internal static void CheckParents(string path) {
            for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent)
                if (Exists(current.FullName)) RequirePlain(current.FullName);
        }

        private static bool Exists(string path) {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        internal static string Digest(string path) {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        internal static void CopyTree(string source, string destination) {
            RequirePlain(source);
            if (Exists(destination)) throw new IOException("Snapshot destination already exists");
            Directory.CreateDirectory(destination);
            foreach (string child in Directory.GetFileSystemEntries(source)) {
                RequirePlain(child);
                string copy = Path.Combine(destination, Path.GetFileName(child));
                if (Directory.Exists(child)) {
                    CopyTree(child, copy);
                } else {
                    using (var input = new FileStream(child, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                        input.CopyTo(output);
                        output.Flush(true);
                    }
                    if (Digest(child) != Digest(copy)) throw new IOException("Snapshot verification failed");
                }
            }
        }

        // Directory digests include empty directories and unambiguous, ordinal file names.
        internal static string TreeDigest(string path) {
            if (!Exists(path)) return "absent";
            RequirePlain(path);
            var entries = Directory.GetFileSystemEntries(path);
            Array.Sort(entries, StringComparer.Ordinal);
            var descriptor = new StringBuilder();
            foreach (string child in entries) {
                RequirePlain(child);
                string name = Path.GetFileName(child);
                bool dir = Directory.Exists(child);
                descriptor.Append(dir ? 'd' : 'f').Append(name).Append('\0')
                    .Append(dir ? TreeDigest(child) : Digest(child)).Append('\0');
            }
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(descriptor.ToString())))
                    .Replace("-", "").ToLowerInvariant();
        }

        // Only use on a transaction-owned staging directory after validating its exact name/location.
        internal static void RemoveCopy(string path) {
            if (!Exists(path)) return;
            CheckParents(path);
            foreach (string child in Directory.GetFileSystemEntries(path)) {
                RequirePlain(child);
                if (Directory.Exists(child)) RemoveCopy(child);
                else File.Delete(child);
            }
            Directory.Delete(path);
        }

        // Roots come from the application, including local and roaming storage and home config.
        // SQLite's database, WAL and SHM are copied together while the installation is idle.
        internal static void Capture(IList<string> roots, string snapshot) {
            CheckParents(snapshot);
            if (Exists(snapshot)) throw new IOException("Snapshot already exists");
            Directory.CreateDirectory(snapshot);
            var hashes = new List<string>();
            for (int i = 0; i < roots.Count; i++) {
                CheckParents(roots[i]);
                string copy = Path.Combine(snapshot, i.ToString());
                if (Exists(roots[i])) CopyTree(roots[i], copy);
                hashes.Add(TreeDigest(copy));
            }
            DurableFile.Write(Path.Combine(snapshot, "complete"), new JavaScriptSerializer().Serialize(hashes));
        }

        // Keep divergent user data together under the updater's recovery directory. Repeated
        // recovery of identical content is deduplicated even when roots live on another volume.
        private static void Archive(string displaced, string archive, string baseline) {
            if (!Exists(displaced)) return;
            string digest = TreeDigest(displaced);
            if (digest != baseline) {
                string final = Path.Combine(archive, digest);
                if (!Exists(final)) {
                    Directory.CreateDirectory(archive);
                    string partial = final + ".incomplete";
                    RemoveCopy(partial);
                    CopyTree(displaced, partial);
                    if (TreeDigest(partial) != digest) throw new IOException("Recovery archive verification failed");
                    Directory.Move(partial, final);
                }
                if (TreeDigest(final) != digest) throw new IOException("Recovery archive changed");
            }
            if (TreeDigest(displaced) != digest) throw new IOException("Displaced data changed");
            RemoveCopy(displaced);
        }

        internal static void Restore(IList<string> roots, string snapshot, string id) {
            Guid parsed;
            CheckParents(snapshot);
            string[] hashes = new JavaScriptSerializer().Deserialize<string[]>(File.ReadAllText(Path.Combine(snapshot, "complete")));
            if (!Guid.TryParseExact(id, "N", out parsed) || hashes == null || hashes.Length != roots.Count)
                throw new InvalidDataException("Incomplete profile snapshot");
            for (int i = 0; i < roots.Count; i++) {
                CheckParents(roots[i]);
                if (TreeDigest(Path.Combine(snapshot, i.ToString())) != hashes[i])
                    throw new InvalidDataException("Damaged profile snapshot");
            }
            for (int i = 0; i < roots.Count; i++) {
                string root = roots[i];
                string backup = Path.Combine(snapshot, i.ToString());
                string displaced = root + ".before-rollback-" + id;
                string temporary = root + ".restore-" + id;
                string archive = Path.Combine(snapshot, "changed", i.ToString());
                string restored = Path.Combine(snapshot, "restored-" + i);
                if (File.Exists(restored)) continue;
                Archive(displaced, archive, hashes[i]);
                if (TreeDigest(root) != hashes[i]) {
                    if (hashes[i] != "absent" && TreeDigest(temporary) != hashes[i]) {
                        RemoveCopy(temporary);
                        CopyTree(backup, temporary);
                        if (TreeDigest(temporary) != hashes[i]) throw new IOException("Restore staging verification failed");
                    }
                    if (Exists(root)) Directory.Move(root, displaced);
                    if (hashes[i] != "absent") Directory.Move(temporary, root);
                    Archive(displaced, archive, hashes[i]);
                }
                RemoveCopy(temporary);
                if (TreeDigest(root) != hashes[i]) throw new IOException("Restored profile failed verification");
                DurableFile.Write(restored, "ok");
            }
        }
    }
}

using System;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace WarpIsh.Updates {
    internal sealed class GithubAsset {
        public long id { get; set; }
        public string name { get; set; }
        public string state { get; set; }
        public string digest { get; set; }
        public long size { get; set; }
    }
    internal sealed class GithubRelease {
        public string tag_name { get; set; }
        public bool? draft { get; set; }
        public bool? prerelease { get; set; }
        public GithubAsset[] assets { get; set; }
    }
    internal sealed class SetupAsset {
        public string version { get; set; }
        public long asset_id { get; set; }
        public string sha256 { get; set; }
        public long size { get; set; }

        internal void Validate() {
            UpdateTransaction.StableVersion(version);
            if (size < 1 || asset_id < 1 || sha256 == null || !Regex.IsMatch(sha256, @"\A[0-9a-f]{64}\z"))
                throw new InvalidDataException("Invalid Windows Setup asset");
        }
    }

    internal sealed class ReleaseFeed {
        private const string Api = "https://api.github.com/repos/thebtf/warp-ish/releases";
        private readonly string cache;
        internal ReleaseFeed(string cache) { this.cache = cache; }

        private static HttpWebResponse Open(Uri url, bool binary) {
            for (int n = 0; n < 6; n++) {
                bool host = url.Host == "api.github.com" || (binary &&
                    (url.Host == "release-assets.githubusercontent.com" || url.Host == "objects.githubusercontent.com"));
                if (!host || url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0)
                    throw new InvalidDataException("Unexpected release host");
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.AllowAutoRedirect = false;
                request.UserAgent = "warp-ish-windows-updater";
                request.Accept = binary ? "application/octet-stream" : "application/vnd.github+json";
                request.Timeout = 30000;
                request.ReadWriteTimeout = 30000;
                var response = (HttpWebResponse)request.GetResponse();
                if (response.StatusCode == HttpStatusCode.OK) return response;
                using (response) {
                    int status = (int)response.StatusCode;
                    Uri location;
                    if ((status != 301 && status != 302 && status != 307 && status != 308)
                        || !Uri.TryCreate(url, response.Headers["Location"], out location))
                        throw new IOException("Unexpected release response");
                    url = location;
                }
            }
            throw new IOException("Too many release redirects");
        }

        internal static SetupAsset Select(GithubRelease release, string expected) {
            if (release == null || release.draft != false || release.prerelease != false
                || String.IsNullOrEmpty(release.tag_name) || !release.tag_name.StartsWith("v", StringComparison.Ordinal))
                throw new InvalidDataException("Expected a stable release");
            string version = release.tag_name.Substring(1);
            UpdateTransaction.StableVersion(version);
            if (expected != null && expected != version) throw new InvalidDataException("Release tag mismatch");
            string name = "warp-ish-" + version + "-windows-x64-setup.exe";
            SetupAsset result = null;
            foreach (GithubAsset asset in release.assets ?? new GithubAsset[0]) {
                if (asset == null || asset.name != name) continue;
                if (result != null || asset.state != "uploaded" || asset.digest == null
                    || !asset.digest.StartsWith("sha256:", StringComparison.Ordinal))
                    throw new InvalidDataException("Ambiguous or incomplete Windows Setup");
                result = new SetupAsset { version = version, asset_id = asset.id, size = asset.size, sha256 = asset.digest.Substring(7) };
                result.Validate();
            }
            if (result == null) throw new InvalidDataException("Windows Setup is missing");
            return result;
        }

        internal SetupAsset Lookup(string version) {
            if (version != null) UpdateTransaction.StableVersion(version);
            var uri = new Uri(Api + (version == null ? "/latest" : "/tags/v" + version));
            using (var response = Open(uri, false))
            using (var input = response.GetResponseStream())
            using (var data = new MemoryStream()) {
                const int limit = 4 * 1024 * 1024;
                var buf = new byte[8192];
                int count;
                while ((count = input.Read(buf, 0, buf.Length)) > 0) {
                    if (data.Length + count > limit) throw new InvalidDataException("Release metadata exceeds limit");
                    data.Write(buf, 0, count);
                }
                var serializer = new JavaScriptSerializer { MaxJsonLength = limit };
                return Select(serializer.Deserialize<GithubRelease>(System.Text.Encoding.UTF8.GetString(data.ToArray())), version);
            }
        }

        internal string Verify(SetupAsset asset) {
            asset.Validate();
            string path = Path.Combine(cache, asset.sha256 + ".exe");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(path).Length != asset.size || ProfileSnapshot.Digest(path) != asset.sha256)
                throw new InvalidDataException("Setup failed verification");
            return path;
        }

        internal void Stage(SetupAsset asset) {
            asset.Validate();
            string name = Path.Combine(cache, asset.sha256 + ".exe");
            if (File.Exists(name)) {
                try { Verify(asset); return; } catch (InvalidDataException) { }
            }
            // The channel lock permits one writer. A previous crash can leave only this exact partial.
            string temp = name + ".part";
            if (File.Exists(temp)) File.Delete(temp);
            try {
                using (var response = Open(new Uri(Api + "/assets/" + asset.asset_id), true))
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    if (response.ContentLength >= 0 && response.ContentLength != asset.size)
                        throw new InvalidDataException("Release size mismatch");
                    var buf = new byte[1024 * 1024];
                    long remaining = asset.size;
                    while (remaining > 0) {
                        int count = input.Read(buf, 0, (int)Math.Min(remaining, buf.Length));
                        if (count == 0) throw new EndOfStreamException();
                        output.Write(buf, 0, count);
                        remaining -= count;
                    }
                    if (input.ReadByte() >= 0) throw new InvalidDataException("Oversized Setup");
                    output.Flush(true);
                }
                if (ProfileSnapshot.Digest(temp) != asset.sha256) throw new InvalidDataException("Downloaded Setup digest mismatch");
                if (File.Exists(name)) File.Replace(temp, name, null);
                else File.Move(temp, name);
            } finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}

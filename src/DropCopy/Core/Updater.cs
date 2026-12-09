using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DropCopy.Core
{
    /// <summary>
    /// Looks for newer FFmpeg and DropCopy versions. It only asks: nothing is downloaded or
    /// installed until the user presses "Update".
    /// </summary>
    public static class Updater
    {
        public const string FfmpegVersionUrl = "https://www.gyan.dev/ffmpeg/builds/release-version";
        public const string FfmpegZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
        public const string AppReleaseApi = "https://api.github.com/repos/kostyamat/DropCopy/releases/latest";

        public static Version AppVersion => typeof(Updater).Assembly.GetName().Version;

        private static HttpClient NewClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("DropCopy/" + AppVersion);
            return c;
        }

        public static bool IsNewer(string candidate, string current)
        {
            if (string.IsNullOrEmpty(candidate)) return false;
            if (string.IsNullOrEmpty(current)) return true;
            return Version.TryParse(Normalize(candidate), out var a) && Version.TryParse(Normalize(current), out var b) && a > b;
        }

        private static string Normalize(string v)
        {
            v = v.Trim().TrimStart('v', 'V');
            var digits = new string(v.TakeWhile(ch => char.IsDigit(ch) || ch == '.').ToArray()).Trim('.');
            return digits.Contains('.') ? digits : digits + ".0";
        }

        // ------------------------------------------------------------ FFmpeg

        public static async Task<string> LatestFfmpegAsync(CancellationToken ct)
        {
            using (var c = NewClient())
            {
                var r = await c.GetAsync(FfmpegVersionUrl, ct).ConfigureAwait(false);
                r.EnsureSuccessStatusCode();
                return (await r.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
            }
        }

        /// <summary>Downloads the FFmpeg build, checks its SHA-256 and puts ffmpeg.exe into the user's profile.</summary>
        public static async Task InstallFfmpegAsync(Action<long, long> onProgress, CancellationToken ct)
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "DropCopy", "ffmpeg-update-" + DateTime.Now.Ticks);
            Directory.CreateDirectory(tmpDir);
            string zip = Path.Combine(tmpDir, "ffmpeg.zip");
            using (var c = NewClient())
            {
                await DownloadAsync(c, FfmpegZipUrl, zip, onProgress, ct).ConfigureAwait(false);
                string expected = (await c.GetStringAsync(FfmpegZipUrl + ".sha256").ConfigureAwait(false)).Trim().Split(' ')[0];
                string actual;
                using (var sha = new SHA256Cng())
                using (var fs = File.OpenRead(zip))
                    actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(Loc.T("Upd.BadChecksum"));
            }

            Directory.CreateDirectory(Ffmpeg.UserDir);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var exe = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                          ?? throw new InvalidDataException(Loc.T("Upd.NoExe"));
                string target = Path.Combine(Ffmpeg.UserDir, "ffmpeg.exe");
                string staging = target + ".new";
                exe.ExtractToFile(staging, true);
                if (File.Exists(target)) File.Delete(target);
                File.Move(staging, target);
                var license = archive.Entries.FirstOrDefault(e => e.Name.Equals("LICENSE", StringComparison.OrdinalIgnoreCase));
                license?.ExtractToFile(Path.Combine(Ffmpeg.UserDir, "LICENSE.txt"), true);
            }
            try { File.Delete(zip); Directory.Delete(tmpDir); } catch { }
        }

        // ------------------------------------------------------------ DropCopy itself

#pragma warning disable CS0649 // filled by the JSON serializer
        [DataContract]
        private class Release
        {
            [DataMember(Name = "tag_name")] public string Tag;
            [DataMember(Name = "assets")] public Asset[] Assets;
        }

        [DataContract]
        private class Asset
        {
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "browser_download_url")] public string Url;
        }

#pragma warning restore CS0649

        public class AppUpdate { public string Version; public string SetupUrl; }

        /// <summary>The newest release with an installer, or null when there is none or nothing newer.</summary>
        public static async Task<AppUpdate> LatestAppAsync(CancellationToken ct)
        {
            using (var c = NewClient())
            {
                var r = await c.GetAsync(AppReleaseApi, ct).ConfigureAwait(false);
                if (!r.IsSuccessStatusCode) return null;
                using (var s = await r.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    var rel = (Release)new DataContractJsonSerializer(typeof(Release)).ReadObject(s);
                    var setup = rel?.Assets?.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                    if (setup == null || !IsNewer(rel.Tag, AppVersion.ToString())) return null;
                    return new AppUpdate { Version = rel.Tag.TrimStart('v', 'V'), SetupUrl = setup.Url };
                }
            }
        }

        public static async Task<string> DownloadAppAsync(AppUpdate u, Action<long, long> onProgress, CancellationToken ct)
        {
            string path = Path.Combine(Path.GetTempPath(), "DropCopy", $"DropCopy-{u.Version}-setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var c = NewClient()) await DownloadAsync(c, u.SetupUrl, path, onProgress, ct).ConfigureAwait(false);
            return path;
        }

        private static async Task DownloadAsync(HttpClient c, string url, string path, Action<long, long> onProgress, CancellationToken ct)
        {
            using (var r = await c.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                r.EnsureSuccessStatusCode();
                long total = r.Content.Headers.ContentLength ?? -1;
                using (var src = await r.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = File.Create(path))
                {
                    var buf = new byte[1 << 20];
                    long done = 0; int n;
                    while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                        done += n;
                        onProgress?.Invoke(done, total);
                    }
                }
            }
        }
    }
}

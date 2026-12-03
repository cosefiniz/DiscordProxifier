using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace DiscordUnblocker
{
    // Where updates come from: our own GitHub repo. dist/manifest.json lists every
    // downloadable file with its version and SHA256; nothing is installed unless the hash matches.
    public static class UpdateSource
    {
        public const string Owner = "cosefiniz"; // GitHub user that hosts the repo
        public const string Repo = "DiscordProxifier";
        public const string Branch = "main";

        public static bool Configured => Owner != "OWNER" || TestManifest != null;
        public static string Raw(string path) => $"https://raw.githubusercontent.com/{Owner}/{Repo}/{Branch}/{path}";
        public static string ManifestUrl => TestManifest ?? Raw("dist/manifest.json");
        public static string ReleasesPage => $"https://github.com/{Owner}/{Repo}/releases/latest";

        // Test hook, Debug builds only: DISCORDPROXIFIER_MANIFEST points the app at another
        // manifest (used to test self-updates against a local server). Release builds ignore it.
        static string TestManifest
        {
            get
            {
#if DEBUG
                return Environment.GetEnvironmentVariable("DISCORDPROXIFIER_MANIFEST");
#else
                return null;
#endif
            }
        }

        // True for an absolute https:// URL. Everything taken from the manifest and opened or
        // downloaded must pass this.
        public static bool IsHttpsUrl(string url)
        {
            Uri u;
            return !string.IsNullOrWhiteSpace(url)
                && Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)
                && u.Scheme == Uri.UriSchemeHttps
                && !string.IsNullOrEmpty(u.Host);
        }

        // Download sources: https only. Debug builds also accept plain http to the local machine
        // (the self-update test serves its manifest and files with a local http server).
        public static bool IsAllowedDownloadUrl(string url)
        {
            if (IsHttpsUrl(url))
                return true;
#if DEBUG
            Uri u;
            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)
                && u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)
                return true;
#endif
            return false;
        }
    }

    public class ManifestFile
    {
        [JsonProperty("version")] public string Version;
        [JsonProperty("sha256")] public string Sha256;
        [JsonProperty("path")] public string Path;
        [JsonProperty("size")] public long Size;
        [JsonProperty("url")] public string Url; // absolute (GitHub release asset); else Path is used

        public string Source => !string.IsNullOrEmpty(Url) ? Url : UpdateSource.Raw(Path);
    }

    public class Manifest
    {
        [JsonProperty("appVersion")] public string AppVersion;
        [JsonProperty("appDownload")] public string AppDownload;
        [JsonProperty("files")] public Dictionary<string, ManifestFile> Files = new Dictionary<string, ManifestFile>();

        public ManifestFile Get(string key)
        {
            ManifestFile f;
            return Files != null && Files.TryGetValue(key, out f) ? f : null;
        }
    }

    public class Updater
    {
        readonly Logger logger;
        readonly string dataDir;

        public Updater(Logger logger, string dataDir)
        {
            this.logger = logger;
            this.dataDir = dataDir;
        }

        // Keys in manifest.files, relative to Data\.
        // gost.exe (used until 2.2.0) is no longer published; old clients skip the missing entry.
        public static readonly string[] DataFiles = { "Tor.zip", "wgcf.exe", "wireproxy.exe", "x64/version.dll", "x86/version.dll", "bridges.json" };

        static HttpClient Client(TimeSpan timeout)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient { Timeout = timeout };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordProxifier/" + AppSetup.AppVersion);
            return c;
        }

        public async Task<Manifest> FetchManifestAsync()
        {
            if (!UpdateSource.Configured)
                return null;
            try
            {
                using (HttpClient c = Client(TimeSpan.FromSeconds(15)))
                {
                    string json = await c.GetStringAsync(UpdateSource.ManifestUrl + "?t=" + DateTime.UtcNow.Ticks);
                    return JsonConvert.DeserializeObject<Manifest>(json);
                }
            }
            catch (Exception ex)
            {
                logger.Log("Could not read the update manifest: " + ex.Message, LogType.WARNING);
                return null;
            }
        }

        public static string Sha256(string file)
        {
            using (var sha = SHA256.Create())
            using (FileStream s = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        // Downloads a manifest entry to 'target' and keeps it only if the SHA256 matches.
        public async Task<bool> DownloadVerifiedAsync(ManifestFile f, string target)
        {
            if (f == null || (string.IsNullOrEmpty(f.Path) && string.IsNullOrEmpty(f.Url)) || string.IsNullOrEmpty(f.Sha256))
                return false;
            if (!UpdateSource.IsAllowedDownloadUrl(f.Source))
            {
                logger.Log($"{f.Path ?? "manifest entry"}: download address is not https; skipped", LogType.ERROR);
                return false;
            }
            string part = target + ".part";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                logger.Log($"Downloading {f.Path ?? f.Url} ({f.Version})");
                using (HttpClient c = Client(TimeSpan.FromMinutes(10)))
                using (Stream src = await c.GetStreamAsync(f.Source))
                using (FileStream dst = File.Create(part))
                    await src.CopyToAsync(dst);
                string actual = Sha256(part);
                if (!actual.Equals(f.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    logger.Log($"{f.Path}: SHA256 mismatch (expected {f.Sha256}, got {actual}); discarded", LogType.ERROR);
                    File.Delete(part);
                    return false;
                }
                if (File.Exists(target))
                    File.Delete(target);
                File.Move(part, target);
                return true;
            }
            catch (Exception ex)
            {
                logger.Log($"Download of {f.Path} failed: {ex.Message}", LogType.ERROR);
                try
                {
                    File.Delete(part);
                }
                catch { }
                return false;
            }
        }

        // Fills in anything missing from Data\ (fresh install with a partial folder).
        public async Task EnsureFilesAsync(Manifest m)
        {
            foreach (string key in DataFiles)
            {
                string target = Path.Combine(dataDir, key.Replace('/', '\\'));
                if (key == "Tor.zip" && File.Exists(Path.Combine(dataDir, "Tor", "tor.exe")))
                    continue;
                if (File.Exists(target) || m.Get(key) == null)
                    continue;
                if (await DownloadVerifiedAsync(m.Get(key), target) && key == "Tor.zip")
                    InstallTorZip(target, m.Get(key).Version);
            }
        }

        // ---------- the app itself ----------

        public const string AppKey = "DiscordProxifier.exe";

        static string ExePath => Process.GetCurrentProcess().MainModule.FileName;

        // The manifest entry for a newer exe, or null when up to date / not published.
        public static ManifestFile AppUpdate(Manifest m)
        {
            ManifestFile f = m?.Get(AppKey);
            return f != null && IsNewer(f.Version, AppSetup.AppVersion) ? f : null;
        }

        // Downloads the new exe next to the running one and checks both the SHA256 and the
        // assembly version inside it. Returns the path of the verified file, or null.
        public async Task<string> DownloadAppAsync(ManifestFile f)
        {
            string target = ExePath + ".new";
            if (!await DownloadVerifiedAsync(f, target))
                return null;
            try
            {
                Version v = System.Reflection.AssemblyName.GetAssemblyName(target).Version;
                if (!IsNewer(v.ToString(3), AppSetup.AppVersion) || v.ToString(3) != new Version(f.Version).ToString(3))
                {
                    logger.Log($"Downloaded exe reports version {v}, expected {f.Version}; discarded", LogType.ERROR);
                    File.Delete(target);
                    return null;
                }
            }
            catch (Exception ex)
            {
                logger.Log("Downloaded exe is not a valid program: " + ex.Message, LogType.ERROR);
                try
                {
                    File.Delete(target);
                }
                catch { }
                return null;
            }
            return target;
        }

        // Swaps the running exe for the new one and starts it. A running exe can't be
        // overwritten on Windows but it can be renamed, so: exe -> exe.old, new -> exe.
        // The new process waits for this one to exit before its single-instance check.
        public bool SwapAndRestart(string newExe, bool startHidden)
        {
            string exe = ExePath;
            string old = exe + ".old";
            try
            {
                if (File.Exists(old))
                    File.Delete(old);
                File.Move(exe, old);
                try
                {
                    File.Move(newExe, exe);
                }
                catch
                {
                    File.Move(old, exe); // put the working exe back
                    throw;
                }
                string args = $"--updated --wait-pid {Process.GetCurrentProcess().Id}" + (startHidden ? " --tray" : "");
                Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WorkingDirectory = System.IO.Path.GetDirectoryName(exe) });
                logger.Log("Update installed, restarting");
                return true;
            }
            catch (Exception ex)
            {
                logger.Log("Could not install the update: " + ex.Message, LogType.ERROR);
                return false;
            }
        }

        // Removes the previous exe left behind by an update (it was still running back then).
        public static void CleanupOldExe()
        {
            try
            {
                string old = ExePath + ".old";
                if (File.Exists(old))
                    File.Delete(old);
                string part = ExePath + ".new";
                if (File.Exists(part))
                    File.Delete(part);
            }
            catch { }
        }

        // SHA256 check of the Data files against the manifest. Returns the keys that are missing
        // or differ (Tor.zip is skipped once Tor is unpacked; tor.exe itself is checked by running).
        public List<string> VerifyDataFiles(Manifest m)
        {
            List<string> keptNewer;
            return VerifyDataFiles(m, out keptNewer);
        }

        // keptNewer: the version.dll keys that differ from the manifest but are kept because the
        // installed DLL ranks newer than the published one (a local build). They are not "bad",
        // but they don't match either, so reports must not call them matching.
        public List<string> VerifyDataFiles(Manifest m, out List<string> keptNewer)
        {
            var bad = new List<string>();
            keptNewer = new List<string>();
            foreach (string key in DataFiles)
            {
                ManifestFile f = m.Get(key);
                if (f == null && key == "bridges.json")
                    continue; // not published by older manifests
                string path = System.IO.Path.Combine(dataDir, key.Replace('/', '\\'));
                if (f != null && key.EndsWith("version.dll") && File.Exists(path) && DllNewer(InstalledDllVersion, f.Version))
                {
                    // A newer version.dll than the published one (a local build): keep it.
                    if (!Sha256(path).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
                        keptNewer.Add(key);
                    continue;
                }
                if (key == "Tor.zip")
                {
                    if (!File.Exists(System.IO.Path.Combine(dataDir, "Tor", "tor.exe")))
                        bad.Add(key);
                    continue;
                }
                if (!File.Exists(path) || (f != null && !Sha256(path).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)))
                    bad.Add(key);
            }
            return bad;
        }

        // ---------- Tor's built-in bridges (updated automatically) ----------

        // Replaces Data\bridges.json when the published list differs (verified by SHA256).
        public async Task<bool> UpdateBridgesAsync(Manifest m)
        {
            ManifestFile f = m.Get("bridges.json");
            if (f == null)
                return false;
            string path = Path.Combine(dataDir, "bridges.json");
            if (File.Exists(path) && Sha256(path).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
            bool ok = await DownloadVerifiedAsync(f, path);
            if (ok)
                logger.Log("Tor built-in bridges updated (" + f.Version + ")");
            return ok;
        }

        // ---------- version.dll (updated automatically) ----------

        string DllVerFile => Path.Combine(dataDir, "DllVer");

        // version.dll versions: "dp-x.y.z" is our own DLL (v4+), "vX.Y.Z" the one from
        // aiqinxuancai/discord-proxy used before; ours always ranks higher. Only a newer one is installed.
        public static bool DllNewer(string candidate, string installed)
        {
            Tuple<int, Version> a = DllRank(candidate), b = DllRank(installed);
            return a.Item1 != b.Item1 ? a.Item1 > b.Item1 : a.Item2 > b.Item2;
        }

        static Tuple<int, Version> DllRank(string v)
        {
            v = (v ?? "").Trim();
            int family = v.StartsWith("dp-", StringComparison.OrdinalIgnoreCase) ? 2 : v.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            string num = family == 2 ? v.Substring(3) : family == 1 ? v.Substring(1) : v;
            Version parsed;
            return Tuple.Create(family, Version.TryParse(num, out parsed) ? parsed : new Version(0, 0));
        }

        public string InstalledDllVersion => File.Exists(DllVerFile) ? File.ReadAllText(DllVerFile).Trim() : "";

        public async Task<bool> UpdateDllAsync(Manifest m)
        {
            ManifestFile x64 = m.Get("x64/version.dll"), x86 = m.Get("x86/version.dll");
            if (x64 == null || x86 == null || !DllNewer(x64.Version, InstalledDllVersion))
                return false;
            string tmp = Path.Combine(dataDir, "dll-update");
            bool ok = await DownloadVerifiedAsync(x64, Path.Combine(tmp, "x64", "version.dll"))
                && await DownloadVerifiedAsync(x86, Path.Combine(tmp, "x86", "version.dll"));
            if (ok)
            {
                foreach (string arch in new[] { "x64", "x86" })
                {
                    Directory.CreateDirectory(Path.Combine(dataDir, arch));
                    File.Copy(Path.Combine(tmp, arch, "version.dll"), Path.Combine(dataDir, arch, "version.dll"), true);
                }
                File.WriteAllText(DllVerFile, x64.Version);
                logger.Log($"version.dll updated to {x64.Version}");
            }
            try
            {
                Directory.Delete(tmp, true);
            }
            catch { }
            return ok;
        }

        // ---------- Tor (updated from Settings) ----------

        string TorDir => Path.Combine(dataDir, "Tor");
        string TorVerFile => Path.Combine(TorDir, "TorVer");

        public string InstalledTorVersion()
        {
            try
            {
                if (File.Exists(TorVerFile))
                {
                    string cached = File.ReadAllText(TorVerFile).Trim();
                    if (cached.Length > 0)
                        return cached;
                }
                string exe = Path.Combine(TorDir, "tor.exe");
                if (!File.Exists(exe))
                    return null;
                var p = Process.Start(new ProcessStartInfo(exe, "--version")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                });
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                Match mt = Regex.Match(output, @"Tor version (\d+(\.\d+)+)");
                if (!mt.Success)
                    return null;
                File.WriteAllText(TorVerFile, mt.Groups[1].Value);
                return mt.Groups[1].Value;
            }
            catch
            {
                return null;
            }
        }

        public static bool IsNewer(string candidate, string installed)
        {
            Version a, b;
            if (!Version.TryParse(candidate ?? "", out a))
                return false;
            if (!Version.TryParse(installed ?? "", out b))
                return true;
            return a > b;
        }

        public bool TorUpdateAvailable(Manifest m)
        {
            ManifestFile f = m?.Get("Tor.zip");
            return f != null && IsNewer(f.Version, InstalledTorVersion());
        }

        // Downloads only; call InstallTorZip after tor.exe has been stopped.
        public async Task<string> DownloadTorAsync(Manifest m)
        {
            ManifestFile f = m.Get("Tor.zip");
            string tmp = Path.Combine(dataDir, "Tor.zip.new");
            return await DownloadVerifiedAsync(f, tmp) ? tmp : null;
        }

        // Replaces tor.exe and the pluggable transports; keeps Data\Tor\data (cached consensus).
        public bool InstallTorZip(string zipPath, string version)
        {
            try
            {
                using (ZipArchive zip = ZipFile.OpenRead(zipPath))
                {
                    // Every entry must land inside Data\Tor ("zip slip"); checked before anything
                    // is deleted, so a bad archive leaves the installed Tor untouched.
                    foreach (ZipArchiveEntry entry in zip.Entries)
                        if (SafeExtractPath(TorDir, entry.FullName) == null)
                        {
                            logger.Log("Tor install failed: the archive contains a path outside the Tor folder", LogType.ERROR);
                            return false;
                        }
                    string pt = Path.Combine(TorDir, "PluggableTransports");
                    if (Directory.Exists(pt))
                        Directory.Delete(pt, true);
                    Directory.CreateDirectory(TorDir);
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        string dest = SafeExtractPath(TorDir, entry.FullName);
                        if (dest == null)
                            throw new InvalidDataException("unsafe zip entry");
                        if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                        {
                            Directory.CreateDirectory(dest);
                            continue;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        entry.ExtractToFile(dest, true);
                    }
                }
                string final = Path.Combine(dataDir, "Tor.zip");
                if (!zipPath.Equals(final, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(final))
                        File.Delete(final);
                    File.Move(zipPath, final);
                }
                // Unknown version (first-run unpack of the bundled zip): let InstalledTorVersion ask
                // tor.exe. An empty file used to make every start report "Tor update available".
                if (string.IsNullOrEmpty(version))
                    File.Delete(TorVerFile);
                else
                    File.WriteAllText(TorVerFile, version);
                logger.Log($"Tor {version} installed");
                return true;
            }
            catch (Exception ex)
            {
                logger.Log("Tor install failed: " + ex.Message, LogType.ERROR);
                return false;
            }
        }

        // Full destination path of a zip entry under 'root', or null when the entry would land
        // outside it (".." segments, an absolute path, a drive letter, an NTFS stream name).
        public static string SafeExtractPath(string root, string entryName)
        {
            if (string.IsNullOrEmpty(entryName))
                return null;
            try
            {
                string full = Path.GetFullPath(root).TrimEnd('\\', '/') + "\\";
                string dest = Path.GetFullPath(Path.Combine(full, entryName));
                if (!dest.StartsWith(full, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (dest.IndexOf(':', full.Length) >= 0)
                    return null;
                return dest;
            }
            catch
            {
                return null; // invalid characters and the like
            }
        }
    }
}

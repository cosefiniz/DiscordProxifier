using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordUnblocker
{
    // Which links the downloader accepts: Discord's own domains only, over https. The app must
    // not turn into a general unblocking downloader (user decision, 2026-12-11).
    public static class DiscordLinks
    {
        static readonly string[] Domains = { "discord.com", "discordapp.com", "discordapp.net", "discord.media" };

        public static bool IsAllowed(Uri u)
        {
            if (u == null || !u.IsAbsoluteUri || u.Scheme != Uri.UriSchemeHttps)
                return false;
            string host = u.Host.ToLowerInvariant().TrimEnd('.');
            return Domains.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal));
        }

        // Every http(s) token in a pasted text: Discord links once each, the rest in refused.
        public static List<Uri> Parse(string text, out List<string> refused)
        {
            refused = new List<string>();
            var result = new List<Uri>();
            if (string.IsNullOrWhiteSpace(text))
                return result;
            foreach (string raw in text.Split(new[] { ' ', '\t', '\r', '\n', '<', '>', '"' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string token = raw.Trim().TrimEnd(')', ',', '.', ';');
                if (!token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !token.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;
                Uri u;
                if (Uri.TryCreate(token, UriKind.Absolute, out u) && IsAllowed(u))
                {
                    if (!result.Any(x => x.AbsoluteUri == u.AbsoluteUri))
                        result.Add(u);
                }
                else if (!refused.Contains(token))
                    refused.Add(token);
            }
            return result;
        }
    }

    public enum DownloadState
    {
        Queued,
        Running,
        Done,
        Failed,
        Canceled
    }

    // One download. Changed is raised on the context the download runs on (the UI thread in the app).
    public class DownloadItem
    {
        public Uri Url;
        public string FileName;
        public string FilePath;
        public long Received;
        public long Total = -1; // -1: unknown
        public double BytesPerSecond;
        public DownloadState State = DownloadState.Queued;
        public string Error; // localized, for the user
        public bool IsExecutable;
        public event Action Changed;
        internal CancellationTokenSource Cts = new CancellationTokenSource();

        public void Cancel()
        {
            try
            {
                Cts.Cancel();
            }
            catch { }
        }

        internal void Raise()
        {
            Changed?.Invoke();
        }
    }

    // Downloads Discord links through the app's local proxy (127.0.0.1:GostPort), so they take the
    // connected route (Direct / WARP / Tor), never a direct connection.
    public class Downloader
    {
        readonly Logger logger;
        readonly Func<int> proxyPort;
        readonly Func<bool> tlsHelperMissing;
        static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
        const int MaxRedirects = 5;

        static readonly string[] ExecutableExtensions =
        {
            ".exe", ".msi", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".scr", ".com", ".pif",
            ".lnk", ".jar", ".reg", ".hta", ".cpl", ".msc", ".vbe", ".wsh", ".wsc", ".url", ".website", ".chm",
            ".msp", ".mst", ".appx", ".appxbundle", ".msix", ".msixbundle", ".appinstaller", ".application",
            ".appref-ms", ".scf", ".settingcontent-ms", ".psm1", ".psd1", ".py", ".pyw", ".iso", ".img", ".vhd", ".vhdx",
        };

        // Windows' own list of types that are dangerous to open (kept current by Windows).
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        static extern bool AssocIsDangerous(string assoc);

        // proxyPort: the local proxy's port while connected, 0 when not.
        public Downloader(Logger logger, Func<int> proxyPort) : this(logger, proxyPort, null) { }

        // tlsHelperMissing: true while the Direct route has no helper. .NET's client speaks TLS 1.2
        // (SChannel on Windows 10), which the Direct route only carries through a helper, so the
        // download can't go out then and the user is told to switch routes.
        public Downloader(Logger logger, Func<int> proxyPort, Func<bool> tlsHelperMissing)
        {
            this.logger = logger;
            this.proxyPort = proxyPort;
            this.tlsHelperMissing = tlsHelperMissing;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024)
                return bytes + " B";
            string[] units = { "KB", "MB", "GB" };
            double v = bytes;
            int i = -1;
            do
            {
                v /= 1024;
                i++;
            }
            while (v >= 1024 && i < units.Length - 1);
            return v.ToString(v < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
        }

        public static bool IsExecutableName(string name)
        {
            string ext = Path.GetExtension(name ?? "").ToLowerInvariant();
            if (ext.Length == 0)
                return false;
            if (ExecutableExtensions.Contains(ext))
                return true;
            try
            {
                return AssocIsDangerous(ext);
            }
            catch
            {
                return false;
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

        public static string DownloadsFolder()
        {
            try
            {
                IntPtr p;
                if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
                {
                    string s = Marshal.PtrToStringUni(p);
                    Marshal.FreeCoTaskMem(p);
                    if (!string.IsNullOrEmpty(s))
                        return s;
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        // fixedName: save under this name and replace an older file (the installer); otherwise the
        // server's name, made unique.
        public async Task RunAsync(DownloadItem item, string folder, CancellationToken ct, string fixedName = null)
        {
            string part = null;
            bool writing = false; // an IOException while writing is the disk's fault, while reading the route's
            item.State = DownloadState.Running;
            item.Error = null;
            item.Received = 0;
            item.Total = -1;
            item.Raise();
            try
            {
                int port = Port();
                if (port == 0)
                {
                    Fail(item, "dl.err.offline", null);
                    return;
                }
                if (!DiscordLinks.IsAllowed(item.Url))
                {
                    Fail(item, "dl.err.notdiscord", null);
                    return;
                }
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, item.Cts.Token))
                using (var handler = new HttpClientHandler { Proxy = new WebProxy("127.0.0.1", port), UseProxy = true, AllowAutoRedirect = false })
                using (var http = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan })
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) DiscordProxifier");
                    Uri url = item.Url;
                    HttpResponseMessage resp = null;
                    for (int hop = 0; ; hop++)
                    {
                        resp = await WithTimeout(http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linked.Token), linked.Token);
                        int code = (int)resp.StatusCode;
                        if (code < 300 || code > 399 || code == 304)
                            break;
                        Uri next = resp.Headers.Location == null ? null : (resp.Headers.Location.IsAbsoluteUri ? resp.Headers.Location : new Uri(url, resp.Headers.Location));
                        resp.Dispose();
                        if (next == null || hop >= MaxRedirects || !DiscordLinks.IsAllowed(next))
                        {
                            logger.Log($"Download refused: redirect to {(next == null ? "nothing" : next.Host)}", LogType.WARNING);
                            Fail(item, "dl.err.redirect", null);
                            return;
                        }
                        url = next;
                    }
                    using (resp)
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            int code = (int)resp.StatusCode;
                            bool attachment = url.Host.EndsWith("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith("media.discordapp.net", StringComparison.OrdinalIgnoreCase);
                            logger.Log($"Download failed: HTTP {code} from {url.Host}", LogType.WARNING);
                            if ((code == 404 || code == 403) && attachment)
                                Fail(item, "dl.err.expired", null);
                            else
                                Fail(item, "dl.err.http", code);
                            return;
                        }
                        Directory.CreateDirectory(folder);
                        string path;
                        if (fixedName != null)
                        {
                            path = Path.Combine(folder, fixedName);
                            writing = true;
                            File.Delete(path);
                            File.Delete(path + ".part");
                            writing = false;
                        }
                        else
                            path = UniquePath(folder, NameFor(resp, url));
                        item.FileName = Path.GetFileName(path);
                        item.FilePath = path;
                        item.IsExecutable = IsExecutableName(item.FileName);
                        item.Total = resp.Content.Headers.ContentLength ?? -1;
                        item.Raise();
                        part = path + ".part";
                        using (Stream src = await resp.Content.ReadAsStreamAsync())
                        using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                        {
                            byte[] buf = new byte[65536];
                            var clock = Stopwatch.StartNew();
                            long lastBytes = 0;
                            double lastTick = 0;
                            while (true)
                            {
                                int n = await WithTimeout(src.ReadAsync(buf, 0, buf.Length, linked.Token), linked.Token);
                                if (n == 0)
                                    break;
                                writing = true;
                                await dst.WriteAsync(buf, 0, n, linked.Token);
                                writing = false;
                                item.Received += n;
                                double now = clock.Elapsed.TotalSeconds;
                                if (now - lastTick >= 0.25)
                                {
                                    item.BytesPerSecond = (item.Received - lastBytes) / (now - lastTick);
                                    lastBytes = item.Received;
                                    lastTick = now;
                                    item.Raise();
                                }
                            }
                        }
                        if (item.Total >= 0 && item.Received != item.Total)
                            throw new IOException("incomplete download");
                        writing = true;
                        File.Move(part, path);
                        writing = false;
                        part = null;
                        MarkOfTheWeb(path, item.Url);
                        item.State = DownloadState.Done;
                        item.BytesPerSecond = 0;
                        // No file name: the log goes into the diagnostic report, which users share.
                        logger.Log($"Downloaded a {Path.GetExtension(item.FileName)} file ({item.Received} bytes) from {item.Url.Host}");
                        item.Raise();
                    }
                }
            }
            catch (OperationCanceledException) when (item.Cts.IsCancellationRequested || ct.IsCancellationRequested)
            {
                item.State = DownloadState.Canceled;
                item.Error = L.T("dl.canceled");
                item.Raise();
            }
            catch (TimeoutException)
            {
                Fail(item, "dl.err.timeout", null);
            }
            catch (Exception ex) when (writing)
            {
                logger.Log("Download write failed: " + ex.Message, LogType.WARNING);
                Fail(item, "dl.err.disk", null);
            }
            catch (Exception ex)
            {
                logger.Log("Download failed: " + ex.GetBaseException().Message, LogType.WARNING);
                Fail(item, Port() == 0 ? "dl.err.offline" : HelperMissing() ? "dl.err.helper" : "dl.err.timeout", null);
            }
            finally
            {
                if (part != null)
                {
                    try
                    {
                        File.Delete(part);
                    }
                    catch { }
                }
            }
        }

        bool HelperMissing()
        {
            try
            {
                return tlsHelperMissing != null && tlsHelperMissing();
            }
            catch
            {
                return false;
            }
        }

        // 0 when not connected, or when the lookup itself fails.
        int Port()
        {
            try
            {
                return proxyPort();
            }
            catch
            {
                return 0;
            }
        }

        void Fail(DownloadItem item, string key, object arg)
        {
            item.State = DownloadState.Failed;
            item.BytesPerSecond = 0;
            item.Error = arg == null ? L.T(key) : L.F(key, arg);
            item.Raise();
        }

        // No progress for ReadTimeout: the route is down or stalled.
        static async Task<T> WithTimeout<T>(Task<T> task, CancellationToken ct)
        {
            Task done = await Task.WhenAny(task, Task.Delay(ReadTimeout, ct));
            ct.ThrowIfCancellationRequested();
            if (done != task)
            {
                var _ = task.ContinueWith(t => { var e = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException();
            }
            return await task;
        }

        static string NameFor(HttpResponseMessage resp, Uri url)
        {
            string name = null;
            var cd = resp.Content.Headers.ContentDisposition;
            if (cd != null)
                name = (cd.FileNameStar ?? cd.FileName)?.Trim('"', ' ');
            if (string.IsNullOrWhiteSpace(name))
            {
                string last = url.Segments.Length > 0 ? url.Segments[url.Segments.Length - 1] : "";
                name = Uri.UnescapeDataString(last.Trim('/'));
            }
            if (string.IsNullOrWhiteSpace(name))
                name = "download";
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            name = name.Trim(' ', '.');
            if (name.Length > 150)
                name = name.Substring(0, 120) + Path.GetExtension(name);
            return name.Length == 0 ? "download" : name;
        }

        static string UniquePath(string folder, string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            string path = Path.Combine(folder, name);
            for (int i = 1; File.Exists(path) || File.Exists(path + ".part"); i++)
                path = Path.Combine(folder, $"{stem} ({i}){ext}");
            return path;
        }

        // Windows then treats the file like any download from the internet (SmartScreen, Office).
        // (.NET Framework refuses ':' in paths, so the alternate stream is opened with CreateFileW.)
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

        static void MarkOfTheWeb(string path, Uri url)
        {
            try
            {
                byte[] text = System.Text.Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=" + url.GetLeftPart(UriPartial.Path) + "\r\n");
                using (var h = CreateFileW(path + ":Zone.Identifier", 0x40000000 /* GENERIC_WRITE */, 0, IntPtr.Zero, 2 /* CREATE_ALWAYS */, 0x80, IntPtr.Zero))
                {
                    if (h.IsInvalid)
                        return;
                    using (var fs = new FileStream(h, FileAccess.Write))
                        fs.Write(text, 0, text.Length);
                }
            }
            catch { }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordUnblocker
{
    // Discord always talks to gost's HTTP proxy (127.0.0.1:GostPort). gost forwards to a
    // SOCKS5 backend on 127.0.0.1:MainProxyPort, which is either Tor or WARP (wireproxy).
    // Switching modes only swaps the backend; Discord's shortcuts and arguments stay the same.
    public enum ProxyMode
    {
        Tor,
        Warp,
        Direct
    }

    public static class ProxyModes
    {
        // Order of the route switch, fastest first.
        public static readonly ProxyMode[] All = { ProxyMode.Direct, ProxyMode.Warp, ProxyMode.Tor };

        public static int Index(ProxyMode m)
        {
            return Array.IndexOf(All, m);
        }

        public static ProxyMode Parse(string s)
        {
            ProxyMode m;
            return Enum.TryParse((s ?? "").Trim(), true, out m) ? m : ProxyMode.Tor;
        }

        public static string ToConfig(ProxyMode m)
        {
            return m.ToString();
        }

        // The route's name in the UI language. Logs use LogName: they stay English.
        public static string Display(ProxyMode m)
        {
            return m == ProxyMode.Warp ? "WARP" : m == ProxyMode.Direct ? L.T("mode.direct") : "Tor";
        }

        public static string LogName(ProxyMode m)
        {
            return m == ProxyMode.Warp ? "WARP" : m == ProxyMode.Direct ? "Direct" : "Tor";
        }

        // What to suggest when a route fails: the next one that works differently.
        public static ProxyMode Next(ProxyMode m)
        {
            return m == ProxyMode.Direct ? ProxyMode.Warp : m == ProxyMode.Warp ? ProxyMode.Tor : ProxyMode.Direct;
        }
    }

    // Child processes assigned here are killed by Windows when this app exits or crashes,
    // so tor/gost/wireproxy can no longer be orphaned.
    internal static class ChildProcessJob
    {
        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        const int JobObjectExtendedLimitInformation = 9;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll")]
        static extern bool SetInformationJobObject(
            IntPtr hJob,
            int infoType,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength
        );

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        static readonly IntPtr job = Create();

        static IntPtr Create()
        {
            IntPtr h = CreateJobObject(IntPtr.Zero, null);
            if (h == IntPtr.Zero)
                return h;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            SetInformationJobObject(
                h,
                JobObjectExtendedLimitInformation,
                ref info,
                (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))
            );
            return h;
        }

        public static bool Add(Process p)
        {
            return job != IntPtr.Zero && AssignProcessToJobObject(job, p.Handle);
        }
    }

    public abstract class ProxyProcess
    {
        protected readonly Logger logger;
        protected readonly string dataDir;
        protected Process process;
        string lastLine;

        // Strips the timestamps tools prefix their lines with, so repeats can be detected.
        static readonly Regex TimestampRe = new Regex(
            @"^(\w+: )?(\d{4}/\d\d/\d\d \d\d:\d\d:\d\d|\w{3} \d\d \d\d:\d\d:\d\d\.\d+)\s*"
        );

        protected ProxyProcess(Logger logger, string dataDir)
        {
            this.logger = logger;
            this.dataDir = dataDir;
        }

        public abstract string Name { get; }

        public virtual bool IsAlive
        {
            get
            {
                try
                {
                    return process != null && !process.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }

        // Return true for output lines worth showing in the Logs window.
        protected virtual bool ShouldLog(string line)
        {
            return true;
        }

        protected virtual void OnOutput(string line) { }

        static LogType Severity(string line)
        {
            string l = line.ToLowerInvariant();
            if (l.Contains("[err]") || l.Contains("error") || l.Contains("fatal"))
                return LogType.ERROR;
            if (l.Contains("[warn]") || l.Contains("warning"))
                return LogType.WARNING;
            return LogType.NORMAL;
        }

        // Retire(): this object is finished for good. A process it was about to start is never
        // started (Launch and Guarded check under the same lock), and one already running stops.
        // The Direct route's helper needs this: a helper Tor shares Data\Tor with the Tor route,
        // and Stop() can run while the helper is still preparing its launch on another thread.
        readonly object launchLock = new object();
        bool retired;

        // Under the lock, so a second caller (e.g. the route's Stop() while the helper search
        // retires the same object) returns only after the process is gone.
        public void Retire()
        {
            lock (launchLock)
            {
                retired = true;
                Stop();
            }
        }

        // Runs f (e.g. writing a config file the next launch reads) unless Retire() ran.
        protected T Guarded<T>(Func<T> f)
        {
            lock (launchLock)
            {
                if (retired)
                    throw new OperationCanceledException();
                return f();
            }
        }

        protected Process Launch(string exe, string args, string workDir)
        {
            lock (launchLock)
            {
                if (retired)
                    throw new OperationCanceledException();
                // Assigned under the lock so a Retire() right after this sees it and stops it.
                process = LaunchUnguarded(exe, args, workDir);
                return process;
            }
        }

        Process LaunchUnguarded(string exe, string args, string workDir)
        {
            if (!File.Exists(exe))
                throw new ProxyFailure("DP-103", Path.GetFileName(exe), $"{Name}: {exe} not found");

            var p = new Process();
            p.StartInfo.FileName = exe;
            p.StartInfo.Arguments = args;
            p.StartInfo.WorkingDirectory = workDir;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.CreateNoWindow = true;
            p.StartInfo.RedirectStandardOutput = true;
            p.StartInfo.RedirectStandardError = true;
            // The Go tools and tor print UTF-8; the default OEM code page garbles it.
            p.StartInfo.StandardOutputEncoding = Encoding.UTF8;
            p.StartInfo.StandardErrorEncoding = Encoding.UTF8;
            p.EnableRaisingEvents = true;
            DataReceivedEventHandler h = (s, e) =>
            {
                if (e.Data == null)
                    return;
                OnOutput(e.Data);
                string key = TimestampRe.Replace(e.Data, "");
                if (key != lastLine && ShouldLog(e.Data))
                    logger.Log($"[{Name}] {e.Data}", Severity(e.Data));
                lastLine = key;
            };
            p.OutputDataReceived += h;
            p.ErrorDataReceived += h;

            logger.Log($"Starting {Name}: {Path.GetFileName(exe)} {args}");
            p.Start();
            if (!ChildProcessJob.Add(p))
                logger.Log($"{Name}: could not attach to job object", LogType.WARNING);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return p;
        }

        // Under the launch lock: a Retire() that comes in while this kills the process (e.g.
        // Tor between two bridge attempts) waits until the process is gone.
        public virtual void Stop()
        {
            lock (launchLock)
            {
                Process p = process;
                process = null;
                if (p == null)
                    return;
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill();
                        p.WaitForExit(3000);
                    }
                    logger.Log($"{Name} stopped");
                }
                catch (Exception ex)
                {
                    logger.Log($"Error stopping {Name}: {ex.Message}", LogType.ERROR);
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        // First port in [start, start+count) that nobody listens on, skipping 'avoid'.
        public static int FreePort(int start, int count, params int[] avoid)
        {
            for (int p = start; p < start + count; p++)
                if (Array.IndexOf(avoid, p) < 0 && !IsPortOpen(p))
                    return p;
            return start + count;
        }

        public static bool IsPortOpen(int port)
        {
            using (var c = new TcpClient())
            {
                try
                {
                    Task t = c.ConnectAsync(IPAddress.Loopback, port);
                    t.ContinueWith(x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return t.Wait(500) && c.Connected;
                }
                catch
                {
                    return false;
                }
            }
        }

        protected async Task<bool> WaitForPortAsync(int port, TimeSpan timeout, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsAlive)
                    return false;
                if (await Task.Run(() => IsPortOpen(port)))
                    return true;
                await Task.Delay(300, ct);
            }
            return false;
        }

        protected static void EnsurePortFree(int port)
        {
            if (IsPortOpen(port))
                throw new ProxyFailure("DP-101", port.ToString(), $"Port {port} is already in use");
        }
    }

    public abstract class ProxyBackend : ProxyProcess
    {
        protected ProxyBackend(Logger logger, string dataDir)
            : base(logger, dataDir) { }

        public abstract ProxyMode Mode { get; }

        // Localized progress line, e.g. "Connecting to Tor · 45%". Read by the UI timer.
        public string Progress { get; set; } = "";

        // 0..100 when the backend can tell, -1 otherwise.
        public int Percent { get; protected set; } = -1;

        // How long to wait for the end-to-end Discord probe once the backend is listening.
        public abstract TimeSpan ProbeTimeout { get; }

        // Throws ProxyFailure with a DP-xxx code on failure.
        public abstract Task StartAsync(int socksPort, Configuration cfg, CancellationToken ct);
    }

    public class TorBackend : ProxyBackend
    {
        public TorBackend(Logger logger, string dataDir)
            : base(logger, dataDir) { }

        public override string Name => "Tor";
        public override ProxyMode Mode => ProxyMode.Tor;
        public override TimeSpan ProbeTimeout => TimeSpan.FromSeconds(40);

        TaskCompletionSource<bool> bootstrapped;
        static readonly Regex BootstrapRe = new Regex(@"Bootstrapped (\d+)%");
        string bridgeKind; // the built-in bridge type of the current attempt, null without bridges
        int controlPort;
        string cookieFile;

        // Asks Tor for fresh circuits (a new exit). Discord often rejects or rate-limits a
        // particular exit (HTTP 403/429); a new exit fixes that in a second, without a restart.
        public async Task<bool> NewCircuitAsync()
        {
            if (!IsAlive || controlPort == 0 || !File.Exists(cookieFile))
                return false;
            try
            {
                string cookie = BitConverter.ToString(File.ReadAllBytes(cookieFile)).Replace("-", "");
                using (var c = new TcpClient())
                {
                    await c.ConnectAsync(IPAddress.Loopback, controlPort);
                    var s = c.GetStream();
                    var r = new StreamReader(s, Encoding.ASCII);
                    var w = new StreamWriter(s, Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
                    await w.WriteLineAsync("AUTHENTICATE " + cookie);
                    string auth = await r.ReadLineAsync();
                    await w.WriteLineAsync("SIGNAL NEWNYM");
                    string sig = await r.ReadLineAsync();
                    await w.WriteLineAsync("QUIT");
                    bool ok = auth != null && auth.StartsWith("250") && sig != null && sig.StartsWith("250");
                    logger.Log(ok ? "Tor: new circuits requested (NEWNYM)" : $"Tor: NEWNYM refused ({auth} / {sig})", ok ? LogType.NORMAL : LogType.WARNING);
                    return ok;
                }
            }
            catch (Exception ex)
            {
                logger.Log("Tor: NEWNYM failed: " + ex.Message, LogType.WARNING);
                return false;
            }
        }

        protected override bool ShouldLog(string line)
        {
            if (line.Contains("GeoIP"))
                return false; // the bundled zip has no geoip files; not needed for Discord
            return line.Contains("Bootstrapped") || line.Contains("[warn]") || line.Contains("[err]");
        }

        protected override void OnOutput(string line)
        {
            Match m = BootstrapRe.Match(line);
            if (m.Success)
            {
                Percent = int.Parse(m.Groups[1].Value);
                Progress = bridgeKind == null ? L.F("progress.tor", Percent) : L.F("progress.tor.bridge", bridgeKind, Percent);
                if (Percent == 100)
                    bootstrapped?.TrySetResult(true);
            }
        }

        // Accepts lines as given by bridges.torproject.org, with or without a leading "Bridge ".
        static string[] ParseBridges(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return new string[0];
            var result = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0 || l.StartsWith("#"))
                    continue;
                if (l.StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase))
                    l = l.Substring(7).Trim();
                result.Add(l);
            }
            return result.ToArray();
        }

        // A bridge line goes into torrc as "Bridge <line>", so it must stay one line: tabs become
        // spaces, any other control character (CR, LF, NUL, ...) rejects the line. Returns the
        // trimmed line, or null when it can't be used.
        public static string CleanBridgeLine(string line)
        {
            if (line == null)
                return null;
            string l = line.Replace('\t', ' ').Trim();
            if (l.Length == 0 || l.Length > 4096)
                return null;
            foreach (char ch in l)
                if (char.IsControl(ch) || ch == (char)0x2028 || ch == (char)0x2029)
                    return null;
            return l;
        }

        // Keeps the usable lines; skipped ones are logged by count only (never their content).
        string[] SafeBridgeLines(IEnumerable<string> lines, string source)
        {
            var ok = new List<string>();
            int bad = 0;
            foreach (string raw in lines)
            {
                string l = CleanBridgeLine(raw);
                if (l == null)
                    bad++;
                else
                    ok.Add(l);
            }
            if (bad > 0)
                logger.Log($"Tor: skipped {bad} invalid line(s) in {source} (control characters or empty)", LogType.WARNING);
            return ok.ToArray();
        }

        // Tor Expert Bundle 13.x shipped snowflake-client.exe and webtunnel-client.exe separately;
        // 14.x+ folds both into lyrebird.exe. Pick whatever exists under Data\Tor\PluggableTransports.
        static IEnumerable<string> TransportPluginLines(string torDir)
        {
            string pt = Path.Combine(torDir, "PluggableTransports");
            Func<string, bool> has = exe => File.Exists(Path.Combine(pt, exe));
            const string dir = "PluggableTransports\\";

            if (has("lyrebird.exe"))
            {
                var viaLyrebird = new List<string> { "meek_lite", "obfs2", "obfs3", "obfs4", "scramblesuit" };
                if (!has("webtunnel-client.exe"))
                    viaLyrebird.Add("webtunnel");
                if (!has("snowflake-client.exe"))
                    viaLyrebird.Add("snowflake");
                yield return $"ClientTransportPlugin {string.Join(",", viaLyrebird)} exec {dir}lyrebird.exe";
            }
            if (has("snowflake-client.exe"))
                yield return $"ClientTransportPlugin snowflake exec {dir}snowflake-client.exe";
            if (has("webtunnel-client.exe"))
                yield return $"ClientTransportPlugin webtunnel exec {dir}webtunnel-client.exe";
            if (has("conjure-client.exe"))
                yield return $"ClientTransportPlugin conjure exec {dir}conjure-client.exe -registerURL https://registration.refraction.network/api";
        }

        // Tor's own built-in bridges (Data\bridges.json, from the Tor Project's Moat API,
        // shipped and updated through the manifest). Kinds in the order they are tried.
        public static readonly string[] BuiltinKinds = { "obfs4", "snowflake", "meek" };

        public static Dictionary<string, string[]> LoadBuiltinBridges(string dataDir)
        {
            var result = new Dictionary<string, string[]>();
            try
            {
                string path = Path.Combine(dataDir, "bridges.json");
                if (!File.Exists(path))
                    return result;
                var o = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
                foreach (string kind in BuiltinKinds)
                {
                    Newtonsoft.Json.Linq.JToken tok = o[kind];
                    if (tok == null)
                        continue;
                    // An array of bridge lines (a single line may also come as a plain string).
                    IEnumerable<string> raw = tok is Newtonsoft.Json.Linq.JArray arr ? arr.Select(t => (string)t) : new[] { (string)tok };
                    string[] lines = raw.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).Distinct().ToArray();
                    if (lines.Length > 0)
                        result[kind] = lines;
                }
            }
            catch { }
            return result;
        }

        // One way of starting Tor: without bridges, with the user's bridges, or with one kind of
        // built-in bridge. Stall: give up when the bootstrap percentage hasn't moved for this long.
        class Attempt
        {
            public string Kind;      // null = no bridges, "custom" = the user's own, else a built-in kind
            public string[] Bridges;
            public TimeSpan Total, Stall;
        }

        // Only for the Direct route's helper, after the user's own bridges failed there: ignore
        // them and try only Tor's built-in bridges. Never Tor without bridges: someone who set
        // bridges may be hiding Tor use from the provider. Nothing is remembered in the config.
        public bool BuiltinBridgesOnly { get; set; }

        // Started as the Direct route's helper (a background route for Discord's updater) rather
        // than as the Tor route itself: a stalled attempt may give way to the next helper sooner.
        public bool IsHelper { get; set; }

        // True when the settings hold at least one usable bridge line of the user's own.
        public static bool HasOwnBridges(Configuration cfg)
        {
            return cfg != null && ParseBridges(cfg.TorBridges).Any(l => CleanBridgeLine(l) != null);
        }

        // No bootstrap progress for this long ends an attempt with the user's own bridges early
        // (it used to wait the whole 240 s). On the Tor route they are the only thing to try, so
        // it is patient: obfs4-like and vanilla 90 s, snowflake / meek / webtunnel / conjure
        // (slower to start) 120 s. As the Direct route's helper, where another helper follows,
        // the same values as the built-in kinds: 45 s and 70 s.
        static TimeSpan OwnBridgeStall(string[] lines, bool helper)
        {
            bool slow = lines.Any(l => Regex.IsMatch(l, @"^(snowflake|meek|meek_lite|webtunnel|conjure)\b", RegexOptions.IgnoreCase));
            return TimeSpan.FromSeconds(helper ? (slow ? 70 : 45) : (slow ? 120 : 90));
        }

        // Without bridges first; if Tor is blocked (stuck or exits), the built-in bridges in turn.
        // The kind that worked is remembered and tried first next time. The user's own bridges,
        // when set, are used alone (as before), with a stall timeout (OwnBridgeStall).
        public override async Task StartAsync(int socksPort, Configuration cfg, CancellationToken ct)
        {
            var plan = new List<Attempt>();
            string[] own = BuiltinBridgesOnly ? new string[0] : SafeBridgeLines(ParseBridges(cfg.TorBridges), "your bridge list");
            Dictionary<string, string[]> builtin = own.Length == 0 && (cfg.TorAutoBridges || BuiltinBridgesOnly) ? LoadBuiltinBridges(dataDir) : new Dictionary<string, string[]>();
            foreach (string kind in builtin.Keys.ToList())
            {
                builtin[kind] = SafeBridgeLines(builtin[kind], "the built-in " + kind + " bridges");
                if (builtin[kind].Length == 0)
                    builtin.Remove(kind);
            }
            if (own.Length > 0)
                plan.Add(new Attempt { Kind = "custom", Bridges = own, Total = TimeSpan.FromSeconds(240), Stall = OwnBridgeStall(own, IsHelper) });
            else if (builtin.Count == 0)
            {
                if (BuiltinBridgesOnly)
                    throw new ProxyFailure("DP-203", null, "Tor: no built-in bridges available");
                plan.Add(new Attempt { Total = TimeSpan.FromSeconds(120), Stall = TimeSpan.Zero });
            }
            else
            {
                if (!BuiltinBridgesOnly)
                    plan.Add(new Attempt { Total = TimeSpan.FromSeconds(90), Stall = TimeSpan.FromSeconds(35) });
                foreach (string kind in BuiltinKinds.Where(builtin.ContainsKey))
                {
                    bool slow = kind != "obfs4"; // snowflake/meek take longer to start
                    plan.Add(new Attempt
                    {
                        Kind = kind,
                        Bridges = builtin[kind],
                        Total = TimeSpan.FromSeconds(slow ? 150 : 100),
                        Stall = TimeSpan.FromSeconds(slow ? 70 : 45),
                    });
                }
                Attempt remembered = plan.FirstOrDefault(a => a.Kind != null && a.Kind == cfg.TorAutoBridge);
                if (remembered != null)
                {
                    plan.Remove(remembered);
                    plan.Insert(0, remembered);
                }
            }

            ProxyFailure last = null;
            for (int i = 0; i < plan.Count; i++)
            {
                Attempt a = plan[i];
                ct.ThrowIfCancellationRequested();
#if DEBUG
                if (a.Kind == null && plan.Count > 1 && Environment.GetEnvironmentVariable("DISCORDPROXIFIER_TOR_BLOCK_DIRECT") == "1")
                {
                    // Test hook (Debug builds only): behave as if this network blocked Tor without bridges.
                    logger.Log("Tor: test mode, skipping the attempt without bridges", LogType.WARNING);
                    last = new ProxyFailure("DP-201", null, "test: Tor without bridges blocked");
                    continue;
                }
#endif
                try
                {
                    await RunAttemptAsync(a, socksPort, cfg, ct);
                    if (a.Kind != "custom" && cfg.TorAutoBridge != a.Kind && plan.Count > 1 && !BuiltinBridgesOnly)
                    {
                        cfg.TorAutoBridge = a.Kind;
                        cfg.Save();
                    }
                    if (a.Kind != null && a.Kind != "custom")
                        logger.Log($"Tor: connected through the built-in {a.Kind} bridges");
                    return;
                }
                catch (ProxyFailure f)
                {
                    last = f;
                    if (plan.Count == 1)
                    {
                        // The user's own bridges were all there was to try: the card says so.
                        if (a.Kind == "custom" && f.Code == "DP-201")
                            throw new ProxyFailure(f.Code, f.Arg, f.Message) { Variant = ".own" };
                        throw;
                    }
                    string next = i < plan.Count - 1 ? "trying " + (plan[i + 1].Kind ?? "without bridges") : "no more bridges to try";
                    logger.Log($"Tor: {(a.Kind == null ? "without bridges" : a.Kind + " bridges")} didn't work ({f.Message}); {next}", LogType.WARNING);
                    base.Stop();
                }
            }
            if (plan.Count > 1)
                throw new ProxyFailure("DP-203", null, "Tor couldn't connect, even with the built-in bridges");
            throw last ?? new ProxyFailure("DP-201", null, "Tor did not connect");
        }

        async Task RunAttemptAsync(Attempt a, int socksPort, Configuration cfg, CancellationToken ct)
        {
            string torDir = Path.Combine(dataDir, "Tor");
            string dataDirectory = Path.Combine(torDir, "data");
            Directory.CreateDirectory(dataDirectory);
            EnsurePortFree(socksPort);

            string[] bridges = a.Bridges ?? new string[0];
            bridgeKind = a.Kind == null || a.Kind == "custom" ? null : a.Kind;
            var torrc = new StringBuilder();
            torrc.AppendLine($"SocksPort 127.0.0.1:{socksPort}");
            torrc.AppendLine($"DataDirectory {dataDirectory}");
            // Control port (cookie auth) so a new exit can be requested without restarting Tor.
            controlPort = FreePort(socksPort + 50, 30, int.Parse(cfg.GostPort));
            cookieFile = Path.Combine(dataDirectory, "control_auth_cookie");
            torrc.AppendLine($"ControlPort 127.0.0.1:{controlPort}");
            torrc.AppendLine("CookieAuthentication 1");
            if (bridges.Length > 0)
            {
                // Relative exec paths are resolved against tor's working directory (Data\Tor).
                torrc.AppendLine("UseBridges 1");
                foreach (string line in TransportPluginLines(torDir))
                    torrc.AppendLine(line);
                foreach (string b in bridges)
                {
                    string clean = CleanBridgeLine(b); // already filtered in StartAsync; checked again here
                    if (clean != null)
                        torrc.AppendLine("Bridge " + clean);
                }
                logger.Log(bridgeKind == null ? $"Tor: using {bridges.Length} bridge(s)" : $"Tor: trying the built-in {bridgeKind} bridges ({bridges.Length})");
            }
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bootstrapped = done;
            Percent = 0;
            Progress = bridgeKind == null ? L.F("progress.tor", 0) : L.F("progress.tor.bridge", bridgeKind, 0);
            ct.ThrowIfCancellationRequested();
            // torrc and Data\Tor are shared with any other TorBackend (the Tor route and the Direct
            // route's helper): once this one is retired it must not rewrite torrc or start tor.
            process = Guarded(() =>
            {
                File.WriteAllText(Path.Combine(torDir, "torrc"), torrc.ToString());
                return Launch(Path.Combine(torDir, "tor.exe"), "-f torrc", torDir);
            });
            process.Exited += (s, e) => done.TrySetResult(false);

            // Bridges (especially snowflake) can take minutes to bootstrap; a stalled attempt
            // (no progress for a.Stall) gives way to the next one sooner.
            var started = DateTime.Now;
            var lastMove = DateTime.Now;
            int lastPercent = -1;
            using (ct.Register(() => done.TrySetCanceled()))
            {
                while (!done.Task.IsCompleted)
                {
                    await Task.WhenAny(done.Task, Task.Delay(1000));
                    if (done.Task.IsCompleted)
                        break;
                    if (Percent != lastPercent)
                    {
                        lastPercent = Percent;
                        lastMove = DateTime.Now;
                    }
                    if (DateTime.Now - started > a.Total)
                        throw new ProxyFailure("DP-201", null, $"Tor did not finish bootstrapping in {a.Total.TotalSeconds}s");
                    if (a.Stall > TimeSpan.Zero && DateTime.Now - lastMove > a.Stall)
                        throw new ProxyFailure("DP-201", null, $"Tor stalled at {Percent}% for {a.Stall.TotalSeconds}s ({(int)(DateTime.Now - started).TotalSeconds}s after start)");
                }
                if (!await done.Task)
                    throw new ProxyFailure("DP-202", null, "Tor exited during bootstrap");
            }
            if (!await WaitForPortAsync(socksPort, TimeSpan.FromSeconds(10), ct))
                throw new ProxyFailure("DP-202", null, "Tor is not listening on its SOCKS port");
        }
    }

    public class WarpBackend : ProxyBackend
    {
        public WarpBackend(Logger logger, string dataDir)
            : base(logger, dataDir) { }

        public override string Name => "WARP";
        public override ProxyMode Mode => ProxyMode.Warp;
        public override TimeSpan ProbeTimeout => TimeSpan.FromSeconds(20);

        // Set once wireproxy reports a WireGuard handshake response from Cloudflare.
        public bool HandshakeSeen { get; private set; }

        // True when this start created the WARP account; such accounts can take a minute
        // or two before Cloudflare routes their traffic (seen as HTTP 503 from gost).
        public bool FreshAccount { get; private set; }

        string WarpDir => Path.Combine(dataDir, "Warp");
        string AccountFile => Path.Combine(WarpDir, "wgcf-account.toml");
        string ProfileFile => Path.Combine(WarpDir, "wgcf-profile.conf");
        string ActiveProfileFile => Path.Combine(WarpDir, "wgcf-profile.active.conf");

        public static bool HasAccount(string dataDir)
        {
            return File.Exists(Path.Combine(dataDir, "Warp", "wgcf-account.toml"));
        }

        // wireproxy's debug output starts ~50 "Routine: … started" lines; keep only the useful ones.
        protected override bool ShouldLog(string line)
        {
            if (line.Contains("Routine:") || line.Contains("UAPI:") || line.Contains("worker"))
                return false;
            if (scanning)
                return false; // the scan logs one line per candidate itself
            // After the first successful handshake WireGuard repeats handshakes and keepalives
            // every couple of minutes; they only add noise.
            return !(HandshakeSeen && (line.Contains("handshake") || line.Contains("keepalive")));
        }

        protected override void OnOutput(string line)
        {
            if (line.Contains("Received handshake response"))
                HandshakeSeen = true;
        }

        async Task<bool> RunWgcfAsync(string args, CancellationToken ct)
        {
            var helper = new WgcfRunner(logger, dataDir);
            return await helper.RunAsync(Path.Combine(dataDir, "wgcf.exe"), args, WarpDir, ct);
        }

        public override async Task StartAsync(int socksPort, Configuration cfg, CancellationToken ct)
        {
            Directory.CreateDirectory(WarpDir);
            EnsurePortFree(socksPort);

            if (!File.Exists(AccountFile))
            {
                if (!cfg.WarpTosAccepted)
                    throw new ProxyFailure("DP-301", null, "WARP: Cloudflare terms were not accepted");
                Progress = L.T("progress.warp.register");
                if (!await RunWgcfAsync("register --accept-tos", ct) || !File.Exists(AccountFile))
                    throw new ProxyFailure("DP-301", null, "WARP: registration failed");
                FreshAccount = true;
            }
            if (!File.Exists(ProfileFile))
            {
                Progress = L.T("progress.warp.profile");
                if (!await RunWgcfAsync("generate", ct) || !File.Exists(ProfileFile))
                    throw new ProxyFailure("DP-301", null, "WARP: profile generation failed");
            }

            // The default endpoint (engage.cloudflareclient.com:2408) is blocked by some ISPs;
            // an override such as 162.159.192.1:2408 or another WARP port can get around that.
            // The user's own override wins; otherwise one the scan found earlier.
            string own = !string.IsNullOrWhiteSpace(cfg.WarpEndpoint) ? cfg.WarpEndpoint.Trim() : null;
            string auto = !string.IsNullOrWhiteSpace(cfg.WarpAutoEndpoint) ? cfg.WarpAutoEndpoint.Trim() : null;
            if (own != null && !IsValidEndpoint(own))
            {
                logger.Log("WARP: the custom endpoint in the settings is not a valid host:port; ignored", LogType.WARNING);
                own = null;
            }
            if (auto != null && !IsValidEndpoint(auto))
            {
                logger.Log("WARP: the remembered scan endpoint is not a valid host:port; ignored", LogType.WARNING);
                auto = null;
            }
            string endpoint = own ?? auto;
            if (endpoint != null)
                logger.Log(own == null ? $"WARP: endpoint found by scan {endpoint}" : "WARP: using the custom endpoint from the settings");
            await LaunchWithEndpointAsync(socksPort, endpoint, ct);
        }

        // Writes the active profile (with an endpoint override, or the profile's own one when
        // null) and starts wireproxy on socksPort.
        async Task LaunchWithEndpointAsync(int socksPort, string endpoint, CancellationToken ct)
        {
            string profile = File.ReadAllText(ProfileFile);
            if (endpoint != null && !IsValidEndpoint(endpoint))
            {
                logger.Log("WARP: endpoint override is not a valid host:port; using the profile's own", LogType.WARNING);
                endpoint = null;
            }
#if DEBUG
            string effective = endpoint ?? DefaultEndpoint(profile);
            // Test hook (Debug builds only): endpoints listed here behave as if this network blocked them.
            string blocked = Environment.GetEnvironmentVariable("DISCORDPROXIFIER_WARP_BLOCK");
            if (!string.IsNullOrEmpty(blocked) && effective != null && blocked.Split(',').Any(x => x.Trim().Equals(effective, StringComparison.OrdinalIgnoreCase)))
                endpoint = "192.0.2.1:" + effective.Substring(effective.LastIndexOf(':') + 1);
#endif
            if (endpoint != null)
            {
                string value = endpoint;
                profile = Regex.Replace(profile, @"^\s*Endpoint\s*=.*$", m => "Endpoint = " + value, RegexOptions.Multiline);
            }
            if (Progress.Length == 0 || !Progress.Contains("·"))
                Progress = L.T("progress.warp.connect");
            ct.ThrowIfCancellationRequested();
            HandshakeSeen = false;
            // Data\Warp is shared with any other WarpBackend (the WARP route and the Direct
            // route's helper): once this one is retired it must not rewrite the files or launch.
            process = Guarded(() =>
            {
                File.WriteAllText(ActiveProfileFile, profile);
                File.WriteAllText(
                    Path.Combine(WarpDir, "wireproxy.conf"),
                    $"WGConfig = {ActiveProfileFile.Replace('\\', '/')}\r\n\r\n[Socks5]\r\nBindAddress = 127.0.0.1:{socksPort}\r\n"
                );
                return Launch(Path.Combine(dataDir, "wireproxy.exe"), "-c wireproxy.conf", WarpDir);
            });
            // wireproxy listens immediately even if WireGuard can't reach Cloudflare;
            // the manager's end-to-end probe decides whether WARP actually works.
            if (!await WaitForPortAsync(socksPort, TimeSpan.FromSeconds(10), ct))
                throw new ProxyFailure("DP-303", null, "wireproxy did not start listening");
        }

        // host:port for wireproxy's Endpoint line: a DNS name, an IPv4 address or a bracketed
        // IPv6 address, then a port 1-65535. Nothing else (no spaces, control characters, '$').
        static readonly Regex EndpointRx = new Regex(
            @"^(?:(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)*[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?|\[[0-9A-Fa-f:.]{2,45}\]):([0-9]{1,5})\z",
            RegexOptions.CultureInvariant);

        public static bool IsValidEndpoint(string endpoint)
        {
            if (string.IsNullOrEmpty(endpoint) || endpoint.Length > 260)
                return false;
            Match m = EndpointRx.Match(endpoint);
            int port;
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out port) || port < 1 || port > 65535)
                return false;
            if (endpoint.StartsWith("["))
            {
                System.Net.IPAddress ip;
                return System.Net.IPAddress.TryParse(endpoint.Substring(1, endpoint.IndexOf(']') - 1), out ip)
                    && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            }
            return true;
        }

        // The user's own endpoint from the settings, only when it is one Start would use.
        // An invalid value is ignored there, so it must not count as "has its own endpoint"
        // anywhere else either (e.g. the endpoint scan).
        public static bool HasValidOwnEndpoint(Configuration cfg)
        {
            return cfg != null && !string.IsNullOrWhiteSpace(cfg.WarpEndpoint) && IsValidEndpoint(cfg.WarpEndpoint.Trim());
        }

        static string DefaultEndpoint(string profile)
        {
            Match m = Regex.Match(profile, @"^\s*Endpoint\s*=\s*(\S+)", RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value : null;
        }

        // Cloudflare serves WARP on other address blocks and UDP ports too; some networks only
        // block the default one. Ordered so the likeliest work first; kept short because each
        // try restarts wireproxy (a few seconds).
        public static readonly string[] ScanCandidates = BuildCandidates();
        bool scanning;

        static string[] BuildCandidates()
        {
            var list = new List<string>();
            string[] ips = { "162.159.192.1", "162.159.195.1", "188.114.98.1" };
            foreach (int port in new[] { 2408, 500, 1701, 4500 })
                foreach (string ip in ips)
                    list.Add(ip + ":" + port);
            foreach (int port in new[] { 854, 878, 2371, 7559, 8854 })
                list.Add("162.159.193.10:" + port);
            return list.ToArray();
        }

        // Tries the candidates in turn and stops at the first one that completes a real WireGuard
        // handshake (wireproxy logs it). Leaves wireproxy running on that endpoint; null if none.
        public async Task<string> ScanAsync(int socksPort, CancellationToken ct)
        {
            string[] candidates = ScanCandidates;
            scanning = true;
            try
            {
                for (int i = 0; i < candidates.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string ep = candidates[i];
                    Progress = L.F("progress.warp.scan", i + 1, candidates.Length);
                    Stop();
                    await LaunchWithEndpointAsync(socksPort, ep, ct);
                    // WireGuard only handshakes when there's traffic: open one tunnel through it.
                    var kick = new TcpClient();
                    Sockets.NoInherit(kick.Client);
                    Task<NetworkStream> c = Sockets.Socks5ConnectAsync(kick, socksPort, "1.1.1.1", 443);
                    var sw = Stopwatch.StartNew();
                    while (!HandshakeSeen && sw.Elapsed < TimeSpan.FromSeconds(4))
                        await Task.Delay(150, ct);
                    try
                    {
                        kick.Close();
                    }
                    catch { }
                    _ = c.ContinueWith(t => { var ex = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted); // observe the failed kick
                    if (HandshakeSeen)
                    {
                        logger.Log($"WARP scan: {ep} answers (try {i + 1} of {candidates.Length})");
                        return ep;
                    }
                    logger.Log($"WARP scan: {ep} no handshake");
                }
                Stop();
                return null;
            }
            finally
            {
                scanning = false;
            }
        }
    }

    // Runs one-shot wgcf commands (register / generate) and waits for them to exit.
    class WgcfRunner : ProxyProcess
    {
        public WgcfRunner(Logger logger, string dataDir)
            : base(logger, dataDir) { }

        public override string Name => "wgcf";

        public async Task<bool> RunAsync(string exe, string args, string workDir, CancellationToken ct)
        {
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process = Launch(exe, args, workDir);
            process.Exited += (s, e) => exited.TrySetResult(true);
            if (process.HasExited)
                exited.TrySetResult(true);
            using (ct.Register(() => exited.TrySetCanceled()))
            {
                Task done = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(60)));
                if (done != exited.Task)
                {
                    logger.Log($"wgcf {args} timed out", LogType.ERROR);
                    Stop();
                    return false;
                }
                await exited.Task;
            }
            process.WaitForExit(); // flush redirected output
            int code = process.ExitCode;
            Stop();
            return code == 0;
        }
    }

    public class ProbeResult
    {
        public bool Ok;
        public int Status; // 0 when no HTTP response was received
        public long Ms;
        public string Detail;
    }

    public class TestItem
    {
        public string Name;
        public bool Reachable;
        public ProbeResult Result;
    }

    public class ProxyManager
    {
        readonly Logger logger;
        readonly string dataDir;
        readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        CancellationTokenSource cts = new CancellationTokenSource();
        LocalHttpProxy gost; // the HTTP proxy Discord uses (formerly gost.exe)
        ProxyBackend backend;
        int httpPort;
        int socksPort;
        string progress = "";

        public ProxyManager(Logger logger, string dataDir)
        {
            this.logger = logger;
            this.dataDir = dataDir;
        }

        public string DataDir => dataDir;
        public bool IsStarting { get; private set; }
        public bool IsRunning => gost != null && backend != null && !IsStarting;
        public bool IsHealthy => IsRunning && gost.IsAlive && backend.IsAlive;
        public ProxyMode? ActiveMode => IsRunning ? backend.Mode : (ProxyMode?)null;
        public int HttpPort => httpPort;
        public AppError LastError { get; private set; }
        public long LastLatencyMs { get; private set; }

        // Raised (on the caller's context) when WARP failed and Tor was used instead.
        public event Action FellBackToTor;

        // Raised when the WARP scan found a working endpoint (the address).
        public event Action<string> WarpEndpointFound;

        // Raised (on a background thread) when the Direct route's helper for TLS 1.2 traffic
        // (Discord's updater) changed state: found, broken, working again.
        public event Action HelperChanged;

        // The running Direct route (its helper state), null on other routes or when stopped.
        public DirectBackend Direct => IsRunning ? backend as DirectBackend : null;

        // Watchdog: a cheap re-check of the Direct helper (force: after resume / network change).
        public Task CheckHelperAsync(bool force)
        {
            DirectBackend d = Direct;
            return d != null ? d.CheckHelperAsync(force) : Task.CompletedTask;
        }

        // DP-603 "Try again": look for a working helper now; the Direct route itself stays up.
        public bool RetryHelper()
        {
            DirectBackend d = Direct;
            return d != null && d.RetryHelperNow();
        }

        // Discord's updater manifest: what updater.node asks for first. Fetched with HttpClient,
        // which is TLS 1.2 here like updater.node on Windows 10, so on the Direct route it goes
        // through the helper; any HTTP answer below 500 (except 403/429) means the path works.
        public const string UpdaterUrl = "https://updates.discord.com/distributions/app/manifests/latest?channel=stable&platform=win&arch=x64";

        public static bool Reachable(ProbeResult r)
        {
            return r != null && r.Status > 0 && r.Status != 403 && r.Status != 429 && r.Status < 500;
        }

        public string Progress
        {
            get
            {
                ProxyBackend b = backend;
                return b != null && b.Progress.Length > 0 ? b.Progress : progress;
            }
        }

        public int Percent
        {
            get
            {
                ProxyBackend b = backend;
                return b != null ? b.Percent : -1;
            }
        }

        // Which part died, for the "stopped unexpectedly" status; null while healthy.
        public string DeadPart
        {
            get
            {
                if (!IsRunning)
                    return null;
                if (!gost.IsAlive)
                    return gost.Name;
                if (!backend.IsAlive)
                    return backend.Name;
                return null;
            }
        }

        // Quick end-to-end check of the running route, used by the watchdog.
        public async Task<ProbeResult> HealthCheckAsync()
        {
            ProxyBackend b = backend;
            if (!IsRunning || b == null)
                return null;
            return b is DirectBackend
                ? await TlsProbe.ProbeAsync(httpPort, "discord.com", TimeSpan.FromSeconds(15), CancellationToken.None)
                : await ProbeAsync(httpPort, ProbeUrl, TimeSpan.FromSeconds(20), CancellationToken.None);
        }

        public async Task<bool> NewCircuitAsync()
        {
            var tor = backend as TorBackend;
            return tor != null && await tor.NewCircuitAsync();
        }

        // Kills tor/gost/wireproxy left over from a crashed earlier run (only those under our Data dir).
        public void KillOrphans()
        {
            foreach (string name in new[] { "tor", "gost", "wireproxy" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        string path = p.MainModule.FileName;
                        if (path.StartsWith(dataDir, StringComparison.OrdinalIgnoreCase))
                        {
                            logger.Log($"Killing leftover {name} (pid {p.Id})", LogType.WARNING);
                            p.Kill();
                        }
                    }
                    catch { }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
        }

        // tor/gost/wireproxy started by *another* DiscordProxifier copy (e.g. the old 01A build).
        // 01A never stopped them on exit, so they keep holding the ports. Matched by the
        // DiscordProxifier Data layout so Tor Browser and unrelated programs are left alone.
        public List<Process> FindForeignLeftovers()
        {
            var result = new List<Process>();
            var suffixes = new[] { "\\data\\gost.exe", "\\data\\tor\\tor.exe", "\\data\\wireproxy.exe" };
            foreach (string name in new[] { "tor", "gost", "wireproxy" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        string path = p.MainModule.FileName;
                        string lower = path.ToLowerInvariant();
                        bool layout = Array.Exists(suffixes, s => lower.EndsWith(s));
                        if (layout && !path.StartsWith(dataDir, StringComparison.OrdinalIgnoreCase))
                        {
                            result.Add(p);
                            continue;
                        }
                    }
                    catch { }
                    p.Dispose();
                }
            }
            return result;
        }

        static ProxyBackend Create(ProxyMode mode, Logger logger, string dataDir)
        {
            switch (mode)
            {
                case ProxyMode.Warp:
                    return new WarpBackend(logger, dataDir);
                case ProxyMode.Direct:
                    return new DirectBackend(logger, dataDir);
                default:
                    return new TorBackend(logger, dataDir);
            }
        }

        CancellationToken ResetToken()
        {
            cts.Cancel();
            cts = new CancellationTokenSource();
            return cts.Token;
        }

        public async Task<bool> StartAsync(ProxyMode mode, Configuration cfg)
        {
            CancellationToken ct = ResetToken();
            await gate.WaitAsync();
            try
            {
                StopAllInternal();
                LastError = null;
                IsStarting = true;
                httpPort = int.Parse(cfg.GostPort);
                socksPort = int.Parse(cfg.MainProxyPort);

                progress = L.T("progress.gost");
                gost = new LocalHttpProxy(logger);
                await gost.StartAsync(httpPort, socksPort, ct);
                return await StartBackendAsync(mode, cfg, ct);
            }
            catch (OperationCanceledException)
            {
                StopAllInternal();
                return false;
            }
            catch (ProxyFailure f)
            {
                Fail(f);
                return false;
            }
            catch (Exception ex)
            {
                Fail(new ProxyFailure("DP-102", httpPort.ToString(), ex.Message));
                return false;
            }
            finally
            {
                IsStarting = false;
                progress = "";
                gate.Release();
            }
        }

        // Swaps only the SOCKS backend; gost and Discord's proxy setting are untouched.
        public async Task<bool> SwitchModeAsync(ProxyMode mode, Configuration cfg)
        {
            if (gost == null || !gost.IsAlive || cfg.GostPort != httpPort.ToString() || cfg.MainProxyPort != socksPort.ToString())
                return await StartAsync(mode, cfg);

            CancellationToken ct = ResetToken();
            await gate.WaitAsync();
            try
            {
                LastError = null;
                IsStarting = true;
                logger.Log($"Switching mode to {ProxyModes.LogName(mode)}");
                backend?.Stop();
                backend = null;
                return await StartBackendAsync(mode, cfg, ct);
            }
            catch (OperationCanceledException)
            {
                StopAllInternal();
                return false;
            }
            catch (ProxyFailure f)
            {
                Fail(f);
                return false;
            }
            catch (Exception ex)
            {
                Fail(new ProxyFailure("DP-401", "error", ex.Message));
                return false;
            }
            finally
            {
                IsStarting = false;
                gate.Release();
            }
        }

        // Order for the automatic route: the preferred (last working) mode, then the rest fastest
        // first. WARP is only tried once its terms were accepted (no dialogs during auto).
        static List<ProxyMode> AutoOrder(ProxyMode preferred, Configuration cfg)
        {
            var order = new List<ProxyMode> { preferred };
            order.AddRange(ProxyModes.All.Where(m => m != preferred));
            if (!cfg.WarpTosAccepted)
                order.Remove(ProxyMode.Warp);
            return order;
        }

        async Task<bool> StartBackendAsync(ProxyMode mode, Configuration cfg, CancellationToken ct)
        {
            if (cfg.AutoRoute)
            {
                List<ProxyMode> order = AutoOrder(mode, cfg);
                var tried = new List<string>();    // UI language: the DP-700 card
                var triedLog = new List<string>(); // English: the log (Fail logs the message)
                foreach (ProxyMode m in order)
                {
                    try
                    {
                        logger.Log($"Auto route: trying {ProxyModes.LogName(m)}");
                        progress = L.F("progress.auto", ProxyModes.Display(m));
                        await TryBackendAsync(m, cfg, ct);
                        return true;
                    }
                    catch (ProxyFailure f)
                    {
                        logger.Log($"Auto route: {ProxyModes.LogName(m)} failed ({f.Code})", LogType.WARNING);
                        tried.Add($"{ProxyModes.Display(m)} {f.Code}");
                        triedLog.Add($"{ProxyModes.LogName(m)} {f.Code}");
                    }
                }
                // With the user's own Tor bridges, "bridges usually help" isn't the advice: theirs failed.
                throw new ProxyFailure("DP-700", string.Join(", ", tried), "No route works: " + string.Join(", ", triedLog))
                {
                    Variant = TorBackend.HasOwnBridges(cfg) ? ".own" : null
                };
            }
            try
            {
                await TryBackendAsync(mode, cfg, ct);
                return true;
            }
            catch (ProxyFailure f) when (mode == ProxyMode.Warp && cfg.WarpFallbackToTor)
            {
                logger.Log($"WARP failed ({f.Code}: {f.Message}), falling back to Tor", LogType.WARNING);
                FellBackToTor?.Invoke();
                await TryBackendAsync(ProxyMode.Tor, cfg, ct);
                return true;
            }
        }

        async Task TryBackendAsync(ProxyMode mode, Configuration cfg, CancellationToken ct)
        {
            backend?.Stop();
            backend = Create(mode, logger, dataDir);
            var direct = backend as DirectBackend;
            if (direct != null)
                direct.HelperChanged += () => HelperChanged?.Invoke();
            try
            {
                await backend.StartAsync(socksPort, cfg, ct);

                backend.Progress = L.T("progress.testing");
                ProxyBackend b = backend;
                Func<Task<ProbeResult>> probe = b is DirectBackend
                    ? (Func<Task<ProbeResult>>)(() => TlsProbe.ProbeAsync(httpPort, "discord.com", b.ProbeTimeout, ct))
                    : () => ProbeAsync(httpPort, ProbeUrl, b.ProbeTimeout, ct);
                ProbeResult r = await probe();
                var warp = backend as WarpBackend;
                if (!r.Ok && warp != null && warp.FreshAccount)
                {
                    // New WARP accounts often answer 503 for the first minute or so.
                    backend.Progress = L.T("progress.warp.activating");
                    var sw = Stopwatch.StartNew();
                    while (!r.Ok && sw.Elapsed < TimeSpan.FromSeconds(75))
                    {
                        await Task.Delay(5000, ct);
                        r = await probe();
                    }
                }
                else if (!r.Ok && warp != null && !warp.HandshakeSeen && cfg.WarpAutoScan && !WarpBackend.HasValidOwnEndpoint(cfg))
                {
                    // No WireGuard handshake at all: this network probably blocks the endpoint.
                    // Look for another address/port Cloudflare serves WARP on.
                    logger.Log("WARP: no handshake, scanning for a working endpoint", LogType.WARNING);
                    string found = await warp.ScanAsync(socksPort, ct);
                    if (found != null)
                    {
                        warp.Progress = L.T("progress.testing");
                        r = await probe();
                        if (r.Ok && cfg.WarpAutoEndpoint != found)
                        {
                            cfg.WarpAutoEndpoint = found;
                            cfg.Save();
                            WarpEndpointFound?.Invoke(found);
                        }
                    }
                    else
                    {
                        logger.Log("WARP scan: no endpoint answered", LogType.WARNING);
                        if (cfg.WarpAutoEndpoint != null)
                        {
                            cfg.WarpAutoEndpoint = null; // stale: start from Cloudflare's default next time
                            cfg.Save();
                        }
                    }
                }
                else if (!r.Ok)
                {
                    // WireGuard may need a moment for the first handshake.
                    await Task.Delay(1000, ct);
                    r = await probe();
                }
                logger.Log($"{backend.Name} probe: {r.Detail}", r.Ok ? LogType.NORMAL : LogType.ERROR);
                if (!r.Ok)
                    throw ClassifyProbeFailure(r, backend);

                LastLatencyMs = r.Ms;
                logger.Log($"Proxy is up in {ProxyModes.LogName(mode)} mode");
            }
            catch
            {
                backend?.Stop();
                backend = null;
                throw;
            }
        }

        const string ProbeUrl = "https://discord.com/api/v9/gateway";

        static ProxyFailure ClassifyProbeFailure(ProbeResult r, ProxyBackend b)
        {
            if (r.Status == 403 || r.Status == 429)
                return new ProxyFailure("DP-402", "HTTP " + r.Status, r.Detail);
            var direct = b as DirectBackend;
            if (direct != null)
                return new ProxyFailure(direct.DnsFailed ? "DP-602" : "DP-601", null, r.Detail);
            var warp = b as WarpBackend;
            if (warp != null)
                return new ProxyFailure(warp.HandshakeSeen ? "DP-302" : "DP-303", null, r.Detail);
            return new ProxyFailure("DP-401", r.Status > 0 ? "HTTP " + r.Status : "timeout", r.Detail);
        }

        void Fail(ProxyFailure f)
        {
            logger.Log($"{f.Code}: {f.Message}", LogType.ERROR);
            StopAllInternal();
            LastError = AppError.For(f.Code, f.Arg, f.Variant);
        }

        public void ClearError()
        {
            LastError = null;
        }

        void StopAllInternal()
        {
            backend?.Stop();
            backend = null;
            gost?.Stop();
            gost = null;
        }

        public async Task StopAsync()
        {
            ResetToken();
            await gate.WaitAsync();
            try
            {
                StopAllInternal();
                LastError = null;
            }
            finally
            {
                gate.Release();
            }
        }

        // Synchronous stop for app exit; does not wait for an in-flight start.
        public void StopNow()
        {
            cts.Cancel();
            StopAllInternal();
        }

        // Hosts the app itself is requesting right now with HttpClient (TLS 1.2 on Windows 10)
        // through the local proxy, with a count. The Direct route uses it to tell its own checks
        // from a real TLS 1.2 client such as Discord's updater (DirectBackend.Tls12ClientSeen).
        static readonly ConcurrentDictionary<string, int> ownRequests = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public static bool IsOwnRequest(string host)
        {
            int n;
            return host != null && ownRequests.TryGetValue(host, out n) && n > 0;
        }

        public static async Task<ProbeResult> ProbeAsync(int httpPort, string url, TimeSpan timeout, CancellationToken ct)
        {
            string host = new Uri(url).Host;
            ownRequests.AddOrUpdate(host, 1, (k, n) => n + 1);
            try
            {
                return await ProbeCoreAsync(httpPort, url, timeout, ct);
            }
            finally
            {
                ownRequests.AddOrUpdate(host, 0, (k, n) => Math.Max(0, n - 1));
            }
        }

        static async Task<ProbeResult> ProbeCoreAsync(int httpPort, string url, TimeSpan timeout, CancellationToken ct)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy("http://127.0.0.1:" + httpPort),
                UseProxy = true
            };
            using (var client = new HttpClient(handler) { Timeout = timeout })
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    using (HttpResponseMessage resp = await client.GetAsync(url, ct))
                    {
                        return new ProbeResult
                        {
                            Ok = resp.IsSuccessStatusCode,
                            Status = (int)resp.StatusCode,
                            Ms = sw.ElapsedMilliseconds,
                            Detail = $"{url} -> HTTP {(int)resp.StatusCode} in {sw.ElapsedMilliseconds} ms"
                        };
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Exception inner = ex;
                    while (inner.InnerException != null)
                        inner = inner.InnerException;
                    // gost answers a failed upstream CONNECT with 503; surface it as a status.
                    int status = 0;
                    Match m = Regex.Match(inner.Message, @"\((\d{3})\)");
                    if (m.Success)
                        status = int.Parse(m.Groups[1].Value);
                    return new ProbeResult
                    {
                        Ok = false,
                        Status = status,
                        Ms = sw.ElapsedMilliseconds,
                        // HttpClient's timeout is a TaskCanceledException with a localized message; logs stay English.
                        Detail = $"{url} -> failed after {sw.ElapsedMilliseconds} ms: {(inner is TaskCanceledException ? "timeout" : inner.Message)}"
                    };
                }
            }
        }

        // Manual diagnostics: API (text messages), CDN (images) and media proxy.
        public async Task<List<TestItem>> TestAsync()
        {
            var items = new List<TestItem>();
            if (!IsRunning)
                return items;
            var targets = new[]
            {
                new[] { "API", "https://discord.com/api/v9/gateway" },
                new[] { "CDN", "https://cdn.discordapp.com/embed/avatars/0.png" },
                new[] { "Media", "https://media.discordapp.net/embed/avatars/0.png" }
            };
            bool direct = backend is DirectBackend;
            if (direct)
                targets = targets.Concat(new[] { new[] { "Updater", UpdaterUrl } }).ToArray();
            foreach (string[] t in targets)
            {
                bool viaTls12 = t[0] == "Updater";
                ProbeResult r = direct && !viaTls12
                    ? await TlsProbe.ProbeAsync(httpPort, new Uri(t[1]).Host, TimeSpan.FromSeconds(20), CancellationToken.None)
                    : await ProbeAsync(httpPort, t[1], TimeSpan.FromSeconds(20), CancellationToken.None);
                // Any HTTP answer proves the path works; unsigned media URLs return 401/404 by design.
                // 403 (blocked exit), 429 (rate limited) and 5xx point at a real problem.
                bool reachable = Reachable(r);
                logger.Log(
                    "Test: " + r.Detail + (reachable && !r.Ok ? " (reachable)" : ""),
                    reachable ? LogType.NORMAL : LogType.ERROR
                );
                items.Add(new TestItem { Name = t[0], Reachable = reachable, Result = r });
            }
            return items;
        }
    }
}

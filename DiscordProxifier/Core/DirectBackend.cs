using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DiscordUnblocker
{
    // "Direct" route: no relay at all. Measured on Superonline (2026-11): Discord is blocked by
    // (1) DNS answers pointing at a block page and (2) an SNI filter that resets TLS when the
    // ClientHello names a Discord host. The filter reassembles TCP segments but does not join
    // TLS records, so splitting the ClientHello into two TLS records inside the host name gets
    // through. This backend is a loopback SOCKS5 server that resolves names over DoH and
    // re-frames the first TLS record that way; everything after it is passed through untouched.
    public class DirectBackend : ProxyBackend
    {
        public DirectBackend(Logger logger, string dataDir)
            : base(logger, dataDir) { }

        public override string Name => "Direct";
        public override ProxyMode Mode => ProxyMode.Direct;
        public override TimeSpan ProbeTimeout => TimeSpan.FromSeconds(15);

        TcpListener listener;
        CancellationTokenSource cts;
        readonly HashSet<string> reported = new HashSet<string>();
        readonly ConcurrentDictionary<TcpClient, byte> open = new ConcurrentDictionary<TcpClient, byte>();

        // TLS 1.2 clients can't use the split trick: in TLS 1.2 the server certificate is sent in
        // clear text and the filter cuts the reply when it sees a Discord name in it. Discord's
        // own traffic (Chromium) is TLS 1.3, but its updater (updater.node, Windows SChannel on
        // Windows 10) is TLS 1.2 and would hang on "Checking for updates". Those connections go
        // through a helper route (WARP or Tor), whose search starts in the background as soon as
        // the route starts; a helper is used only after a real TLS 1.2 request to the updater
        // went through it (see RunHelperAsync). The route counts as up without waiting for it;
        // TLS 1.2 clients that arrive meanwhile are held until a helper is verified or none works.
        public enum HelperState
        {
            Starting,  // looking for a helper (first search after connecting)
            Working,   // a helper carries TLS 1.2 traffic; the updater request succeeded
            Broken     // no helper works: Discord's updater may hang (DP-603 when HelperNeededNow)
        }

        readonly object sync = new object();
        ProxyBackend helper;     // the verified helper carrying TLS 1.2 traffic (null: none right now)
        ProxyBackend trial;      // a started helper being verified: only the app's own check uses it
        ProxyBackend candidate;  // a helper being started
        // Helpers taken out of their slot and being stopped on another thread: Stop() waits for
        // them too (Retire), so no helper tor.exe outlives the route.
        readonly List<ProxyBackend> retiring = new List<ProxyBackend>();
        int helperPort, httpPort;
        TaskCompletionSource<bool> helperReady; // completes when a verified helper takes traffic (false: none)
        Configuration cfg;
        CancellationToken token;
        volatile bool stopped;
        int helperRunning;        // 1 while RunHelperAsync runs (single flight)
        DateTime nextCheck = DateTime.MaxValue, nextRetry = DateTime.MaxValue;
        TimeSpan retryDelay = TimeSpan.Zero;
        int checkFails;

        // A TLS 1.2 client waits this long at most for a helper that is still being found.
        static readonly TimeSpan HelperWait = TimeSpan.FromSeconds(180);

        // Set once in this app session when a TLS 1.2 ClientHello arrived that wasn't one of the
        // app's own checks (ProxyManager.IsOwnRequest): Discord's updater, or another program
        // that needs the helper. Static, so it outlives reconnects and route switches.
        static volatile bool tls12Seen;
        public static bool Tls12ClientSeen => tls12Seen;

        // Windows' build number from the registry (0 when unknown).
        static readonly Lazy<int> windowsBuild = new Lazy<int>(Diagnostics.WindowsBuild);
        public static int WindowsBuild => windowsBuild.Value;

        // Is the helper needed (so its failure is worth a warning)? On Windows 10 (build below
        // 22000, or unknown) SChannel offers only TLS 1.2, so Discord's updater needs it.
        // Elsewhere only once a real TLS 1.2 client showed up. The helper is searched for either way.
        public static bool HelperNeeded(int windowsBuild, bool tls12ClientSeen)
        {
            return windowsBuild < 22000 || tls12ClientSeen;
        }

        public bool HelperNeededNow => HelperNeeded(WindowsBuild, Tls12ClientSeen);

        // English, for the log and the report.
        public static string HelperNeedText()
        {
            string build = WindowsBuild > 0 ? WindowsBuild.ToString() : "unknown";
            if (WindowsBuild < 22000)
                return $"needed (Windows build {build}: its TLS client offers only TLS 1.2)";
            if (Tls12ClientSeen)
                return $"needed (a TLS 1.2 client was seen; Windows build {build})";
            return $"not needed so far (Windows build {build}, no TLS 1.2 client seen)";
        }

        public HelperState HelperStatus { get; private set; } = HelperState.Starting;
        public string HelperKind { get; private set; }       // the working kind: "warp", "tor", "tor-builtin"; null while searching or when none works
        public DateTime HelperWorkingSince { get; private set; } // when the working helper was found
        public string HelperResult { get; private set; }     // the last updater check (English)
        public DateTime HelperCheckedAt { get; private set; }
        public string HelperTried { get; private set; }      // English: the kinds that failed in the last search, and why
        public bool HelperTriedWarp { get; private set; }    // WARP was among the kinds tried
        public bool HelperOwnBridges { get; private set; }   // the user's own Tor bridges were among them
        public bool HelperBuiltinTried { get; private set; } // ... and Tor's built-in bridges as their fallback
        public bool HelperBusy => helperRunning == 1;

        // Raised on a background thread when the search ended (a helper works, or none does),
        // and when a first TLS 1.2 client shows up while none works.
        public event Action HelperChanged;

        // Set when name resolution over DoH failed for the probe host (DP-602 vs DP-601).
        public bool DnsFailed { get; private set; }

        public string HelperName => HelperKind == null ? null : HelperLogName(HelperKind, cfg);

        public override bool IsAlive => listener != null;

        // The helper's name in the logs (English).
        public static string HelperLogName(string kind, Configuration cfg)
        {
            switch (kind)
            {
                case "warp":
                    return "WARP";
                case "tor-builtin":
                    return "Tor (built-in bridges)";
                default:
                    return TorBackend.HasOwnBridges(cfg) ? "Tor (your bridges)" : "Tor";
            }
        }

        // The helper's name in the UI language, for notes.
        public static string HelperDisplayName(string kind)
        {
            switch (kind)
            {
                case "warp":
                    return "WARP";
                case "tor-builtin":
                    return L.T("helper.tor.builtin");
                default:
                    return "Tor";
            }
        }

        public override Task StartAsync(int socksPort, Configuration cfg, CancellationToken ct)
        {
            EnsurePortFree(socksPort);
            Progress = L.T("progress.direct");
            this.cfg = cfg;
            cts = new CancellationTokenSource();
            listener = new TcpListener(IPAddress.Loopback, socksPort);
            listener.Start(256);
            NoInherit(listener.Server);
            logger.Log($"Direct: listening on 127.0.0.1:{socksPort} (DoH + TLS record split)");
            token = cts.Token;
            CancellationToken t = token;
            Task.Run(() => AcceptLoop(t));

            // The helper search starts right away, alongside the route's own probe.
            helperReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            httpPort = int.Parse(cfg.GostPort);
            helperPort = FreePortNear(socksPort, httpPort);
            Task.Run(() => RunHelperAsync());
            return Task.FromResult(true);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        // .NET Framework sockets are inheritable, and child processes (the WARP/Tor helper,
        // anything started with UseShellExecute=false) would keep a copy that holds the port.
        static void NoInherit(Socket s)
        {
            try
            {
                SetHandleInformation(s.Handle, 1 /* HANDLE_FLAG_INHERIT */, 0);
            }
            catch { }
        }

        static int FreePortNear(int socksPort, int gostPort)
        {
            for (int p = socksPort + 1; p < socksPort + 40; p++)
                if (p != gostPort && !IsPortOpen(p))
                    return p;
            return socksPort + 41;
        }

        void Raise()
        {
            if (!stopped)
                HelperChanged?.Invoke();
        }

        // Kinds in the order they are tried. WARP only when its terms were accepted and the
        // account already exists (never a dialog from here). "tor" is Tor as configured: the
        // user's own bridges alone, or without bridges and then the built-in ones. With own
        // bridges, "tor-builtin" follows (if built-in bridges are allowed): only Discord's
        // updater uses it, and never Tor without bridges. The kind that worked last time goes
        // first; a remembered kind that isn't in the list (e.g. an old "direct") is ignored.
        List<string> HelperKinds()
        {
            var kinds = new List<string>();
            if (cfg.WarpTosAccepted && WarpBackend.HasAccount(dataDir))
                kinds.Add("warp");
            kinds.Add("tor");
            if (TorBackend.HasOwnBridges(cfg) && cfg.TorAutoBridges)
                kinds.Add("tor-builtin");
            string remembered = cfg.DirectHelper;
            if (remembered != null && kinds.Remove(remembered))
                kinds.Insert(0, remembered);
            return kinds;
        }

        // Finds a helper for TLS 1.2 traffic: each kind is started (Tor: until bootstrapped,
        // with its own stall and total timeouts), then judged by a real TLS 1.2 request to
        // Discord's updater through the local proxy. One search at a time.
        async Task RunHelperAsync()
        {
            if (Interlocked.Exchange(ref helperRunning, 1) == 1)
                return;
            CancellationToken ct = token;
            var failed = new List<string>();
            bool triedWarp = false, triedOwn = false, triedBuiltin = false, found = false, raise = false;
            try
            {
                Unpublish(); // a search replaces the current helper (it failed, or the user asked)
                HelperKind = null; // nothing carries TLS 1.2 traffic until the search finds a helper
                List<string> kinds = HelperKinds();
                logger.Log("Direct: looking for a helper route for TLS 1.2 clients (Discord's updater): " + string.Join(", ", kinds.Select(k => HelperLogName(k, cfg))));
                foreach (string kind in kinds)
                {
                    ct.ThrowIfCancellationRequested();
                    triedWarp |= kind == "warp";
                    triedOwn |= kind == "tor" && TorBackend.HasOwnBridges(cfg);
                    triedBuiltin |= kind == "tor-builtin";
                    string why = await TryHelperAsync(kind, ct);
                    if (stopped || ct.IsCancellationRequested)
                        throw new OperationCanceledException(); // stopped meanwhile: not the helper's fault
                    if (why == null)
                    {
                        HelperTried = string.Join("; ", failed);
                        HelperTriedWarp = triedWarp;
                        HelperOwnBridges = triedOwn;
                        HelperBuiltinTried = triedBuiltin;
                        HelperKind = kind;
                        HelperWorkingSince = DateTime.Now;
                        HelperStatus = HelperState.Working;
                        retryDelay = TimeSpan.Zero;
                        nextRetry = DateTime.MaxValue;
                        nextCheck = DateTime.Now.AddMinutes(5);
                        checkFails = 0;
                        logger.Log($"Direct: TLS 1.2 connections (Discord's updater) go through {HelperLogName(kind, cfg)} on port {helperPort} [{HelperResult}]");
                        if (kind == "tor-builtin" && triedOwn)
                            logger.Log("Direct: your own Tor bridges didn't work, so Discord's updater uses Tor's built-in bridges instead (only this helper; the Tor route still uses only your bridges)", LogType.WARNING);
                        Remember(kind);
                        found = true;
                        break;
                    }
                    failed.Add(HelperLogName(kind, cfg) + ": " + why);
                    logger.Log($"Direct: helper {HelperLogName(kind, cfg)} didn't work ({why})", LogType.WARNING);
                    Unpublish();
                }
                ct.ThrowIfCancellationRequested();
                if (!found)
                    MarkBroken(failed, triedWarp, triedOwn, triedBuiltin);
                raise = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                // Never leave the state at Starting (or a stale Working): clients stop waiting,
                // the retry is armed and the UI hears about it.
                logger.Log("Direct: helper search failed: " + ex.Message, LogType.ERROR);
                if (!stopped)
                {
                    failed.Add("search failed: " + ex.Message);
                    try
                    {
                        Unpublish();
                    }
                    catch { }
                    MarkBroken(failed, triedWarp, triedOwn, triedBuiltin);
                    raise = true;
                }
            }
            finally
            {
                Interlocked.Exchange(ref helperRunning, 0);
            }
            if (raise)
                Raise();
        }

        // No helper works: waiting TLS 1.2 clients are let go, and a new search is scheduled
        // with a growing pause (2, 4, 8, 16, then every 20 minutes).
        void MarkBroken(List<string> failed, bool triedWarp, bool triedOwn, bool triedBuiltin)
        {
            lock (sync)
                helperReady.TrySetResult(false);
            HelperKind = null;
            HelperTried = string.Join("; ", failed);
            HelperTriedWarp = triedWarp;
            HelperOwnBridges = triedOwn;
            HelperBuiltinTried = triedBuiltin;
            HelperStatus = HelperState.Broken;
            retryDelay = retryDelay == TimeSpan.Zero ? TimeSpan.FromMinutes(2) : TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, TimeSpan.FromMinutes(20).Ticks));
            nextRetry = DateTime.Now + retryDelay;
            if (HelperNeededNow)
                logger.Log($"Direct: no helper route works; Discord's updater may stay on \"Checking for updates\" (DP-603). Trying again in {retryDelay.TotalMinutes:0} min", LogType.ERROR);
            else
                logger.Log($"Direct: no helper route works; {HelperNeedText()}, so no warning. Trying again in {retryDelay.TotalMinutes:0} min", LogType.WARNING);
        }

        // The kind is tried first next time. Config.Save is serialized (Configuration.Save) and
        // never throws; the guard keeps a surprise from ending the search as failed.
        void Remember(string kind)
        {
            if (cfg.DirectHelper == kind)
                return;
            try
            {
                cfg.DirectHelper = kind;
                cfg.Save();
            }
            catch (Exception ex)
            {
                logger.Log("Direct: could not save the helper kind: " + ex.Message, LogType.WARNING);
            }
        }

        // Starts one kind and checks it. Null when it works (it is then the helper), otherwise
        // a short English reason.
        async Task<string> TryHelperAsync(string kind, CancellationToken ct)
        {
#if DEBUG
            // Test hook (Debug builds only): helper kinds listed here act as broken, e.g.
            // DISCORDPROXIFIER_HELPER_BLOCK=warp,tor,tor-builtin.
            string blocked = Environment.GetEnvironmentVariable("DISCORDPROXIFIER_HELPER_BLOCK");
            if (!string.IsNullOrEmpty(blocked) && blocked.Split(',').Any(x => x.Trim().Equals(kind, StringComparison.OrdinalIgnoreCase)))
            {
                logger.Log($"Direct: test mode, helper {kind} acts as broken", LogType.WARNING);
                return "test: blocked";
            }
#endif
            ProxyBackend b = kind == "warp"
                ? (ProxyBackend)new WarpBackend(logger, dataDir)
                : new TorBackend(logger, dataDir) { BuiltinBridgesOnly = kind == "tor-builtin", IsHelper = true };
            lock (sync)
            {
                if (stopped)
                    throw new OperationCanceledException();
                candidate = b;
            }
            try
            {
                await b.StartAsync(helperPort, cfg, ct);
            }
            catch (Exception ex)
            {
                lock (sync)
                {
                    if (candidate == b)
                        candidate = null;
                    retiring.Add(b);
                }
                Drop(b);
                if (ex is OperationCanceledException || ct.IsCancellationRequested || stopped)
                    throw new OperationCanceledException();
                var f = ex as ProxyFailure;
                return f != null ? f.Code + " " + f.Message : ex.Message;
            }
            lock (sync)
            {
                if (candidate == b)
                    candidate = null;
                if (!stopped && !ct.IsCancellationRequested)
                {
                    trial = b;
                    b = null;
                }
                else
                    retiring.Add(b);
            }
            if (b != null)
            {
                Drop(b); // Stop() ran while it was starting: it must not outlive the route
                throw new OperationCanceledException();
            }

            // Tor's first circuits (or a WARP tunnel) can take a moment after "ready": a few tries.
            // Only this check goes through the trial helper; other TLS 1.2 clients keep waiting.
            ProxyBackend t = trial;
            ProbeResult r = null;
            for (int i = 0; i < 3; i++)
            {
                if (i > 0)
                    await Task.Delay(3000, ct);
                r = await CheckOnceAsync(TimeSpan.FromSeconds(20), ct);
                if (ProxyManager.Reachable(r))
                {
                    lock (sync)
                    {
                        if (stopped || trial != t)
                            throw new OperationCanceledException();
                        helper = t;
                        trial = null;
                        helperReady.TrySetResult(true);
                    }
                    return null;
                }
                var tor = t as TorBackend;
                if (tor != null && (r.Status == 403 || r.Status == 429))
                    await tor.NewCircuitAsync(); // a refused exit; a new one usually works
            }
            return r.Detail;
        }

        // One TLS 1.2 request to Discord's updater through the local HTTP proxy, like updater.node.
        async Task<ProbeResult> CheckOnceAsync(TimeSpan timeout, CancellationToken ct)
        {
            ProbeResult r = await ProxyManager.ProbeAsync(httpPort, ProxyManager.UpdaterUrl, timeout, ct);
            HelperResult = r.Detail;
            HelperCheckedAt = DateTime.Now;
            return r;
        }

        // Takes the current helper out of service: stops it (and one being started or checked)
        // and makes TLS 1.2 clients wait again.
        void Unpublish()
        {
            ProxyBackend h, t, c;
            lock (sync)
            {
                h = helper;
                t = trial;
                c = candidate;
                helper = null;
                trial = null;
                candidate = null;
                foreach (ProxyBackend b in new[] { h, t, c })
                    if (b != null)
                        retiring.Add(b);
                if (helperReady.Task.IsCompleted && !stopped)
                    helperReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            Drop(h);
            Drop(t);
            Drop(c);
        }

        // Stops a helper that was moved to 'retiring' (under sync) and forgets it afterwards.
        void Drop(ProxyBackend b)
        {
            if (b == null)
                return;
            try
            {
                b.Retire();
            }
            finally
            {
                lock (sync)
                    retiring.Remove(b);
            }
        }

        // Called by the watchdog (every minute; force after resume / network change). Cheap: a
        // working helper gets one updater request every 5 minutes; a broken one is searched for
        // again with a growing pause (MarkBroken).
        public async Task CheckHelperAsync(bool force)
        {
            if (stopped || HelperBusy || HelperStatus == HelperState.Starting)
                return;
            if (HelperStatus == HelperState.Broken)
            {
                if (force || DateTime.Now >= nextRetry)
                {
                    logger.Log(force ? "Direct: network changed, looking for a helper route again" : "Direct: looking for a helper route again");
                    var _ = Task.Run(() => RunHelperAsync());
                }
                return;
            }
            if (!force && DateTime.Now < nextCheck)
                return;
            nextCheck = DateTime.Now.AddMinutes(5);
            ProxyBackend h = helper;
            string name = HelperName;
            if (h == null)
                return; // being replaced right now
            bool dead = !h.IsAlive;
            bool newCircuit = false;
            ProbeResult r = null;
            if (!dead)
            {
                try
                {
                    r = await CheckOnceAsync(TimeSpan.FromSeconds(20), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (ProxyManager.Reachable(r))
                {
                    checkFails = 0;
                    return;
                }
                // A refused Tor exit (403/429): ask for a new one, but the check still counts as
                // failed, so two such checks in a row start a new search.
                var tor = h as TorBackend;
                if (tor != null && (r.Status == 403 || r.Status == 429))
                    newCircuit = await tor.NewCircuitAsync();
            }
            if (stopped || HelperBusy || helper != h)
                return;
            if (dead || (force && !newCircuit) || ++checkFails >= 2)
            {
                checkFails = 0;
                logger.Log($"Direct: helper {name} " + (dead ? "stopped" : "fails the updater check (" + r.Detail + ")") + "; looking for another", LogType.WARNING);
                var _ = Task.Run(() => RunHelperAsync());
            }
            else
            {
                logger.Log($"Direct: helper {name} failed one updater check ({r.Detail})" + (newCircuit ? "; asked Tor for a new circuit" : ""), LogType.WARNING);
                nextCheck = DateTime.Now.AddMinutes(1);
            }
        }

        // DP-603 "Try again": search now. False when a search is already running.
        public bool RetryHelperNow()
        {
            if (stopped || HelperBusy)
                return false;
            logger.Log("Direct: looking for a helper route again (asked by the user)");
            var _ = Task.Run(() => RunHelperAsync());
            return true;
        }

        // A TLS 1.2 ClientHello that isn't the app's own check: the helper is needed from now on.
        void NoteTls12Client(string target, int port)
        {
            if (tls12Seen)
                return;
            tls12Seen = true;
            logger.Log($"Direct: a TLS 1.2 client connected to {target}:{port} (Discord's updater, or another program that needs the helper route)");
            if (HelperStatus == HelperState.Broken)
                Raise(); // the warning now applies
        }

        // Opens a SOCKS5 CONNECT through a local SOCKS server; null if refused.
        static async Task<NetworkStream> SocksConnect(TcpClient c, int socksPort, string host, int port)
        {
            await c.ConnectAsync(IPAddress.Loopback, socksPort);
            NetworkStream s = c.GetStream();
            await s.WriteAsync(new byte[] { 5, 1, 0 }, 0, 3);
            byte[] method = await ReadExact(s, 2);
            if (method[1] != 0)
                return null;
            byte[] name = Encoding.ASCII.GetBytes(host);
            byte[] req = new byte[] { 5, 1, 0, 3, (byte)name.Length }
                .Concat(name)
                .Concat(new[] { (byte)(port >> 8), (byte)port })
                .ToArray();
            await s.WriteAsync(req, 0, req.Length);
            byte[] reply = await ReadExact(s, 4);
            if (reply[1] != 0)
                return null;
            int skip = reply[3] == 1 ? 4 : reply[3] == 4 ? 16 : (await ReadExact(s, 1))[0];
            await ReadExact(s, skip + 2);
            return s;
        }

        public override void Stop()
        {
            TcpListener l = listener;
            listener = null;
            if (l == null)
                return;
            // Close the listening socket first: cancelling can throw from registered callbacks
            // while Discord connections are open, which used to leave the port taken (DP-101).
            try
            {
                l.Stop();
            }
            catch { }
            try
            {
                cts.Cancel();
            }
            catch { }
            // The helper, one being checked and one still starting (a helper Tor shares Data\Tor
            // with the Tor route) stop now, before another route can start. Retire() also keeps
            // one that is about to launch its process from doing so (ProxyProcess.Launch).
            var helpers = new List<ProxyBackend>();
            lock (sync)
            {
                stopped = true;
                helpers.AddRange(new[] { helper, trial, candidate }.Where(b => b != null));
                helpers.AddRange(retiring); // being stopped by the search: wait for them too
                helper = null;
                trial = null;
                candidate = null;
                helperReady?.TrySetResult(false);
            }
            foreach (ProxyBackend b in helpers.Distinct())
                b.Retire();
            foreach (TcpClient c in open.Keys.ToList())
            {
                try
                {
                    c.Close();
                }
                catch { }
            }
            open.Clear();
            logger.Log("Direct stopped");
        }

        async Task AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    TcpListener l = listener;
                    if (l == null)
                        return;
                    client = await l.AcceptTcpClientAsync();
                }
                catch
                {
                    return; // listener stopped
                }
                var _ = Task.Run(() => Serve(client, ct));
            }
        }

        void Report(string key, string message, LogType type = LogType.WARNING)
        {
            lock (reported)
            {
                if (!reported.Add(key))
                    return;
            }
            logger.Log("Direct: " + message, type);
        }

        async Task Serve(TcpClient client, CancellationToken ct)
        {
            open[client] = 0;
            TcpClient remote = null;
            string host = null;
            try
            {
                client.NoDelay = true;
                NoInherit(client.Client);
                NetworkStream local = client.GetStream();

                // SOCKS5 greeting: no authentication.
                byte[] head = await ReadExact(local, 2);
                await ReadExact(local, head[1]);
                await local.WriteAsync(new byte[] { 5, 0 }, 0, 2);

                // CONNECT request.
                byte[] req = await ReadExact(local, 4);
                if (req[1] != 1)
                {
                    await Reply(local, 7); // command not supported
                    return;
                }
                IPAddress literal = null;
                switch (req[3])
                {
                    case 1:
                        literal = new IPAddress(await ReadExact(local, 4));
                        break;
                    case 4:
                        literal = new IPAddress(await ReadExact(local, 16));
                        break;
                    case 3:
                        byte[] len = await ReadExact(local, 1);
                        host = Encoding.ASCII.GetString(await ReadExact(local, len[0]));
                        break;
                    default:
                        await Reply(local, 8);
                        return;
                }
                byte[] portBytes = await ReadExact(local, 2);
                int port = (portBytes[0] << 8) | portBytes[1];
                string target = host ?? literal.ToString();

                NetworkStream up;
                if (port == 443)
                {
                    // Reply first so the client sends its ClientHello; its TLS version decides the route.
                    await Reply(local, 0);
                    byte[] hello = await ReadRecord(local, ct);
                    if (!OffersTls13(hello))
                    {
                        // The app's own updater check may use a helper still being verified;
                        // every other TLS 1.2 client waits (bounded) for a verified one.
                        bool own = ProxyManager.IsOwnRequest(host);
                        if (!own && hello.Length > 5 && hello[0] == 0x16 && hello[5] == 0x01)
                            NoteTls12Client(target, port); // a real ClientHello, not stray bytes
                        ProxyBackend h = own ? trial : null;
                        if (h == null)
                        {
                            Task<bool> ready;
                            lock (sync)
                                ready = helperReady.Task;
                            bool ok;
                            if (ready.IsCompleted)
                                ok = ready.Result;
                            else
                            {
                                var held = System.Diagnostics.Stopwatch.StartNew();
                                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                                {
                                    Task first = await Task.WhenAny(ready, Task.Delay(HelperWait, wait.Token));
                                    wait.Cancel(); // the timer ends with the wait, not after 180 s
                                    ok = first == ready && ready.Result;
                                }
                                if (!ct.IsCancellationRequested)
                                    Report("held:" + target, $"{target}: TLS 1.2 client held {held.ElapsedMilliseconds} ms until the helper search " + (ok ? "verified a helper" : "ended"), LogType.NORMAL);
                            }
                            if (ct.IsCancellationRequested)
                                return;
                            if (!ok)
                            {
                                Report("nohelper:" + target, $"{target}: TLS 1.2 client and no helper route");
                                return;
                            }
                            h = helper;
                            if (h == null)
                                return; // replaced in the meantime; the client retries
                        }
                        Report("helper:" + target + h.Name, $"{target}: TLS 1.2 client, sent through {h.Name}", LogType.NORMAL);
                        remote = new TcpClient { NoDelay = true };
                        NoInherit(remote.Client);
                        open[remote] = 0;
                        up = await SocksConnect(remote, helperPort, target, port);
                        if (up == null)
                            return;
                        await up.WriteAsync(hello, 0, hello.Length, ct);
                    }
                    else
                    {
                        remote = await ConnectDirect(host, literal, port, ct);
                        if (remote == null)
                            return;
                        open[remote] = 0;
                        up = remote.GetStream();
                        byte[] split = SplitInsideName(hello, host);
                        await up.WriteAsync(split, 0, split.Length, ct);
                    }
                }
                else
                {
                    remote = await ConnectDirect(host, literal, port, ct);
                    if (remote == null)
                    {
                        await Reply(local, 5);
                        return;
                    }
                    open[remote] = 0;
                    await Reply(local, 0);
                    up = remote.GetStream();
                }

                Task a = Pump(local, up, ct);
                Task b = Pump(up, local, ct);
                await Task.WhenAny(a, b);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is ObjectDisposedException))
            {
                if (host != null)
                    Report("err:" + host + ex.GetType().Name, $"{host}: {ex.Message}");
            }
            catch
            {
            }
            finally
            {
                if (remote != null)
                {
                    byte unused;
                    open.TryRemove(remote, out unused);
                    remote.Close();
                }
                byte gone;
                open.TryRemove(client, out gone);
                client.Close();
            }
        }

        async Task<TcpClient> ConnectDirect(string host, IPAddress literal, int port, CancellationToken ct)
        {
            IPAddress[] targets = literal != null ? new[] { literal } : await Doh.Resolve(host);
            if (targets.Length == 0)
            {
                if (host != null && host.EndsWith("discord.com"))
                    DnsFailed = true;
                // Discord also asks for random telemetry names that don't exist; only Discord
                // names matter for whether the route works.
                Report("dns:" + host, $"could not resolve {host} over DoH",
                    host != null && host.Contains("discord") ? LogType.WARNING : LogType.NORMAL);
                return null;
            }
            Report("route:" + (host ?? targets[0].ToString()), $"{host ?? "(address)"}:{port} -> {targets[0]}", LogType.NORMAL);
            var remote = new TcpClient(targets[0].AddressFamily) { NoDelay = true };
            NoInherit(remote.Client);
            Task connect = remote.ConnectAsync(targets, port);
            if (await Task.WhenAny(connect, Task.Delay(8000, ct)) != connect || connect.IsFaulted)
            {
                Report("conn:" + host + port, $"could not connect to {host ?? targets[0].ToString()}:{port}");
                remote.Close();
                return null;
            }
            return remote;
        }

        // True when the ClientHello's supported_versions extension offers TLS 1.3.
        static bool OffersTls13(byte[] record)
        {
            try
            {
                if (record.Length < 48 || record[0] != 0x16 || record[5] != 0x01)
                    return false;
                int p = 5 + 4 + 2 + 32; // record header, handshake header, version, random
                p += 1 + record[p]; // session id
                p += 2 + ((record[p] << 8) | record[p + 1]); // cipher suites
                p += 1 + record[p]; // compression methods
                int end = p + 2 + ((record[p] << 8) | record[p + 1]);
                p += 2;
                while (p + 4 <= end && p + 4 <= record.Length)
                {
                    int type = (record[p] << 8) | record[p + 1];
                    int len = (record[p + 2] << 8) | record[p + 3];
                    if (type == 0x002b)
                    {
                        for (int i = p + 5; i + 1 < p + 4 + len; i += 2)
                            if (record[i] == 3 && record[i + 1] == 4)
                                return true;
                        return false;
                    }
                    p += 4 + len;
                }
            }
            catch { }
            return false;
        }

        static async Task<byte[]> ReadRecord(NetworkStream s, CancellationToken ct)
        {
            byte[] header = await ReadExact(s, 5);
            byte[] payload = await ReadExact(s, (header[3] << 8) | header[4]);
            return header.Concat(payload).ToArray();
        }

        // Re-frames one TLS record as two records split inside the host name, which the SNI
        // filter does not reassemble. Returns the record unchanged when the name isn't found.
        // Can the Direct route reach Discord right now? Runs without the proxy chain: DoH, a TCP
        // connection to Discord's address and a split TLS 1.3 handshake. About a second when it works.
        public static async Task<bool> WorksNowAsync(TimeSpan timeout)
        {
            try
            {
                IPAddress[] ips = await Doh.Resolve("discord.com");
                if (ips.Length == 0)
                    return false;
                using (var c = new TcpClient(ips[0].AddressFamily) { NoDelay = true })
                {
                    Task connect = c.ConnectAsync(ips, 443);
                    if (await Task.WhenAny(connect, Task.Delay(timeout)) != connect || connect.IsFaulted)
                        return false;
                    return await TlsProbe.HandshakeAsync(c.GetStream(), "discord.com", timeout, CancellationToken.None,
                        hello => SplitInsideName(hello, "discord.com"));
                }
            }
            catch
            {
                return false;
            }
        }

        // Plain internet check that doesn't depend on DNS: TCP to well-known anycast resolvers.
        public static async Task<bool> InternetUpAsync()
        {
            if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
                return false;
            foreach (string ip in new[] { "1.1.1.1", "8.8.8.8", "9.9.9.9" })
            {
                using (var c = new TcpClient())
                {
                    try
                    {
                        Task t = c.ConnectAsync(IPAddress.Parse(ip), 443);
                        if (await Task.WhenAny(t, Task.Delay(3000)) == t && !t.IsFaulted)
                            return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        static byte[] SplitInsideName(byte[] record, string host)
        {
            byte[] payload = record.Skip(5).ToArray();
            int at = -1;
            if (record[0] == 0x16 && host != null)
            {
                int sni = IndexOf(payload, Encoding.ASCII.GetBytes(host));
                if (sni > 0)
                    at = sni + 2;
            }
            if (at <= 0 || at >= payload.Length)
                return record;
            byte[] split = new byte[record.Length + 5];
            Buffer.BlockCopy(record, 0, split, 0, 3);
            split[3] = (byte)(at >> 8);
            split[4] = (byte)at;
            Buffer.BlockCopy(payload, 0, split, 5, at);
            int rest = payload.Length - at;
            Buffer.BlockCopy(record, 0, split, 5 + at, 3);
            split[5 + at + 3] = (byte)(rest >> 8);
            split[5 + at + 4] = (byte)rest;
            Buffer.BlockCopy(payload, at, split, 10 + at, rest);
            return split;
        }

        static int IndexOf(byte[] data, byte[] needle)
        {
            for (int i = 0; i <= data.Length - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && data[i + j] == needle[j])
                    j++;
                if (j == needle.Length)
                    return i;
            }
            return -1;
        }

        static async Task Pump(Stream from, Stream to, CancellationToken ct)
        {
            byte[] buf = new byte[32768];
            try
            {
                int n;
                while ((n = await from.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                    await to.WriteAsync(buf, 0, n, ct);
            }
            catch { }
        }

        static Task Reply(NetworkStream s, byte code)
        {
            byte[] r = { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 };
            return s.WriteAsync(r, 0, r.Length);
        }

        static async Task<byte[]> ReadExact(Stream s, int count)
        {
            byte[] buf = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = await s.ReadAsync(buf, read, count - read);
                if (n == 0)
                    throw new EndOfStreamException();
                read += n;
            }
            return buf;
        }
    }

    // Probe for the Direct route. .NET Framework on Windows 10 only speaks TLS 1.2 (SChannel),
    // and in TLS 1.2 the server certificate travels in clear text: the ISP filter reads
    // "discord.com" in it and cuts the reply. Discord itself (Chromium) uses TLS 1.3, where the
    // certificate is encrypted, so the route is judged by a TLS 1.3 handshake instead:
    // CONNECT through gost, send a TLS 1.3 ClientHello, and require the ServerHello plus at
    // least one encrypted record behind it.
    public static class TlsProbe
    {
        static readonly Random rng = new Random();

        static byte[] Rand(int n)
        {
            var b = new byte[n];
            lock (rng)
                rng.NextBytes(b);
            return b;
        }

        static byte[] U16(int v) => new[] { (byte)(v >> 8), (byte)v };

        static byte[] Ext(int type, byte[] body) => U16(type).Concat(U16(body.Length)).Concat(body).ToArray();

        public static byte[] ClientHello(string host)
        {
            byte[] name = Encoding.ASCII.GetBytes(host);
            byte[] sni = U16(name.Length + 3).Concat(new byte[] { 0 }).Concat(U16(name.Length)).Concat(name).ToArray();
            byte[] exts = new byte[0]
                .Concat(Ext(0x0000, sni))
                .Concat(Ext(0x000a, new byte[] { 0, 4, 0, 0x1d, 0, 0x17 }))                       // x25519, secp256r1
                .Concat(Ext(0x000d, new byte[] { 0, 8, 4, 3, 8, 4, 4, 1, 5, 3 }))                   // signature algorithms
                .Concat(Ext(0x0010, new byte[] { 0, 9, 8, 0x68, 0x74, 0x74, 0x70, 0x2f, 0x31, 0x2e, 0x31 })) // ALPN http/1.1
                .Concat(Ext(0x002b, new byte[] { 2, 3, 4 }))                                         // TLS 1.3 only
                .Concat(Ext(0x002d, new byte[] { 1, 1 }))                                            // psk_dhe_ke
                .Concat(Ext(0x0033, new byte[] { 0, 0x24, 0, 0x1d, 0, 0x20 }.Concat(Rand(32)).ToArray()))
                .ToArray();
            byte[] body = new byte[] { 3, 3 }
                .Concat(Rand(32))
                .Concat(new byte[] { 32 }).Concat(Rand(32))
                .Concat(new byte[] { 0, 6, 0x13, 0x01, 0x13, 0x02, 0x13, 0x03 })
                .Concat(new byte[] { 1, 0 })
                .Concat(U16(exts.Length)).Concat(exts)
                .ToArray();
            byte[] hs = new byte[] { 1, (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length }.Concat(body).ToArray();
            return new byte[] { 0x16, 3, 1 }.Concat(U16(hs.Length)).Concat(hs).ToArray();
        }

        // TLS 1.3 handshake on an already open tunnel: ServerHello plus one encrypted record.
        public static async Task<bool> HandshakeAsync(NetworkStream s, string host, TimeSpan timeout, CancellationToken ct,
            Func<byte[], byte[]> transform = null)
        {
            using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                t.CancelAfter(timeout);
                using (t.Token.Register(() => s.Close()))
                {
                    try
                    {
                        byte[] hello = ClientHello(host);
                        if (transform != null)
                            hello = transform(hello);
                        await s.WriteAsync(hello, 0, hello.Length, t.Token);
                        byte[] rec = await ReadRecord(s, t.Token);
                        if (rec[0] != 0x16 || rec[5] != 0x02)
                            return false;
                        byte[] next = await ReadRecord(s, t.Token);
                        if (next[0] == 0x14)
                            next = await ReadRecord(s, t.Token);
                        return next[0] == 0x17;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }
        }

        public static async Task<ProbeResult> ProbeAsync(int httpPort, string host, TimeSpan timeout, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string label = $"tls13://{host}";
            using (var c = new TcpClient { NoDelay = true })
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(timeout);
                CancellationToken t = timeoutCts.Token;
                using (t.Register(() => c.Close()))
                {
                    try
                    {
                        await c.ConnectAsync(IPAddress.Loopback, httpPort);
                        NetworkStream s = c.GetStream();
                        byte[] connect = Encoding.ASCII.GetBytes($"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n");
                        await s.WriteAsync(connect, 0, connect.Length, t);
                        string head = "";
                        var one = new byte[1];
                        while (!head.EndsWith("\r\n\r\n"))
                        {
                            if (await s.ReadAsync(one, 0, 1, t) == 0)
                                throw new EndOfStreamException("proxy closed");
                            head += (char)one[0];
                        }
                        int status = int.Parse(head.Split(' ')[1]);
                        if (status != 200)
                            return new ProbeResult { Status = status, Ms = sw.ElapsedMilliseconds, Detail = $"{label} -> CONNECT {status}" };

                        byte[] hello = ClientHello(host);
                        await s.WriteAsync(hello, 0, hello.Length, t);
                        byte[] rec = await ReadRecord(s, t);
                        if (rec[0] != 0x16 || rec[5] != 0x02)
                            return Fail(label, sw, $"unexpected reply type {rec[0]:x2}");
                        long ms = sw.ElapsedMilliseconds;
                        // The encrypted remainder of the server's flight must arrive too.
                        byte[] next = await ReadRecord(s, t);
                        if (next[0] == 0x14)
                            next = await ReadRecord(s, t);
                        if (next[0] != 0x17)
                            return Fail(label, sw, $"no encrypted records (type {next[0]:x2})");
                        return new ProbeResult { Ok = true, Status = 200, Ms = ms, Detail = $"{label} -> TLS 1.3 handshake in {ms} ms" };
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        return Fail(label, sw, ex is ObjectDisposedException || t.IsCancellationRequested ? "timeout" : ex.Message);
                    }
                }
            }
        }

        static ProbeResult Fail(string label, System.Diagnostics.Stopwatch sw, string why)
        {
            return new ProbeResult { Ok = false, Status = 0, Ms = sw.ElapsedMilliseconds, Detail = $"{label} -> failed after {sw.ElapsedMilliseconds} ms: {why}" };
        }

        static async Task<byte[]> ReadRecord(NetworkStream s, CancellationToken t)
        {
            byte[] header = await ReadExactly(s, 5, t);
            byte[] body = await ReadExactly(s, (header[3] << 8) | header[4], t);
            return header.Concat(body).ToArray();
        }

        static async Task<byte[]> ReadExactly(NetworkStream s, int count, CancellationToken t)
        {
            byte[] buf = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = await s.ReadAsync(buf, read, count - read, t);
                if (n == 0)
                    throw new EndOfStreamException("connection closed");
                read += n;
            }
            return buf;
        }
    }

    // DNS over HTTPS with a small cache. The ISP's resolver answers Discord names with a block
    // page address, so the system resolver can't be used for this route.
    public static class Doh
    {
        static readonly string[] Endpoints =
        {
            "https://cloudflare-dns.com/dns-query?name={0}&type=A",
            "https://dns.google/resolve?name={0}&type=A",
            "https://1.1.1.1/dns-query?name={0}&type=A",
            "https://8.8.8.8/resolve?name={0}&type=A"
        };

        static readonly ConcurrentDictionary<string, Tuple<IPAddress[], DateTime>> cache =
            new ConcurrentDictionary<string, Tuple<IPAddress[], DateTime>>(StringComparer.OrdinalIgnoreCase);

        static readonly HttpClient http = CreateClient();

        static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            c.DefaultRequestHeaders.Accept.ParseAdd("application/dns-json");
            return c;
        }

        public static async Task<IPAddress[]> Resolve(string host)
        {
            IPAddress literal;
            if (IPAddress.TryParse(host, out literal))
                return new[] { literal };
            Tuple<IPAddress[], DateTime> hit;
            if (cache.TryGetValue(host, out hit) && hit.Item2 > DateTime.UtcNow)
                return hit.Item1;

            foreach (string url in Endpoints)
            {
                try
                {
                    JObject json = JObject.Parse(await http.GetStringAsync(string.Format(url, Uri.EscapeDataString(host))));
                    var answers = (json["Answer"] as JArray)?.Where(a => (int)a["type"] == 1).ToList();
                    if (answers == null || answers.Count == 0)
                        continue;
                    IPAddress[] ips = answers.Select(a => IPAddress.Parse((string)a["data"])).ToArray();
                    int ttl = Math.Max(60, Math.Min(3600, answers.Min(a => (int)a["TTL"])));
                    cache[host] = Tuple.Create(ips, DateTime.UtcNow.AddSeconds(ttl));
                    return ips;
                }
                catch { }
            }
            return hit != null ? hit.Item1 : new IPAddress[0]; // stale answer beats none
        }
    }
}

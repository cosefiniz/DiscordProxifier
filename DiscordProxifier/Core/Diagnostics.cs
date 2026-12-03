using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordUnblocker
{
    // Builds the plain-text diagnostic report users send when something doesn't work.
    // It answers "what does this provider block, and how" on its own, so problems on other
    // networks can be understood without remote access. Personal paths, the machine name,
    // WARP keys and bridge lines never go into it.
    public static class Diagnostics
    {
        public class Context
        {
            public Configuration Config;
            public ProxyManager Proxy;
            public DiscordClients Discord;
            public List<DiscordClient> Clients;
            public DiscordClient Selected;
            public Updater Updater;
            public Logger Logger;
        }

        public static async Task<string> BuildReportAsync(Context c)
        {
            var sb = new StringBuilder();
            Action<string> line = s => sb.AppendLine(s);
            Action<string> section = s =>
            {
                sb.AppendLine();
                sb.AppendLine("== " + s);
            };

            line("Discord Proxifier diagnostic report");
            line($"Created: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
            line($"App: {AppSetup.AppVersion}");
            line($"Windows: {WindowsVersion()} ({(Environment.Is64BitOperatingSystem ? "64" : "32")}-bit), .NET {Environment.Version}");
            line($"Language: {c.Config.Language}, UI culture {System.Globalization.CultureInfo.CurrentUICulture.Name}");

            section("Settings");
            Configuration cfg = c.Config;
            line($"Route: {cfg.Mode} (automatic: {cfg.AutoRoute}), connect on open: {cfg.AutoConnect}, start with Windows: {cfg.OpenAtStartup}");
            line($"Ports: Discord/HTTP {cfg.GostPort}, backend/SOCKS {cfg.MainProxyPort}");
            line($"WARP: terms accepted {cfg.WarpTosAccepted}, account {(WarpBackend.HasAccount(AppSetup.DataDir) ? "present" : "none")}, fallback to Tor {cfg.WarpFallbackToTor}, custom endpoint: {(string.IsNullOrWhiteSpace(cfg.WarpEndpoint) ? "no" : WarpBackend.HasValidOwnEndpoint(cfg) ? "yes" : "invalid (ignored)")}, scan-found endpoint: {(string.IsNullOrWhiteSpace(cfg.WarpAutoEndpoint) ? "no" : "yes")}");
            line($"Tor bridges: {DescribeBridges(cfg.TorBridges)}");

            section("Connection");
            ProxyManager p = c.Proxy;
            line($"State: {(p.IsStarting ? "starting" : p.IsRunning ? "running" : "stopped")}, active route: {p.ActiveMode?.ToString() ?? "-"}, last latency {p.LastLatencyMs} ms");
            if (p.DeadPart != null)
                line($"Stopped part: {p.DeadPart}");
            Dictionary<string, string> secrets = PrivateValues(cfg);
            var allowed = new HashSet<string>(AlwaysShown, StringComparer.OrdinalIgnoreCase);
            line(HelperLine(p.Direct, cfg, secrets, allowed));
            if (p.LastError != null)
                line($"Last error: {p.LastError.Code} {MaskHosts(MaskAddresses(p.LastError.Arg, secrets, allowed))}");

            section("Program files");
            Manifest m = await c.Updater.FetchManifestAsync();
            if (m == null)
            {
                line("Update server: not reachable (files not verified)");
            }
            else
            {
                line($"Update server: ok, latest app {m.Get(Updater.AppKey)?.Version ?? m.AppVersion}");
                List<string> kept;
                List<string> bad = c.Updater.VerifyDataFiles(m, out kept);
                if (kept.Count > 0)
                    line($"{string.Join(", ", kept)}: local {c.Updater.InstalledDllVersion} is newer than the published {m.Get(kept[0])?.Version ?? "?"} (kept)");
                if (bad.Count > 0)
                    line("Missing or changed: " + string.Join(", ", bad));
                else
                    line(kept.Count == 0 ? "All files match the published checksums" : "All other files match the published checksums");
            }
            line($"Tor: {c.Updater.InstalledTorVersion() ?? "unknown"}, version.dll: {c.Updater.InstalledDllVersion}");

            section("Discord");
            if (c.Clients == null || c.Clients.Count == 0)
                line("No installation found");
            foreach (DiscordClient d in c.Clients ?? new List<DiscordClient>())
            {
                string app = d.LatestAppDir;
                line($"{d.DisplayName}{(d == c.Selected ? " [selected]" : "")}");
                line($"  folder: {Mask(d.RootDir)}, newest: {(app != null ? Path.GetFileName(app) : "-")}");
                line($"  launcher: {Path.GetFileName(d.LauncherPath)} ({(d.IsSquirrelLauncher ? "Squirrel" : "new launcher")})");
                line($"  version.dll in app folder: {(app != null && File.Exists(Path.Combine(app, "version.dll")) ? "yes" : "no")}");
                line($"  state: {c.Discord.GetState(d, cfg.GostPort)}");
                if (d.ShortcutPath != null)
                    line($"  shortcut: {Mask(d.ShortcutArgs)}");
            }

            section("Network (what this provider blocks)");
            foreach (string l in await NetworkProbeAsync())
            {
                line(l);
                // The addresses this section prints on purpose (Discord's, the block page's,
                // Cloudflare's) stay readable in the log below too.
                foreach (string ip in AddressesIn(l))
                    allowed.Add(ip);
            }

            section("Recent log");
            string[] log = c.Logger.AllText().Split('\n');
            foreach (string l in log.Skip(Math.Max(0, log.Length - 300)))
                line(MaskHosts(MaskAddresses(Mask(l.TrimEnd('\r')), secrets, allowed)));

            return sb.ToString();
        }

        // ---------- host names in log lines (report only) ----------
        //
        // Everything Discord's Chromium opens goes through the proxy, so the log also names other
        // sites (Spotify integration, telemetry with ID-like labels, ...). In the report, a host
        // name outside KeptDomains becomes "<other-host>". Only tokens in host position are
        // touched, so file names (version.dll, wireproxy.conf), versions, .NET type names and
        // "updater.node" never are:
        //  - after "://"                      tls13://discord.com, https://api.example.com/...
        //  - before ":<port>"                 Direct: api.spotify.com:443 -> ..., could not connect to x.y:443
        //  - Direct's own formats             "could not resolve <host> over DoH", "Direct: <host>: ..."
        //  - .NET's resolver message          could not be resolved: '<host>'
        // A host name needs a dot and a last label that starts with a letter, so addresses
        // (handled by MaskAddresses) never match. Kept: the domains below and their subdomains.

        static readonly string[] KeptDomains =
        {
            "discord.com", "discordapp.com", "discordapp.net", "discord.gg", "discord.media", "discordcdn.com", "discord.co",
            "dis.gd", "discordstatus.com", "cloudflare.com", "cloudflare-dns.com", "cloudflareclient.com", "one.one.one.one",
            "dns.google", "google.com", "googleapis.com", "gstatic.com", "github.com", "githubusercontent.com", "torproject.org",
            "localhost",
        };

        const string HostPattern = @"(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?";
        // Before ":<port>" the last label must be lower case: host names in these lines come from
        // Chromium / DoH in lower case, while "Namespace.Type:12" (a .NET name) ends in upper case.
        const string LowerTldHostPattern = @"(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?";
        const string HostEnd = @"(?![A-Za-z0-9-]|\.[A-Za-z0-9])";

        static readonly Regex[] HostPositionRx =
        {
            new Regex(@"(?<=://)" + HostPattern + HostEnd, RegexOptions.CultureInvariant),
            new Regex(@"(?<![A-Za-z0-9.\-_/\\])" + LowerTldHostPattern + @"(?=:[0-9]{1,5}(?![0-9]))", RegexOptions.CultureInvariant),
            new Regex(@"(?<=could not resolve )" + HostPattern + @"(?= over DoH)", RegexOptions.CultureInvariant),
            new Regex(@"(?<=(?:^|\] ?)Direct: )" + HostPattern + @"(?=: )", RegexOptions.CultureInvariant),
            new Regex(@"(?<=could not be resolved: ')" + HostPattern + @"(?=')", RegexOptions.CultureInvariant),
        };

        public static bool IsKeptHost(string host)
        {
            string h = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            return KeptDomains.Any(d => h == d || h.EndsWith("." + d, StringComparison.Ordinal));
        }

        public static string MaskHosts(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            foreach (Regex rx in HostPositionRx)
                s = rx.Replace(s, m => IsKeptHost(m.Value) ? m.Value : "<other-host>");
            return s;
        }

        // Classifies the block: DNS poisoning, SNI filtering, whether the record split gets
        // through, and whether Cloudflare's WARP endpoint answers at all.
        static async Task<List<string>> NetworkProbeAsync()
        {
            var r = new List<string>();
            r.Add($"Internet: {(await DirectBackend.InternetUpAsync() ? "yes" : "no")}");

            string system;
            try
            {
                IPAddress[] sys = await Dns.GetHostAddressesAsync("discord.com");
                system = string.Join(", ", sys.Select(a => a.ToString()));
            }
            catch (Exception ex)
            {
                system = "failed (" + ex.Message + ")";
            }
            IPAddress[] doh = await Doh.Resolve("discord.com");
            r.Add($"discord.com via system DNS: {system}");
            r.Add($"discord.com via DoH: {(doh.Length > 0 ? string.Join(", ", doh.Select(a => a.ToString())) : "failed")}");
            bool poisoned = doh.Length > 0 && !system.Split(new[] { ", " }, StringSplitOptions.None).Any(s => doh.Any(d => d.ToString() == s));
            r.Add($"DNS poisoned: {(doh.Length == 0 ? "unknown" : poisoned ? "yes" : "no")}");

            if (doh.Length > 0)
            {
                bool tcp = await TcpOpen(doh[0], 443);
                r.Add($"TCP to Discord's address: {(tcp ? "open" : "blocked")}");
                if (tcp)
                {
                    bool plain = await TlsTo(doh[0], "discord.com", split: false);
                    bool split = await DirectBackend.WorksNowAsync(TimeSpan.FromSeconds(6));
                    r.Add($"TLS 1.3 with plain ClientHello: {(plain ? "works (no SNI filter)" : "cut (SNI filter)")}");
                    r.Add($"TLS 1.3 with split ClientHello (Direct route): {(split ? "works" : "cut")}");
                }
            }

            // WARP: the default endpoint over UDP can't be probed simply; report name resolution.
            try
            {
                IPAddress[] warp = await Dns.GetHostAddressesAsync("engage.cloudflareclient.com");
                r.Add($"WARP endpoint name resolves: {string.Join(", ", warp.Select(a => a.ToString()))}");
            }
            catch
            {
                r.Add("WARP endpoint name resolves: no");
            }
            return r;
        }

        static async Task<bool> TcpOpen(IPAddress ip, int port)
        {
            using (var c = new TcpClient(ip.AddressFamily))
            {
                try
                {
                    Task t = c.ConnectAsync(ip, port);
                    return await Task.WhenAny(t, Task.Delay(5000)) == t && !t.IsFaulted;
                }
                catch
                {
                    return false;
                }
            }
        }

        static async Task<bool> TlsTo(IPAddress ip, string host, bool split)
        {
            using (var c = new TcpClient(ip.AddressFamily) { NoDelay = true })
            {
                try
                {
                    Task t = c.ConnectAsync(ip, 443);
                    if (await Task.WhenAny(t, Task.Delay(5000)) != t || t.IsFaulted)
                        return false;
                    return await TlsProbe.HandshakeAsync(c.GetStream(), host, TimeSpan.FromSeconds(6), CancellationToken.None);
                }
                catch
                {
                    return false;
                }
            }
        }

        // The report's helper line. It carries failure texts (exception messages may name profile
        // paths, a WARP endpoint or other hosts), so it is masked like the log lines.
        public static string HelperLine(DirectBackend d, Configuration cfg, IDictionary<string, string> secrets, ISet<string> allowed)
        {
            return MaskHosts(MaskAddresses(Mask("Direct helper (TLS 1.2, Discord's updater): " + DescribeHelper(d, cfg)), secrets, allowed));
        }

        // The Direct route's helper: state, kind, whether it is needed, the last updater check
        // and what failed. No bridge lines or keys: the reasons are the app's own messages.
        static string DescribeHelper(DirectBackend d, Configuration cfg)
        {
            string remembered = cfg.DirectHelper ?? "none";
            if (d == null)
                return $"not in use (route isn't Direct); remembered kind: {remembered}; {DirectBackend.HelperNeedText()}";
            string s = $"state {d.HelperStatus}{(d.HelperBusy ? " (searching)" : "")}, kind {d.HelperName ?? "-"}, remembered {remembered}, {DirectBackend.HelperNeedText()}";
            if (d.HelperResult != null)
                s += $"; last check {d.HelperCheckedAt:HH:mm:ss}: {d.HelperResult}";
            if (!string.IsNullOrEmpty(d.HelperTried))
                s += "; failed: " + d.HelperTried;
            return s;
        }

        // How many bridges of which kind, e.g. "2 obfs4, 1 vanilla". Only a transport name is
        // ever printed; a vanilla line starts with the bridge address, so it becomes "vanilla".
        static string DescribeBridges(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "none";
            var kinds = text.Split('\n')
                .Select(BridgeTokens)
                .Where(t => t.Length > 0)
                .Select(t => TransportRx.IsMatch(t[0]) ? t[0].ToLowerInvariant() : "vanilla")
                .GroupBy(k => k)
                .Select(g => $"{g.Count()} {g.Key}")
                .ToList();
            return kinds.Count == 0 ? "none" : string.Join(", ", kinds) + " (lines not included)";
        }

        // A pluggable-transport name (obfs4, snowflake, meek_lite, webtunnel, ...). Capped at 20
        // characters so a fingerprint that starts with a letter (a wrapped paste) never counts.
        static readonly Regex TransportRx = new Regex(@"^[A-Za-z][A-Za-z0-9_]{0,19}$", RegexOptions.CultureInvariant);

        // The parts of one bridge line (split on spaces and tabs), without a leading "Bridge"
        // keyword; empty for blank and comment lines.
        static string[] BridgeTokens(string line)
        {
            string l = (line ?? "").Trim();
            if (l.Length == 0 || l.StartsWith("#"))
                return new string[0];
            string[] parts = l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && parts[0].Equals("Bridge", StringComparison.OrdinalIgnoreCase))
                parts = parts.Skip(1).ToArray();
            return parts;
        }

        // The real Windows version, e.g. "Windows 10 Pro 22H2 (build 19045.5131)". Without a
        // compatibility manifest Environment.OSVersion stops at 6.2.9200 (Windows 8), so it is
        // read from the registry. ProductName still says "Windows 10" on Windows 11: the build
        // number decides (22000 and up is Windows 11).
        public static string WindowsVersion()
        {
            try
            {
                using (var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,
                    Environment.Is64BitOperatingSystem ? Microsoft.Win32.RegistryView.Registry64 : Microsoft.Win32.RegistryView.Default))
                using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (k != null)
                        return WindowsVersion(k.GetValue("ProductName") as string, (k.GetValue("DisplayVersion") ?? k.GetValue("ReleaseId")) as string,
                            (k.GetValue("CurrentBuildNumber") ?? k.GetValue("CurrentBuild")) as string, k.GetValue("UBR"));
                }
            }
            catch { }
            return Environment.OSVersion.Version + " (reported by .NET, may be capped)";
        }

        // Windows' build number (CurrentBuildNumber in the registry, not capped by the manifest
        // like Environment.OSVersion); 0 when unknown.
        public static int WindowsBuild()
        {
            try
            {
                using (var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,
                    Environment.Is64BitOperatingSystem ? Microsoft.Win32.RegistryView.Registry64 : Microsoft.Win32.RegistryView.Default))
                using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int b;
                    if (k != null && int.TryParse(((k.GetValue("CurrentBuildNumber") ?? k.GetValue("CurrentBuild")) as string ?? "").Trim(), out b))
                        return b;
                }
            }
            catch { }
            return 0;
        }

        // Formats the registry values; separate so it can be checked with sample values.
        public static string WindowsVersion(string productName, string displayVersion, string build, object ubr)
        {
            int b;
            if (!int.TryParse((build ?? "").Trim(), out b) || b <= 0)
                return Environment.OSVersion.Version + " (reported by .NET, may be capped)";
            string name = string.IsNullOrWhiteSpace(productName) ? "Windows" : productName.Trim();
            if (b >= 22000 && name.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase))
                name = "Windows 11" + name.Substring("Windows 10".Length);
            var sb = new StringBuilder(name);
            if (!string.IsNullOrWhiteSpace(displayVersion))
                sb.Append(' ').Append(displayVersion.Trim());
            sb.Append(" (build ").Append(b);
            if (ubr is int)
                sb.Append('.').Append((int)ubr);
            sb.Append(')');
            return sb.ToString();
        }

        // Hides the user's profile path and the machine name.
        public static string Mask(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
                s = s.Replace(profile, "%USERPROFILE%");
            s = s.Replace(Environment.MachineName, "<pc>");
            s = s.Replace(Environment.UserName, "<user>");
            return s;
        }

        // ---------- addresses in log lines ----------
        //
        // Log lines (Tor's especially) can name bridge addresses and relay fingerprints. The rules:
        //  1. The user's own values are replaced first: every address, fingerprint and key=value
        //     part of the configured Tor bridge lines -> "<bridge>", the custom WARP endpoint
        //     (and its host alone) -> "<warp-endpoint>".
        //  2. 40-hex relay fingerprints (optionally "$"-prefixed) -> "<fingerprint>", with a
        //     following "~nickname" / "=nickname" -> "~<nick>"; a user's fingerprint already
        //     replaced by "<bridge>" loses its "~nickname" the same way. Tor's ed25519
        //     identities in the "[43 base64 chars]" form -> "[<ed25519>]".
        //  3. IPv4 "a.b.c.d:port", "[IPv6]:port", "[IPv6]" -> "<ip:port>" / "<ip>".
        //  4. A bare IPv4 "a.b.c.d" -> "<ip>" only when it is a unicast address (first octet
        //     1-223, all octets 0-255), is not part of a longer dotted number and does not follow
        //     "version", "ver", "build ", ".NET " or "Windows ". So version numbers such as
        //     0.4.9.13 (first octet 0), Version=4.0.0.0 or v1.2.3.4 stay as they are.
        //  5. A bare IPv6 address (with "::" or all 8 groups) -> "<ip>".
        // Never masked: loopback (127.x, ::1, "localhost" is a name), 0.0.0.0 / ::, the public
        // resolvers in AlwaysShown, Cloudflare's WARP scan addresses, the Discord/Cloudflare
        // ranges in PublicRanges (needed to tell address blocking on the Direct route apart),
        // and whatever the report's network section printed. Host names are left to MaskHosts
        // below. The user's private values are replaced in step 1, before any of this, so a
        // private value inside these ranges is still hidden.

        static readonly string[] AlwaysShown = new[] { "1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4", "9.9.9.9", "0.0.0.0", "::" }
            .Concat(WarpBackend.ScanCandidates.Select(c => c.Substring(0, c.LastIndexOf(':'))))
            .Distinct().ToArray();

        // Cloudflare ranges Discord's API/gateway/CDN and WARP answer from.
        static readonly string[] PublicRangeText = { "162.159.0.0/16", "104.16.0.0/12", "172.64.0.0/13", "188.114.96.0/20", "2606:4700::/32" };
        static readonly Tuple<byte[], int>[] PublicRanges = PublicRangeText.Select(ParseCidr).ToArray();

        static Tuple<byte[], int> ParseCidr(string cidr)
        {
            int slash = cidr.IndexOf('/');
            return Tuple.Create(IPAddress.Parse(cidr.Substring(0, slash)).GetAddressBytes(), int.Parse(cidr.Substring(slash + 1)));
        }

        // True when 'a' lies in network/bits (same address family only).
        static bool InCidr(IPAddress a, byte[] network, int bits)
        {
            byte[] b = a.GetAddressBytes();
            if (b.Length != network.Length)
                return false;
            int i = 0;
            for (; bits >= 8; bits -= 8, i++)
                if (b[i] != network[i])
                    return false;
            if (bits == 0)
                return true;
            int mask = (0xFF << (8 - bits)) & 0xFF;
            return (b[i] & mask) == (network[i] & mask);
        }

        public static bool IsPublicDiscordAddress(IPAddress a)
        {
            if (a == null)
                return false;
            if (a.IsIPv4MappedToIPv6)
                a = a.MapToIPv4();
            return PublicRanges.Any(r => InCidr(a, r.Item1, r.Item2));
        }

        static readonly Regex FingerprintRx = new Regex(@"(?<![0-9A-Fa-f$])\$?[0-9A-Fa-f]{40}(?![0-9A-Fa-f])", RegexOptions.CultureInvariant);
        // A relay nickname right after a masked fingerprint: 1-19 letters/digits after '~' (or '=').
        static readonly Regex NicknameRx = new Regex(@"(?:(?<tag><fingerprint>)(?<sep>[~=])|(?<tag><bridge>)(?<sep>~))[A-Za-z0-9]{1,19}(?![A-Za-z0-9])", RegexOptions.CultureInvariant);
        // ed25519 identity as Tor prints it: 32 bytes in unpadded base64, in square brackets.
        static readonly Regex Ed25519Rx = new Regex(@"\[[A-Za-z0-9+/]{43}\]", RegexOptions.CultureInvariant);
        static readonly Regex BracketV6Rx = new Regex(@"\[(?<ip>[0-9A-Fa-f:.]+(?:%[0-9A-Za-z]+)?)\](?::(?<port>[0-9]{1,5}))?", RegexOptions.CultureInvariant);
        static readonly Regex V4Rx = new Regex(@"(?<![\w.])(?<ip>[0-9]{1,3}(?:\.[0-9]{1,3}){3})(?::(?<port>[0-9]{1,5}))?(?!\w|\.[0-9])", RegexOptions.CultureInvariant);
        static readonly Regex BareV6Rx = new Regex(@"(?<![\w:.<])(?<ip>(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4})(?![\w:.>])", RegexOptions.CultureInvariant);
        static readonly Regex VersionContextRx = new Regex(@"(?:\bversion\s*[=:]?\s*|\bver\.?\s*|\bbuild\s+|\.net\s+(?:framework\s+)?|\bwindows\s+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // The user's private values (bridge parts, custom WARP endpoint) with their replacement.
        public static Dictionary<string, string> PrivateValues(Configuration cfg)
        {
            return PrivateValues(cfg?.TorBridges, cfg?.WarpEndpoint);
        }

        public static Dictionary<string, string> PrivateValues(string torBridges, string warpEndpoint)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string> add = (v, label) =>
            {
                v = (v ?? "").Trim();
                if (v.Length >= 4 && !d.ContainsKey(v))
                    d[v] = label;
            };
            Action<string, string> addAddress = (v, label) =>
            {
                add(v, label);
                // host alone, without the port and brackets
                int colon = v.LastIndexOf(':');
                string host = v;
                if (v.StartsWith("[") && v.IndexOf(']') > 0)
                    host = v.Substring(1, v.IndexOf(']') - 1);
                else if (colon > 0 && v.IndexOf(':') == colon)
                    host = v.Substring(0, colon);
                if (host != v)
                    add(host, label);
            };

            foreach (string raw in (torBridges ?? "").Split('\n'))
            {
                string[] parts = BridgeTokens(raw);
                for (int i = 0; i < parts.Length; i++)
                {
                    string t = parts[i];
                    if (i == 0 && TransportRx.IsMatch(t))
                        continue; // the transport name (obfs4, snowflake, ...)
                    int eq = t.IndexOf('=');
                    if (eq > 0)
                    {
                        string value = t.Substring(eq + 1);
                        if (value.Length >= 6)
                            add(value, "<bridge>"); // cert=, url=, front=, fingerprint=, ...
                        // url=/front=/fronts= hold host names that can show up alone in Tor's log
                        foreach (string part in value.Split(','))
                        {
                            Uri u;
                            if (part.Contains("://") && Uri.TryCreate(part, UriKind.Absolute, out u) && !string.IsNullOrEmpty(u.Host))
                                add(u.Host, "<bridge>");
                            else if (part.Length >= 6) // same minimum as whole values: no short fragments such as "0.0.1"
                                add(part, "<bridge>");
                        }
                        continue;
                    }
                    addAddress(t, "<bridge>");
                }
            }
            if (!string.IsNullOrWhiteSpace(warpEndpoint))
                addAddress(warpEndpoint.Trim(), "<warp-endpoint>");
            return d;
        }

        // Normalized IP addresses that appear in a line (used to keep the network section's ones).
        static IEnumerable<string> AddressesIn(string s)
        {
            var r = new List<string>();
            if (string.IsNullOrEmpty(s))
                return r;
            foreach (Match m in V4Rx.Matches(s))
            {
                string ip = NormalizeV4(m.Groups["ip"].Value);
                if (ip != null)
                    r.Add(ip);
            }
            foreach (string tok in s.Split(new[] { ' ', ',', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries))
            {
                IPAddress a;
                if (tok.Contains(":") && IPAddress.TryParse(tok, out a) && a.AddressFamily == AddressFamily.InterNetworkV6)
                    r.Add(a.ToString());
            }
            return r;
        }

        static string NormalizeV4(string s)
        {
            string[] o = s.Split('.');
            if (o.Length != 4)
                return null;
            var n = new int[4];
            for (int i = 0; i < 4; i++)
                if (!int.TryParse(o[i], out n[i]) || n[i] > 255)
                    return null;
            return string.Join(".", n);
        }

        static bool Keep(IPAddress a, ISet<string> allowed)
        {
            string s = a.ToString();
            return IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any)
                || AlwaysShown.Contains(s) || IsPublicDiscordAddress(a) || (allowed != null && allowed.Contains(s));
        }

        // Applies the rules above to one line. 'allowed' may be null (only loopback/any kept).
        public static string MaskAddresses(string s, IDictionary<string, string> privateValues, ISet<string> allowed)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            if (privateValues != null)
                foreach (KeyValuePair<string, string> pv in privateValues.OrderByDescending(kv => kv.Key.Length))
                    s = Regex.Replace(s, @"(?<![A-Za-z0-9.])" + Regex.Escape(pv.Key) + @"(?![A-Za-z0-9]|\.[A-Za-z0-9])",
                        pv.Value.Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            s = FingerprintRx.Replace(s, "<fingerprint>");
            s = NicknameRx.Replace(s, "${tag}${sep}<nick>");
            s = Ed25519Rx.Replace(s, "[<ed25519>]"); // before the bracketed-IPv6 rule

            s = BracketV6Rx.Replace(s, m =>
            {
                IPAddress a;
                string ip = m.Groups["ip"].Value;
                int pct = ip.IndexOf('%');
                if (!IPAddress.TryParse(pct >= 0 ? ip.Substring(0, pct) : ip, out a) || a.AddressFamily != AddressFamily.InterNetworkV6)
                    return m.Value;
                if (Keep(a, allowed))
                    return m.Value;
                return m.Groups["port"].Success ? "<ip:port>" : "<ip>";
            });

            string input = s;
            s = V4Rx.Replace(input, m =>
            {
                string norm = NormalizeV4(m.Groups["ip"].Value);
                if (norm == null)
                    return m.Value; // not an address (an octet above 255)
                IPAddress a = IPAddress.Parse(norm);
                if (Keep(a, allowed))
                    return m.Value;
                if (m.Groups["port"].Success)
                    return "<ip:port>";
                int first = int.Parse(norm.Substring(0, norm.IndexOf('.')));
                if (first < 1 || first > 223)
                    return m.Value; // 0.x (versions such as 0.4.9.13), multicast, reserved
                string before = input.Substring(Math.Max(0, m.Index - 24), Math.Min(24, m.Index));
                if (VersionContextRx.IsMatch(before))
                    return m.Value;
                return "<ip>";
            });

            s = BareV6Rx.Replace(s, m =>
            {
                string ip = m.Groups["ip"].Value;
                if (!ip.Contains("::") && ip.Count(ch => ch == ':') != 7)
                    return m.Value; // times such as 12:34:56
                IPAddress a;
                if (!IPAddress.TryParse(ip, out a) || a.AddressFamily != AddressFamily.InterNetworkV6 || Keep(a, allowed))
                    return m.Value;
                return "<ip>";
            });
            return s;
        }

        // Writes the report to the desktop and returns the file path.
        public static string Save(string report)
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string path = Path.Combine(dir, $"DiscordProxifier-report-{DateTime.Now:yyyyMMdd-HHmm}.txt");
            File.WriteAllText(path, report, new UTF8Encoding(true));
            return path;
        }
    }
}

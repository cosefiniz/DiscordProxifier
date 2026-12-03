using System;
using System.IO;
using Newtonsoft.Json;

namespace DiscordUnblocker
{
    // Persisted to Config.json next to the exe. Every UI change is saved immediately,
    // so the app always reopens in the state the user left it.
    public class Configuration
    {
        // General
        public string Language { get; set; } = "en"; // "en" or "tr"
        public bool OpenAtStartup { get; set; }
        public bool AutoConnect { get; set; } = true; // Tor bootstraps while the user is still getting ready
        public bool AutoRoute { get; set; } = true; // try Direct, WARP and Tor; keep the first that works
        public bool LaunchDiscordAfterConnect { get; set; }
        public bool AutoUpdateProxified { get; set; }
        public string SelectedClient { get; set; } // DiscordClient.Key
        public string[] CustomClientRoots { get; set; } = new string[0];

        // The "Before you start" notice the user acknowledged (AppController.NoticeVersion);
        // 0 = never. Raising NoticeVersion shows a changed notice once more.
        public int NoticeSeen { get; set; }

        // Look: "glass" (Liquid Glass, WPF) or "classic" (the 2.x WinForms windows).
        public string Appearance { get; set; } = "glass";
        // Liquid Glass background tone: "light" (first start), "mixed" or "dark".
        public string GlassTone { get; set; } = "light";

        // Notifications while the window isn't in front: "all", "important" or "off"; with sound.
        public string Notifications { get; set; } = "all";
        public bool NotificationSound { get; set; } = true;

        // Proxy chain
        public string Mode { get; set; } = "Tor";
        public string MainProxyPort { get; set; } = "42213";
        public string GostPort { get; set; } = "42212";

        // WARP mode
        public bool WarpTosAccepted { get; set; }
        public bool WarpFallbackToTor { get; set; } = true;
        public string WarpEndpoint { get; set; }
        // Without an own endpoint: if WARP gets no handshake, scan Cloudflare's other addresses/ports.
        public bool WarpAutoScan { get; set; } = true;
        // The endpoint the scan found (used until it stops working); null = the profile's default.
        public string WarpAutoEndpoint { get; set; }

        // Tor mode: bridge lines from bridges.torproject.org, one per line.
        public string TorBridges { get; set; }
        // Without own bridges: if Tor is blocked, try Tor's built-in bridges (Data\bridges.json).
        public bool TorAutoBridges { get; set; } = true;
        // The built-in bridge kind that worked last ("obfs4", "snowflake", "meek"); null = none needed.
        public string TorAutoBridge { get; set; }

        // Direct route: the helper that last carried Discord's updater (TLS 1.2) traffic, tried
        // first next time: "warp", "tor" or "tor-builtin"; null = none worked yet (any other
        // value, e.g. "direct" from a test build, is ignored).
        public string DirectHelper { get; set; }

        static string FilePath => Path.Combine(AppContext.BaseDirectory, "Config.json");

        public static Configuration Load()
        {
            Configuration c = null;
            try
            {
                if (File.Exists(FilePath))
                    c = JsonConvert.DeserializeObject<Configuration>(File.ReadAllText(FilePath));
            }
            catch { }
            c = c ?? new Configuration();
            if (string.IsNullOrEmpty(c.Mode))
                c.Mode = "Tor";
            if (string.IsNullOrEmpty(c.MainProxyPort))
                c.MainProxyPort = "42213";
            if (string.IsNullOrEmpty(c.GostPort))
                c.GostPort = "42212";
            if (c.Language != "tr")
                c.Language = "en";
            if (c.Appearance != "classic")
                c.Appearance = "glass";
            if (c.GlassTone != "mixed" && c.GlassTone != "dark")
                c.GlassTone = "light";
            if (c.Notifications != "important" && c.Notifications != "off")
                c.Notifications = "all";
            c.CustomClientRoots = c.CustomClientRoots ?? new string[0];
            if (c.DirectHelper != "warp" && c.DirectHelper != "tor" && c.DirectHelper != "tor-builtin")
                c.DirectHelper = null; // e.g. "direct" from a test build: no such helper any more
            return c;
        }

        // Saves come from the UI thread and from background work (Tor's remembered bridge kind,
        // the WARP endpoint scan, the Direct helper): one at a time, so two writers never collide
        // on the file and the last write holds the latest values.
        static readonly object saveLock = new object();

        public void Save()
        {
            lock (saveLock)
            {
                try
                {
                    File.WriteAllText(FilePath, JsonConvert.SerializeObject(this, Formatting.Indented));
                }
                catch { }
            }
        }

        public Configuration Clone()
        {
            return JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(this));
        }

        // True when a running proxy chain must restart to pick up the change.
        public bool NetworkDiffers(Configuration o)
        {
            return MainProxyPort != o.MainProxyPort
                || GostPort != o.GostPort
                || (WarpEndpoint ?? "") != (o.WarpEndpoint ?? "")
                || (WarpAutoEndpoint ?? "") != (o.WarpAutoEndpoint ?? "")
                || (TorBridges ?? "") != (o.TorBridges ?? "");
        }
    }
}

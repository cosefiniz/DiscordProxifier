using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DiscordUnblocker
{
    public enum NoteKind
    {
        Info,
        Success,
        Warning,
        Error
    }

    public enum StatusKind
    {
        Down,
        Connecting,
        Connected,
        Unhealthy,
        Failed
    }

    // Everything the status card shows, computed once for both looks.
    public class StatusInfo
    {
        public StatusKind Kind;
        public string Title, Sub;
        public float? Progress;   // null = no bar, < 0 = indeterminate, 0..1
        public string ButtonText;
        public bool ButtonPrimary;
        public string RouteHint;
        public string ModeName;
        public bool Warning;      // connected, but something only partly works (amber light; DP-603)
    }

    // What a window must provide to show the app. The classic WinForms window and the
    // Liquid Glass WPF window both implement it; all behaviour lives in AppController.
    public interface IAppView
    {
        bool WindowVisible { get; }      // shown (possibly minimized)
        bool IsShownToUser { get; }      // shown and not minimized
        bool IsInFront { get; }          // the window is the active one (in-app toasts are seen)
        AppError Card { get; }           // the error/info card on screen, null if none
        void ShowCard(AppError e);
        // Hides the card. notify = true: treat it as closed (the view then calls
        // AppController.OnCardDismissed); false: hidden by the app, e.g. on reconnect.
        void HideCard(bool notify);
        void ShowToast(NoteKind kind, string title, string sub);
        void RefreshStatus();
        void RefreshClient();
        void ModeChanged(bool animate);  // the selected route changed (auto route, fallback, tray)
        bool Confirm(string title, string body, string okText = null);
        string PickFolder(string description, string startPath);
        void ShowSettings(string focus); // modal
        // Modal; run starts once it is shown and the window can't be closed until it has ended
        // (Finish, or the run threw). Returns after both. removal: the "Remove from Discord" texts.
        Task ShowRepairAsync(Func<IRepairView, Task> run, bool removal = false);
        bool ShowNotice();               // modal "Before you start"; true = "I understand"
        void ShowLogs();
        void ShowDownloads(string tab);  // "attachments" or "install"
        void ShowWindow();
        void HideWindow();
        void Shutdown();                 // end the UI message loop
    }

    public interface IRepairView
    {
        int Step(string title);
        void Done(int index, int status, string detail); // RepairStatus
        void Finish(bool allGood);
    }

    public static class RepairStatus
    {
        public const int Ok = 0, Warning = 1, Failed = 2;
        public const int Info = 3; // neutral note (e.g. "not ours, left alone"); not a problem
    }

    // The app's behaviour, independent of how it looks: connecting, the automatic route,
    // the watchdog, updates, repair, Discord installs and the tray icon.
    public class AppController
    {
        public readonly Configuration Config;
        public readonly Logger Logger;
        public readonly ProxyManager Proxy;
        public readonly DiscordClients Discord;
        public readonly Updater Updater;
        IAppView view;
        SynchronizationContext ui;
        TrayIcon tray;
        Notifier notifier;
        readonly List<DateTime> reconnects = new List<DateTime>();

        ManifestFile pendingUpdate;
        string updateDismissedFor; // the user closed the card for this version: don't show it again
        string updateBalloonFor;   // tray balloon already shown for this version
        string torUpdateNotified;
        DateTime nextUpdateCheck = DateTime.MaxValue;
        DateTime lastUpdateCheck = DateTime.MinValue;
        bool updateChecking;

        // Set by Program when this process was started by a self-update.
        public bool JustUpdated { get; set; }
        // Set by Program when started with Windows (--tray): routine notes stay quiet for a while.
        public bool StartedHidden { get; set; }
        public List<DiscordClient> Clients { get; private set; } = new List<DiscordClient>();
        public DiscordClient Selected { get; private set; }
        public ClientState ClientState { get; private set; } = ClientState.Stopped;
        public ProxyMode Mode { get; private set; }
        public bool Testing { get; private set; }
        public bool Launching { get; private set; }
        public ManifestFile PendingUpdate => pendingUpdate;
        bool initialized;
        bool exiting;
        int tick;
        bool polling;

        // Watchdog: periodic health checks, plus a check shortly after resume / network change.
        DateTime nextHealthCheck = DateTime.MaxValue;
        DateTime pendingCheck = DateTime.MaxValue;
        string pendingReason;
        bool checking;
        int healthFails;
        DateTime lastReconnect = DateTime.MinValue;
        bool lastConnectFailed;
        DateTime nextDirectCheck = DateTime.MaxValue;

        static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(6);
        static readonly TimeSpan UpdateRetryInterval = TimeSpan.FromMinutes(30);

        public AppController(Configuration cfg, Logger logger)
        {
            Config = cfg;
            Logger = logger;
            Mode = ProxyModes.Parse(cfg.Mode);
            Proxy = new ProxyManager(logger, AppSetup.DataDir);
            Proxy.FellBackToTor += () => Post(() => Notify(NoteKind.Warning, L.T("toast.fallback"), null, NoteGroup.Connection));
            Proxy.WarpEndpointFound += ep => Post(() => Notify(NoteKind.Success, L.T("toast.warp.found"), ep, NoteGroup.Connection));
            Proxy.HelperChanged += () => Post(OnHelperChanged);
            Discord = new DiscordClients(logger, AppSetup.DataDir);
            Updater = new Updater(logger, AppSetup.DataDir);
            downloader = new Downloader(logger, () => Proxy.IsRunning ? int.Parse(Config.GostPort) : 0,
                () => Proxy.Direct != null && Proxy.Direct.HelperStatus == DirectBackend.HelperState.Broken);
            Downloads = new DownloadQueue(downloader);
        }

        readonly Downloader downloader;

        // Attachment downloads through the connected route (Downloads window).
        public readonly DownloadQueue Downloads;

        public bool Exiting => exiting;

        // Called once by the window, on the UI thread, before anything else.
        public void Attach(IAppView v)
        {
            view = v;
            ui = SynchronizationContext.Current;
            tray = new TrayIcon(this);
            try
            {
                notifier = new Notifier(Config, new Glass.BannerStack(), Logger);
                if (StartedHidden)
                    notifier.QuietFor(TimeSpan.FromMinutes(2));
            }
            catch (Exception ex)
            {
                Logger.Log("Notifications fall back to the tray: " + ex.Message, LogType.WARNING);
            }
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            L.Changed += () => tray.ApplyTexts();
        }

        void Post(Action a)
        {
            if (ui == null || SynchronizationContext.Current == ui)
                a();
            else
                ui.Post(_ => a(), null);
        }

        // ---------------- lifecycle ----------------

        public async Task Init()
        {
            if (initialized)
                return;
            initialized = true;
            var clock = Stopwatch.StartNew();
            Logger.Log($"Discord Proxifier {AppSetup.AppVersion} starting");
            Proxy.KillOrphans();
            Rescan();
            view.RefreshStatus();
            RefreshTray();
            AppSetup.SetAutoStart(Config.OpenAtStartup, Logger);

            // Connect right away with the last used mode; nothing below waits on the network first.
            List<string> missing = await AppSetup.PrepareLocalDataAsync(Logger);
            // Over the window while connecting; with --tray: when first shown. Called before the
            // connection starts, so the automatic Discord launch is already held when it finishes.
            MaybeShowNotice(true);
            Task connecting = Config.AutoConnect && missing.Count == 0 ? Connect() : null;
            Logger.Log($"Startup ready in {clock.ElapsedMilliseconds} ms");
            if (JustUpdated)
                Notify(NoteKind.Success, L.F("toast.updated", AppSetup.AppVersion), L.T("toast.updated.sub"), NoteGroup.Update);

            await CheckUpdatesAsync(missing);
            if (connecting != null)
                await connecting;
            else if (Config.AutoConnect && !Proxy.IsRunning && !Proxy.IsStarting && (await AppSetup.PrepareLocalDataAsync(Logger)).Count == 0)
                await Connect();
        }

        // Called by the window every 500 ms.
        public void Tick()
        {
            if (!initialized || exiting)
                return;
            view.RefreshStatus();
            RefreshTray();
            if (++tick % 6 == 0)
                PollClient();
            if (!checking && (DateTime.Now >= pendingCheck || DateTime.Now >= nextHealthCheck))
                _ = WatchdogAsync();
            if (!updateChecking && DateTime.Now >= nextUpdateCheck)
                _ = PeriodicUpdateCheck();
            SyncHelperWarning();
            ShowPendingUpdate();
            notifier?.Tick();
        }

        // The window is closing: stop everything (the app ends with it).
        public void OnViewClosing()
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            if (!exiting)
            {
                exiting = true;
                Proxy.StopNow();
                tray?.Hide();
            }
            notifier?.CloseAll();
        }

        public void Exit()
        {
            exiting = true;
            Proxy.StopNow();
            tray?.Hide();
            notifier?.CloseAll();
            view.Shutdown();
        }

        public void HideToTray()
        {
            view.HideWindow();
            Notify(NoteKind.Info, L.T("toast.tray"), null);
        }

        public void ShowFromTray()
        {
            view.ShowWindow();
            if (DateTime.Now - lastUpdateCheck > TimeSpan.FromHours(1) && lastUpdateCheck != DateTime.MinValue)
                nextUpdateCheck = DateTime.Now; // Tick picks it up
            MaybeShowNotice();
        }

        // ---------------- "Before you start" notice ----------------

        // Version of the notice text. Raise it when the text changes so everyone sees it once more.
        public const int NoticeVersion = 1;
        bool noticeAsked;

        // Shows the notice once per run until the user presses "I understand" (closing it is not
        // an acknowledgement: it comes back on the next start). Only over a window the user can
        // see, so a --tray start waits for the first ShowFromTray. Posted, so it never holds up
        // Init or the connection, which is already starting underneath.
        //
        // holdLaunch (only from Init, i.e. a start with the window shown): the connection starts
        // as usual, but "launch Discord after connecting" waits until the notice is closed, so
        // Discord's window doesn't cover it and version.dll isn't installed before it is read.
        // Every way the notice ends (button, X, Esc, Alt+F4, owner closed, an exception, not
        // shown at all) releases the hold; see ReleaseLaunch.
        void MaybeShowNotice(bool holdLaunch = false)
        {
            if (!initialized || exiting || noticeAsked || Config.NoticeSeen >= NoticeVersion || !view.IsShownToUser)
                return;
            noticeAsked = true;
            if (holdLaunch && !StartedHidden)
            {
                launchHeld = true;
                Logger.Log("Auto-launch waits for the first-run notice");
            }
            SendOrPostCallback show = _ =>
            {
                try
                {
                    if (exiting || !view.IsShownToUser)
                    {
                        noticeAsked = false;
                        return;
                    }
                    bool ok = view.ShowNotice();
                    Logger.Log(ok ? "Notice acknowledged" : "Notice closed without acknowledging; it shows again next start");
                    if (ok && !exiting)
                    {
                        Config.NoticeSeen = NoticeVersion;
                        Config.Save();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log("Could not show the notice: " + ex.Message, LogType.WARNING);
                }
                finally
                {
                    ReleaseLaunch();
                }
            };
            if (ui != null)
                ui.Post(show, null);
            else
                show(null);
        }

        // The automatic Discord launch is held while the first-run notice is open (launchHeld);
        // a connection that came up in the meantime only sets launchDeferred.
        bool launchHeld;
        bool launchDeferred;

        // The notice is gone: launch once if a connection finished while it was open and is
        // still up. Otherwise nothing is owed here: a connection still starting (or a later
        // reconnect) launches Discord itself in Connect, now that nothing holds it.
        void ReleaseLaunch()
        {
            if (!launchHeld)
                return;
            launchHeld = false;
            bool due = launchDeferred;
            launchDeferred = false;
            if (!due)
            {
                Logger.Log("Auto-launch released");
                return;
            }
            if (exiting || removing || !Config.LaunchDiscordAfterConnect || Selected == null)
            {
                Logger.Log("Auto-launch released; not launching (turned off or no Discord install)");
                return;
            }
            if (!Proxy.IsRunning || Proxy.IsStarting)
            {
                Logger.Log("Auto-launch released; Discord starts with the next connection");
                return;
            }
            if (ClientState == ClientState.RunningWithProxy)
            {
                Logger.Log("Auto-launch released; Discord already runs through the proxy");
                return;
            }
            Logger.Log("Auto-launch released: starting Discord");
            _ = LaunchSelected();
        }

        // Switches between the Liquid Glass and the classic look: saves it and restarts the app.
        public void SwitchAppearance(string appearance)
        {
            if (Config.Appearance == appearance)
                return;
            Config.Appearance = appearance;
            Config.Save();
            Logger.Log("Appearance changed to " + appearance + ", restarting");
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, "--wait-pid " + Process.GetCurrentProcess().Id)
                {
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                exiting = true;
                Proxy.StopNow();
                tray?.Hide();
                notifier?.CloseAll();
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Logger.Log("Could not restart: " + ex.Message, LogType.ERROR);
            }
            view.Shutdown();
        }

        // ---------------- updates ----------------

        // Shows the update card for the pending version, but never over an error card: it waits
        // until that card is gone (Tick calls this every time). A card the user closed stays closed;
        // one hidden for another reason (reconnect, an error) comes back.
        // A warning card (DP-603) makes room: the connection works, and the warning comes back when
        // the update card is closed (SyncHelperWarning); the amber status line stays meanwhile.
        void ShowPendingUpdate()
        {
            AppError card = view.Card;
            if (pendingUpdate == null || updateDismissedFor == pendingUpdate.Version || (card != null && !card.IsWarning) || exiting)
                return;
            bool balloon = updateBalloonFor != pendingUpdate.Version;
            updateBalloonFor = pendingUpdate.Version;
            ShowError(AppError.For("UPDATE", pendingUpdate.Version), balloon);
        }

        // While the app keeps running (tray, started with Windows) it checks again every 6 hours,
        // and when the window is opened from the tray if the last check is over an hour old.
        async Task PeriodicUpdateCheck()
        {
            updateChecking = true;
            try
            {
                Logger.Log("Checking for updates");
                await CheckUpdatesAsync(new List<string>());
            }
            finally
            {
                updateChecking = false;
            }
        }

        // Background update check against our own repo: fills in missing files, updates
        // version.dll automatically, and announces Tor / app updates.
        async Task CheckUpdatesAsync(List<string> missing)
        {
            lastUpdateCheck = DateTime.Now;
            nextUpdateCheck = DateTime.Now + UpdateInterval;
            Manifest m = await Updater.FetchManifestAsync();
            if (m == null)
            {
                // Offline (e.g. started with Windows before the network was up): try again sooner.
                nextUpdateCheck = DateTime.Now + UpdateRetryInterval;
                if (missing.Count > 0)
                    ShowError(missing.Contains("x64/version.dll") ? AppError.For("DP-502") : AppError.For("DP-103", missing[0]));
                return;
            }
            if (missing.Count > 0)
                await Updater.EnsureFilesAsync(m);
            bool dllUpdated = await Updater.UpdateDllAsync(m);
            await Updater.UpdateBridgesAsync(m);
            if (!AppSetup.HasDll)
                ShowError(AppError.For("DP-502"));

            bool torUpdate = await Task.Run(() => Updater.TorUpdateAvailable(m));
            pendingUpdate = Updater.AppUpdate(m);
            if (pendingUpdate != null)
            {
                ShowPendingUpdate(); // now, or as soon as the error card is gone
            }
            else if (Updater.IsNewer(m.AppVersion, AppSetup.AppVersion))
                Notify(NoteKind.Info, L.F("toast.update.app", m.AppVersion), L.T("toast.update.sub"), NoteGroup.Update);
            else if (torUpdate && torUpdateNotified != m.Get("Tor.zip")?.Version)
            {
                torUpdateNotified = m.Get("Tor.zip")?.Version;
                Notify(NoteKind.Info, L.T("toast.update.tor"), L.T("toast.update.sub"), NoteGroup.Update);
            }
            else if (dllUpdated)
                Notify(NoteKind.Info, L.F("toast.dll.updated", Updater.InstalledDllVersion), null);
        }

        // Settings → installed Tor version line.
        public string TorVersion()
        {
            return Updater.InstalledTorVersion();
        }

        // Settings → Update Tor. Stops Tor if it is the active backend, swaps the files, reconnects.
        public async Task<string> UpdateTor()
        {
            if (!UpdateSource.Configured)
                return L.T("update.notconfigured");
            Manifest m = await Updater.FetchManifestAsync();
            if (m == null)
                return L.T("update.offline");
            if (!await Task.Run(() => Updater.TorUpdateAvailable(m)))
                return L.T("update.latest");
            string version = m.Get("Tor.zip").Version;
            string zip = await Updater.DownloadTorAsync(m);
            if (zip == null)
                return L.T("update.failed");
            bool torActive = (Proxy.IsRunning || Proxy.IsStarting) && Mode == ProxyMode.Tor;
            if (torActive)
                await Proxy.StopAsync();
            bool ok = await Task.Run(() => Updater.InstallTorZip(zip, version));
            if (torActive)
                _ = Connect();
            view.RefreshStatus();
            return ok ? L.F("update.done", version) : L.T("update.failed");
        }

        // Settings → Check for updates. Installs a newer build after asking.
        public async Task<string> CheckAppUpdate()
        {
            if (!UpdateSource.Configured)
                return L.T("update.notconfigured");
            Manifest m = await Updater.FetchManifestAsync();
            if (m == null)
                return L.T("update.offline");
            bool dll = await Updater.UpdateDllAsync(m);
            if (!Updater.IsNewer(m.AppVersion, AppSetup.AppVersion))
                return dll ? L.F("toast.dll.updated", Updater.InstalledDllVersion) : L.T("update.latest");
            ManifestFile exe = Updater.AppUpdate(m);
            if (exe != null)
            {
                if (!view.Confirm("Discord Proxifier", L.F("update.confirm", exe.Version)))
                    return L.F("UPDATE.t", exe.Version);
                await InstallUpdateAsync(exe);
                return L.T("update.install.failed"); // only reached when the install didn't restart the app
            }
            OpenUrl(string.IsNullOrEmpty(m.AppDownload) ? UpdateSource.ReleasesPage : m.AppDownload);
            return L.F("update.available", m.AppVersion);
        }

        // Downloads, verifies and installs the new exe, then restarts into it. On any failure the
        // running version keeps working and the download page opens instead.
        async Task InstallUpdateAsync(ManifestFile f)
        {
            Notify(NoteKind.Info, L.T("toast.updating"), L.F("UPDATE.t", f.Version), NoteGroup.Update);
            string newExe = await Updater.DownloadAppAsync(f);
            if (newExe != null)
            {
                bool wasHidden = !view.WindowVisible;
                exiting = true;
                Proxy.StopNow();
                if (Updater.SwapAndRestart(newExe, wasHidden))
                {
                    tray?.Hide();
                    notifier?.CloseAll();
                    view.Shutdown();
                    return;
                }
                exiting = false;
                await Connect();
            }
            Notify(NoteKind.Error, L.T("update.install.failed"), L.T("update.install.failed.sub"), NoteGroup.Update);
            OpenUrl(UpdateSource.ReleasesPage);
        }

        // Opens only absolute https:// links (the address can come from the update manifest);
        // anything else opens the Releases page instead.
        public static void OpenUrl(string url)
        {
            if (!UpdateSource.IsHttpsUrl(url))
                url = UpdateSource.ReleasesPage;
            try
            {
                Process.Start(url.Trim());
            }
            catch { }
        }

        // ---------------- repair and report ----------------

        // Set while a Repair or Remove window is open (they share IRepairView and both change
        // Discord's files), so a second run can't start alongside the first.
        bool repairWindowOpen;

        public async Task OpenRepair()
        {
            if (repairWindowOpen)
            {
                Logger.Log("Repair not started: a repair or removal is already running", LogType.WARNING);
                return;
            }
            repairWindowOpen = true;
            try
            {
                await view.ShowRepairAsync(RunRepairAsync);
            }
            finally
            {
                repairWindowOpen = false;
            }
        }

        // Checks and fixes files, leftovers, Discord and the connection, showing each step live.
        async Task RunRepairAsync(IRepairView w)
        {
            bool allGood = true;
            Action<int, int, string> done = (i, status, detail) =>
            {
                if (status != 0)
                    allGood = false;
                w.Done(i, status, detail);
            };
            Logger.Log("Repair started");

            // 1. Program files against the published checksums.
            int s1 = w.Step(L.T("repair.files"));
            List<string> missing = await AppSetup.PrepareLocalDataAsync(Logger);
            Manifest m = await Updater.FetchManifestAsync();
            if (m == null)
            {
                done(s1, missing.Count == 0 ? 1 : 2, missing.Count == 0 ? L.T("repair.files.unverified") : L.F("repair.files.missing", string.Join(", ", missing)));
            }
            else
            {
                List<string> kept = null;
                List<string> bad = await Task.Run(() => Updater.VerifyDataFiles(m, out kept));
                // A newer local version.dll is kept on purpose: not a problem (status stays OK),
                // but the line must not claim that every file matches.
                string keptNote = kept.Count == 0 ? null
                    : L.F("repair.files.kept", Updater.InstalledDllVersion, m.Get(kept[0])?.Version ?? "?");
                if (bad.Count == 0)
                {
                    done(s1, 0, keptNote == null ? L.T("repair.files.ok") : keptNote + " · " + L.T("repair.files.okother"));
                }
                else
                {
                    if (Proxy.IsRunning || Proxy.IsStarting)
                        await Proxy.StopAsync(); // files in use can't be replaced
                    var failed = new List<string>();
                    foreach (string key in bad)
                    {
                        string target = System.IO.Path.Combine(AppSetup.DataDir, key.Replace('/', '\\'));
                        bool ok = await Updater.DownloadVerifiedAsync(m.Get(key), target);
                        if (ok && key == "Tor.zip")
                            ok = await Task.Run(() => Updater.InstallTorZip(target, m.Get(key).Version));
                        if (!ok)
                            failed.Add(key);
                    }
                    done(s1, failed.Count == 0 ? 0 : 2, (failed.Count == 0
                        ? L.F("repair.files.fixed", bad.Count)
                        : L.F("repair.files.failed", string.Join(", ", failed)))
                        + (keptNote != null ? " · " + keptNote : ""));
                }
            }

            // 2. tor/gost/wireproxy left behind by other copies.
            int s2 = w.Step(L.T("repair.leftovers"));
            int closed = 0;
            foreach (Process p in Proxy.FindForeignLeftovers())
            {
                try
                {
                    p.Kill();
                    p.WaitForExit(3000);
                    closed++;
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
            Proxy.KillOrphans();
            done(s2, 0, closed == 0 ? L.T("repair.leftovers.none") : L.F("repair.leftovers.closed", closed));

            // 3. Discord install, proxy module, shortcuts.
            int s3 = w.Step(L.T("repair.discord"));
            Rescan();
            bool restartDiscord = false;
            if (Selected == null)
            {
                done(s3, 2, L.T("client.none"));
            }
            else
            {
                DiscordClient c = Selected;
                bool killed = false;
                bool ok = await Task.Run(() => Discord.EnsureDll(c, out killed));
                Discord.FixProxifiedShortcuts(Clients, Config.GostPort);
                restartDiscord = killed;
                done(s3, ok ? 0 : 2, L.F(ok ? (killed ? "repair.discord.restarted" : "repair.discord.ok") : "repair.discord.failed", c.DisplayName));
            }

            // 4. The connection itself.
            int s4 = w.Step(L.T("repair.conn"));
            ProbeResult health = Proxy.IsRunning ? await Proxy.HealthCheckAsync() : null;
            if (health == null || !health.Ok)
                await Connect();
            if (Proxy.IsRunning)
                done(s4, 0, L.F("repair.conn.ok", ProxyModes.Display(Mode)));
            else
                done(s4, 2, L.T("repair.conn.failed"));
            if (restartDiscord && Proxy.IsRunning)
                await LaunchSelected();

            Logger.Log("Repair finished" + (allGood ? "" : " with problems"));
            w.Finish(allGood);
        }

        // Writes the diagnostic report to the desktop and selects it in Explorer.
        public async Task<string> CreateReport()
        {
            var ctx = new Diagnostics.Context
            {
                Config = Config,
                Proxy = Proxy,
                Discord = Discord,
                Clients = Clients,
                Selected = Selected,
                Updater = Updater,
                Logger = Logger
            };
            try
            {
                string text = await Task.Run(() => Diagnostics.BuildReportAsync(ctx));
                string path = Diagnostics.Save(text);
                Logger.Log("Diagnostic report saved: " + Diagnostics.Mask(path));
                Process.Start("explorer.exe", "/select,\"" + path + "\"");
                return L.T("report.saved");
            }
            catch (Exception ex)
            {
                Logger.Log("Could not create the report: " + ex.Message, LogType.ERROR);
                return L.T("update.failed");
            }
        }

        // ---------------- remove from Discord ----------------

        // Set while removing: the client poll must not copy version.dll back in the meantime.
        volatile bool removing;

        // Settings → Troubleshooting → Remove from Discord. Undoes what the app changed outside
        // its own folder: version.dll in every app-* folder of every known install, proxied
        // Discord shortcuts and the Windows startup entry. Shown step by step like Repair.
        // Afterwards nothing puts the DLL back by itself (see PrepareNewAppFolder); Launch and
        // Repair install it again.
        public async Task RemoveFromDiscord()
        {
            if (repairWindowOpen)
            {
                Logger.Log("Remove from Discord not started: a repair or removal is already running", LogType.WARNING);
                return;
            }
            repairWindowOpen = true;
            try
            {
                if (!view.Confirm(L.T("remove.confirm.title"), L.T("remove.confirm.body"), L.T("remove.confirm.ok")))
                    return;
                await view.ShowRepairAsync(RunRemovalAsync, true);
            }
            finally
            {
                repairWindowOpen = false;
            }
        }

        async Task RunRemovalAsync(IRepairView w)
        {
            bool allGood = true;
            Action<int, int, string> done = (i, status, detail) =>
            {
                if (status != 0)
                    allGood = false;
                w.Done(i, status, detail);
            };
            Logger.Log("Remove from Discord started");
            removing = true;
            try
            {
                // 1. The connection: stopped like the Disconnect button, so neither the watchdog nor
                //    "launch Discord after connecting" starts Discord (and the DLL) again.
                int s1 = w.Step(L.T("remove.step.conn"));
                bool wasConnected = Proxy.IsRunning || Proxy.IsStarting;
                lastConnectFailed = false;
                nextHealthCheck = DateTime.MaxValue;
                pendingCheck = DateTime.MaxValue;
                if (wasConnected)
                    await Proxy.StopAsync();
                view.RefreshStatus();
                done(s1, 0, L.T(wasConnected ? "remove.conn.stopped" : "remove.conn.none"));

                // Settings that would rewrite shortcuts or relaunch Discord go off before the rescan.
                Config.OpenAtStartup = false;
                Config.LaunchDiscordAfterConnect = false;
                Config.AutoUpdateProxified = false;
                Config.Save();

                // A client poll may be copying right now; let it finish first.
                for (int i = 0; i < 50 && polling; i++)
                    await Task.Delay(100);

                // 2. version.dll in every install.
                int s2 = w.Step(L.T("remove.step.dll"));
                Rescan();
                List<DiscordClient> clients = Clients.ToList();
                var r = new RemovalResult();
                await Task.Run(() => Discord.RemoveDlls(clients, r));
                if (r.DllFailures.Count > 0)
                    // A leftover of ours in an older app-* folder: this run won't copy it back
                    // (DiscordClients skips the install until Launch/Repair), but after an app
                    // restart it counts as "install uses the DLL" again. Say so.
                    done(s2, 2, Failures(r.DllFailures) + " · " + L.T("remove.fail.restart"));
                else if (r.DllsRemoved.Count == 0)
                    done(s2, 0, L.T(clients.Count == 0 ? "remove.dll.noclient" : "remove.dll.none"));
                else
                    done(s2, 0, L.F("remove.dll.done", r.DllsRemoved.Count)
                        + (r.ClosedClients.Count > 0 ? " · " + L.F("remove.dll.closed", string.Join(", ", r.ClosedClients)) : ""));
                if (r.LeftAlone.Count > 0)
                {
                    // Information, not a failure: doesn't change the summary.
                    int sx = w.Step(L.T("remove.step.leftalone"));
                    w.Done(sx, RepairStatus.Info, LeftAlone(r.LeftAlone));
                }

                // 3. Shortcuts that start Discord through the proxy.
                int s3 = w.Step(L.T("remove.step.shortcuts"));
                Discord.RestoreShortcuts(clients, DiscordClients.StartMenuShortcuts(), r); // WshShell COM, on the UI (STA) thread like the other shortcut code
                if (r.ShortcutFailures.Count > 0)
                    done(s3, 2, Failures(r.ShortcutFailures));
                else
                    done(s3, 0, r.ShortcutsRestored.Count == 0 ? L.T("remove.shortcuts.none") : L.F("remove.shortcuts.done", r.ShortcutsRestored.Count));

                // 4. Start with Windows.
                int s4 = w.Step(L.T("remove.step.autostart"));
                string err;
                AppSetup.RunValueResult run = AppSetup.RemoveAutoStart(Logger, out err);
                if (run == AppSetup.RunValueResult.Failed)
                    done(s4, 2, L.F("remove.autostart.failed", err));
                else
                    done(s4, 0, L.T(run == AppSetup.RunValueResult.Removed ? "remove.autostart.done" : "remove.autostart.none"));
            }
            finally
            {
                removing = false;
            }
            view.RefreshClient();
            PollClient();
            Logger.Log("Remove from Discord finished" + (allGood ? "" : " with problems"));
            w.Finish(allGood);
        }

        // One line for a step's detail: what couldn't be removed and why.
        static string Failures(List<RemovalFailure> list)
        {
            return string.Join(" · ", list.Select(f =>
            {
                string name = f.Client ?? System.IO.Path.GetFileName(f.Path);
                return f.Reason == RemovalFailReason.InUse
                    ? L.F("remove.fail.inuse", name)
                    : L.F("remove.fail.other", name, f.Message);
            }));
        }

        // One line for the "not ours, left alone" row: install and app-* folder of each file.
        static string LeftAlone(List<RemovalFailure> list)
        {
            return string.Join(" · ", list.Select(f =>
            {
                string folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(f.Path) ?? "");
                return L.F(f.Reason == RemovalFailReason.NotDiscordFolder ? "remove.leftalone.notdiscord" : "remove.leftalone.notours", f.Client ?? folder, folder);
            }));
        }

        // ---------------- watchdog ----------------

        void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
                Post(() => ScheduleCheck("reason.resume"));
        }

        void OnNetworkChanged(object sender, EventArgs e)
        {
            Post(() => ScheduleCheck("reason.network"));
        }

        // Network events come in bursts; check once things have settled.
        void ScheduleCheck(string reason)
        {
            if (exiting)
                return;
            pendingReason = reason;
            pendingCheck = DateTime.Now.AddSeconds(6);
        }

        // Keeps the connection alive without the user noticing: reconnects when a part died,
        // when two health checks in a row fail, or when a check after resume / network change
        // fails. On Tor, a 403/429 from Discord only needs a new exit, not a reconnect.
        async Task WatchdogAsync()
        {
            checking = true;
            try
            {
                bool triggered = DateTime.Now >= pendingCheck;
                string reason = triggered ? pendingReason : null;
                pendingCheck = DateTime.MaxValue;
                nextHealthCheck = DateTime.Now.AddSeconds(60);
                if (exiting || Proxy.IsStarting)
                    return;
                if (!Proxy.IsRunning)
                {
                    // A failed auto-connect gets another chance once the network changes.
                    if (triggered && Config.AutoConnect && lastConnectFailed)
                        await Reconnect(reason);
                    return;
                }
                if (Proxy.DeadPart != null)
                {
                    await Reconnect("reason.dropped");
                    return;
                }
                ProbeResult r = await Proxy.HealthCheckAsync();
                if (r == null || r.Ok)
                {
                    healthFails = 0;
                    // Direct: also the helper for Discord's updater (cheap; a search runs in the background).
                    await Proxy.CheckHelperAsync(triggered);
                    await TryUpgradeToDirect();
                    return;
                }
                if (!await DirectBackend.InternetUpAsync())
                {
                    WaitForInternet(reason ?? "reason.dropped");
                    return;
                }
                Logger.Log("Watchdog: health check failed: " + r.Detail, LogType.WARNING);
                if (Proxy.ActiveMode == ProxyMode.Tor && (r.Status == 403 || r.Status == 429))
                {
                    if (await Proxy.NewCircuitAsync())
                        Notify(NoteKind.Info, L.T("toast.newcircuit"), L.T("toast.newcircuit.sub"), NoteGroup.Connection);
                    return;
                }
                if (triggered || ++healthFails >= 2)
                {
                    healthFails = 0;
                    await Reconnect(reason ?? "reason.dropped");
                }
            }
            finally
            {
                checking = false;
            }
        }

        void WaitForInternet(string reasonKey)
        {
            Logger.Log("Watchdog: no internet, waiting for the network");
            pendingReason = reasonKey;
            pendingCheck = DateTime.Now.AddSeconds(8);
        }

        // With the automatic route on a slower route (WARP/Tor), every few minutes check whether
        // Direct works again and move back to it; a temporary outage shouldn't leave the app on Tor.
        async Task TryUpgradeToDirect()
        {
            if (!Config.AutoRoute || Proxy.ActiveMode == ProxyMode.Direct || DateTime.Now < nextDirectCheck)
                return;
            nextDirectCheck = DateTime.Now.AddMinutes(10);
            if (!await DirectBackend.WorksNowAsync(TimeSpan.FromSeconds(6)))
                return;
            Logger.Log("Auto route: Direct works again, switching back");
            SetMode(ProxyMode.Direct, true);
            Task<bool> sw = Proxy.SwitchModeAsync(ProxyMode.Direct, Config);
            view.RefreshStatus();
            AfterStart(await sw, true);
        }

        async Task Reconnect(string reasonKey)
        {
            if (!await DirectBackend.InternetUpAsync())
            {
                WaitForInternet(reasonKey);
                return;
            }
            if (DateTime.Now - lastReconnect < TimeSpan.FromSeconds(30))
                return;
            lastReconnect = DateTime.Now;
            Logger.Log($"Watchdog: reconnecting ({reasonKey})");
            await Connect(reasonKey);
        }

        // ---------------- Direct: the route for Discord's updater (DP-603) ----------------

        bool helperWarned;         // this episode of "no helper works" was announced
        bool helperCardDismissed;  // the user closed the DP-603 card in this episode
        DateTime helperNotedAt = DateTime.MinValue;

        // The Direct route is up, but no helper carries TLS 1.2 (Discord's updater), and one is
        // needed: Windows 10, or a real TLS 1.2 client was seen (DirectBackend.HelperNeeded).
        bool HelperBroken
        {
            get
            {
                DirectBackend d = Proxy.Direct;
                return d != null && d.HelperStatus == DirectBackend.HelperState.Broken && Proxy.DeadPart == null && d.HelperNeededNow;
            }
        }

        // "Works again" is announced only after the helper kept working this long, so a helper
        // that comes and goes doesn't send a note each time.
        static readonly TimeSpan HelperSettle = TimeSpan.FromMinutes(3);

        // The DP-603 card for the current situation: the text says what was tried; "Use WARP"
        // only when WARP wasn't one of the helpers tried (it needs its terms accepted first).
        AppError HelperWarning()
        {
            DirectBackend d = Proxy.Direct;
            string variant = d != null && d.HelperOwnBridges ? (d.HelperBuiltinTried ? ".own" : ".ownonly") : null;
            var actions = new List<ErrorAction> { ErrorAction.AddBridges };
            if (d == null || !d.HelperTriedWarp)
                actions.Add(ErrorAction.UseWarp);
            actions.Add(ErrorAction.RetryHelper);
            return new AppError("DP-603", null, actions.ToArray()) { IsWarning = true, Variant = variant };
        }

        // A helper search ended (raised on a background thread, posted here). The search can end
        // before the route counts as up, so the announcing is done by SyncHelperWarning, which
        // also runs every tick.
        void OnHelperChanged()
        {
            if (exiting)
                return;
            SyncHelperWarning();
            view.RefreshStatus();
        }

        void EndHelperEpisode()
        {
            helperWarned = false;
            helperCardDismissed = false;
        }

        // Shows the card (never over an error card or the update card: SyncHelperWarning brings
        // it back once those are gone) and, when asked, the note for when the window isn't in front.
        void ShowHelperWarning(bool note)
        {
            AppError e = HelperWarning();
            AppError card = view.Card;
            if (card == null || card.Code == e.Code)
                view.ShowCard(e);
            view.RefreshStatus();
            if (!note || (view.IsShownToUser && view.IsInFront))
                return;
            var n = new Note { Kind = NoteKind.Warning, Group = NoteGroup.Problem, Title = e.Code + " · " + e.Title, Sub = e.Description };
            n.Actions.Add(new NoteAction { Label = ActionLabel(ErrorAction.RetryHelper), Primary = true, Run = () => RunAction(ErrorAction.RetryHelper) });
            n.Actions.Add(new NoteAction { Label = L.T("note.open"), Run = () => { ShowFromTray(); return Task.CompletedTask; } });
            Post(n);
        }

        // Every tick: the card follows the state (shown again after a reconnect hid it, gone
        // when the helper works or the route changed). The episode ends when the route stops
        // being Direct; a reconnect (helper still starting) doesn't end it.
        void SyncHelperWarning()
        {
            if (exiting)
                return;
            bool broken = HelperBroken;
            AppError card = view.Card;
            bool showing = card != null && card.Code == "DP-603";
            DirectBackend d = Proxy.Direct;
            if (!broken)
            {
                if (showing)
                {
                    view.HideCard(false);
                    view.RefreshStatus(); // the amber line goes with the card
                }
                if (helperWarned && d != null && d.HelperStatus == DirectBackend.HelperState.Working && !d.HelperBusy
                    && DateTime.Now - d.HelperWorkingSince >= HelperSettle)
                {
                    // Works again after a warning, and kept working: say so once (replaces the
                    // warning note). The 30-minute hold on warning notes stays: a helper that
                    // fails again soon gets its card back, not another note.
                    Notify(NoteKind.Success, L.T("toast.helper.ok"), L.F("toast.helper.ok.sub", DirectBackend.HelperDisplayName(d.HelperKind)), NoteGroup.Problem);
                    EndHelperEpisode();
                }
                else if (helperWarned && d == null && !Proxy.IsStarting)
                    EndHelperEpisode(); // the route isn't Direct any more
                return;
            }
            if (!helperWarned)
            {
                // A new episode: the card, and a note when the window isn't in front (at most
                // every 30 minutes while it lasts across reconnects).
                helperWarned = true;
                helperCardDismissed = false;
                bool note = DateTime.Now - helperNotedAt > TimeSpan.FromMinutes(30);
                if (note)
                    helperNotedAt = DateTime.Now;
                ShowHelperWarning(note);
                return;
            }
            // Back in view once the slot is free (after a reconnect, or after the update card).
            if (!showing && !helperCardDismissed && card == null)
            {
                view.ShowCard(HelperWarning());
                view.RefreshStatus();
            }
        }

        // ---------------- status ----------------

        // Previews (--glass-preview) show a fixed state without connecting.
        public StatusInfo StatusOverride { get; set; }

        public void SetPreviewClient(DiscordClient c, ClientState state)
        {
            Clients = c == null ? new List<DiscordClient>() : new List<DiscordClient> { c };
            Selected = c;
            ClientState = state;
        }

        public StatusInfo Status
        {
            get
            {
                if (StatusOverride != null)
                    return StatusOverride;
                var s = new StatusInfo { ModeName = ProxyModes.Display(Mode) };
                AppError card = view?.Card;
                AppError err = card != null && !card.IsInfo && !card.IsWarning ? card : null;
                if (Proxy.IsStarting)
                {
                    s.Kind = StatusKind.Connecting;
                    s.Title = L.T("status.connecting");
                    s.Sub = Proxy.Progress;
                    s.Progress = Proxy.Percent >= 0 ? Proxy.Percent / 100f : -1;
                    s.ButtonText = L.T("btn.cancel");
                }
                else if (Proxy.IsRunning)
                {
                    string dead = Proxy.DeadPart;
                    if (dead != null)
                    {
                        s.Kind = StatusKind.Unhealthy;
                        s.Title = L.T("status.error");
                        s.Sub = L.F("status.sub.unhealthy", dead);
                    }
                    else
                    {
                        s.Kind = StatusKind.Connected;
                        s.Title = L.T("status.connected");
                        s.Sub = L.F("status.sub.connected", Proxy.LastLatencyMs, s.ModeName);
                        if (HelperBroken)
                        {
                            s.Warning = true;
                            s.Sub = L.T("status.sub.helper");
                        }
                    }
                    s.ButtonText = L.T("btn.disconnect");
                }
                else if (err != null)
                {
                    s.Kind = StatusKind.Failed;
                    s.Title = L.T("status.error");
                    s.Sub = err.Title;
                    s.ButtonText = L.T("btn.connect");
                    s.ButtonPrimary = true;
                }
                else
                {
                    s.Kind = StatusKind.Down;
                    s.Title = L.T("status.down");
                    s.Sub = L.T("status.sub.down");
                    s.ButtonText = L.T("btn.connect");
                    s.ButtonPrimary = true;
                }
                string hint = L.T(Mode == ProxyMode.Warp ? "route.warp.hint" : Mode == ProxyMode.Direct ? "route.direct.hint" : "route.tor.hint");
                s.RouteHint = Config.AutoRoute ? L.F("route.auto.hint", hint) : hint;
                return s;
            }
        }

        public string ActionLabel(ErrorAction a)
        {
            switch (a)
            {
                case ErrorAction.SwitchMode:
                    return L.F("action.SwitchMode", ProxyModes.Display(ProxyModes.Next(Mode)));
                case ErrorAction.UseWarp:
                    return L.F("action.SwitchMode", ProxyModes.Display(ProxyMode.Warp));
                case ErrorAction.AddBridges:
                    // With bridges already set, the fix is replacing them.
                    return L.T(TorBackend.HasOwnBridges(Config) ? "action.EditBridges" : "action.AddBridges");
                default:
                    return L.T("action." + a);
            }
        }

        void RefreshTray()
        {
            tray?.Refresh(Status);
        }

        // In the window when the user is looking at it; otherwise the app's own notification
        // (Liquid Glass banner, see Notifier), or the tray balloon if banners are unavailable.
        public void Notify(NoteKind kind, string title, string sub, NoteGroup group = NoteGroup.General)
        {
            if (exiting)
                return;
            if (view.IsShownToUser && view.IsInFront)
            {
                view.ShowToast(kind, title, sub);
                return;
            }
            Post(new Note { Kind = kind, Group = group, Title = title, Sub = sub });
        }

        void Post(Note n)
        {
            n.Open = n.Open ?? ShowFromTray;
            if (notifier != null)
                notifier.Post(n);
            else if (n.Important || view.IsShownToUser)
                tray?.Balloon(4000, n.Title, n.Sub, n.Kind);
        }

        void ShowError(AppError e, bool balloon = true)
        {
            view.ShowCard(e);
            view.RefreshStatus();
            if (!balloon || (view.IsShownToUser && view.IsInFront))
                return;
            var n = new Note
            {
                Kind = e.IsInfo ? NoteKind.Info : e.IsWarning ? NoteKind.Warning : NoteKind.Error,
                Group = e.Code == "UPDATE" ? NoteGroup.Update : NoteGroup.Problem,
                Title = e.IsInfo ? e.Title : e.Code + " · " + e.Title,
                Sub = e.Description,
            };
            ErrorAction first = e.Actions.FirstOrDefault();
            if (e.Code == "UPDATE")
            {
                n.Actions.Add(new NoteAction { Label = ActionLabel(ErrorAction.InstallUpdate), Primary = true, Run = () => RunAction(ErrorAction.InstallUpdate) });
                n.Actions.Add(new NoteAction { Label = ActionLabel(ErrorAction.ReleaseNotes), Run = () => RunAction(ErrorAction.ReleaseNotes) });
            }
            else
            {
                if (e.Actions.Length > 0 && !OpensWindow(first))
                    n.Actions.Add(new NoteAction { Label = ActionLabel(first), Primary = true, Run = () => RunAction(first) });
                n.Actions.Add(new NoteAction { Label = L.T("note.open"), Primary = n.Actions.Count == 0, Run = () => { ShowFromTray(); return Task.CompletedTask; } });
            }
            Post(n);
        }

        // Actions that open a dialog need the window in front first.
        static bool OpensWindow(ErrorAction a)
        {
            return a == ErrorAction.OpenSettings || a == ErrorAction.AddBridges || a == ErrorAction.ChangeEndpoint
                || a == ErrorAction.BrowseDiscord || a == ErrorAction.Repair || a == ErrorAction.OpenLogs
                || a == ErrorAction.UseWarp; // may ask for Cloudflare's terms
        }

        // Settings → Notifications → Try.
        public void ShowSampleNote()
        {
            var n = new Note { Kind = NoteKind.Success, Group = NoteGroup.General, Title = L.T("notify.test.t"), Sub = L.T("notify.test.d") };
            n.Actions.Add(new NoteAction { Label = L.T("note.open"), Primary = true, Run = () => { ShowFromTray(); return Task.CompletedTask; } });
            n.Open = ShowFromTray;
            notifier?.ShowSample(n);
        }

        // The view calls this after a card was closed (by the user, or by an action that resolved it).
        public void OnCardDismissed(AppError e)
        {
            if (e != null && e.Code == "UPDATE")
                updateDismissedFor = e.Arg;
            if (e != null && e.Code == "DP-603")
                helperCardDismissed = true; // until it works again, or Launch is pressed

            Proxy.ClearError();
            view.RefreshStatus();
        }

        // ---------------- proxy ----------------

        bool EnsureWarpConsent()
        {
            if (Config.WarpTosAccepted || WarpBackend.HasAccount(AppSetup.DataDir))
                return true;
            if (!view.Confirm(L.T("warp.consent.title"), L.T("warp.consent.body")))
                return false;
            Config.WarpTosAccepted = true;
            Config.Save();
            return true;
        }

        void SetMode(ProxyMode m, bool animate)
        {
            Mode = m;
            Config.Mode = ProxyModes.ToConfig(m);
            Config.Save();
            view.ModeChanged(animate);
        }

        public void SetAutoConnect(bool on)
        {
            Config.AutoConnect = on;
            Config.Save();
        }

        public void SetAutoRoute(bool on)
        {
            Config.AutoRoute = on;
            Config.Save();
            view.RefreshStatus();
        }

        public async Task ConnectButtonClicked()
        {
            if (Proxy.IsStarting || Proxy.IsRunning)
            {
                lastConnectFailed = false;
                nextHealthCheck = DateTime.MaxValue;
                await Proxy.StopAsync();
                if (!exiting)
                {
                    view.RefreshStatus();
                    Notify(NoteKind.Info, L.T("toast.disconnected"), null, NoteGroup.Connection);
                }
                return;
            }
            await Connect();
        }

        public async Task Connect(string reconnectReason = null)
        {
            if (Mode == ProxyMode.Warp && !EnsureWarpConsent())
            {
                SetMode(ProxyMode.Tor, true);
                Notify(NoteKind.Warning, L.T("warp.consent.declined"), null);
            }
            view.HideCard(false);
            if (Config.AutoRoute && Mode != ProxyMode.Direct && await DirectBackend.WorksNowAsync(TimeSpan.FromSeconds(4)))
            {
                Logger.Log("Auto route: Direct works on this network, trying it first");
                SetMode(ProxyMode.Direct, false);
            }
            Task<bool> start = Proxy.StartAsync(Mode, Config);
            view.RefreshStatus();
            bool ok = await start;
            AfterStart(ok, false, reconnectReason);
            if (ok && Config.LaunchDiscordAfterConnect && Selected != null && ClientState != ClientState.RunningWithProxy)
            {
                if (launchHeld)
                {
                    if (!launchDeferred)
                        Logger.Log("Auto-launch held until the first-run notice is closed");
                    launchDeferred = true;
                    return;
                }
                await LaunchSelected();
            }
        }

        // The user picked a route (the switch or the tray).
        public async Task ModeChosen(ProxyMode target)
        {
            if (target == Mode)
                return;
            if (target == ProxyMode.Warp && !EnsureWarpConsent())
            {
                view.ModeChanged(true); // back to the current one
                Notify(NoteKind.Warning, L.T("warp.consent.declined"), null);
                return;
            }
            if (Config.AutoRoute)
            {
                Config.AutoRoute = false;
                Config.Save();
                Notify(NoteKind.Info, L.T("toast.auto.off"), null);
            }
            SetMode(target, true);
            view.RefreshStatus();
            if (!Proxy.IsRunning && !Proxy.IsStarting)
                return;
            view.HideCard(false);
            Task<bool> sw = Proxy.SwitchModeAsync(target, Config);
            view.RefreshStatus();
            bool ok = await sw;
            AfterStart(ok, true);
        }

        public Task SwitchToNextMode()
        {
            return ModeChosen(ProxyModes.Next(Mode));
        }

        void AfterStart(bool ok, bool switched, string reconnectReason = null)
        {
            if (exiting)
                return;
            lastConnectFailed = !ok;
            nextDirectCheck = DateTime.Now.AddMinutes(2);
            nextHealthCheck = ok ? DateTime.Now.AddSeconds(60) : DateTime.MaxValue;
            healthFails = 0;
            bool moved = Proxy.ActiveMode.HasValue && Proxy.ActiveMode.Value != Mode;
            if (moved)
                SetMode(Proxy.ActiveMode.Value, true); // auto route, or WARP -> Tor fallback
            view.RefreshStatus();
            if (ok)
            {
                string m = ProxyModes.Display(Mode);
                if (reconnectReason != null)
                {
                    // A flaky network can reconnect several times: one note that counts them.
                    reconnects.RemoveAll(t => DateTime.Now - t > TimeSpan.FromMinutes(10));
                    reconnects.Add(DateTime.Now);
                    string title = reconnects.Count > 1 ? L.F("note.reconnected.n", reconnects.Count, m) : L.F("toast.reconnected", m);
                    Notify(NoteKind.Info, title, L.T(reconnectReason), NoteGroup.Connection);
                }
                else if (moved && Config.AutoRoute)
                    Notify(NoteKind.Info, L.F("toast.auto.picked", m), L.T("toast.auto.picked.sub"), NoteGroup.Connection);
                else if (switched)
                    Notify(NoteKind.Success, L.F("toast.mode", m), L.T("toast.mode.sub"), NoteGroup.Connection);
                else
                    Notify(NoteKind.Success, L.F("toast.connected", m), L.F("status.sub.connected", Proxy.LastLatencyMs, m), NoteGroup.Connection);
            }
            else if (Proxy.LastError != null)
            {
                ShowError(Proxy.LastError);
            }
        }

        public async Task RunAction(ErrorAction a)
        {
            switch (a)
            {
                case ErrorAction.Retry:
                    await Connect();
                    break;
                case ErrorAction.NewCircuit:
                    if (await Proxy.NewCircuitAsync())
                    {
                        view.HideCard(true);
                        Notify(NoteKind.Info, L.T("toast.newcircuit"), null);
                    }
                    else
                    {
                        await Connect();
                    }
                    break;
                case ErrorAction.SwitchMode:
                    ProxyMode target = ProxyModes.Next(Mode);
                    if (target == ProxyMode.Warp && !EnsureWarpConsent())
                        return;
                    SetMode(target, true);
                    await Connect();
                    break;
                case ErrorAction.OpenSettings:
                    OpenSettings(null);
                    break;
                case ErrorAction.AddBridges:
                    OpenSettings("bridges");
                    break;
                case ErrorAction.ChangeEndpoint:
                    OpenSettings("endpoint");
                    break;
                case ErrorAction.KillLeftovers:
                    int n = 0;
                    foreach (Process p in Proxy.FindForeignLeftovers())
                    {
                        try
                        {
                            Logger.Log($"Closing leftover {p.ProcessName} (pid {p.Id})", LogType.WARNING);
                            p.Kill();
                            p.WaitForExit(3000);
                            n++;
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"Could not close pid {p.Id}: {ex.Message}", LogType.ERROR);
                        }
                        finally
                        {
                            p.Dispose();
                        }
                    }
                    Notify(NoteKind.Info, L.F("toast.leftovers", n), null);
                    await Connect();
                    break;
                case ErrorAction.OpenLogs:
                    view.ShowLogs();
                    break;
                case ErrorAction.OpenFolder:
                    Process.Start("explorer.exe", "\"" + AppContext.BaseDirectory + "\"");
                    break;
                case ErrorAction.BrowseDiscord:
                    BrowseForDiscord();
                    break;
                case ErrorAction.RescanDiscord:
                    Rescan();
                    if (Selected != null)
                        view.HideCard(true);
                    break;
                case ErrorAction.InstallUpdate:
                    if (pendingUpdate != null)
                        await InstallUpdateAsync(pendingUpdate);
                    break;
                case ErrorAction.ReleaseNotes:
                    OpenUrl(UpdateSource.ReleasesPage);
                    break;
                case ErrorAction.Repair:
                    view.HideCard(true);
                    await OpenRepair();
                    break;
                case ErrorAction.RetryHelper:
                    Notify(NoteKind.Info, L.T(Proxy.RetryHelper() ? "toast.helper.retry" : "toast.helper.busy"), null);
                    break;
                case ErrorAction.UseWarp:
                    await ModeChosen(ProxyMode.Warp);
                    break;
                case ErrorAction.RetryDll:
                    Manifest m = await Updater.FetchManifestAsync();
                    if (m != null)
                        await Updater.EnsureFilesAsync(m);
                    if (AppSetup.HasDll)
                        view.HideCard(true);
                    else
                        Notify(NoteKind.Error, L.T("update.offline"), null);
                    break;
            }
        }

        public async Task RunTest()
        {
            if (!Proxy.IsRunning)
            {
                Notify(NoteKind.Info, L.T("toast.notconnected"), null);
                return;
            }
            Testing = true;
            view.RefreshStatus();
            List<TestItem> items;
            try
            {
                items = await Proxy.TestAsync();
            }
            finally
            {
                Testing = false;
                view.RefreshStatus();
            }
            Func<TestItem, string> fmt = i => i.Reachable ? i.Result.Ms + " ms" : (i.Result.Status > 0 ? "HTTP " + i.Result.Status : "✕");
            string detail = string.Join(" · ", items.Select(i => L.T("test." + i.Name) + " " + fmt(i)));
            TestItem bad = items.FirstOrDefault(i => !i.Reachable);
            if (bad == null)
            {
                Notify(NoteKind.Success, L.T("toast.test.ok"), detail);
                return;
            }
            int st = bad.Result.Status;
            if (bad.Name == "Updater" && items.Count(i => !i.Reachable) == 1 && Proxy.Direct != null)
            {
                // Only the updater's route (the Direct helper) failed: chat works.
                DirectBackend d = Proxy.Direct;
                if (d.HelperStatus == DirectBackend.HelperState.Starting || d.HelperBusy)
                {
                    Notify(NoteKind.Info, L.T("toast.helper.pending"), detail);
                    return;
                }
                helperCardDismissed = false;
                Notify(NoteKind.Warning, L.T("toast.test.fail"), detail);
                if (d.HelperStatus == DirectBackend.HelperState.Broken)
                    SyncHelperWarning();
                else
                    _ = Proxy.CheckHelperAsync(true); // it worked a moment ago: check it again now
                return;
            }
            if (Proxy.ActiveMode == ProxyMode.Tor && (st == 403 || st == 429) && await Proxy.NewCircuitAsync())
            {
                Notify(NoteKind.Info, L.T("toast.newcircuit"), L.T("toast.newcircuit.sub"));
                return;
            }
            Notify(NoteKind.Error, L.T("toast.test.fail"), detail);
            ShowError(st == 403 || st == 429
                ? AppError.For("DP-402", "HTTP " + st)
                : AppError.For("DP-401", st > 0 ? "HTTP " + st : bad.Name));
        }

        // ---------------- Discord client ----------------

        public void Rescan()
        {
            Clients = Discord.Scan(Config.CustomClientRoots);
            Logger.Log($"Discord installs found: {(Clients.Count == 0 ? "none" : string.Join(", ", Clients.Select(c => c.DisplayName)))}");
            Selected = Clients.FirstOrDefault(c => c.Key == Config.SelectedClient) ?? Clients.FirstOrDefault();
            if (Config.AutoUpdateProxified)
                Discord.FixProxifiedShortcuts(Clients, Config.GostPort);
            ClientState = ClientState.Stopped;
            view.RefreshClient();
            PollClient();
        }

        public void Select(DiscordClient c)
        {
            Selected = c;
            Config.SelectedClient = c.Key;
            Config.Save();
            view.RefreshClient();
            PollClient();
        }

        public void SetShortcutProxy(bool on)
        {
            if (Selected != null)
                Discord.SetShortcutProxy(Selected, on, Config.GostPort);
        }

        public void BrowseForDiscord()
        {
            string path = view.PickFolder(L.T("client.browse.desc"), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (path == null)
                return;
            DiscordClient c = DiscordClients.FromFolder(path);
            if (c == null)
            {
                Notify(NoteKind.Error, L.T("client.browse.invalid"), path);
                return;
            }
            if (!Config.CustomClientRoots.Contains(c.RootDir, StringComparer.OrdinalIgnoreCase))
                Config.CustomClientRoots = Config.CustomClientRoots.Concat(new[] { c.RootDir }).ToArray();
            Config.SelectedClient = c.Key;
            Config.Save();
            Rescan();
            if (Selected != null && view.Card != null && view.Card.Code == "DP-501")
                view.HideCard(true);
        }

        // WMI is slow-ish, so the running state is read off the UI thread every few seconds.
        void PollClient()
        {
            DiscordClient c = Selected;
            if (c == null || polling)
                return;
            polling = true;
            string port = Config.GostPort;
            Task.Run(() =>
            {
                if (!removing)
                    Discord.PrepareNewAppFolder(c);
                return Discord.GetState(c, port);
            }).ContinueWith(t =>
            {
                polling = false;
                if (exiting || c != Selected)
                    return;
                if (t.Status == TaskStatus.RanToCompletion && t.Result != ClientState)
                {
                    ClientState = t.Result;
                    view.RefreshClient();
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        public async Task LaunchSelected()
        {
            if (Selected == null)
            {
                ShowError(AppError.For("DP-501"));
                return;
            }
            if (!Proxy.IsRunning)
            {
                // Discord launched before the proxy is up hangs on "Starting"; connect first.
                await Connect();
                if (!Proxy.IsRunning)
                    return;
            }
            launchDeferred = false; // launching now (e.g. from the tray while the notice is open): nothing owed later
            Launching = true;
            view.RefreshClient();
            DiscordClient c = Selected;
            string port = Config.GostPort;
            bool restarted = false;
            string error = null;
            bool ok = await Task.Run(() => Discord.Launch(c, port, out restarted, out error));
            Launching = false;
            view.RefreshClient();
            if (!ok)
            {
                ShowError(AppError.For("DP-503", error));
                return;
            }
            if (HelperBroken)
            {
                // Not blocked: chat works. But the updater may hang, so the warning must be in view.
                Logger.Log("Discord launched while no route works for its updater (DP-603)", LogType.WARNING);
                helperCardDismissed = false;
                SyncHelperWarning();
                Notify(NoteKind.Warning, L.T("toast.discord.helper"), L.T("toast.discord.helper.sub"), NoteGroup.Problem);
            }
            else
            {
                if (Proxy.Direct != null && (Proxy.Direct.HelperStatus == DirectBackend.HelperState.Starting || Proxy.Direct.HelperBusy))
                    Logger.Log("Discord launched while the route for its updater is still being checked");
                Notify(NoteKind.Success, L.T(restarted ? "toast.discord.restarted" : "toast.discord.started"), L.T("toast.discord.sub"));
            }
            await Task.Delay(4000);
            PollClient();
        }

        // ---------------- settings ----------------

        public void OpenSettings(string focus)
        {
            Configuration before = Config.Clone();
            view.ShowSettings(focus);

            // The toggle already applied it; this only catches a change made another way
            // (SetAutoStart writes or deletes the value only when it differs).
            if (Config.OpenAtStartup != before.OpenAtStartup)
                AppSetup.SetAutoStart(Config.OpenAtStartup, Logger);
            // Port changed, or "keep proxied shortcuts updated" just turned on (it used to wait
            // for the next rescan).
            if ((Config.GostPort != before.GostPort || !before.AutoUpdateProxified) && Config.AutoUpdateProxified)
                Discord.FixProxifiedShortcuts(Clients, Config.GostPort);
            if (Config.NetworkDiffers(before) && (Proxy.IsRunning || Proxy.IsStarting))
            {
                Notify(NoteKind.Info, L.T("toast.settings"), null);
                var _ = Connect();
            }
            view.RefreshStatus();
        }

        public void OpenLogs()
        {
            view.ShowLogs();
        }

        public void OpenDownloads(string tab)
        {
            view.ShowDownloads(tab);
        }

        public bool Installing { get; private set; }

        // Downloads the official installer through the route, checks Discord's signature, runs it,
        // waits for the install to appear and starts it through the proxy. The installer starts
        // Discord directly on its own; LaunchSelected then restarts it through the proxy.
        public async Task<bool> InstallDiscordAsync(string channel, DownloadItem progress, Action<InstallStep, string> report, CancellationToken ct)
        {
            if (Installing)
                return false;
            Installing = true;
            string flavor = DiscordInstaller.FlavorFor(channel);
            Action checking = () =>
            {
                if (progress.State == DownloadState.Done)
                    report(InstallStep.Checking, null);
            };
            try
            {
                if (!Proxy.IsRunning)
                {
                    await Connect();
                    if (!Proxy.IsRunning)
                    {
                        report(InstallStep.Failed, L.T("dl.err.offline"));
                        return false;
                    }
                }
                report(InstallStep.Downloading, null);
                progress.Changed += checking;
                string path = await new DiscordInstaller(downloader, Logger).DownloadAsync(channel, progress, ct);
                progress.Changed -= checking;

                report(InstallStep.Installing, null);
                Logger.Log($"Running the Discord installer ({channel})");
                using (Process p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }))
                {
                    await Task.Run(() =>
                    {
                        while (!p.WaitForExit(500))
                            ct.ThrowIfCancellationRequested();
                    });
                }
                DiscordClient found = null;
                DateTime deadline = DateTime.UtcNow.AddMinutes(10);
                while (true)
                {
                    found = Discord.Scan(Config.CustomClientRoots).FirstOrDefault(c => c.Flavor == flavor && c.LatestAppDir != null
                        && System.IO.File.Exists(System.IO.Path.Combine(c.LatestAppDir, c.ExeName)));
                    if (found != null)
                        break;
                    if (DateTime.UtcNow > deadline)
                    {
                        Logger.Log($"Discord installer ({channel}) exited but no {flavor} install appeared", LogType.ERROR);
                        report(InstallStep.Failed, L.T("dl.err.installtimeout"));
                        return false;
                    }
                    await Task.Delay(2000, ct);
                }
                Logger.Log($"Discord installed: {found.DisplayName} in {found.LatestAppDir}");

                report(InstallStep.Starting, null);
                Rescan();
                DiscordClient pick = Clients.FirstOrDefault(c => c.Key == found.Key) ?? Clients.FirstOrDefault(c => c.Flavor == flavor);
                if (pick != null)
                    Select(pick);
                // Give the installer's own (direct) start a moment to show up, so Launch restarts it
                // through the proxy instead of starting a second copy beside it.
                for (int i = 0; i < 15 && pick != null && Discord.GetState(pick, Config.GostPort) == ClientState.Stopped; i++)
                    await Task.Delay(1000, ct);
                await LaunchSelected();
                report(InstallStep.Done, null);
                return true;
            }
            catch (OperationCanceledException)
            {
                report(InstallStep.Failed, L.T("dl.canceled"));
                return false;
            }
            catch (InstallFailure f)
            {
                report(InstallStep.Failed, f.Message);
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log("Discord install failed: " + ex.Message, LogType.ERROR);
                report(InstallStep.Failed, ex.Message);
                return false;
            }
            finally
            {
                progress.Changed -= checking;
                Installing = false;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DiscordUnblocker.Glass
{
    // Downloads through the connected route: "Attachments" (paste Discord links, they land in
    // Downloads) and "Install Discord" (the official installer for someone without Discord).
    public class GlassDownloadsWindow : GlassWindow
    {
        class ItemRow
        {
            public DownloadItem Item;
            public TextBlock Name, Status;
            public GlassProgress Bar;
            public GlassButton Open, Folder, Cancel;
        }

        class StepRow
        {
            public Grid Icon;
            public GlassSpinner Spinner;
            public TextBlock Detail;
        }

        readonly AppController app;
        readonly LiquidSegments tabs;
        readonly StackPanel attachPanel, installPanel;
        // attachments
        readonly GlassField links;
        readonly GlassButton download, clear, openFolder;
        readonly TextBlock refusedText, offlineText;
        readonly InsetGroup list = new InsetGroup(16);
        readonly List<ItemRow> rows = new List<ItemRow>();
        // install
        readonly LiquidSegments channel;
        readonly GlassButton install;
        readonly InsetGroup steps = new InsetGroup(16);
        readonly Dictionary<InstallStep, StepRow> stepRows = new Dictionary<InstallStep, StepRow>();
        readonly TextBlock installResult;
        readonly DownloadItem installProgress = new DownloadItem();
        readonly DispatcherTimer poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        CancellationTokenSource installCts;
        static readonly string[] Channels = { "stable", "ptb", "canary" };

        public GlassDownloadsWindow(AppController app, string tab) : base(430, false, L.T("dl.title"))
        {
            this.app = app;
            CloseOnEscape = true;
            var sp = new StackPanel { Margin = new Thickness(18, 0, 18, 18) };
            tabs = new LiquidSegments(new[] { L.T("dl.tab.attach"), L.T("dl.tab.install") }, new[] { Glyph.Link, Glyph.Download }) { Margin = new Thickness(0, 0, 0, 14) };
            sp.Children.Add(tabs);

            // ---- attachments ----
            attachPanel = new StackPanel();
            attachPanel.Children.Add(Para(L.T("dl.attach.intro")));
            links = new GlassField(true, false, 74, "https://cdn.discordapp.com/attachments/…");
            links.Box.AcceptsReturn = true;
            links.Box.TextWrapping = TextWrapping.Wrap;
            attachPanel.Children.Add(links);
            var actions = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var notes = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            refusedText = Foot("");
            refusedText.Foreground = GlassTheme.Warning;
            offlineText = Foot(L.T("dl.err.offline"));
            notes.Children.Add(offlineText);
            notes.Children.Add(refusedText);
            actions.Children.Add(notes);
            download = new GlassButton(L.T("dl.download"), ButtonKind.Primary, Glyph.Download, 32) { MinWidth = 110 };
            Grid.SetColumn(download, 1);
            actions.Children.Add(download);
            attachPanel.Children.Add(actions);
            list.Margin = new Thickness(0, 14, 0, 0);
            list.Visibility = Visibility.Collapsed;
            attachPanel.Children.Add(list);
            var listButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            openFolder = new GlassButton(L.T("dl.openfolder"), ButtonKind.Secondary, Glyph.Folder, 28);
            clear = new GlassButton(L.T("dl.clear"), ButtonKind.Secondary, null, 28) { Margin = new Thickness(8, 0, 0, 0) };
            listButtons.Children.Add(openFolder);
            listButtons.Children.Add(clear);
            attachPanel.Children.Add(listButtons);
            sp.Children.Add(attachPanel);

            // ---- install Discord ----
            installPanel = new StackPanel { Visibility = Visibility.Collapsed };
            installPanel.Children.Add(Para(L.T("dl.install.intro")));
            channel = new LiquidSegments(new[] { "Stable", "PTB", "Canary" }, null, 32) { Margin = new Thickness(0, 2, 0, 4) };
            channel.SetIndex(0, false);
            installPanel.Children.Add(channel);
            installPanel.Children.Add(Foot(L.T("dl.install.channel")));
            install = new GlassButton(L.T("dl.install.go"), ButtonKind.Primary, Glyph.Download, 34) { HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 150, Margin = new Thickness(0, 14, 0, 0) };
            installPanel.Children.Add(install);
            steps.Margin = new Thickness(0, 14, 0, 0);
            steps.Visibility = Visibility.Collapsed;
            installPanel.Children.Add(steps);
            installResult = G.Text("", TextStyle.Subhead);
            installResult.TextWrapping = TextWrapping.Wrap;
            installResult.TextTrimming = TextTrimming.None;
            installResult.Margin = new Thickness(4, 12, 4, 0);
            installResult.Visibility = Visibility.Collapsed;
            installPanel.Children.Add(installResult);
            sp.Children.Add(installPanel);
            Body = sp;

            tabs.UserChanged += i => ShowTab(i);
            tabs.SetIndex(tab == "install" ? 1 : 0, false);
            ShowTab(tabs.Index);

            download.Click += StartDownloads;
            links.Box.KeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0)
                {
                    e.Handled = true;
                    StartDownloads();
                }
            };
            clear.Click += () => app.Downloads.ClearFinished();
            openFolder.Click += () => Shell(app.Downloads.Folder, null);
            install.Click += StartInstall;

            app.Downloads.Changed += OnQueueChanged;
            Closed += (s, e) =>
            {
                app.Downloads.Changed -= OnQueueChanged;
                poll.Stop();
            };
            Closing += (s, e) =>
            {
                // Closing stops only the installer download; once the installer runs, the flow still
                // restarts Discord through the proxy (InstallFlow).
                if (app.Installing && installCts != null && !GlassPreview.Active)
                    installCts.Cancel();
            };
            poll.Tick += (s, e) => UpdateConnected();
            Loaded += (s, e) =>
            {
                PrefillFromClipboard();
                if (!GlassPreview.Active)
                    poll.Start();
            };
            UpdateConnected();
            SyncRows();
        }

        public void SelectTab(string tab)
        {
            int i = tab == "install" ? 1 : 0;
            tabs.SetIndex(i, true);
            ShowTab(i);
        }

        void ShowTab(int i)
        {
            attachPanel.Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed;
            installPanel.Visibility = i == 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        static TextBlock Para(string s)
        {
            TextBlock t = G.Text(s, TextStyle.Subhead, GlassTheme.Secondary);
            t.TextWrapping = TextWrapping.Wrap;
            t.TextTrimming = TextTrimming.None;
            t.Margin = new Thickness(2, 0, 2, 10);
            return t;
        }

        static TextBlock Foot(string s)
        {
            TextBlock t = G.Text(s, TextStyle.Footnote, GlassTheme.Secondary);
            t.TextWrapping = TextWrapping.Wrap;
            t.TextTrimming = TextTrimming.None;
            t.Margin = new Thickness(2, 2, 10, 0);
            t.Visibility = string.IsNullOrEmpty(s) ? Visibility.Collapsed : Visibility.Visible;
            return t;
        }

        void UpdateConnected()
        {
            bool up = app.Proxy.IsRunning || GlassPreview.Active;
            offlineText.Visibility = up ? Visibility.Collapsed : Visibility.Visible;
            download.IsEnabled = up;
        }

        void PrefillFromClipboard()
        {
            if (GlassPreview.Active || links.Text.Length > 0)
                return;
            try
            {
                if (!Clipboard.ContainsText())
                    return;
                string text = Clipboard.GetText();
                List<string> refused;
                if (DiscordLinks.Parse(text, out refused).Count > 0)
                    links.Text = text.Trim();
            }
            catch { } // the clipboard may be held by another program
        }

        void StartDownloads()
        {
            if (!download.IsEnabled)
                return;
            List<string> refused;
            bool added = DiscordLinks.Parse(links.Text, out refused).Count > 0;
            app.Downloads.Add(links.Text);
            G.SetText(refusedText, refused.Count == 0 ? "" : L.F("dl.refused", refused.Count));
            refusedText.Visibility = refused.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            links.Invalid = refused.Count > 0 && !added;
            if (added)
                links.Text = "";
        }

        // ---------------- the list ----------------

        void OnQueueChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnQueueChanged));
                return;
            }
            SyncRows();
        }

        void SyncRows()
        {
            List<DownloadItem> items = app.Downloads.Items;
            if (!items.SequenceEqual(rows.Select(r => r.Item)))
            {
                list.Rows.Clear();
                rows.Clear();
                foreach (DownloadItem item in items)
                    rows.Add(AddRow(item));
            }
            foreach (ItemRow r in rows)
                Update(r);
            list.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            clear.IsEnabled = items.Any(i => i.State == DownloadState.Done || i.State == DownloadState.Failed || i.State == DownloadState.Canceled);
        }

        ItemRow AddRow(DownloadItem item)
        {
            var r = new ItemRow { Item = item };
            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            r.Name = G.Text("", TextStyle.Body);
            r.Status = G.Text("", TextStyle.Footnote, GlassTheme.Secondary);
            r.Status.Margin = new Thickness(0, 2, 0, 0);
            r.Status.TextWrapping = TextWrapping.Wrap;
            r.Status.TextTrimming = TextTrimming.None;
            r.Bar = new GlassProgress { Margin = new Thickness(0, 5, 0, 2) };
            left.Children.Add(r.Name);
            left.Children.Add(r.Bar);
            left.Children.Add(r.Status);
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            r.Open = Small(Glyph.Play, L.T("btn.open"), () => Shell(item.FilePath, null));
            r.Folder = Small(Glyph.Folder, L.T("dl.showfolder"), () => Shell("explorer.exe", "/select,\"" + item.FilePath + "\""));
            r.Cancel = Small(Glyph.Close, L.T("dl.cancel"), () => app.Downloads.Cancel(item));
            right.Children.Add(r.Open);
            right.Children.Add(r.Folder);
            right.Children.Add(r.Cancel);
            list.AddRow(left, right, 52);
            return r;
        }

        static GlassButton Small(string glyph, string tip, Action click)
        {
            var b = new GlassButton("", ButtonKind.Plain, glyph, 30) { ToolTip = tip, Margin = new Thickness(2, 0, 0, 0) };
            b.Click += click;
            return b;
        }

        static void Update(ItemRow r)
        {
            DownloadItem i = r.Item;
            G.SetText(r.Name, i.FileName ?? i.Url.Host);
            string status;
            switch (i.State)
            {
                case DownloadState.Queued:
                    status = L.T("dl.state.queued");
                    break;
                case DownloadState.Running:
                    status = i.Total > 0
                        ? L.F("dl.state.progress", Downloader.FormatSize(i.Received), Downloader.FormatSize(i.Total), Downloader.FormatSize((long)i.BytesPerSecond))
                        : L.F("dl.state.progress.nototal", Downloader.FormatSize(i.Received), Downloader.FormatSize((long)i.BytesPerSecond));
                    break;
                case DownloadState.Done:
                    status = L.F("dl.state.done", Downloader.FormatSize(i.Received)) + (i.IsExecutable ? " · " + L.T("dl.state.program") : "");
                    break;
                default:
                    status = i.Error ?? "";
                    break;
            }
            G.SetText(r.Status, status);
            r.Status.Foreground = i.State == DownloadState.Failed ? GlassTheme.Danger : GlassTheme.Secondary;
            if (i.State == DownloadState.Running)
                r.Bar.Set(i.Total > 0 ? (float)i.Received / i.Total : -1f);
            else
                r.Bar.Set(null);
            bool done = i.State == DownloadState.Done;
            r.Open.Visibility = done && !i.IsExecutable ? Visibility.Visible : Visibility.Collapsed;
            r.Folder.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
            r.Cancel.Visibility = i.State == DownloadState.Queued || i.State == DownloadState.Running ? Visibility.Visible : Visibility.Collapsed;
        }

        void Shell(string file, string args)
        {
            if (GlassPreview.Active || string.IsNullOrEmpty(file))
                return;
            try
            {
                Process.Start(new ProcessStartInfo(file) { Arguments = args ?? "", UseShellExecute = true });
            }
            catch (Exception ex)
            {
                app.Logger.Log("Couldn't open " + file + ": " + ex.Message, LogType.WARNING);
            }
        }

        // ---------------- install Discord ----------------

        async void StartInstall()
        {
            if (app.Installing)
                return;
            install.IsEnabled = false;
            channel.IsEnabled = false;
            steps.Rows.Clear();
            stepRows.Clear();
            installResult.Visibility = Visibility.Collapsed;
            installCts = new CancellationTokenSource();
            Action onProgress = () => Dispatcher.BeginInvoke(new Action(UpdateDownloadStep));
            installProgress.Changed += onProgress;
            try
            {
                await app.InstallDiscordAsync(Channels[Math.Max(0, channel.Index)], installProgress, (step, detail) =>
                {
                    if (Dispatcher.CheckAccess())
                        ShowStep(step, detail);
                    else
                        Dispatcher.BeginInvoke(new Action(() => ShowStep(step, detail)));
                }, installCts.Token);
            }
            finally
            {
                installProgress.Changed -= onProgress;
                install.IsEnabled = true;
                channel.IsEnabled = true;
            }
        }

        void UpdateDownloadStep()
        {
            StepRow r;
            if (!stepRows.TryGetValue(InstallStep.Downloading, out r) || installProgress.State != DownloadState.Running)
                return;
            r.Detail.Visibility = Visibility.Visible;
            G.SetText(r.Detail, installProgress.Total > 0
                ? L.F("dl.state.progress", Downloader.FormatSize(installProgress.Received), Downloader.FormatSize(installProgress.Total), Downloader.FormatSize((long)installProgress.BytesPerSecond))
                : L.F("dl.state.progress.nototal", Downloader.FormatSize(installProgress.Received), Downloader.FormatSize((long)installProgress.BytesPerSecond)));
        }

        // Each step gets a row with a spinner; reaching the next step ticks the ones before.
        void ShowStep(InstallStep step, string detail)
        {
            if (step == InstallStep.Done || step == InstallStep.Failed)
            {
                foreach (var kv in stepRows)
                    if (kv.Value.Spinner.Running)
                        Mark(kv.Value, step == InstallStep.Done);
                G.SetText(installResult, step == InstallStep.Done ? L.T("dl.install.done") : detail);
                installResult.Foreground = step == InstallStep.Done ? GlassTheme.Success : GlassTheme.Danger;
                installResult.Visibility = Visibility.Visible;
                return;
            }
            foreach (var kv in stepRows)
                if (kv.Value.Spinner.Running)
                    Mark(kv.Value, true);
            if (stepRows.ContainsKey(step))
                return;
            var r = new StepRow { Spinner = new GlassSpinner(17) { Running = true } };
            r.Icon = new Grid { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            r.Icon.Children.Add(r.Spinner);
            TextBlock t;
            StackPanel label = InsetGroup.Label(L.T("dl.step." + step.ToString().ToLowerInvariant()), detail, out t, out r.Detail);
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(label, 1);
            line.Children.Add(r.Icon);
            line.Children.Add(label);
            Grid row = steps.AddRow(line, null, 48);
            steps.Visibility = Visibility.Visible;
            if (!GlassTheme.ReduceMotion)
                row.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.D(220)));
            stepRows[step] = r;
        }

        static void Mark(StepRow r, bool ok)
        {
            r.Spinner.Running = false;
            r.Icon.Children.Clear();
            TextBlock icon = G.Icon(ok ? "" : "", 16, ok ? GlassTheme.Success : GlassTheme.Danger);
            icon.VerticalAlignment = VerticalAlignment.Center;
            r.Icon.Children.Add(icon);
            r.Detail.Visibility = Visibility.Collapsed;
        }

        // Design check states: attachments, progress, install, installing, error.
        public static Window CreatePreview(AppController app, string state)
        {
            var q = app.Downloads;
            if (state == "progress" || state == "error")
            {
                Func<string, DownloadState, long, long, string, DownloadItem> mk = (name, st, got, total, err) =>
                    new DownloadItem { Url = new Uri("https://cdn.discordapp.com/attachments/1/2/" + name), FileName = name, State = st, Received = got, Total = total, BytesPerSecond = 1.8e6, Error = err, IsExecutable = Downloader.IsExecutableName(name) };
                q.Items.Add(mk("photo_2026-12-10.jpg", DownloadState.Done, 2457600, 2457600, null));
                q.Items.Add(mk("project-notes.pdf", DownloadState.Running, 5400000, 12800000, null));
                q.Items.Add(mk("tool-setup.exe", state == "error" ? DownloadState.Done : DownloadState.Queued, 7340032, 7340032, null));
                if (state == "error")
                    q.Items.Add(mk("old-video.mp4", DownloadState.Failed, 0, -1, L.T("dl.err.expired")));
            }
            var w = new GlassDownloadsWindow(app, state.StartsWith("install") ? "install" : "attachments");
            if (state == "error")
            {
                w.refusedText.Text = L.F("dl.refused", 1);
                w.refusedText.Visibility = Visibility.Visible;
            }
            if (state == "installing")
            {
                w.ShowStep(InstallStep.Downloading, null);

                w.ShowStep(InstallStep.Checking, null);
                w.ShowStep(InstallStep.Installing, null);
            }
            return w;
        }
    }
}

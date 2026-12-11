using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace DiscordUnblocker
{
    // One download in the classic window: name, progress line, status, and its buttons.
    public class DownloadRow : DrawnControl
    {
        public readonly DownloadItem Item;
        public readonly FlatButton Open, Folder, Cancel;

        public DownloadRow(DownloadItem item, ToolTip tips)
        {
            Item = item;
            Open = Small(Theme.Glyph.Play, L.T("btn.open"), tips);
            Folder = Small(Theme.Glyph.Folder, L.T("dl.showfolder"), tips);
            Cancel = Small(Theme.Glyph.Close, L.T("dl.cancel"), tips);
            Controls.AddRange(new Control[] { Open, Folder, Cancel });
            Height = Theme.S(50); // after the buttons: a resize places them
        }

        static FlatButton Small(string glyph, string tip, ToolTip tips)
        {
            var b = new FlatButton { Glyph = glyph, Quiet = true, Font = Theme.Small, Size = new Size(Theme.S(28), Theme.S(28)) };
            tips.SetToolTip(b, tip);
            return b;
        }

        public void Sync()
        {
            if (Open == null)
                return;
            // Placed from the wanted states, not from Visible (that reads false until the window shows).
            bool done = Item.State == DownloadState.Done;
            bool[] show = { Item.State == DownloadState.Queued || Item.State == DownloadState.Running, done, done && !Item.IsExecutable };
            FlatButton[] buttons = { Cancel, Folder, Open };
            int x = Width;
            for (int k = 0; k < buttons.Length; k++)
            {
                buttons[k].Visible = show[k];
                if (!show[k])
                    continue;
                x -= buttons[k].Width + Theme.S(2);
                buttons[k].Location = new Point(x, (Height - buttons[k].Height) / 2);
            }
            buttonsWidth = Width - x + Theme.S(6);
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Sync();
        }

        int buttonsWidth;

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Surround);
            int w = Width - buttonsWidth;
            DownloadItem i = Item;
            Theme.DrawText(g, i.FileName ?? i.Url.Host, Theme.Strong, new Rectangle(0, Theme.S(4), w, Theme.S(20)), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (i.State == DownloadState.Running && i.Total > 0)
            {
                var track = new Rectangle(0, Theme.S(26), w - Theme.S(8), Theme.S(3));
                using (var b = new SolidBrush(Theme.Control))
                    g.FillRectangle(b, track);
                using (var b = new SolidBrush(Theme.Accent))
                    g.FillRectangle(b, new Rectangle(track.X, track.Y, (int)(track.Width * Math.Min(1.0, (double)i.Received / i.Total)), track.Height));
            }
            Color c = i.State == DownloadState.Failed ? Theme.Danger : Theme.TextMuted;
            Theme.DrawText(g, StatusText(i), Theme.Small, new Rectangle(0, Theme.S(30), w, Theme.S(18)), c, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        public static string StatusText(DownloadItem i)
        {
            switch (i.State)
            {
                case DownloadState.Queued:
                    return L.T("dl.state.queued");
                case DownloadState.Running:
                    return i.Total > 0
                        ? L.F("dl.state.progress", Downloader.FormatSize(i.Received), Downloader.FormatSize(i.Total), Downloader.FormatSize((long)i.BytesPerSecond))
                        : L.F("dl.state.progress.nototal", Downloader.FormatSize(i.Received), Downloader.FormatSize((long)i.BytesPerSecond));
                case DownloadState.Done:
                    return L.F("dl.state.done", Downloader.FormatSize(i.Received)) + (i.IsExecutable ? " · " + L.T("dl.state.program") : "");
                default:
                    return i.Error ?? "";
            }
        }
    }

    // Classic look of the Downloads window (same two tabs as the glass one).
    public class DownloadsWindow : BorderlessWindow
    {
        readonly AppController app;
        readonly SegmentSwitch tabs;
        readonly Panel attachPanel, installPanel;
        readonly ToolTip tips = new ToolTip();
        // attachments
        readonly TextLine attachIntro, noteText;
        readonly ThemedTextBox links;
        readonly FlatButton download, openFolder, clear;
        readonly Panel list;
        readonly List<DownloadRow> rows = new List<DownloadRow>();
        // install
        readonly TextLine installIntro, channelHint, installResult;
        readonly SegmentSwitch channel;
        readonly FlatButton install;
        readonly List<StepRow> steps = new List<StepRow>();
        readonly Dictionary<InstallStep, StepRow> stepRows = new Dictionary<InstallStep, StepRow>();
        readonly DownloadItem installProgress = new DownloadItem();
        readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 1000 };
        CancellationTokenSource installCts;
        string refusedNote = "";
        int currentTab; // Control.Visible reads false until the window is shown, so layout keeps its own state
        bool resultShown;
        static readonly string[] Channels = { "stable", "ptb", "canary" };

        public DownloadsWindow(AppController app, string tab)
        {
            this.app = app;
            Text = L.T("dl.title");
            ClientSize = new Size(Theme.S(460), Theme.S(300));

            tabs = new SegmentSwitch { Labels = new[] { L.T("dl.tab.attach"), L.T("dl.tab.install") }, Glyphs = new[] { Theme.Glyph.Link, Theme.Glyph.Download } };
            tabs.UserChanged += i => ShowTab(i);
            Controls.Add(tabs);

            attachPanel = new Panel { BackColor = Theme.Bg };
            attachIntro = Para(L.T("dl.attach.intro"));
            links = new ThemedTextBox(true);
            noteText = new TextLine { Font = Theme.Small, ForeColor = Theme.TextMuted, Flags = TextFormatFlags.WordBreak | TextFormatFlags.VerticalCenter };
            download = new FlatButton { Primary = true, Glyph = Theme.Glyph.Download, Text = L.T("dl.download"), Font = Theme.Body };
            download.Click += (s, e) => StartDownloads();
            list = new Panel { BackColor = Theme.Bg };
            openFolder = new FlatButton { Glyph = Theme.Glyph.Folder, Text = L.T("dl.openfolder"), Font = Theme.Small };
            openFolder.Click += (s, e) => Shell(app.Downloads.Folder, null);
            clear = new FlatButton { Text = L.T("dl.clear"), Font = Theme.Small };
            clear.Click += (s, e) => app.Downloads.ClearFinished();
            attachPanel.Controls.AddRange(new Control[] { attachIntro, links, noteText, download, list, openFolder, clear });
            Controls.Add(attachPanel);

            installPanel = new Panel { BackColor = Theme.Bg, Visible = false };
            installIntro = Para(L.T("dl.install.intro"));
            channel = new SegmentSwitch { Labels = new[] { "Stable", "PTB", "Canary" }, Height = Theme.S(32) };
            channelHint = new TextLine { Font = Theme.Small, ForeColor = Theme.TextMuted, Text = L.T("dl.install.channel") };
            install = new FlatButton { Primary = true, Glyph = Theme.Glyph.Download, Text = L.T("dl.install.go"), Font = Theme.Body };
            install.Click += (s, e) => StartInstall();
            installResult = new TextLine { Font = Theme.Body, Flags = TextFormatFlags.WordBreak, Visible = false };
            installPanel.Controls.AddRange(new Control[] { installIntro, channel, channelHint, install, installResult });
            Controls.Add(installPanel);

            app.Downloads.Changed += OnQueueChanged;
            poll.Tick += (s, e) => UpdateConnected();
            poll.Start();
            tabs.SetIndex(tab == "install" ? 1 : 0, false);
            ShowTab(tabs.Index);
            UpdateConnected();
            SyncRows();
            Shown += (s, e) => PrefillFromClipboard();
        }

        static TextLine Para(string s)
        {
            return new TextLine { Font = Theme.Body, ForeColor = Theme.TextMuted, Text = s, Flags = TextFormatFlags.WordBreak };
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            app.Downloads.Changed -= OnQueueChanged;
            poll.Stop();
            if (app.Installing && installCts != null)
                installCts.Cancel();
            base.OnFormClosed(e);
        }

        public void SelectTab(string tab)
        {
            int i = tab == "install" ? 1 : 0;
            tabs.SetIndex(i, true);
            ShowTab(i);
        }

        void ShowTab(int i)
        {
            currentTab = i;
            attachPanel.Visible = i == 0;
            installPanel.Visible = i == 1;
            DoLayout();
        }

        // ---------------- layout ----------------

        void DoLayout()
        {
            if (tabs == null)
                return;
            int pad = Theme.S(16), W = Theme.S(460), inner = W - pad * 2;
            int y = TitleHeight + Theme.S(4);
            tabs.Bounds = new Rectangle(pad, y, inner, Theme.S(36));
            y = tabs.Bottom + Theme.S(12);
            int h = currentTab == 0 ? LayoutAttach(inner) : LayoutInstall(inner);
            (currentTab == 0 ? attachPanel : installPanel).Bounds = new Rectangle(pad, y, inner, h);
            int total = y + h + pad;
            int max = Screen.FromControl(this).WorkingArea.Height - Theme.S(40);
            ClientSize = new Size(W, Math.Min(total, max));
        }

        int LayoutAttach(int w)
        {
            int y = 0;
            attachIntro.Bounds = new Rectangle(0, y, w, attachIntro.MeasureHeight(w));
            y = attachIntro.Bottom + Theme.S(8);
            links.Bounds = new Rectangle(0, y, w, Theme.S(68));
            y = links.Bottom + Theme.S(10);
            download.Size = new Size(download.PreferredWidth() + Theme.S(12), Theme.S(32));
            download.Location = new Point(w - download.Width, y);
            int nw = w - download.Width - Theme.S(10);
            noteText.Bounds = new Rectangle(0, y, nw, Math.Max(download.Height, noteText.MeasureHeight(nw)));
            y = Math.Max(download.Bottom, noteText.Bottom) + Theme.S(12);
            int ly = 0;
            foreach (DownloadRow r in rows)
            {
                r.Bounds = new Rectangle(0, ly, w, r.Height);
                ly += r.Height + Theme.S(4);
            }
            list.Bounds = new Rectangle(0, y, w, ly);
            list.Visible = rows.Count > 0;
            y = rows.Count > 0 ? list.Bottom + Theme.S(6) : y;
            foreach (FlatButton b in new[] { openFolder, clear })
                b.Size = new Size(b.PreferredWidth() + Theme.S(8), Theme.S(28));
            clear.Location = new Point(w - clear.Width, y);
            openFolder.Location = new Point(clear.Left - Theme.S(8) - openFolder.Width, y);
            return clear.Bottom;
        }

        int LayoutInstall(int w)
        {
            int y = 0;
            installIntro.Bounds = new Rectangle(0, y, w, installIntro.MeasureHeight(w));
            y = installIntro.Bottom + Theme.S(10);
            channel.Bounds = new Rectangle(0, y, w, Theme.S(32));
            y = channel.Bottom + Theme.S(4);
            channelHint.Bounds = new Rectangle(0, y, w, Theme.S(20));
            y = channelHint.Bottom + Theme.S(12);
            install.Size = new Size(install.PreferredWidth() + Theme.S(16), Theme.S(34));
            install.Location = new Point(w - install.Width, y);
            y = install.Bottom + Theme.S(12);
            foreach (StepRow r in steps)
            {
                r.Bounds = new Rectangle(0, y, w, r.RowHeight(w));
                y = r.Bottom + Theme.S(2);
            }
            if (resultShown)
            {
                installResult.Bounds = new Rectangle(0, y + Theme.S(6), w, installResult.MeasureHeight(w));
                y = installResult.Bottom;
            }
            return y;
        }

        // ---------------- attachments ----------------

        void UpdateConnected()
        {
            bool up = app.Proxy.IsRunning;
            download.Enabled = up;
            string text = up ? refusedNote : L.T("dl.err.offline");
            if (noteText.Text != text)
            {
                noteText.Text = text;
                noteText.ForeColor = up ? Theme.Warning : Theme.TextMuted;
                DoLayout();
            }
        }

        void PrefillFromClipboard()
        {
            if (links.Box.Text.Length > 0)
                return;
            try
            {
                if (!Clipboard.ContainsText())
                    return;
                string text = Clipboard.GetText();
                List<string> refused;
                if (DiscordLinks.Parse(text, out refused).Count > 0)
                    links.Box.Text = text.Trim();
            }
            catch { } // the clipboard may be held by another program
        }

        void StartDownloads()
        {
            if (!download.Enabled)
                return;
            List<string> refused;
            bool any = DiscordLinks.Parse(links.Box.Text, out refused).Count > 0;
            app.Downloads.Add(links.Box.Text);
            refusedNote = refused.Count == 0 ? "" : L.F("dl.refused", refused.Count);
            if (any)
                links.Box.Text = "";
            UpdateConnected();
            noteText.Text = refusedNote;
            noteText.ForeColor = Theme.Warning;
            DoLayout();
        }

        void OnQueueChanged()
        {
            if (IsDisposed)
                return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(OnQueueChanged));
                return;
            }
            SyncRows();
        }

        void SyncRows()
        {
            List<DownloadItem> items = app.Downloads.Items;
            if (!items.SequenceEqual(rows.Select(r => r.Item)))
            {
                foreach (DownloadRow r in rows)
                    r.Dispose();
                list.Controls.Clear();
                rows.Clear();
                foreach (DownloadItem item in items)
                {
                    var r = new DownloadRow(item, tips);
                    DownloadItem it = item;
                    r.Open.Click += (s, e) => Shell(it.FilePath, null);
                    r.Folder.Click += (s, e) => Shell("explorer.exe", "/select,\"" + it.FilePath + "\"");
                    r.Cancel.Click += (s, e) => app.Downloads.Cancel(it);
                    rows.Add(r);
                    list.Controls.Add(r);
                }
                DoLayout();
            }
            foreach (DownloadRow r in rows)
                r.Sync();
            clear.Enabled = items.Any(i => i.State == DownloadState.Done || i.State == DownloadState.Failed || i.State == DownloadState.Canceled);
        }

        void Shell(string file, string args)
        {
            if (string.IsNullOrEmpty(file))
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
            install.Enabled = false;
            channel.Busy = true;
            foreach (StepRow r in steps)
                r.Dispose();
            steps.Clear();
            stepRows.Clear();
            installResult.Visible = false;
            resultShown = false;
            DoLayout();
            installCts = new CancellationTokenSource();
            Action onProgress = () =>
            {
                if (!IsDisposed)
                    BeginInvoke(new Action(UpdateDownloadStep));
            };
            installProgress.Changed += onProgress;
            try
            {
                await app.InstallDiscordAsync(Channels[Math.Max(0, channel.Index)], installProgress, (step, detail) =>
                {
                    if (IsDisposed)
                        return;
                    if (InvokeRequired)
                        BeginInvoke(new Action(() => ShowStep(step, detail)));
                    else
                        ShowStep(step, detail);
                }, installCts.Token);
            }
            finally
            {
                installProgress.Changed -= onProgress;
                if (!IsDisposed)
                {
                    install.Enabled = true;
                    channel.Busy = false;
                }
            }
        }

        void UpdateDownloadStep()
        {
            StepRow r;
            if (IsDisposed || !stepRows.TryGetValue(InstallStep.Downloading, out r) || installProgress.State != DownloadState.Running)
                return;
            r.RunningText = DownloadRow.StatusText(installProgress);
            r.Invalidate();
        }

        void ShowStep(InstallStep step, string detail)
        {
            if (step == InstallStep.Done || step == InstallStep.Failed)
            {
                foreach (StepRow r in steps.Where(r => r.Status < 0))
                    r.Set(step == InstallStep.Done ? 0 : 2, "");
                installResult.Text = step == InstallStep.Done ? L.T("dl.install.done") : detail;
                installResult.ForeColor = step == InstallStep.Done ? Theme.Success : Theme.Danger;
                installResult.Visible = true;
                resultShown = true;
                DoLayout();
                return;
            }
            foreach (StepRow r in steps.Where(r => r.Status < 0))
                r.Set(0, "");
            if (stepRows.ContainsKey(step))
                return;
            var row = new StepRow { Title = L.T("dl.step." + step.ToString().ToLowerInvariant()), Detail = detail ?? "", RunningText = detail ?? "" };
            steps.Add(row);
            stepRows[step] = row;
            installPanel.Controls.Add(row);
            DoLayout();
        }
    }
}

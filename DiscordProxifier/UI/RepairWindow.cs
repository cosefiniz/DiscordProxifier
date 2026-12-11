using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace DiscordUnblocker
{
    // One line of the repair log: status glyph, title and a detail line.
    public class StepRow : DrawnControl
    {
        public string Title = "", Detail = "";
        public string RunningText; // shown while running; null = "Checking…"
        public int Status = -1; // -1 running, 0 ok, 1 warning, 2 failed
        float phase;
        readonly Action tick;

        public StepRow()
        {
            Height = Theme.S(46);
            tick = () =>
            {
                phase += 0.08f;
                Invalidate();
            };
            Anim.AddTicker(tick);
        }

        public void Set(int status, string detail)
        {
            Status = status;
            Detail = detail ?? "";
            Anim.RemoveTicker(tick);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            Anim.RemoveTicker(tick);
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Surround);
            string glyph;
            Color c;
            switch (Status)
            {
                case 0:
                    glyph = Theme.Glyph.Check;
                    c = Theme.Success;
                    break;
                case 1:
                    glyph = Theme.Glyph.Warning;
                    c = Theme.Warning;
                    break;
                case 2:
                    glyph = Theme.Glyph.Warning;
                    c = Theme.Danger;
                    break;
                case RepairStatus.Info: // a neutral note, not a problem
                    glyph = Theme.Glyph.Info;
                    c = Theme.TextMuted;
                    break;
                default:
                    glyph = Theme.Glyph.Refresh;
                    c = Theme.Blend(Theme.TextFaint, Theme.Accent, 0.5f + 0.5f * (float)Math.Sin(phase));
                    break;
            }
            Theme.DrawText(g, glyph, Theme.Icons(11), new Rectangle(0, Theme.S(4), Theme.S(24), Theme.S(20)), c, TextFormatFlags.VerticalCenter);
            Theme.DrawText(g, Title, Theme.Strong, new Rectangle(Theme.S(30), Theme.S(2), Width - Theme.S(30), Theme.S(22)), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Theme.DrawText(g, DetailText, Theme.Small, new Rectangle(Theme.S(30), Theme.S(24), Width - Theme.S(30), Math.Max(Theme.S(18), Height - Theme.S(26))), Theme.TextMuted, DetailFlags);
        }

        string DetailText => Status < 0 ? (RunningText ?? L.T("repair.running")) : Detail;
        const TextFormatFlags DetailFlags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis;

        // Height for this width: one detail line as before (46), more when the detail wraps.
        public int RowHeight(int width)
        {
            int dw = Math.Max(1, width - Theme.S(30));
            int h = TextRenderer.MeasureText(DetailText, Theme.Small, new Size(dw, int.MaxValue), DetailFlags).Height;
            return Theme.S(28) + Math.Max(Theme.S(18), h);
        }
    }

    // Shows the repair steps live, then offers to create a diagnostic report.
    public class RepairWindow : BorderlessWindow, IRepairView
    {
        readonly List<StepRow> rows = new List<StepRow>();
        readonly TextLine summary, summarySub;
        readonly FlatButton report, close;
        readonly bool removal; // "Remove from Discord" uses this window with its own texts
        public Func<FlatButton, System.Threading.Tasks.Task> ReportClicked;

        public RepairWindow(bool removal = false)
        {
            this.removal = removal;
            Text = L.T(removal ? "remove.title" : "repair.title");
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            summary = new TextLine { Font = Theme.Body, ForeColor = Theme.TextMuted, Height = Theme.S(22) };
            summarySub = new TextLine { Font = Theme.Small, ForeColor = Theme.TextFaint, Height = Theme.S(36), Flags = TextFormatFlags.WordBreak, Visible = false };
            Controls.Add(summarySub);
            report = new FlatButton { Glyph = Theme.Glyph.Logs, Text = L.T("settings.report"), Font = Theme.Small, Height = Theme.S(30), Enabled = false };
            report.Click += async (s, e) =>
            {
                if (ReportClicked != null)
                    await ReportClicked(report);
            };
            close = new FlatButton { Primary = true, Text = L.T("btn.close"), Height = Theme.S(30), Enabled = false };
            close.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { summary, report, close });
            DoLayout();
        }

        // True from before the window is shown until the run has ended (Finish, or it threw).
        public bool Running
        {
            get { return running; }
            set
            {
                running = value;
                CloseButton.Enabled = !value;
            }
        }
        bool running, closed;

        // Runs the steps; whatever happens, the window ends up closable. An exception shows as
        // an unfinished run with problems (and is logged) instead of a window stuck open.
        public async System.Threading.Tasks.Task RunGuarded(Func<IRepairView, System.Threading.Tasks.Task> run, Logger logger)
        {
            Running = true;
            try
            {
                await run(this);
            }
            catch (Exception ex)
            {
                logger?.Log((removal ? "Remove from Discord" : "Repair") + " stopped by an error: " + ex, LogType.ERROR);
                try
                {
                    Finish(false);
                }
                catch { }
            }
            finally
            {
                if (!Gone)
                {
                    Running = false;
                    close.Enabled = true;
                }
                else
                    running = false;
            }
        }

        // Closed (app exit mid-run) or disposed: the run's remaining calls do nothing.
        bool Gone => closed || IsDisposed || Disposing;

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Only the user's own close (X, Esc, Alt+F4) waits for the run; Application.Exit
            // (tray Exit) and Windows shutting down still close the window.
            if (running && e.CloseReason == CloseReason.UserClosing)
                e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closed = true;
            base.OnFormClosed(e);
        }

        public int Step(string title)
        {
            if (Gone)
                return -1;
            var row = new StepRow { Title = title };
            rows.Add(row);
            Controls.Add(row);
            DoLayout();
            return rows.Count - 1;
        }

        public void Done(int i, int status, string detail)
        {
            if (Gone || i < 0 || i >= rows.Count)
                return;
            rows[i].Set(status, detail);
            DoLayout(); // a long detail can take more than one line
        }

        public void Finish(bool allGood)
        {
            if (Gone)
                return;
            Running = false;
            summary.ForeColor = allGood ? Theme.Success : Theme.Warning;
            string prefix = removal ? "remove" : "repair";
            summary.Text = L.T(prefix + (allGood ? ".summary.ok" : ".summary.issues"));
            if (removal && allGood)
            {
                summarySub.Text = L.T("remove.summary.sub");
                summarySub.Visible = true;
                DoLayout();
            }
            report.Enabled = true;
            close.Enabled = true;
        }

        void DoLayout()
        {
            int pad = Theme.S(18);
            int w = Theme.S(420);
            int y = TitleHeight + Theme.S(14);
            foreach (StepRow r in rows)
            {
                int h = r.RowHeight(w - pad * 2);
                r.SetBounds(pad, y, w - pad * 2, h);
                y += h + Theme.S(4);
            }
            y += Theme.S(4);
            summary.SetBounds(pad, y, w - pad * 2, Theme.S(22));
            y += Theme.S(34);
            if (summarySub.Visible)
            {
                summarySub.SetBounds(pad, y - Theme.S(10), w - pad * 2, Theme.S(36));
                y += Theme.S(30);
            }
            close.Width = Math.Max(Theme.S(80), close.PreferredWidth());
            report.Width = report.PreferredWidth();
            close.Location = new Point(w - pad - close.Width, y);
            report.Location = new Point(close.Left - Theme.S(8) - report.Width, y);
            y += Theme.S(30) + pad;
            ClientSize = new Size(w, y);
            LayoutTitleButtons();
        }
    }
}

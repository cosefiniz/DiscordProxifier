using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace DiscordUnblocker.Glass
{
    // The tray icon's right-click menu in the Liquid Glass look: a status header, connect /
    // disconnect, the three routes (current one checked), launch Discord, show, exit.
    // Opens next to the pointer, closes on a click outside, Esc or when an item runs.
    public class GlassTrayMenu : Window
    {
        const double Shadow = 14, MenuWidth = 244;
        static GlassTrayMenu open;
        readonly AppController app;
        readonly StackPanel list = new StackPanel { Margin = new Thickness(6) };
        readonly List<MenuRow> rows = new List<MenuRow>();
        readonly Border card;
        readonly ScaleTransform pop = new ScaleTransform(1, 1);
        int focus = -1;
        bool closing;

        // x, y: the pointer in screen pixels.
        public static void ShowAt(AppController app, int x, int y)
        {
            open?.Close();
            var m = new GlassTrayMenu(app);
            open = m;
            m.Place(x, y);
            m.anchorX = x;
            m.anchorY = y;
            m.Show();
            m.FitToScreen();
            m.SizeChanged += (s, e) => m.FitToScreen();
            m.Activate();
            SetForegroundWindow(new WindowInteropHelper(m).Handle);
        }

        GlassTrayMenu(AppController app)
        {
            this.app = app;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            SizeToContent = SizeToContent.Height;
            Width = MenuWidth + Shadow * 2;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            FontFamily = GlassTheme.TextFont;
            WindowStartupLocation = WindowStartupLocation.Manual;

            Build();

            var frame = new Grid();
            frame.Children.Add(new Backdrop());
            frame.Children.Add(new Border { Background = GlassTheme.Glass });
            frame.Children.Add(new Border { Background = GlassTheme.Sheen, Height = 16, VerticalAlignment = VerticalAlignment.Top });
            frame.Children.Add(list);
            frame.SizeChanged += (s, e) => frame.Clip = new RectangleGeometry(new Rect(0, 0, frame.ActualWidth, frame.ActualHeight), 11, 11);
            card = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                BorderBrush = GlassTheme.WindowRim,
                Child = frame,
                Margin = new Thickness(Shadow),
                RenderTransform = pop,
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Direction = 270, Opacity = GlassTheme.P.ShadowOpacity, Color = GlassTheme.P.Shadow, RenderingBias = RenderingBias.Performance },
            };
            Content = card;

            Deactivated += (s, e) => Dismiss();
            PreviewKeyDown += OnKey;
            Loaded += (s, e) => PlayOpen();
            Closed += (s, e) =>
            {
                if (open == this)
                    open = null;
            };
        }

        void Build()
        {
            StatusInfo s = app.Status;
            // Header: light + status + route and latency
            var head = new Grid { Margin = new Thickness(10, 8, 10, 8) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition());
            var light = new StatusLight(8) { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 9, 0) };
            Brush color = s.Kind == StatusKind.Connected ? (s.Warning ? GlassTheme.Warning : GlassTheme.Success) : s.Kind == StatusKind.Connecting ? GlassTheme.Warning
                : s.Kind == StatusKind.Down ? GlassTheme.Idle : GlassTheme.Danger;
            light.Set(color, false);
            head.Children.Add(light);
            var ht = new StackPanel();
            ht.Children.Add(G.Text(s.Title, TextStyle.Headline));
            TextBlock sub = G.Text(s.Sub, TextStyle.Footnote, GlassTheme.Secondary);
            sub.Margin = new Thickness(0, 1, 0, 0);
            ht.Children.Add(sub);
            Grid.SetColumn(ht, 1);
            head.Children.Add(ht);
            list.Children.Add(head);
            Separator();

            bool busy = s.Kind == StatusKind.Connecting;
            Item(s.Kind == StatusKind.Connected || busy ? "\uE711" : "\uE768", s.ButtonText, true, async () => await app.ConnectButtonClicked());
            Separator();
            list.Children.Add(Header(L.T("route.label")));
            ProxyMode[] modes = ProxyModes.All;
            string[] glyphs = { Glyph.Bolt, Glyph.Cloud, Glyph.Globe };
            for (int i = 0; i < modes.Length; i++)
            {
                ProxyMode m = modes[i];
                bool current = m == app.Mode;
                MenuRow r = Item(glyphs[i], ProxyModes.Display(m), !busy, async () => await app.ModeChosen(m));
                if (current)
                    r.Check();
            }
            Separator();
            Item(Glyph.Play, L.T("tray.launch"), app.Selected != null && !app.Launching, async () => await app.LaunchSelected());
            Item(Glyph.Download, L.T("tray.downloads"), true, () =>
            {
                app.OpenDownloads("attachments");
                return System.Threading.Tasks.Task.CompletedTask;
            });
            Item("\uE8A7", L.T("tray.show"), true, () =>
            {
                app.ShowFromTray();
                return System.Threading.Tasks.Task.CompletedTask;
            });
            Item("\uE7E8", L.T("tray.exit"), true, () =>
            {
                app.Exit();
                return System.Threading.Tasks.Task.CompletedTask;
            });
        }

        TextBlock Header(string text)
        {
            TextBlock t = G.Text(text, TextStyle.Caption, GlassTheme.Tertiary);
            t.FontWeight = FontWeights.SemiBold;
            t.Margin = new Thickness(10, 4, 10, 3);
            return t;
        }

        void Separator()
        {
            list.Children.Add(new Border { Height = 1, Background = GlassTheme.Separator, Margin = new Thickness(8, 4, 8, 4) });
        }

        MenuRow Item(string glyph, string text, bool enabled, Func<System.Threading.Tasks.Task> run)
        {
            var r = new MenuRow(glyph, text) { IsEnabled = enabled };
            r.MouseEnter += (s, e) => SetFocus(rows.IndexOf(r));
            r.MouseLeftButtonUp += async (s, e) => await Run(r, run);
            r.Activate = () => Run(r, run);
            rows.Add(r);
            list.Children.Add(r);
            return r;
        }

        async System.Threading.Tasks.Task Run(MenuRow r, Func<System.Threading.Tasks.Task> run)
        {
            if (!r.IsEnabled || closing)
                return;
            Dismiss();
            await run();
        }

        void SetFocus(int i)
        {
            focus = i;
            for (int k = 0; k < rows.Count; k++)
                rows[k].Highlight(k == i);
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Dismiss();
                e.Handled = true;
            }
            else if (e.Key == Key.Down || e.Key == Key.Up)
            {
                int step = e.Key == Key.Down ? 1 : -1;
                for (int n = 0, i = focus; n < rows.Count; n++)
                {
                    i = (i + step + rows.Count) % rows.Count;
                    if (rows[i].IsEnabled)
                    {
                        SetFocus(i);
                        break;
                    }
                }
                e.Handled = true;
            }
            else if ((e.Key == Key.Enter || e.Key == Key.Space) && focus >= 0)
            {
                _ = rows[focus].Activate?.Invoke();
                e.Handled = true;
            }
        }

        // Next to the pointer, opening away from the taskbar, inside the screen's work area.
        void Place(int x, int y)
        {
            double k = Theme.Scale <= 0 ? 1 : Theme.Scale; // screen pixels -> WPF units (system DPI)
            double px = x / k, py = y / k;
            ((FrameworkElement)Content).Measure(new Size(Width, double.PositiveInfinity));
            double h = ((FrameworkElement)Content).DesiredSize.Height;
            System.Drawing.Rectangle waPx = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(x, y)).WorkingArea;
            Rect wa = new Rect(waPx.X / k, waPx.Y / k, waPx.Width / k, waPx.Height / k);
            double left = px - Width + Shadow;          // right edge of the card at the pointer
            double top = py - h + Shadow;               // bottom of the card at the pointer
            if (left < wa.Left - Shadow)
                left = px - Shadow;
            if (top < wa.Top - Shadow)
                top = py - Shadow;
            left = Math.Max(wa.Left - Shadow, Math.Min(left, wa.Right - Width + Shadow));
            top = Math.Max(wa.Top - Shadow, Math.Min(top, wa.Bottom - h + Shadow));
            Left = left;
            Top = top;
            card.RenderTransformOrigin = new Point(px - left > Width / 2 ? 1 : 0, py - top > h / 2 ? 1 : 0);
        }

        // Place() works in WPF units before the window exists, from a display scale and a measured
        // height. On some screens that guess is off and the menu opened past the screen edge.
        // Here the window exists: its real size and the monitor's work area are both read in
        // screen pixels from Windows, so no scale is involved, and the menu is moved if needed.
        int anchorX, anchorY;

        void FitToScreen()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                RECT r;
                if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out r))
                    return;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (w <= 0 || h <= 0 || !GetMonitorInfo(MonitorFromPoint(new POINT { X = anchorX, Y = anchorY }, 2 /* nearest */), ref mi))
                    return;
                RECT wa = mi.rcWork;
                int sh = (int)Math.Round(Shadow * w / Width); // the transparent shadow margin, in pixels
                int left = anchorX - w + sh;                  // right edge of the card at the pointer
                int top = anchorY - h + sh;                   // bottom of the card at the pointer
                if (left < wa.Left - sh)
                    left = anchorX - sh;
                if (top < wa.Top - sh)
                    top = anchorY - sh;
                left = Math.Max(wa.Left - sh, Math.Min(left, wa.Right - w + sh));
                top = Math.Max(wa.Top - sh, Math.Min(top, wa.Bottom - h + sh));
                if (left != r.Left || top != r.Top)
                    SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0, 0x0001 | 0x0004 | 0x0010); // no size, no z-order, no activate
                card.RenderTransformOrigin = new Point(anchorX - left > w / 2 ? 1 : 0, anchorY - top > h / 2 ? 1 : 0);
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }
        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(POINT p, int flags);
        [DllImport("user32.dll")]
        static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, int flags);

        void PlayOpen()
        {
            if (GlassTheme.ReduceMotion)
                return;
            pop.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, Motion.D(320)) { EasingFunction = SpringEase.Snappy });
            pop.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, Motion.D(320)) { EasingFunction = SpringEase.Snappy });
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.D(140)));
        }

        void Dismiss()
        {
            if (closing)
                return;
            closing = true;
            var a = new DoubleAnimation(0, Motion.D(110));
            a.Completed += (s, e) => Close();
            card.BeginAnimation(OpacityProperty, a);
        }

        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr h);

        // --glass-preview GlassTrayMenu <tone> <lang> <state> out.png
        public static Window CreatePreview(AppController app, string state)
        {
            app.StatusOverride = new StatusInfo { Kind = StatusKind.Connected, Title = L.T("status.connected"), Sub = L.F("status.sub.connected", 142, "Direct"), ButtonText = L.T("btn.disconnect"), ModeName = "Direct" };
            app.SetPreviewClient(new DiscordClient { Key = "Discord", Flavor = "Discord", DisplayName = "Discord", RootDir = @"C:\x" }, ClientState.RunningWithProxy);
            var m = new GlassTrayMenu(app);
            m.closing = true; // never closes itself in a preview
            m.SetFocus(0);
            return m;
        }

        // One menu row: glyph, label, optional check mark; highlighted on hover/keyboard.
        class MenuRow : Border
        {
            readonly Border hi;
            readonly TextBlock check;
            public Func<System.Threading.Tasks.Task> Activate;

            public MenuRow(string glyph, string text)
            {
                Height = 30;
                Background = Brushes.Transparent;
                Cursor = Cursors.Hand;
                hi = new Border { CornerRadius = new CornerRadius(7), Background = GlassTheme.Hover, Opacity = 0 };
                var g = new Grid();
                g.Children.Add(hi);
                var row = new DockPanel { Margin = new Thickness(10, 0, 10, 0), LastChildFill = true };
                check = G.Icon(Glyph.Check, 11, GlassTheme.AccentText);
                check.Visibility = Visibility.Hidden;
                DockPanel.SetDock(check, Dock.Right);
                row.Children.Add(check);
                TextBlock ic = G.Icon(glyph, 12, GlassTheme.Secondary);
                ic.Width = 18;
                ic.Margin = new Thickness(0, 0, 8, 0);
                DockPanel.SetDock(ic, Dock.Left);
                row.Children.Add(ic);
                row.Children.Add(G.Text(text, TextStyle.Body));
                g.Children.Add(row);
                Child = g;
                IsEnabledChanged += (s, e) => Opacity = IsEnabled ? 1 : 0.4;
                Opacity = IsEnabled ? 1 : 0.4;
            }

            public void Check()
            {
                check.Visibility = Visibility.Visible;
            }

            public void Highlight(bool on)
            {
                hi.Opacity = on && IsEnabled ? 1 : 0;
            }
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace DiscordUnblocker.Glass
{
    // "Before you start": four plain facts about what the app does and doesn't do, shown once
    // (AppController.MaybeShowNotice). An acknowledgement, not an agreement: one button, and
    // closing the window (X, Esc) doesn't count, so it comes back on the next start.
    // Used by both looks; the classic one shows it in the dark tone, like its banners.
    public class GlassNoticeWindow : GlassWindow
    {
        public bool Acknowledged { get; private set; }

        readonly GlassButton ok;

        // Glyph and tile colours per point, as in the Settings sidebar.
        static readonly string[] Glyphs = { "", "", "", "" }; // View (eye), Microphone, Lock, Document
        static readonly Color[,] Tiles =
        {
            { Color.FromRgb(150, 152, 164), Color.FromRgb(112, 115, 130) },
            { Color.FromRgb(70, 204, 130), Color.FromRgb(30, 160, 94) },
            { Color.FromRgb(252, 168, 70), Color.FromRgb(234, 122, 28) },
            { Color.FromRgb(184, 132, 246), Color.FromRgb(140, 92, 222) },
        };

        public GlassNoticeWindow() : base(392, false, L.T("notice.title"))
        {
            ShowInTaskbar = false;
            CloseOnEscape = true;
            TitleBlock.Visibility = Visibility.Collapsed; // the large title below names the window
            CloseButton.ToolTip = L.T("btn.close");

            var sp = new StackPanel { Margin = new Thickness(18, 0, 18, 18) };
            if (LogoImage != null)
                sp.Children.Add(new Image { Source = LogoImage, Width = 48, Height = 48, Margin = new Thickness(0, -6, 0, 10), HorizontalAlignment = HorizontalAlignment.Center });
            TextBlock title = G.Text(L.T("notice.title"), TextStyle.LargeTitle);
            title.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(title);
            TextBlock intro = G.Text(L.T("notice.intro"), TextStyle.Subhead, GlassTheme.Secondary);
            intro.TextWrapping = TextWrapping.Wrap;
            intro.TextTrimming = TextTrimming.None;
            intro.TextAlignment = TextAlignment.Center;
            intro.HorizontalAlignment = HorizontalAlignment.Center;
            intro.Margin = new Thickness(0, 4, 0, 16);
            sp.Children.Add(intro);

            var list = new InsetGroup(16);
            for (int i = 0; i < Glyphs.Length; i++)
                list.AddRow(Point(i), null, 46);
            sp.Children.Add(list);

            ok = new GlassButton(L.T("notice.ok"), ButtonKind.Primary, null, 34) { MinWidth = 150, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };
            ok.Click += () =>
            {
                Acknowledged = true;
                Close();
            };
            sp.Children.Add(ok);
            Body = sp;
            ContentRendered += (s, e) =>
            {
                BringToFront();
                ok.Focus();
            };
        }

        // Another app starting at the same time (Discord, a game launcher) must not bury the
        // notice: a brief topmost flip lifts it above them, then it takes the focus. A notice
        // that is topmost on purpose (no owner, see Place) stays topmost.
        void BringToFront()
        {
            if (GlassPreview.Active)
                return;
            bool wasTopmost = Topmost;
            Topmost = true;
            if (!wasTopmost)
                Topmost = false;
            Activate();
        }

        // One fact: coloured glyph tile, a short bold line, the explanation under it.
        static FrameworkElement Point(int i)
        {
            var g = new Grid { Margin = new Thickness(0, 6, 2, 7) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var fill = new LinearGradientBrush(Tiles[i, 0], Tiles[i, 1], 90);
            fill.Freeze();
            var tile = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(7),
                Background = fill,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 12, 0),
                Child = G.Icon(Glyphs[i], 14, GlassTheme.OnAccent),
                Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Opacity = 0.18, Color = Colors.Black, Direction = 270 },
            };
            g.Children.Add(tile);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            TextBlock t = G.Text(L.T("notice." + (i + 1) + ".t"), TextStyle.Headline);
            t.TextWrapping = TextWrapping.Wrap;
            t.TextTrimming = TextTrimming.None;
            text.Children.Add(t);
            TextBlock d = G.Text(L.T("notice." + (i + 1) + ".d"), TextStyle.Subhead, GlassTheme.Secondary);
            d.TextWrapping = TextWrapping.Wrap;
            d.TextTrimming = TextTrimming.None;
            d.LineHeight = 16.5;
            d.Margin = new Thickness(0, 2, 0, 0);
            text.Children.Add(d);
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            return g;
        }

        // Centred on the owner window (glass) or on a WinForms window's handle (classic).
        public void Place(Window owner)
        {
            CenterOn(owner);
            if (Owner == null)
                Topmost = true;
        }

        // Design check: --glass-preview GlassNoticeWindow <tone> <en|tr> default <out.png>
        public static Window CreatePreview(AppController app, string state)
        {
            return new GlassNoticeWindow();
        }
    }
}

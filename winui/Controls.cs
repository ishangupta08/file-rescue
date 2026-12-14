using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace FileRescue.WinUI
{
    // Short animations. They stop when Windows has animations turned off.
    public static class Motion
    {
        // Windows' "Show animations" setting (Settings > Accessibility > Visual effects)
        static readonly Windows.UI.ViewManagement.UISettings ui = new Windows.UI.ViewManagement.UISettings();
        public static bool On { get { try { return ui.AnimationsEnabled; } catch { return true; } } }
        public static Duration Ms(int ms) { return new Duration(TimeSpan.FromMilliseconds(On ? ms : 0)); }
        public static readonly EasingFunctionBase Standard = new CubicEase { EasingMode = EasingMode.EaseOut };
    }

    // The drive map: one block per slice of the files (in copy order), coloured by what happened to them.
    public sealed class DriveMap : Grid
    {
        readonly List<Rectangle> cells = new List<Rectangle>();
        Color[] last = new Color[0];
        public static Color Track { get { return Theme.Dark ? Color.FromArgb(255, 0x1E, 0x22, 0x20) : Color.FromArgb(255, 0xE2, 0xE7, 0xE1); } }

        public DriveMap()
        {
            Height = 20;
            ColumnSpacing = 3;
            SizeChanged += (s, e) => Build((int)Math.Max(8, Math.Min(120, e.NewSize.Width / 14)));
        }

        public int CellCount { get { return cells.Count; } }

        void Build(int n)
        {
            if (n == cells.Count) return;
            Children.Clear(); ColumnDefinitions.Clear(); cells.Clear();
            for (int i = 0; i < n; i++)
            {
                ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Rectangle r = new Rectangle { RadiusX = 2, RadiusY = 2, Fill = new SolidColorBrush(Track) };
                SetColumn(r, i);
                Children.Add(r); cells.Add(r);
            }
            last = new Color[0];
        }

        // Changed blocks fade to their new colour (150 ms). sweep = the finishing moment: left to right.
        public void Show(Color[] colors, bool sweep)
        {
            if (colors == null || colors.Length != cells.Count) return;
            for (int i = 0; i < cells.Count; i++)
            {
                if (!sweep && last.Length == colors.Length && last[i] == colors[i]) continue;
                SolidColorBrush b = (SolidColorBrush)cells[i].Fill;
                if (!Motion.On) { b.Color = colors[i]; continue; }
                ColorAnimation a = new ColorAnimation { To = colors[i], Duration = Motion.Ms(sweep ? 240 : 150), BeginTime = TimeSpan.FromMilliseconds(sweep ? i * 8 : 0), EasingFunction = Motion.Standard };
                if (sweep) a.From = Track;
                Storyboard.SetTarget(a, b); Storyboard.SetTargetProperty(a, "Color");
                Storyboard sb = new Storyboard(); sb.Children.Add(a); sb.Begin();
            }
            last = colors;
        }

        public void Reset() { foreach (Rectangle r in cells) ((SolidColorBrush)r.Fill).Color = Track; last = new Color[0]; }
    }

    // Material-style tabs: text + count badge, an underline that slides to the selected tab.
    public sealed class TabStrip : Grid
    {
        readonly StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        readonly Rectangle indicator = new Rectangle { Height = 3, RadiusX = 1.5, RadiusY = 1.5, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        readonly TranslateTransform move = new TranslateTransform();
        readonly List<Button> buttons = new List<Button>();
        readonly List<TextBlock> labels = new List<TextBlock>();
        readonly List<Border> badges = new List<Border>();
        readonly List<string> lastCounts = new List<string>();
        public int Selected { get; private set; }
        public event Action<int> SelectedChanged;

        public TabStrip()
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Children.Add(new Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Fill = (Brush)MainWindow.Res("LineBrush") });
            Children.Add(row);
            indicator.Fill = (Brush)MainWindow.Res("MossBrush");
            indicator.RenderTransform = move;
            Children.Add(indicator);
            row.LayoutUpdated += (s, e) => PlaceIndicator(false);
        }

        public void Add(string text, Brush badgeBg, Brush badgeFg)
        {
            int idx = buttons.Count;
            StackPanel c = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            TextBlock t = new TextBlock { Text = text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            Border badge = new Border { Style = (Style)MainWindow.Res("Chip"), Background = badgeBg, RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5), RenderTransform = new ScaleTransform() };
            badge.Child = new TextBlock { Text = "0", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = badgeFg };
            c.Children.Add(t); c.Children.Add(badge);
            Button b = new Button { Style = (Style)MainWindow.Res("BaseButton"), Background = new SolidColorBrush(Colors.Transparent), Foreground = (Brush)MainWindow.Res("InkBrush"), CornerRadius = new CornerRadius(4, 4, 0, 0), Padding = new Thickness(14, 10, 14, 12), FontWeight = Microsoft.UI.Text.FontWeights.Normal, Content = c };
            b.Click += (s, e) => Select(idx);
            row.Children.Add(b); buttons.Add(b); labels.Add(t); badges.Add(badge); lastCounts.Add("0");
            if (idx == 0) Paint();
        }

        public void SetCount(int i, int n, bool pulse)
        {
            string s = n.ToString("N0");
            if (lastCounts[i] == s) return;
            lastCounts[i] = s;
            ((TextBlock)badges[i].Child).Text = s;
            badges[i].Visibility = Visibility.Visible;
            if (pulse && Motion.On)
            {
                ScaleTransform st = (ScaleTransform)badges[i].RenderTransform;
                Storyboard sb = new Storyboard();
                foreach (string p in new[] { "ScaleX", "ScaleY" })
                {
                    DoubleAnimationUsingKeyFrames k = new DoubleAnimationUsingKeyFrames();
                    k.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(120), Value = 1.3, EasingFunction = Motion.Standard });
                    k.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(300), Value = 1.0, EasingFunction = Motion.Standard });
                    Storyboard.SetTarget(k, st); Storyboard.SetTargetProperty(k, p);
                    sb.Children.Add(k);
                }
                sb.Begin();
            }
        }

        public void HideBadge(int i) { badges[i].Visibility = Visibility.Collapsed; }

        public void Select(int i)
        {
            if (i == Selected && buttons.Count > 0) { return; }
            Selected = i;
            Paint();
            PlaceIndicator(true);
            if (SelectedChanged != null) SelectedChanged(i);
        }

        void Paint()
        {
            for (int i = 0; i < labels.Count; i++)
            {
                labels[i].FontWeight = i == Selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
                labels[i].Foreground = (Brush)MainWindow.Res(i == Selected ? "InkBrush" : "MutedBrush");
            }
        }

        double placedX = -1, placedW = -1;
        void PlaceIndicator(bool animate)
        {
            if (Selected >= buttons.Count) return;
            Button b = buttons[Selected];
            if (b.ActualWidth <= 0) return;
            double x = b.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point(0, 0)).X + 10;
            double w = b.ActualWidth - 20;
            if (Math.Abs(x - placedX) < 0.5 && Math.Abs(w - placedW) < 0.5) return;
            placedX = x; placedW = w;
            if (!animate || !Motion.On || indicator.Width.Equals(double.NaN)) { move.X = x; indicator.Width = w; return; }
            Storyboard sb = new Storyboard();
            DoubleAnimation ax = new DoubleAnimation { To = x, Duration = Motion.Ms(200), EasingFunction = Motion.Standard };
            Storyboard.SetTarget(ax, move); Storyboard.SetTargetProperty(ax, "X");
            DoubleAnimation aw = new DoubleAnimation { To = w, Duration = Motion.Ms(200), EasingFunction = Motion.Standard, EnableDependentAnimation = true };
            Storyboard.SetTarget(aw, indicator); Storyboard.SetTargetProperty(aw, "Width");
            sb.Children.Add(ax); sb.Children.Add(aw);
            sb.Begin();
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FileRescue.WinUI
{
    // A step of the wizard.
    public interface IStep
    {
        string Title { get; }
        string Sub { get; }
        string NextText { get; }          // null = no Next button on this step
        string Footer();                   // short status line next to the buttons
        string CanLeave();                 // null = ok to go on, otherwise why not
        void OnShow();
    }

    // The window: step rail, page area, footer buttons, theme switch and dialogs.
    public sealed partial class MainWindow : Window
    {
        public SourcePage Source;
        public DestPage Dest;
        public OptionsPage Options;
        public RescuePage Rescue;
        IStep[] pages;
        int step, maxStep;
        readonly List<Grid> stepItems = new List<Grid>();
        static readonly string[][] StepNames = {
            new[] { "Choose what to save", "Drive and folders" },
            new[] { "Where to save", "A healthy drive" },
            new[] { "Options", "Safety and repair" },
            new[] { "Rescue", "Copy, check, repair" } };
        bool closingConfirmed;

        public MainWindow()
        {
            InitializeComponent();
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1360, 900));
            try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico")); } catch { }
            try { LogoImage.Source = new BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png"))); } catch { }

            // the graphite rail runs up into the title bar; caption buttons in the palette
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(DragBar);
            AppWindowTitleBar tb = AppWindow.TitleBar;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            Theme.Load();
            ApplyTheme();
            Theme.Watch(() => DispatcherQueue.TryEnqueue(ApplyTheme));

            Ai.Load();
            Ai.Changed += () => { AiStateText.Text = Ai.StateText; Source.UpdateAi(); Options.UpdateAi(); Rescue.UpdateAi(); };
            AiStateText.Text = Ai.StateText;
            Source = new SourcePage(this);
            Dest = new DestPage(this);
            Options = new OptionsPage(this);
            Rescue = new RescuePage(this);
            pages = new IStep[] { Source, Dest, Options, Rescue };
            BuildRail();

            // drive health arrives a moment after the drive list: redraw the cards when it does
            Drives.HealthUpdated += () => DispatcherQueue.TryEnqueue(() => { Source.LoadDrives(); if (step == 1) Dest.OnShow(); });
            AppWindow.Closing += OnClosing;
            RootGrid.Loaded += (s, e) =>
            {
                try { Drives.Refresh(); } catch (Exception ex) { App.LogError("Drives.Refresh: " + ex); }
                Source.LoadDrives();
                GoTo(0);
                if (App.SelfTest != null) StartSelfTest();
            };
        }

        // ------------------------------------------------------------ rail and navigation

        void BuildRail()
        {
            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                Grid item = new Grid { Padding = new Thickness(10, 10, 12, 10), CornerRadius = new CornerRadius(8), ColumnSpacing = 12 };
                item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid dot = new Grid { Width = 30, Height = 30 };
                dot.Children.Add(new Ellipse { StrokeThickness = 1.5 });
                dot.Children.Add(new TextBlock { Text = (i + 1).ToString(), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                item.Children.Add(dot);
                StackPanel txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                txt.Children.Add(new TextBlock { Text = StepNames[i][0], FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                txt.Children.Add(new TextBlock { Text = StepNames[i][1], FontSize = 12 });
                Grid.SetColumn(txt, 1);
                item.Children.Add(txt);
                Button b = new Button { Content = item, Padding = new Thickness(0), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(8) };
                b.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(ColorHelper.FromArgb(255, 0x2E, 0x32, 0x2F));
                b.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(ColorHelper.FromArgb(255, 0x3A, 0x3E, 0x3B));
                b.Click += (s, e) => { if (idx <= maxStep || idx == step + 1) GoTo(idx); };
                Steps.Children.Add(b);
                if (i < 3) Steps.Children.Add(new Rectangle { Width = 2, Height = 18, Margin = new Thickness(24, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Fill = (Brush)Res("RailTextBrush"), Opacity = 0.35 });
                stepItems.Add(item);
            }
        }

        void PaintRail()
        {
            for (int i = 0; i < stepItems.Count; i++)
            {
                Grid item = stepItems[i];
                bool cur = i == step, done = i < step;
                Grid dot = (Grid)item.Children[0];
                Ellipse e = (Ellipse)dot.Children[0];
                TextBlock num = (TextBlock)dot.Children[1];
                StackPanel txt = (StackPanel)item.Children[1];
                Brush ink = cur ? (Brush)Res("InkBrush") : done ? new SolidColorBrush(Colors.White) : (Brush)Res("RailTextBrush");
                item.Background = cur ? (Brush)Res("SandBrush") : null;
                e.Fill = cur ? (Brush)Res("InkBrush") : done ? (Brush)Res("SageBrush") : null;
                e.Stroke = cur || done ? null : (Brush)Res("RailTextBrush");
                num.Text = done ? "" : (i + 1).ToString();   // E73E = CheckMark in Segoe Fluent Icons
                num.FontFamily = done ? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") : (FontFamily)Res("BodyFont");
                num.Foreground = cur ? (Brush)Res("SandBrush") : done ? (Brush)Res("ForestBrush") : (Brush)Res("RailTextBrush");
                ((TextBlock)txt.Children[0]).Foreground = ink;
                ((TextBlock)txt.Children[1]).Foreground = cur ? (Brush)Res("MutedBrush") : (Brush)Res("RailTextBrush");
                txt.Opacity = !cur && !done && i > maxStep + 1 ? 0.7 : 1;
            }
            for (int i = 1; i < Steps.Children.Count; i += 2)
            {
                Rectangle r = (Rectangle)Steps.Children[i];
                bool passed = (i / 2) < step;
                r.Fill = passed ? (Brush)Res("SageBrush") : (Brush)Res("RailTextBrush");
                r.Opacity = passed ? 1 : 0.35;
            }
        }

        public static object Res(string key) { return Application.Current.Resources[key]; }

        // Light / dark: brush colours (Theme.cs), native controls (RequestedTheme), caption buttons, the switch
        public void ApplyTheme()
        {
            Theme.Apply();
            RootGrid.RequestedTheme = Theme.Dark ? ElementTheme.Dark : ElementTheme.Light;
            AppWindowTitleBar tb = AppWindow.TitleBar;
            tb.ButtonForegroundColor = tb.ButtonHoverForegroundColor = ((SolidColorBrush)Res("InkBrush")).Color;
            tb.ButtonHoverBackgroundColor = Theme.Dark ? ColorHelper.FromArgb(255, 0x26, 0x2C, 0x29) : ColorHelper.FromArgb(255, 0xE2, 0xE7, 0xE1);
            foreach (UIElement u in ThemeSeg.Children)
            {
                Button b = (Button)u;
                bool on = (string)b.Tag == Theme.Pick;
                b.Background = on ? (Brush)Res("SageBrush") : new SolidColorBrush(Colors.Transparent);
                b.Foreground = on ? new SolidColorBrush(ColorHelper.FromArgb(255, 0x12, 0x15, 0x14)) : (Brush)Res("RailTextBrush");
            }
            if (Rescue != null) Rescue.Retheme();
        }

        void Theme_Click(object sender, RoutedEventArgs e) { Theme.Pick = (string)((Button)sender).Tag; Theme.Save(); ApplyTheme(); }

        public async void GoTo(int target)
        {
            if (target < 0 || target > 3) return;
            if (AppState.Busy && target != 3) { Snack("The rescue is running. Pause or stop it first.", InfoBarSeverity.Informational); return; }
            if (target > step)
            {
                for (int i = step; i < target; i++)
                {
                    string why = pages[i].CanLeave();
                    if (why != null) { await Message("Before you go on", why); GoTo(i); return; }
                }
            }
            step = target;
            if (step > maxStep) maxStep = step;
            IStep p = pages[step];
            PageTitle.Text = p.Title;
            PageSub.Text = p.Sub;
            PageHost.Content = p;
            p.OnShow();
            BackButton.Visibility = step == 0 ? Visibility.Collapsed : Visibility.Visible;
            NextButton.Visibility = p.NextText == null ? Visibility.Collapsed : Visibility.Visible;
            NextButton.Content = p.NextText ?? "";
            RefreshFooter();
            PaintRail();
        }

        public void RefreshFooter()
        {
            FooterText.Text = pages[step].Footer() ?? "";
            BackButton.IsEnabled = !AppState.Busy;
        }

        void Back_Click(object sender, RoutedEventArgs e) { GoTo(step - 1); }
        void Next_Click(object sender, RoutedEventArgs e) { GoTo(step + 1); }

        // ------------------------------------------------------------ messages

        DispatcherTimer snackTimer;
        public void Snack(string text, InfoBarSeverity severity)
        {
            Snackbar.IsOpen = false;
            Snackbar.Message = text;
            Snackbar.Severity = severity;
            Snackbar.IsOpen = true;
            if (snackTimer == null)
            {
                snackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                snackTimer.Tick += (s, e) => { snackTimer.Stop(); Snackbar.IsOpen = false; };
            }
            snackTimer.Stop(); snackTimer.Start();
            SelfLog("SNACK: " + text);
        }

        bool dialogOpen;
        ContentDialog openDialog;
        // True while the "Stop the rescue and close?" question is open or answered with "Stop and close".
        public bool ClosePending;
        public async Task<ContentDialogResult> ShowDialog(ContentDialog d)
        {
            while (dialogOpen) await Task.Delay(100);
            dialogOpen = true;
            try
            {
                openDialog = d;
                d.XamlRoot = RootGrid.XamlRoot;
                d.RequestedTheme = RootGrid.RequestedTheme;
                if (d.PrimaryButtonText != null && d.PrimaryButtonStyle == null && d.DefaultButton == ContentDialogButton.Primary) d.PrimaryButtonStyle = (Style)Res("PrimaryButton");
                if (App.SelfTest != null)
                {
                    d.Opened += async (s, e) =>
                    {
                        await Task.Delay(700);
                        await Shot(d.Content as UIElement ?? RootGrid, "-dialog-" + Safe(d.Title as string));
                        SelfLog("DIALOG: " + d.Title);
                        d.Hide();
                    };
                    await d.ShowAsync();
                    return SelfTestAnswer(d);
                }
                return await d.ShowAsync();
            }
            finally { dialogOpen = false; openDialog = null; }
        }

        // Self-test: dialogs answer themselves with their safe default.
        ContentDialogResult SelfTestAnswer(ContentDialog d)
        {
            string t = d.Title as string ?? "";
            if (t.StartsWith("First pass done") || t.StartsWith("Files with problems")) return ContentDialogResult.Primary;
            return ContentDialogResult.None;
        }

        static string Safe(string s) { if (s == null) return "x"; foreach (char c in System.IO.Path.GetInvalidFileNameChars()) s = s.Replace(c, '-'); return s.Length > 30 ? s.Substring(0, 30) : s; }

        public Task<ContentDialogResult> Message(string title, string text)
        {
            return ShowDialog(new ContentDialog { Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 }, CloseButtonText = "OK" });
        }

        // A yes/no question. Destructive = the yes button is red.
        public async Task<bool> Ask(string title, string text, string yes, string no, bool destructive)
        {
            ContentDialog d = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
                PrimaryButtonText = yes,
                CloseButtonText = no,
                DefaultButton = ContentDialogButton.Close,
                PrimaryButtonStyle = (Style)Res(destructive ? "DestructiveFilledButton" : "PrimaryButton")
            };
            return await ShowDialog(d) == ContentDialogResult.Primary;
        }

        async void AiSettings_Click(object sender, RoutedEventArgs e) { await Ai.ShowSettings(this); }

        async void About_Click(object sender, RoutedEventArgs e)
        {
            await Message("How File Rescue keeps your files safe",
                "- In Copy mode the old drive is only read, never changed.\n" +
                "- Files that read cleanly are saved first. Files on damaged spots are set aside and tried again at the end, so the drive spends as little time as possible on bad areas.\n" +
                "- Every copy is read back from the healthy drive and checked.\n" +
                "- Cut-off photos and PDFs are repaired so they open. Files that can't be fixed are kept, with a note explaining what's missing.\n" +
                "- If the drive disconnects, start again: files already saved are skipped.\n\n" +
                "Tip: don't run 'chkdsk' or 'Scan and repair' on the old drive until your files are safe. A repair can delete damaged folders.\n\n" +
                "File Rescue works fully offline.");
        }

        async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (closingConfirmed || !AppState.Busy || App.SelfTest != null) { if (AppState.Busy) AppState.Job.RequestStop(); return; }
            args.Cancel = true;
            ClosePending = true;
            openDialog?.Hide();   // an open dialog would block the question below
            if (await Ask("Stop the rescue and close?", "Files already copied are safe. Next time, press Start again and finished files are skipped.", "Stop and close", "Keep going", true))
            {
                AppState.Job.RequestStop();
                for (int i = 0; i < 50 && !AppState.Job.Finished; i++) await Task.Delay(100);
                closingConfirmed = true;
                Close();
            }
            else ClosePending = false;
        }

        // ------------------------------------------------------------ self-test (screenshots of every step)

        static readonly List<string> selfLog = new List<string>();
        public static void SelfLog(string s) { if (App.SelfTest != null) lock (selfLog) selfLog.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + s); }

        public async Task Shot(UIElement el, string suffix)
        {
            if (App.SelfTest == null) return;
            try
            {
                RenderTargetBitmap rtb = new RenderTargetBitmap();
                await rtb.RenderAsync(el);
                IBuffer px = await rtb.GetPixelsAsync();
                using (Windows.Storage.Streams.InMemoryRandomAccessStream ms = new Windows.Storage.Streams.InMemoryRandomAccessStream())
                {
                    BitmapEncoder enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms);
                    double dpi = 96 * RootGrid.XamlRoot.RasterizationScale;
                    enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, dpi, dpi, px.ToArray());
                    await enc.FlushAsync();
                    byte[] bytes = new byte[ms.Size];
                    ms.Seek(0);
                    await ms.ReadAsync(bytes.AsBuffer(), (uint)ms.Size, Windows.Storage.Streams.InputStreamOptions.None);
                    File.WriteAllBytes(App.SelfTest[0] + suffix + ".png", bytes);
                }
            }
            catch (Exception ex) { SelfLog("SHOT FAILED " + suffix + ": " + ex.Message); }
        }

        int stStage;
        bool stSkipped;
        void StartSelfTest()
        {
            DispatcherTimer t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            t.Tick += async (s, e) =>
            {
                t.Stop();
                try
                {
                    RescueJob j = AppState.Job;
                    switch (stStage)
                    {
                        case 0: Source.UseFolder(App.SelfTest[1]); break;
                        case 1: Source.TickRoot(); Source.CheckDamage(); break;
                        case 2:
                            if (!Source.DamageCheckDone) { t.Start(); return; }   // wait for the damage check
                            await Shot(RootGrid, "-1-source");
                            await Source.AskAiPlan();                            // shows the "send this?" dialog, then cancels
                            break;
                        case 3: AppState.DestFolder = App.SelfTest[2]; Dest.SetFolderText(App.SelfTest[2]); GoTo(1); break;
                        case 4: await Shot(RootGrid, "-2-dest"); GoTo(2); break;
                        case 5: await Shot(RootGrid, "-3-options"); GoTo(3); break;
                        case 6: await Shot(RootGrid, "-4-ready"); await Rescue.Start(); break;
                        default:
                            if (j != null && !j.Finished && !stSkipped && j.Pass == 2 && j.CurFailedReads > 2)
                            {
                                stSkipped = true;
                                await Shot(RootGrid, "-4-stuck");
                                SelfLog("STUCK DETAILS: " + j.CurrentDetails().Replace("\r\n", " | "));
                                Rescue.SkipForTest();
                            }
                            else if (j != null && j.Finished && Rescue.Handled && stStage > 9)
                            {
                                await Task.Delay(1200);
                                for (int i = 0; i < 4; i++) { Rescue.ShowTab(i); await Task.Delay(500); await Shot(RootGrid, "-5-done-tab" + (i + 1)); }
                                await Rescue.AskAiExplain();
                                SelfLog("RESULT: " + j.Phase + " - " + j.SummaryText());
                                Theme.Pick = Theme.Dark ? "light" : "dark"; ApplyTheme();   // live switch (not saved)
                                Rescue.ShowTab(1); await Task.Delay(800); await Shot(RootGrid, "-6-switched");
                                lock (selfLog) File.WriteAllLines(App.SelfTest[0] + ".txt", selfLog);
                                Close();
                                return;
                            }
                            break;
                    }
                }
                catch (Exception ex) { SelfLog("ERROR at stage " + stStage + ": " + ex); }
                stStage++;
                t.Start();
            };
            t.Start();
        }
    }
}

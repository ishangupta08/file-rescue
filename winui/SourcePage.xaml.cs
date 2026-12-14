using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FileRescue.WinUI
{
    // What a tree node stands for.
    public class NodeInfo
    {
        public string Path = "", Label = "";
        public bool FilesOnly, Loaded, IsRoot;
        public override string ToString() { return Label; }
    }

    // Step 1: choose the drive and tick the folders to save.
    public sealed partial class SourcePage : UserControl, IStep
    {
        readonly MainWindow win;
        DriveEntry selected;
        FolderScanner scanner;
        readonly DispatcherTimer poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };

        public SourcePage(MainWindow w)
        {
            win = w;
            InitializeComponent();
            poll.Tick += (s, e) => UpdateDetails();
            healthPoll.Tick += (s, e) => UpdateHealth();
            UpdateAi();
        }

        public string Title { get { return "Choose what to save"; } }
        public string Sub { get { return "Pick the old drive, then tick the folders you want to keep."; } }
        public string NextText { get { return "Next"; } }
        public void OnShow() { }

        public string Footer()
        {
            List<NodeInfo> t = Ticked();
            return t.Count == 0 ? "Nothing ticked yet." : Describe(t);
        }

        public string CanLeave()
        {
            List<NodeInfo> t = Ticked();
            if (t.Count == 0) return "Tick at least one folder (or the whole drive) to save.";
            AppState.Sources.Clear();
            foreach (NodeInfo n in t) AppState.Sources.Add(new SourceItem(n.Path, n.FilesOnly));
            AppState.SourceSummary = Describe(t);
            return null;
        }

        static string Describe(List<NodeInfo> t)
        {
            if (t.Count == 1) return (t[0].IsRoot ? "Everything in " : t[0].FilesOnly ? "The files directly in " : "") + t[0].Path;
            return t.Count.ToString("N0") + " folders ticked, e.g. " + System.IO.Path.GetFileName(t[0].Path.TrimEnd('\\'));
        }

        // ------------------------------------------------------------ drives

        public void LoadDrives()
        {
            DriveCards.Children.Clear();
            DriveEntry pick = null;
            foreach (DriveEntry d in Drives.List)
            {
                DriveEntry dd = d;
                Button card = DriveCardFactory.Make(d, d.Note, d.Unhealthy, d == selected);
                card.Click += (s, e) => SelectDrive(dd);
                DriveCards.Children.Add(card);
                if (pick == null && d.Unhealthy) pick = d;
            }
            if (Drives.List.Count == 0) DriveCards.Children.Add(new TextBlock { Text = "No drives found. Plug the old drive in, then choose Refresh drives.", Style = (Style)MainWindow.Res("MutedText") });
            // start on the drive Windows says is failing - unless something has already been picked
            if (selected == null && pick != null && App.SelfTest == null && AppState.SourceRoot.Length == 0) SelectDrive(pick);
        }

        void SelectDrive(DriveEntry d)
        {
            selected = d;
            LoadDrives();
            ResetTree(d.Root, d.Title + "  (tick to save everything)");
        }

        void Refresh_Click(object sender, RoutedEventArgs e)
        {
            string keep = selected != null ? selected.Root : null;
            Drives.Refresh();
            selected = null;
            foreach (DriveEntry d in Drives.List) if (d.Root == keep) selected = d;
            LoadDrives();
            win.Snack("Drive list refreshed.", InfoBarSeverity.Informational);
        }

        // Shows the health each physical disk reports about itself (SMART), like CrystalDiskInfo.
        async void Health_Click(object sender, RoutedEventArgs e)
        {
            while (true)
            {
                StackPanel p = new StackPanel { Spacing = 12, MaxWidth = 560 };
                p.Children.Add(new TextBlock { Text = "Each disk reports its own health (SMART). Reading it sends only status commands to the disk: no files are read.", TextWrapping = TextWrapping.Wrap, Style = (Style)MainWindow.Res("MutedText") });
                List<uint> missing = new List<uint>();
                foreach (KeyValuePair<uint, string> kv in Drives.DiskLetters())
                {
                    SmartReport r = Drives.SmartOf(kv.Key);
                    if (r == null || !r.Available) missing.Add(kv.Key);
                    bool warn = r != null && (r.Verdict == "Bad" || r.Verdict == "Caution");
                    StackPanel s = new StackPanel { Spacing = 4 };
                    s.Children.Add(new TextBlock { Text = (kv.Value.Contains(",") ? "Drives " : "Drive ") + kv.Value + "  -  " + (r != null ? r.Short : "No answer yet"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = (Brush)MainWindow.Res(warn ? "DangerBrush" : "InkBrush"), TextWrapping = TextWrapping.Wrap });
                    s.Children.Add(new TextBlock { Text = r != null ? r.Details.TrimEnd() : "The disk did not answer in time. Choose Refresh drives, then open this again.", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 13 });
                    p.Children.Add(new Border { Style = (Style)MainWindow.Res("Card"), Padding = new Thickness(12), Child = s });
                }
                ContentDialog d = new ContentDialog { Title = "Disk health", Content = new ScrollViewer { Content = p, MaxHeight = 520 }, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close };
                if (missing.Count > 0) { d.PrimaryButtonText = "Read with administrator rights"; d.PrimaryButtonStyle = (Style)MainWindow.Res("SecondaryButton"); }
                if (await win.ShowDialog(d) != ContentDialogResult.Primary) return;
                string err = await Drives.ReadSmartAsAdmin(missing.ToArray());   // USB disks give health data only to administrators
                LoadDrives();
                if (err != null) { win.Snack(err, InfoBarSeverity.Warning); return; }
            }
        }

        async void PickFolder_Click(object sender, RoutedEventArgs e)
        {
            Windows.Storage.Pickers.FolderPicker fp = new Windows.Storage.Pickers.FolderPicker();
            fp.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(fp, WinRT.Interop.WindowNative.GetWindowHandle(win));
            Windows.Storage.StorageFolder f = await fp.PickSingleFolderAsync();
            if (f == null) return;
            UseFolder(f.Path);
        }

        public void UseFolder(string path)
        {
            selected = null;
            LoadDrives();
            ResetTree(path, path + "  (tick to save it all)");
            ShowDetails((NodeInfo)Tree.RootNodes[0].Content);
        }

        // ------------------------------------------------------------ tree

        void ResetTree(string path, string label)
        {
            Tree.RootNodes.Clear();
            AppState.SourceRoot = Util.NormalizeFolder(path);
            NodeInfo ni = new NodeInfo { Path = AppState.SourceRoot, Label = label, IsRoot = true };
            TreeViewNode root = new TreeViewNode { Content = ni, HasUnrealizedChildren = true };
            Tree.RootNodes.Add(root);
            Load(root);
            root.IsExpanded = true;
            ClearDetails();
            win.RefreshFooter();
        }

        public void TickRoot() { if (Tree.RootNodes.Count > 0) { Tree.SelectedNodes.Add(Tree.RootNodes[0]); UpdateTicked(); } }

        void Load(TreeViewNode node)
        {
            NodeInfo ni = (NodeInfo)node.Content;
            if (ni.Loaded) return;
            ni.Loaded = true;
            node.HasUnrealizedChildren = false;
            ChildList info = Util.ListChildren(ni.Path);
            if (info.Error != null) node.Children.Add(new TreeViewNode { Content = new NodeInfo { Label = "Can't open this folder: " + info.Error.Trim(), Loaded = true } });
            if (info.FileCount > 0 && info.Dirs.Count > 0)
                node.Children.Add(new TreeViewNode { Content = new NodeInfo { Path = ni.Path, FilesOnly = true, Loaded = true, Label = "Only the " + info.FileCount.ToString("N0") + " file" + (info.FileCount == 1 ? "" : "s") + " directly in here (" + Util.FormatSize(info.FileBytes) + ")" } });
            foreach (DirInfoLite d in info.Dirs)
                node.Children.Add(new TreeViewNode { Content = new NodeInfo { Path = d.FullPath, Label = d.Name + (d.Hidden ? "  (hidden)" : "") }, HasUnrealizedChildren = true });
            if (Tree.SelectedNodes.Contains(node))
                foreach (TreeViewNode c in node.Children) if (((NodeInfo)c.Content).Path.Length > 0 && !Tree.SelectedNodes.Contains(c)) Tree.SelectedNodes.Add(c);
        }

        void Tree_Expanding(TreeView sender, TreeViewExpandingEventArgs args) { Load(args.Node); }

        void Tree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
        {
            TreeViewNode n = args.InvokedItem as TreeViewNode;
            if (n != null) ShowDetails((NodeInfo)n.Content);
        }

        void Tree_SelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args) { UpdateTicked(); }

        void UpdateTicked()
        {
            List<NodeInfo> t = Ticked();
            TickedText.Text = t.Count == 0 ? "Nothing ticked yet." : t.Count == 1 ? "1 item ticked" : t.Count.ToString("N0") + " items ticked";
            win.RefreshFooter();
        }

        static string Plural(int n, string one, string many) { return n.ToString("N0") + " " + (n == 1 ? one : many); }

        // Ticked = the highest ticked node of each branch (a ticked folder includes everything under it).
        List<NodeInfo> Ticked()
        {
            List<NodeInfo> r = new List<NodeInfo>();
            Stack<TreeViewNode> st = new Stack<TreeViewNode>();
            foreach (TreeViewNode n in Tree.RootNodes) st.Push(n);
            while (st.Count > 0)
            {
                TreeViewNode n = st.Pop();
                NodeInfo ni = n.Content as NodeInfo;
                if (ni == null || ni.Path.Length == 0) continue;
                if (Tree.SelectedNodes.Contains(n)) { r.Add(ni); continue; }
                for (int i = n.Children.Count - 1; i >= 0; i--) st.Push(n.Children[i]);
            }
            return r;
        }

        // ------------------------------------------------------------ details

        void ClearDetails()
        {
            if (scanner != null) scanner.CancelRequested = true;
            scanner = null;
            poll.Stop();
            if (health != null) health.CancelRequested = true;
            health = null;
            healthPoll.Stop();
            Actions.Visibility = Visibility.Collapsed;
            DamageButton.Content = "Check for damage";
            DamageBar.Visibility = DamageText.Visibility = Visibility.Collapsed;
            DamageNote.Visibility = Visibility.Visible;
            DamageText.Foreground = (Brush)MainWindow.Res("InkBrush");
            DamageList.Children.Clear();
            UpdateAi();
            DetailsBusy.Visibility = Visibility.Collapsed;
            DetailsGrid.Visibility = Visibility.Collapsed;
            DetailsHint.Visibility = Visibility.Visible;
            DetailsHint.Text = "Click a folder's name on the left to see how many files it has, how big it is, and anything unusual.";
            TypeChips.Children.Clear();
        }

        void ShowDetails(NodeInfo ni)
        {
            if (ni == null || ni.Path.Length == 0) return;
            ClearDetails();
            scanner = new FolderScanner(ni.Path, ni.FilesOnly);
            scanner.Start();
            DetailsBusy.Visibility = Visibility.Visible;
            DetailsHint.Text = "Reading " + ni.Path + " ...";
            poll.Start();
        }

        void UpdateDetails()
        {
            FolderScanner sc = scanner;
            if (sc == null) { poll.Stop(); return; }
            if (!sc.Done) { DetailsHint.Text = "Reading " + sc.Root + " ...  " + sc.FileCount.ToString("N0") + " files so far"; return; }
            poll.Stop();
            DetailsBusy.Visibility = Visibility.Collapsed;
            DetailsHint.Visibility = Visibility.Collapsed;
            Summary sum = Util.Summarize(sc.Files);
            DetailsGrid.Children.Clear(); DetailsGrid.RowDefinitions.Clear();
            Row("Folder", sc.Root + (sc.FilesOnly ? " (only the files directly inside)" : ""));
            Row("Contents", Plural(sum.Files, "file", "files") + " in " + Plural(Math.Max(0, sc.FolderCount - 1), "folder", "folders") + ", " + Util.FormatSize(sum.Bytes));
            if (sum.Files > 0)
            {
                if (sum.Oldest <= sum.Newest) Row("Last changed", sum.Oldest.ToString("d MMM yyyy") + " to " + sum.Newest.ToString("d MMM yyyy"));
                Row("Biggest file", sum.Largest.RelPath + " (" + Util.FormatSize(sum.Largest.Size) + ")");
            }
            List<string> w = new List<string>();
            if (sc.Errors.Count > 0) w.Add(Plural(sc.Errors.Count, "place", "places") + " couldn't be read - the drive may be damaged there");
            if (sum.LongPaths > 0) w.Add(Plural(sum.LongPaths, "very long path", "very long paths") + " (handled for you)");
            if (sum.OddNames > 0) w.Add(Plural(sum.OddNames, "name", "names") + " Windows can't use (renamed for you)");
            Row("Worth knowing", w.Count > 0 ? string.Join("\n", w) : "Nothing unusual.", sc.Errors.Count > 0);
            DetailsGrid.Visibility = Visibility.Visible;
            Actions.Visibility = sc.Files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TypeChips.Children.Clear();
            int shown = 0;
            foreach (TypeStat ts in Util.TypeStats(sc.Files))
            {
                if (shown++ >= 6) break;
                TypeChips.Children.Add(new TextBlock
                {
                    Style = (Style)MainWindow.Res("MutedText"),
                    FontSize = 13,
                    Text = (ts.Ext.Length > 0 ? ts.Ext : "(no type)") + "  -  " + Plural(ts.Count, "file", "files") + ", " + Util.FormatSize(ts.Bytes)
                });
            }
        }

        // ------------------------------------------------------------ damage check and AI help

        HealthChecker health;
        public bool DamageCheckDone { get { return health != null && health.Done; } }

        public void UpdateAi()
        {
            AiPlanButton.Visibility = Ai.Enabled ? Visibility.Visible : Visibility.Collapsed;
            AiExplainButton.Visibility = Ai.Enabled && health != null && health.Done && health.Problems > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void Damage_Click(object sender, RoutedEventArgs e) { CheckDamage(); }

        public void CheckDamage()
        {
            FolderScanner sc = scanner;
            if (sc == null || !sc.Done || sc.Files.Count == 0) return;
            if (health != null && !health.Done) { health.CancelRequested = true; return; }
            health = new HealthChecker(sc.Files);
            health.Start();
            DamageButton.Content = "Stop checking";
            DamageBar.Visibility = DamageText.Visibility = Visibility.Visible;
            DamageNote.Visibility = Visibility.Collapsed;
            DamageList.Children.Clear();
            healthPoll.Start();
        }

        readonly DispatcherTimer healthPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };

        void UpdateHealth()
        {
            HealthChecker h = health;
            if (h == null) { healthPoll.Stop(); return; }
            DamageBar.Value = h.Total > 0 ? (double)h.Checked / h.Total : 1;
            if (!h.Done) { DamageText.Text = "Checked " + h.Checked.ToString("N0") + " of " + Plural(h.Total, "file", "files") + "..."; return; }
            healthPoll.Stop();
            DamageButton.Content = "Check again";
            DamageBar.Visibility = Visibility.Collapsed;
            DamageText.Foreground = (Brush)MainWindow.Res(h.Problems > 0 ? "DangerBrush" : "SuccessBrush");
            DamageText.Text = h.Problems == 0
                ? "Checked " + Plural(h.Checked, "file", "files") + ": none look damaged."
                : "Checked " + Plural(h.Checked, "file", "files") + ": " + Plural(h.Problems, "looks damaged", "look damaged") + ". These are copied anyway; the rescue saves what it can and explains the rest.";
            int shown = 0;
            foreach (FileEntry f in scanner.Files)
            {
                if (!(f.Health.StartsWith("Damaged") || f.Health == "Unreadable")) continue;
                if (shown++ >= 30) { DamageList.Children.Add(new TextBlock { Text = "...and more.", Style = (Style)MainWindow.Res("MutedText") }); break; }
                StackPanel row = new StackPanel();
                row.Children.Add(new TextBlock { Text = f.RelPath, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(new TextBlock { Text = f.HealthDetail, Style = (Style)MainWindow.Res("MutedText"), FontSize = 12 });
                DamageList.Children.Add(row);
            }
            UpdateAi();
        }

        async void AiPlan_Click(object sender, RoutedEventArgs e) { await AskAiPlan(); }

        public async System.Threading.Tasks.Task AskAiPlan()
        {
            FolderScanner sc = scanner;
            if (sc == null || !sc.Done || sc.Files.Count == 0) { win.Snack("Click a folder's name first and wait for its details.", InfoBarSeverity.Informational); return; }
            DriveEntry dest = AppState.DestFolder.Length > 1 ? Drives.Of(AppState.DestFolder) : Drives.BestDestination(AppState.SourceRoot);
            await Ai.Plan(win, sc, dest != null ? dest.Free : 0);
        }

        async void AiExplain_Click(object sender, RoutedEventArgs e)
        {
            List<string[]> items = new List<string[]>();
            foreach (FileEntry f in scanner.Files)
                if (f.Health.StartsWith("Damaged")) items.Add(new[] { f.Name, Util.FormatSize(f.Size), f.HealthDetail, "Not copied yet", "" });   // no peek: the file is still on the failing drive
            if (items.Count > 0) await Ai.Explain(win, items);
        }

        void Row(string label, string value, bool warn = false)
        {
            int r = DetailsGrid.RowDefinitions.Count;
            DetailsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            TextBlock l = new TextBlock { Text = label, Style = (Style)MainWindow.Res("MutedText") };
            TextBlock v = new TextBlock { Text = value, Style = (Style)MainWindow.Res("BodyText"), Foreground = warn ? (Brush)MainWindow.Res("DangerBrush") : (Brush)MainWindow.Res("InkBrush"), IsTextSelectionEnabled = true };
            Grid.SetRow(l, r); Grid.SetRow(v, r); Grid.SetColumn(v, 1);
            DetailsGrid.Children.Add(l); DetailsGrid.Children.Add(v);
        }
    }

    // Drive card used on steps 1 and 2: a button with the drive's name, free space and a status pill.
    public static class DriveCardFactory
    {
        public static Button Make(DriveEntry d, string note, bool warn, bool selected)
        {
            Grid g = new Grid { RowSpacing = 6, Width = 216 };
            for (int i = 0; i < 4; i++) g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            StackPanel head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(new FontIcon { Glyph = d.Removable ? "" : "", FontSize = 18, Foreground = (Brush)MainWindow.Res("MossBrush") });
            head.Children.Add(new TextBlock { Text = d.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180 });
            g.Children.Add(head);
            TextBlock space = new TextBlock { Text = d.SpaceText, FontSize = 12, Foreground = (Brush)MainWindow.Res("MutedBrush") };
            Grid.SetRow(space, 1); g.Children.Add(space);
            ProgressBar bar = new ProgressBar { Maximum = 1, Value = d.UsedFraction, Height = 4, Foreground = (Brush)MainWindow.Res(d.UsedFraction > 0.9 ? "DangerBrush" : "MossBrush") };
            Grid.SetRow(bar, 2); g.Children.Add(bar);
            if (!string.IsNullOrEmpty(note))
            {
                Border pill = new Border { Style = (Style)MainWindow.Res("Chip"), HorizontalAlignment = HorizontalAlignment.Left, Background = (Brush)MainWindow.Res(warn ? "DangerSoftBrush" : "NeutralSoftBrush") };
                pill.Child = new TextBlock { Text = note, FontSize = 12, Foreground = (Brush)MainWindow.Res(warn ? "DangerBrush" : "MutedBrush") };
                Grid.SetRow(pill, 3); g.Children.Add(pill);
            }
            Button b = new Button
            {
                Style = (Style)MainWindow.Res("BaseButton"),
                Content = g,
                Padding = new Thickness(16, 12, 16, 12),
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 0, 12, 12),
                Width = 252,
                Height = 106,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Top,
                FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                Foreground = (Brush)MainWindow.Res("InkBrush"),
                Background = (Brush)MainWindow.Res(selected ? "SandBrush" : "SurfaceBrush"),
                BorderBrush = (Brush)MainWindow.Res(selected ? "MossBrush" : "LineBrush"),
                BorderThickness = new Thickness(selected ? 2 : 1)
            };
            AutomationProperties(b, d.Title + ", " + d.SpaceText + (note != null ? ", " + note : ""));
            return b;
        }

        static void AutomationProperties(Button b, string name) { Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name); }
    }
}

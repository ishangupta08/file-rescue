using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FileRescue.WinUI
{
    // One row in a results tab.
    public class FileRow
    {
        public string Name { get; set; }
        public string Detail { get; set; }
        public string Size { get; set; }
        public string Chip { get; set; }
        public Brush ChipBg { get; set; }
        public Brush ChipFg { get; set; }
        public string Source { get; set; }
        public FileRecord Record;
    }

    // Step 4: runs the rescue and shows the progress, the drive map and the results.
    public sealed partial class RescuePage : UserControl, IStep
    {
        readonly MainWindow win;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        readonly Queue<KeyValuePair<DateTime, long>> samples = new Queue<KeyValuePair<DateTime, long>>();
        readonly TextBox logBox = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed };
        readonly StringBuilder log = new StringBuilder();
        public bool Handled = true;
        bool choosingShown;
        DateTime lastList = DateTime.MinValue, lastMap = DateTime.MinValue;
        string listSignature = "";
        int lastNotSaved;

        // tab 0..3 = Saved, With problems, Not saved yet, Not saved; 4 = Activity
        static readonly string[] TabNames = { "Saved", "With problems", "Not saved yet", "Not saved", "Activity" };

        public RescuePage(MainWindow w)
        {
            win = w;
            InitializeComponent();
            Tabs.Add(TabNames[0], (Brush)MainWindow.Res("SuccessSoftBrush"), (Brush)MainWindow.Res("SuccessBrush"));
            Tabs.Add(TabNames[1], (Brush)MainWindow.Res("WarningSoftBrush"), (Brush)MainWindow.Res("WarningBrush"));
            Tabs.Add(TabNames[2], (Brush)MainWindow.Res("NeutralSoftBrush"), (Brush)MainWindow.Res("MutedBrush"));
            Tabs.Add(TabNames[3], (Brush)MainWindow.Res("DangerSoftBrush"), (Brush)MainWindow.Res("DangerBrush"));
            Tabs.Add(TabNames[4], (Brush)MainWindow.Res("NeutralSoftBrush"), (Brush)MainWindow.Res("MutedBrush"));
            Tabs.HideBadge(4);
            Tabs.SelectedChanged += i => { listSignature = ""; RefreshList(true); };
            ListArea.Children.Add(logBox);
            Grid.SetRow(logBox, 1);
            timer.Tick += (s, e) => Tick();
            ShowTabInfo();
        }

        public string Title { get { return "Rescue"; } }
        public string Sub { get { return "Check the plan, then start. You can pause or stop at any time and carry on later."; } }
        public string NextText { get { return null; } }
        public string CanLeave() { return null; }
        public string Footer()
        {
            RescueJob j = AppState.Job;
            if (j == null) return "Nothing has been copied yet.";
            if (!j.Finished) return "Your files are copied to " + AppState.DestFolder + " as they're saved.";
            return "Saved to " + j.DestRoot;
        }

        public void OnShow()
        {
            PlanFrom.Text = "From:  " + AppState.SourceSummary;
            PlanTo.Text = "To:  " + AppState.DestFolder;
            ToolTipService.SetToolTip(PlanFrom, AppState.SourceSummary);   // the lines are cut short; hover shows the full path
            ToolTipService.SetToolTip(PlanTo, AppState.DestFolder);
            List<string> how = new List<string>();
            how.Add(AppState.Move ? "Move (originals deleted after a checked copy)" : "Copy (the old drive is only read)");
            if (AppState.TwoPass) how.Add("easy files first, hard files " + (AppState.AutoTryHard ? "tried at the end" : "at the end after you choose"));
            how.Add(AppState.AutoSkipMinutes == 0 ? "never gives up on a file" : "gives up on a file after " + AppState.AutoSkipMinutes + " min of failed reads");
            PlanHow.Text = string.Join("  ·  ", how);
        }

        // ------------------------------------------------------------ start / controls

        async void Start_Click(object sender, RoutedEventArgs e) { await Start(); }

        public async Task Start()
        {
            if (AppState.Busy) return;
            string dest = AppState.DestFolder;
            if (Drives.SameDisk(dest, AppState.SourceRoot) && App.SelfTest == null)
            {
                bool sameLetter = char.ToUpperInvariant(dest[0]) == char.ToUpperInvariant(AppState.SourceRoot[0]);
                if (!await win.Ask("Save onto the old disk?",
                    "You're saving onto " + (sameLetter ? "the same drive you're rescuing from" : Path.GetPathRoot(dest) + ", which is on the same physical disk as the old drive") +
                    ". If that disk fails, the copies could be lost with it, and it adds strain. A different disk is much safer.", "Save there anyway", "Go back", true)) return;
            }
            if (AppState.Move && App.SelfTest == null &&
                !await win.Ask("Move and delete the originals?", "Each original is deleted from the old drive after its copy has been checked. Files with problems are never deleted.\n\nOn a failing drive, Copy is safer: deleting means writing to the old drive. This can't be undone.", "Yes, move and delete originals", "Cancel", true)) return;

            RescueJob j = new RescueJob();
            j.Sources.AddRange(AppState.Sources);
            j.DestRoot = dest;
            j.Move = AppState.Move; j.Verify = AppState.Verify; j.RecoverPartial = AppState.RecoverPartial; j.RepairFormats = AppState.RepairFormats;
            j.FixNames = AppState.FixNames; j.WriteReports = AppState.WriteReports; j.ClearReadOnly = AppState.ClearReadOnly; j.ExistingMode = AppState.ExistingMode;
            j.TwoPass = AppState.TwoPass; j.AutoTryHard = AppState.AutoTryHard; j.AutoSkipMinutes = AppState.AutoSkipMinutes;
            AppState.Job = j;
            Handled = false; choosingShown = false; listSignature = ""; lastNotSaved = 0;
            samples.Clear(); log.Clear(); logBox.Text = "";
            Map.Reset();
            DoneBar.IsOpen = false;
            NowCard.Visibility = Visibility.Visible;
            SetRunning(true);
            j.Start();
            timer.Start();
            win.RefreshFooter();
            MainWindow.SelfLog("Rescue started");
        }

        void SetRunning(bool on)
        {
            Visibility v = on ? Visibility.Visible : Visibility.Collapsed;
            PauseButton.Visibility = SkipButton.Visibility = StopButton.Visibility = v;
            StartButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            if (on) { OpenButton.Visibility = ReportButton.Visibility = NotesButton.Visibility = AiButton.Visibility = Visibility.Collapsed; PauseButton.Content = "Pause"; }
        }

        void Pause_Click(object sender, RoutedEventArgs e)
        {
            RescueJob j = AppState.Job;
            if (j == null || j.Finished) return;
            j.Paused = !j.Paused;
            samples.Clear();
            PauseButton.Content = j.Paused ? "Continue" : "Pause";
            win.Snack(j.Paused ? "Paused. Nothing is read from the old drive until you press Continue." : "Carrying on.", InfoBarSeverity.Informational);
        }

        void Skip_Click(object sender, RoutedEventArgs e) { SkipForTest(); }
        public void SkipForTest()
        {
            RescueJob j = AppState.Job;
            if (j != null && j.SkipCurrent())
            {
                SkipButton.IsEnabled = false;
                win.Snack("Skipping this file. The part already read is kept in \"_Problem Files\". If the drive is mid-read, this can take up to a minute.", InfoBarSeverity.Informational);
            }
        }

        void Stop_Click(object sender, RoutedEventArgs e)
        {
            RescueJob j = AppState.Job;
            if (j == null || j.Finished) return;
            j.RequestStop();
            StatusText.Text = "Stopping... everything already copied stays saved.";
        }

        // AI help: explain the files that had problems in the rescue
        public void UpdateAi()
        {
            RescueJob j = AppState.Job;
            bool any = j != null && j.Finished && (j.Problems + j.Failed + j.SkippedStuck) > 0;
            AiButton.Visibility = Ai.Enabled && any ? Visibility.Visible : Visibility.Collapsed;
        }

        async void Ai_Click(object sender, RoutedEventArgs e) { await AskAiExplain(); }

        public async Task AskAiExplain()
        {
            RescueJob j = AppState.Job;
            if (j == null || !j.Finished) return;
            List<string[]> items = new List<string[]>();
            foreach (FileRecord r in j.Records)
                if (r.IsProblem || r.Abandoned || r.Status == "Failed")
                    items.Add(new[] { Path.GetFileName(r.Source), Util.FormatSize(r.Size), r.Problem, r.Fix, r.IsProblem && r.Dest.Length > 0 ? r.Dest : "" });
            if (items.Count == 0) { win.Snack("No files with problems to explain.", InfoBarSeverity.Informational); return; }
            await Ai.Explain(win, items);
        }

        void Open_Click(object sender, RoutedEventArgs e) { if (AppState.Job != null) Shell("explorer.exe", "\"" + AppState.Job.DestRoot + "\""); }
        void Report_Click(object sender, RoutedEventArgs e) { if (AppState.Job != null && File.Exists(AppState.Job.ReportPath)) Shell(AppState.Job.ReportPath, null); }
        void Notes_Click(object sender, RoutedEventArgs e)
        {
            if (AppState.Job == null || !AppState.Job.Finished) return;
            int n = AppState.Job.WriteProblemReports();
            win.Snack(n + " note(s) saved. Each file with a problem now has a .txt next to it explaining what's missing.", InfoBarSeverity.Success);
        }

        static void Shell(string file, string args)
        {
            try { ProcessStartInfo p = new ProcessStartInfo(file) { UseShellExecute = true }; if (args != null) p.Arguments = args; Process.Start(p); } catch { }
        }

        void FileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            FileRow r = FileList.SelectedItem as FileRow;
            if (r == null || r.Record == null) return;
            FileRecord f = r.Record;
            if (f.ReportFile.Length > 0 && File.Exists(f.ReportFile)) Shell("notepad.exe", "\"" + f.ReportFile + "\"");
            else if (f.Dest.Length > 0 && File.Exists(f.Dest)) Shell("explorer.exe", "/select,\"" + f.Dest + "\"");
        }

        // ------------------------------------------------------------ live updates

        void Tick()
        {
            RescueJob j = AppState.Job;
            if (j == null || Handled) { timer.Stop(); return; }
            FlushLog(j);
            if (j.Phase == "Scanning") { StatusText.Text = j.Paused ? "Paused while looking through the ticked folders." : "Looking through the ticked folders... " + j.Records.Count.ToString("N0") + " files found so far."; NowCard.Visibility = Visibility.Collapsed; }
            else if (j.Phase == "Checking space") StatusText.Text = "Checking there's enough room...";
            else if (j.Phase == "Choosing")
            {
                NowCard.Visibility = Visibility.Collapsed;
                SkipButton.IsEnabled = false;
                StatusText.Text = "First pass done. " + j.HardFiles.ToString("N0") + " hard file(s) are waiting for your choice.";
                if (!choosingShown) { choosingShown = true; ShowHardChoice(j); }
            }
            else if (j.Copying) UpdateCopying(j);
            Counts(j, false);
            if (j.Finished) { Handled = true; timer.Stop(); Complete(j); }
        }

        void UpdateCopying(RescueJob j)
        {
            long total = j.TotalBytes, done = j.DoneBytes;
            string pass = !j.TwoPass ? "Copying. " : j.Pass == 1 ? "Saving the files that read cleanly. " : "Trying the hard files again - these hit damaged spots earlier. ";
            if (j.Paused) { StatusText.Text = "Paused - the old drive is resting. Press Continue when you're ready."; }
            else
            {
                DateTime now = DateTime.UtcNow;
                samples.Enqueue(new KeyValuePair<DateTime, long>(now, done));
                while (samples.Count > 2 && (now - samples.Peek().Key).TotalSeconds > 20) samples.Dequeue();
                KeyValuePair<DateTime, long> first = samples.Peek();
                double secs = (now - first.Key).TotalSeconds;
                string speed = "";
                if (secs > 2)
                {
                    double bps = (done - first.Value) / secs;
                    if (bps > 0) { double left = (total - done) / bps; speed = "  ·  " + Util.FormatSize((long)bps) + "/s  ·  about " + (left < 60 ? "a minute" : left < 3600 ? ((int)(left / 60)) + " min" : (left / 3600).ToString("N1") + " hours") + " left"; }
                    else speed = "  ·  no progress in the last 20 seconds";
                }
                StatusText.Text = pass + j.FilesDone.ToString("N0") + " of " + j.TotalFiles.ToString("N0") + " files  ·  " + Util.FormatSize(done) + " of " + Util.FormatSize(total) + speed;
            }
            // the file being copied now
            string f = j.CurrentFile;
            if (string.IsNullOrEmpty(f)) { NowCard.Visibility = Visibility.Collapsed; return; }
            NowCard.Visibility = Visibility.Visible;
            int sl = f.LastIndexOf('\\');
            long size = j.CurSize, pos = j.CurPos;
            NowName.Text = f.Substring(sl + 1) + "   " + Util.FormatSize(size);
            NowFolder.Text = sl > 0 ? f.Substring(0, sl) : f;
            NowBar.Value = size > 0 ? Math.Min(1, (double)pos / size) : 0;
            NowPct.Text = (size > 0 ? (100.0 * pos / size).ToString("N0") + "%" : "") + "  ·  " + RescueJob.Dur(DateTime.UtcNow - j.CurStartedUtc);
            NowState.Text = j.Paused && !j.SkipPending ? "Paused - nothing is being read." : Friendly(j.CurState);
            if (j.CurFailedReads > 0)
            {
                NowBad.Visibility = Visibility.Visible;
                long left = j.AutoSkipMinutes * 60000L - j.CurBadMs;
                NowBad.Text = Util.FormatSize(j.CurBad) + " couldn't be read so far (" + j.CurFailedReads.ToString("N0") + " failed reads, " + RescueJob.Dur(TimeSpan.FromMilliseconds(j.CurBadMs)) + " lost)." +
                    (j.AutoSkipMinutes > 0 ? (left > 0 ? " Gives up in about " + RescueJob.Dur(TimeSpan.FromMilliseconds(left)) + "." : " Giving up now.") : "");
                NowBar.Foreground = (Brush)MainWindow.Res("DangerBrush");
            }
            else { NowBad.Visibility = Visibility.Collapsed; NowBar.Foreground = (Brush)MainWindow.Res("MossBrush"); }
            SkipButton.IsEnabled = !j.SkipPending;
        }

        static string Friendly(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s == "Reading") return "Reading normally.";
            if (s.StartsWith("Bad sectors")) return "This part of the drive is damaged. Reading slowly and skipping what can't be read.";
            if (s.StartsWith("Second try")) return s.Replace("Second try - ", "Second try, ") + ".";
            if (s.StartsWith("Double-checking")) return "Checking the new copy against the original.";
            if (s.StartsWith("Opening")) return "Opening the file on the old drive.";
            if (s.StartsWith("Checking whether")) return "Checking whether it's already saved.";
            return s;
        }

        void FlushLog(RescueJob j)
        {
            string line; bool any = false;
            while (j.Log.TryDequeue(out line)) { log.AppendLine(line); any = true; }
            if (log.Length > 2000000) log.Remove(0, 1000000);
            if (any && logBox.Visibility == Visibility.Visible) { logBox.Text = log.ToString(); logBox.Select(logBox.Text.Length, 0); }
        }

        // ------------------------------------------------------------ tabs and drive map

        static int TabOf(FileRecord r)
        {
            if (r.NormalDest.Length == 0) return 3;                     // a folder that couldn't be read
            if (!r.Done) return 2;
            if (r.Abandoned) return r.IsProblem ? 1 : 3;
            if (r.Status == "Failed") return 3;
            if (r.IsProblem) return 1;
            return 0;
        }

        void Counts(RescueJob j, bool force)
        {
            if (j.Phase == "Scanning" || j.Phase == "Waiting") return;
            int[] c = new int[4];
            int n = j.Records.Count;
            for (int i = 0; i < n; i++) c[TabOf(j.Records[i])]++;
            for (int i = 0; i < 4; i++) Tabs.SetCount(i, c[i], i == 3 && c[3] > lastNotSaved);
            lastNotSaved = c[3];
            if (force || (DateTime.UtcNow - lastMap).TotalSeconds >= 1) { lastMap = DateTime.UtcNow; UpdateMap(j, false); }
            RefreshList(force);
        }

        // map colours: Light = status */600, Dark = status */300 (Portfolio Theme collection)
        static Color C(uint light, uint dark) { uint v = Theme.Dark ? dark : light; return Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v); }
        static Color Saved { get { return C(0x3B793F, 0xA2CAA2); } }
        static Color There { get { return C(0xA2CAA2, 0x4F6A51); } }
        static Color Problem { get { return C(0xB27423, 0xE0B587); } }
        static Color Lost { get { return C(0xAB413A, 0xF3A79E); } }
        static Color Waiting { get { return C(0xA3ACA6, 0x717C75); } }
        static Color Working { get { return C(0x1E2220, 0xE2E7E1); } }

        // after a light / dark switch: redraw the map in the new colours
        public void Retheme()
        {
            Map.Reset();
            RescueJob j = AppState.Job;
            if (j != null && j.Phase != "Scanning" && j.Phase != "Waiting") UpdateMap(j, false);   // same rule as Counts: the list still grows while it scans
        }

        void UpdateMap(RescueJob j, bool sweep)
        {
            int cells = Map.CellCount, n = j.Records.Count;
            if (cells == 0 || n == 0) return;
            Color[] map = new Color[cells];
            string cur = j.CurrentFile;
            for (int c = 0; c < cells; c++)
            {
                int a = (int)((long)c * n / cells), b = (int)((long)(c + 1) * n / cells);
                if (b <= a) b = Math.Min(n, a + 1);   // fewer files than blocks: each block shows the file at its position
                int worst = 9; bool working = false, any = false;
                for (int i = a; i < b; i++)
                {
                    FileRecord r = j.Records[i];
                    any = true;
                    if (!r.Done && r.Source == cur) working = true;
                    int t = TabOf(r);
                    int rank = t == 3 ? 0 : t == 1 ? 1 : (t == 2 && r.Deferred) ? 2 : t == 2 ? 3 : r.Status == "Already copied" ? 5 : 4;
                    if (rank < worst) worst = rank;
                }
                map[c] = !any ? DriveMap.Track : working ? Working : worst == 0 ? Lost : worst == 1 ? Problem : worst == 2 ? Waiting : worst == 3 ? DriveMap.Track : worst == 4 ? Saved : There;
            }
            Map.Show(map, sweep);
        }

        static readonly string[] TabTitles = { "Saved and checked", "Saved, with problems", "Not saved yet", "Not saved" };
        static readonly string[] TabMessages = {
            "These files are copied to your destination and checked against the original. You can open them now.",
            "These were copied, but part of each file couldn't be read or was repaired. Each one has a .txt note next to it that says what's missing and what you can try.",
            "These are still only on the old drive. Hard files are tried again at the end, carrying on from where they stopped.",
            "These couldn't be copied. The original is still on the old drive: you can try again later, after the drive has rested, or ask a data-recovery service." };
        static readonly InfoBarSeverity[] TabSeverity = { InfoBarSeverity.Success, InfoBarSeverity.Warning, InfoBarSeverity.Informational, InfoBarSeverity.Error };
        static readonly string[] Empty = { "Nothing saved yet. Files appear here as soon as they're copied.", "No problems so far.", "Nothing waiting.", "Nothing lost so far." };

        void ShowTabInfo()
        {
            int t = Tabs.Selected;
            bool logTab = t == 4;
            TabInfo.Visibility = logTab ? Visibility.Collapsed : Visibility.Visible;
            if (!logTab) { TabInfo.Title = TabTitles[t]; TabInfo.Message = TabMessages[t]; TabInfo.Severity = TabSeverity[t]; }
            logBox.Visibility = logTab ? Visibility.Visible : Visibility.Collapsed;
            ListCard.Visibility = logTab ? Visibility.Collapsed : Visibility.Visible;
            if (logTab) { logBox.Text = log.ToString(); logBox.Select(logBox.Text.Length, 0); }
        }

        void RefreshList(bool force)
        {
            ShowTabInfo();
            RescueJob j = AppState.Job;
            int t = Tabs.Selected;
            if (t == 4) return;
            if (j == null || j.Phase == "Scanning" || j.Phase == "Waiting") { FileList.ItemsSource = null; EmptyText.Text = Empty[t]; EmptyText.Visibility = Visibility.Visible; return; }
            if (!force && (DateTime.UtcNow - lastList).TotalSeconds < 2) return;
            lastList = DateTime.UtcNow;
            List<FileRow> rows = new List<FileRow>();
            int n = j.Records.Count, done = 0;
            for (int i = 0; i < n; i++)
            {
                FileRecord r = j.Records[i];
                if (TabOf(r) != t) continue;
                if (r.Done) done++;
                rows.Add(Row(r, t, j));
            }
            string sig = t + ":" + rows.Count + ":" + done + ":" + (t == 2 ? j.CurrentFile : "");
            if (sig == listSignature) return;
            listSignature = sig;
            FileList.ItemsSource = rows;
            EmptyText.Text = Empty[t];
            EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        FileRow Row(FileRecord r, int tab, RescueJob j)
        {
            int sl = r.Source.LastIndexOf('\\');
            FileRow row = new FileRow { Record = r, Source = r.Source, Name = r.NormalDest.Length == 0 ? r.Source : r.Source.Substring(sl + 1), Size = r.NormalDest.Length == 0 ? "" : Util.FormatSize(r.Size) };
            string folder = sl > 0 ? r.Source.Substring(0, sl) : "";
            string why = r.Problem.Length > 0 ? r.Problem.Split(new[] { "; " }, StringSplitOptions.None)[0] : "";
            string[] k = { "SuccessSoftBrush", "SuccessBrush" };
            switch (tab)
            {
                case 0:
                    row.Detail = folder;
                    row.Chip = r.Status == "Already copied" ? "Already there" : r.Status.StartsWith("Moved") ? "Moved" : r.Deferred ? "Saved on 2nd try" : r.NameFixed ? "Saved, renamed" : (j.Verify ? "Checked" : "Copied");
                    break;
                case 1:
                    row.Detail = why;
                    k = new[] { "WarningSoftBrush", "WarningBrush" };
                    row.Chip = r.Abandoned ? "Partly saved" : r.BadBytes > 0 ? "Partly saved" : r.Status == "Repaired" ? "Repaired" : "Damaged";
                    break;
                case 2:
                    row.Detail = folder;
                    k = new[] { "NeutralSoftBrush", "MutedBrush" };
                    row.Chip = r.Source == j.CurrentFile ? "Copying now" : r.Deferred ? "Waiting for 2nd try · " + (r.Size > 0 ? (100 * r.ResumeAt / r.Size) : 0) + "% read" : "In the queue";
                    break;
                default:
                    row.Detail = r.NormalDest.Length == 0 ? "This folder couldn't be opened, so its files couldn't be listed." : why;
                    k = new[] { "DangerSoftBrush", "DangerBrush" };
                    row.Chip = r.NormalDest.Length == 0 ? "Folder unreadable" : r.Abandoned ? (r.Problem.StartsWith("Skipped by you") ? "Skipped by you" : "Gave up") : "Couldn't be read";
                    break;
            }
            row.ChipBg = (Brush)MainWindow.Res(k[0]);
            row.ChipFg = (Brush)MainWindow.Res(k[1]);
            return row;
        }

        public void ShowTab(int i) { Tabs.Select(i); }

        // ------------------------------------------------------------ first pass done: which hard files to try?

        async void ShowHardChoice(RescueJob j)
        {
            List<FileRecord> hard = j.HardList();
            long bytes = 0, read = 0;
            foreach (FileRecord r in hard) { bytes += r.Size; read += r.ResumeAt; }
            ListView lv = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 320 };
            foreach (FileRecord r in hard)
            {
                int sl = r.Source.LastIndexOf('\\');
                Grid g = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 4, 0, 4) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                StackPanel left = new StackPanel();
                left.Children.Add(new TextBlock { Text = r.Source.Substring(sl + 1), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                left.Children.Add(new TextBlock { Text = "Set aside: " + r.DeferReason, FontSize = 12, Foreground = (Brush)MainWindow.Res("MutedBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
                TextBlock right = new TextBlock { Text = Util.FormatSize(r.Size) + "  ·  " + (r.Size > 0 ? (100 * r.ResumeAt / r.Size) : 0) + "% read", FontSize = 12, Foreground = (Brush)MainWindow.Res("MutedBrush"), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(right, 1);
                g.Children.Add(left); g.Children.Add(right);
                ListViewItem it = new ListViewItem { Content = g, Tag = r };
                ToolTipService.SetToolTip(it, r.Source);
                lv.Items.Add(it);
            }
            lv.Loaded += (s, e) => lv.SelectAll();
            StackPanel body = new StackPanel { Spacing = 12, Width = 720 };
            body.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = (j.Copied + j.Skipped + j.Problems).ToString("N0") + " files that read cleanly are already saved. " +
                       (hard.Count == 1 ? "This file (" + Util.FormatSize(bytes) + ") hit" : "These " + hard.Count.ToString("N0") + " files (" + Util.FormatSize(bytes) + ") hit") +
                       " a damaged or very slow spot, so " + (hard.Count == 1 ? "it was" : "they were") + " set aside.\n\nEvery retry strains the drive, so untick anything you don't really need. Ticked files are tried smallest first, carrying on from where they stopped. Unticked files keep what was read (" + Util.FormatSize(read) + ") in \"_Problem Files\"."
            });
            StackPanel tick = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            Button all = new Button { Content = "Tick all", Style = (Style)MainWindow.Res("TertiaryButton") };
            Button none = new Button { Content = "Untick all", Style = (Style)MainWindow.Res("TertiaryButton") };
            all.Click += (s, e) => lv.SelectAll();
            none.Click += (s, e) => lv.SelectedItems.Clear();
            tick.Children.Add(all); tick.Children.Add(none);
            body.Children.Add(tick);
            body.Children.Add(lv);
            ContentDialog d = new ContentDialog
            {
                Title = "First pass done - " + hard.Count.ToString("N0") + " hard file" + (hard.Count == 1 ? "" : "s") + " left",
                Content = body,
                PrimaryButtonText = "Try the ticked files",
                SecondaryButtonText = "Stop here for now",
                DefaultButton = ContentDialogButton.Primary,
                PrimaryButtonStyle = (Style)MainWindow.Res("PrimaryButton"),
                SecondaryButtonStyle = (Style)MainWindow.Res("DestructiveButton")
            };
            d.Resources["ContentDialogMaxWidth"] = 800.0;
            // Esc, or the window's close question, closes the dialog without a choice. Show it again: only "Stop here for now" stops the rescue.
            ContentDialogResult res;
            do { while (win.ClosePending) await System.Threading.Tasks.Task.Delay(200); res = await win.ShowDialog(d); } while (res == ContentDialogResult.None);
            if (res == ContentDialogResult.Primary)
            {
                int n = 0;
                foreach (ListViewItem it in lv.Items) { bool on = lv.SelectedItems.Contains(it) || App.SelfTest != null; ((FileRecord)it.Tag).HardSkip = !on; if (on) n++; }
                j.HardChoiceMade = true;
                win.Snack("Trying " + n + " of " + hard.Count + " hard file(s) again, smallest first.", InfoBarSeverity.Informational);
            }
            else
            {
                j.RequestStop();
                win.Snack("Stopped after the first pass. The hard files keep what was read so far.", InfoBarSeverity.Informational);
            }
        }

        // ------------------------------------------------------------ finished

        async void Complete(RescueJob j)
        {
            FlushLog(j);
            SetRunning(false);
            NowCard.Visibility = Visibility.Collapsed;
            if (j.Phase == "NoSpace")
            {
                StatusText.Text = "Not started - there isn't enough room.";
                await win.Message("Not enough room", "The ticked folders need " + Util.FormatSize(j.NeededBytes) + ", but the destination has only " + Util.FormatSize(j.FreeBytes) + " free.\n\nGo back and untick some folders, or choose a different drive.");
                return;
            }
            if (j.Problems > 0)
            {
                ContentDialog d = new ContentDialog
                {
                    Title = "Files with problems",
                    Content = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Text = j.Problems.ToString("N0") + " files were saved, but part of each couldn't be read or had to be repaired. For now they're in a separate folder, \"_Problem Files\", so they're easy to find.\n\nKeep them there, or put them in their normal places with your other files?" },
                    PrimaryButtonText = "Keep them separate",
                    SecondaryButtonText = "Put them with the other files",
                    DefaultButton = ContentDialogButton.Primary,
                    PrimaryButtonStyle = (Style)MainWindow.Res("PrimaryButton"),
                    SecondaryButtonStyle = (Style)MainWindow.Res("SecondaryButton")
                };
                ContentDialogResult r = await win.ShowDialog(d);
                j.ResolveProblems(r != ContentDialogResult.Secondary);
            }
            bool anyBad = j.Problems + j.Failed + j.SkippedStuck > 0;
            if (anyBad && j.WriteReports) j.WriteProblemReports();
            FlushLog(j);
            Counts(j, true);
            UpdateMap(j, true);   // the one orchestrated moment: the map sweeps in its final colours

            int saved = j.Copied + j.Skipped;
            int notSaved = 0; foreach (FileRecord r in j.Records) if (TabOf(r) == 3) notSaved++;
            if (j.Phase == "Done")
            {
                DoneBar.Severity = !anyBad ? InfoBarSeverity.Success : notSaved > 0 ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
                DoneBar.Title = !anyBad ? "All done - everything was saved." : saved.ToString("N0") + " files saved. " + (j.Problems + j.SkippedStuck + j.Failed).ToString("N0") + " need a look.";
                DoneBar.Message = !anyBad ? "Every file was copied and checked." : "See the tabs below: each file with a problem has a .txt note next to it explaining what's missing.";
                StatusText.Text = "Rescue finished.";
            }
            else if (j.Phase == "Cancelled")
            {
                DoneBar.Severity = InfoBarSeverity.Informational;
                DoneBar.Title = "Rescue stopped. " + saved.ToString("N0") + " files are saved.";
                DoneBar.Message = "Press Start again later to carry on - files already saved are skipped.";
                StatusText.Text = "Stopped.";
            }
            else
            {
                DoneBar.Severity = InfoBarSeverity.Error;
                DoneBar.Title = "The rescue stopped on its own.";
                DoneBar.Message = j.FatalError;
                StatusText.Text = "Stopped.";
            }
            DoneBar.IsOpen = true;
            StartButton.Content = "Run again";
            StartButton.Style = (Style)MainWindow.Res("SecondaryButton");
            OpenButton.Visibility = Visibility.Visible;
            ReportButton.Visibility = File.Exists(j.ReportPath) ? Visibility.Visible : Visibility.Collapsed;
            NotesButton.Visibility = anyBad ? Visibility.Visible : Visibility.Collapsed;
            UpdateAi();
            Tabs.Select(notSaved > 0 ? 3 : (j.Problems + j.SkippedStuck) > 0 ? 1 : 0);
            win.RefreshFooter();
            MainWindow.SelfLog("Finished: " + j.SummaryText());
        }
    }
}

using System;
using System.IO;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FileRescue.WinUI
{
    // Step 2: choose where to save. The page warns when the folder is on the same disk as the source.
    public sealed partial class DestPage : UserControl, IStep
    {
        readonly MainWindow win;
        bool userTyped;
        // background size count of what's ticked
        long measured; int measuredFiles; volatile bool measureDone; volatile int measureRun; string measuredFor = "";
        readonly DispatcherTimer poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };

        public DestPage(MainWindow w)
        {
            win = w;
            InitializeComponent();
            poll.Tick += (s, e) => UpdateSpace();
        }

        public string Title { get { return "Where to save"; } }
        public string Sub { get { return "Pick a healthy drive with enough room. The old drive is never written to."; } }
        public string NextText { get { return "Next"; } }
        public string Footer() { string d = Folder(); return d.Length > 0 ? "Saving into " + d : "Choose where the rescued files should go."; }

        public string CanLeave()
        {
            string d = Folder();
            if (d.Length == 0 || !Path.IsPathRooted(d)) return "Choose the folder where the rescued files should be saved.";
            try { d = Util.NormalizeFolder(d); } catch { return "That folder name isn't valid:\n" + d; }
            if (!Directory.Exists(Path.GetPathRoot(d))) return "Drive " + Path.GetPathRoot(d) + " isn't available.";
            foreach (SourceItem s in AppState.Sources)
                if (!s.FilesOnly && Util.IsInside(d, s.Path)) return "The destination is inside a folder you're rescuing:\n" + s.Path + "\n\nPick a destination outside it.";
            AppState.DestFolder = d;
            return null;
        }

        string Folder() { return (FolderBox.Text ?? "").Trim().Trim('"'); }

        public void SetFolderText(string path) { userTyped = true; FolderBox.Text = path; }

        public void OnShow()
        {
            if (!userTyped && Folder().Length == 0)
            {
                DriveEntry best = Drives.BestDestination(AppState.SourceRoot);
                if (best != null) FolderBox.Text = best.Root + "Rescued files";
            }
            LoadDrives();
            StartMeasure();
            Validate();
        }

        void LoadDrives()
        {
            DriveCards.Children.Clear();
            string cur = Folder();
            foreach (DriveEntry d in Drives.List)
            {
                DriveEntry dd = d;
                string note = null; bool warn = false;
                if (AppState.SourceRoot.Length > 0 && string.Equals(d.Root, Path.GetPathRoot(AppState.SourceRoot), StringComparison.OrdinalIgnoreCase)) { note = "This is the old drive"; warn = true; }
                else if (Drives.SameDisk(d.Root, AppState.SourceRoot)) { note = "Same disk as the old drive - avoid"; warn = true; }
                else if (d.Unhealthy) { note = d.Note; warn = true; }
                bool sel = cur.Length > 1 && char.ToUpperInvariant(cur[0]) == d.Letter[0];
                Button card = DriveCardFactory.Make(d, note, warn, sel);
                card.Click += (s, e) => { userTyped = true; FolderBox.Text = dd.Root + "Rescued files"; };
                DriveCards.Children.Add(card);
            }
        }

        void FolderBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (FolderBox.FocusState != FocusState.Unfocused) userTyped = true;
            LoadDrives();
            Validate();
            UpdateSpace();
            win.RefreshFooter();
        }

        async void Browse_Click(object sender, RoutedEventArgs e)
        {
            Windows.Storage.Pickers.FolderPicker fp = new Windows.Storage.Pickers.FolderPicker();
            fp.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(fp, WinRT.Interop.WindowNative.GetWindowHandle(win));
            Windows.Storage.StorageFolder f = await fp.PickSingleFolderAsync();
            if (f != null) { userTyped = true; FolderBox.Text = f.Path; }
        }

        void Validate()
        {
            string d = Folder();
            PreviewText.Text = d.Length > 0 && AppState.SourceRoot.Length > 0
                ? "Files keep their folders, e.g. " + Path.Combine(d, AppState.SourceRoot.Substring(0, 1) + " drive", "...") : "";
            bool same = d.Length > 1 && Drives.SameDisk(d, AppState.SourceRoot);
            DiskWarning.IsOpen = same;
            DiskWarning.Message = same ? "If the old disk fails, copies saved on it could be lost too, and saving there adds strain. Pick a drive on a different disk." : "";
        }

        // ------------------------------------------------------------ space

        void StartMeasure()
        {
            string key = string.Join("|", AppState.Sources.ConvertAll(s => s.Path + s.FilesOnly));
            if (key == measuredFor) { poll.Start(); return; }
            int run = ++measureRun;   // a newer count stops this one and its numbers are ignored
            measuredFor = key; measured = 0; measuredFiles = 0; measureDone = false;
            System.Collections.Generic.List<SourceItem> items = new System.Collections.Generic.List<SourceItem>(AppState.Sources);
            Thread t = new Thread(() =>
            {
                try
                {
                    foreach (SourceItem it in items)
                        Walker.Walk(it.Path, it.FilesOnly,
                            f => { if (run != measureRun) return; Interlocked.Add(ref measured, f.Size); Interlocked.Increment(ref measuredFiles); },
                            null, null, () => run != measureRun);
                }
                catch { }
                finally { if (run == measureRun) measureDone = true; }
            }) { IsBackground = true };
            t.Start();
            poll.Start();
        }

        void UpdateSpace()
        {
            string d = Folder();
            DriveEntry de = d.Length > 1 ? Drives.Of(d) : null;
            long need = Interlocked.Read(ref measured);
            NeededText.Text = "Needed: " + Util.FormatSize(need) + " in " + measuredFiles.ToString("N0") + " files" + (measureDone ? "" : " (still counting...)");
            if (de == null) { FreeText.Text = ""; SpaceBar.Value = 0; SpaceVerdict.Text = "Choose a drive to check the space."; return; }
            FreeText.Text = "Free on " + de.Letter + ": " + Util.FormatSize(de.Free);
            SpaceBar.Value = de.Free > 0 ? Math.Min(1, (double)need / de.Free) : 1;
            bool fits = need < de.Free - (64L << 20);
            SpaceBar.Foreground = (Brush)MainWindow.Res(fits ? "MossBrush" : "DangerBrush");
            SpaceVerdict.Foreground = (Brush)MainWindow.Res(fits ? "SuccessBrush" : "DangerBrush");
            SpaceVerdict.Text = fits
                ? "It fits. " + Util.FormatSize(de.Free - need) + " will still be free. Files already saved by an earlier rescue are skipped and need no room."
                : "Not enough room on " + de.Letter + ": - untick some folders or pick a bigger drive.";
            if (measureDone) poll.Stop();
        }
    }
}

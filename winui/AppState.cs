using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace FileRescue.WinUI
{
    // What the user has chosen so far, shared by the four steps.
    public static class AppState
    {
        public static string SourceRoot = "";                       // the drive or folder shown in the tree
        public static List<SourceItem> Sources = new List<SourceItem>();   // what's ticked
        public static string SourceSummary = "";                   // "everything in G:\" / "3 folders"
        public static string DestFolder = "";

        // options
        public static bool Move, Verify = true, RecoverPartial = true, RepairFormats = true, FixNames = true, WriteReports = true, ClearReadOnly;
        public static string ExistingMode = "same";
        public static bool TwoPass = true, AutoTryHard;
        public static int AutoSkipMinutes = 5;

        public static RescueJob Job;
        public static bool Busy { get { return Job != null && !Job.Finished; } }
    }

    // One drive letter, with what Windows says about its health and which physical disk it lives on.
    public class DriveEntry
    {
        public DriveInfo Info;
        public string Letter { get { return Info.Name.Substring(0, 1).ToUpperInvariant(); } }
        public string Root { get { return Info.Name; } }
        public string Label = "";
        public string Health = "";
        public uint Disk = uint.MaxValue;
        public long Free, Total;
        public SmartReport Smart;   // what the disk itself reports (SMART), or null before the first answer
        public bool WindowsWarns { get { return Health == "Warning" || Health == "Unhealthy"; } }
        public bool SmartWarns { get { return Smart != null && (Smart.Verdict == "Bad" || Smart.Verdict == "Caution"); } }
        public bool Unhealthy { get { return WindowsWarns || SmartWarns; } }
        // The status line on the drive card: the disk's own warning first, then Windows' warning, then the plain health.
        public string Note { get { return SmartWarns ? Smart.Short : WindowsWarns ? "Windows reports problems" : Smart != null && Smart.Available ? Smart.Short : null; } }
        public bool Removable { get { return Info.DriveType == DriveType.Removable; } }
        public string Title { get { return Letter + ":  " + (Label.Length > 0 ? Label : "Local Disk"); } }
        public string SpaceText { get { return Util.FormatSize(Free) + " free of " + Util.FormatSize(Total); } }
        public double UsedFraction { get { return Total > 0 ? 1.0 - (double)Free / Total : 0; } }
    }

    // The list of drives, with free space and health. It also finds the best place to save.
    public static class Drives
    {
        public static List<DriveEntry> List = new List<DriveEntry>();
        static readonly Dictionary<uint, SmartReport> SmartByDisk = new Dictionary<uint, SmartReport>();

        // Raised (on a background thread) when Windows' health verdicts arrive, a moment after Refresh.
        public static event Action HealthUpdated;
        static int healthRound;

        public static void Refresh()
        {
            List<DriveEntry> l = new List<DriveEntry>();
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || d.DriveType == DriveType.CDRom) continue;
                    DriveEntry e = new DriveEntry { Info = d };
                    try { e.Label = d.VolumeLabel ?? ""; } catch { }
                    try { e.Free = d.AvailableFreeSpace; e.Total = d.TotalSize; } catch { }
                    e.Disk = DiskNumber(char.ToUpperInvariant(d.Name[0]));
                    lock (SmartByDisk) SmartByDisk.TryGetValue(e.Disk, out e.Smart);   // the last known answer, until the new one comes
                    l.Add(e);
                }
                catch { }
            }
            List = l;
            int round = ++healthRound;
            System.Threading.Tasks.Task.Run(() => LoadHealth(l, round));
        }

        // Which physical disk a drive letter lives on, asked straight from Windows (no WMI, no admin rights).
        [StructLayout(LayoutKind.Sequential)]
        struct StorageDeviceNumber { public uint DeviceType, DeviceNumber, PartitionNumber; }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, IntPtr inBuf, uint inSize, out StorageDeviceNumber outBuf, uint outSize, out uint returned, IntPtr overlapped);

        static uint DiskNumber(char letter)
        {
            try
            {
                using (Microsoft.Win32.SafeHandles.SafeFileHandle h = CreateFileW(@"\\.\" + letter + ":", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return uint.MaxValue;
                    StorageDeviceNumber n; uint got;
                    if (DeviceIoControl(h, 0x2D1080, IntPtr.Zero, 0, out n, (uint)Marshal.SizeOf(typeof(StorageDeviceNumber)), out got, IntPtr.Zero)) return n.DeviceNumber;
                }
            }
            catch { }
            return uint.MaxValue;
        }

        // Windows' own health verdict per drive (the "Warning" a failing disk gets), via Get-Volume in a
        // separate PowerShell process - kept out of this process because WMI can bring it down.
        static void LoadHealth(List<DriveEntry> drives, int round)
        {
            // The disks' own health (SMART) is read at the same time, on its own thread.
            List<uint> disks = new List<uint>();
            foreach (DriveEntry d in drives) if (d.Disk != uint.MaxValue && !disks.Contains(d.Disk)) disks.Add(d.Disk);
            SmartScan scan = new SmartScan();
            scan.Start(disks.ToArray());
            DateTime deadline = DateTime.Now.AddSeconds(20);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Get-Volume | Where-Object DriveLetter | ForEach-Object { [string]$_.DriveLetter + '=' + [string]$_.HealthStatus }\"")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using (Process p = Process.Start(psi))
                {
                    // A failing disk can make Get-Volume stop. Wait 20 s at most, then stop the process.
                    System.Threading.Tasks.Task<string> read = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } }
                    string output = read.Wait(1000) ? read.Result : "";
                    foreach (string line in output.Split('\n'))
                    {
                        string[] kv = line.Trim().Split('=');
                        if (kv.Length != 2 || kv[0].Length != 1) continue;
                        foreach (DriveEntry d in drives) if (d.Letter == kv[0].ToUpperInvariant()) d.Health = kv[1].Trim();
                    }
                }
            }
            catch { }
            if (round == healthRound && HealthUpdated != null) HealthUpdated();   // show Windows' verdict now; SMART can take longer
            while (!scan.Done && DateTime.Now < deadline) System.Threading.Thread.Sleep(100);   // a stuck disk gets no more than 20 s
            lock (scan.Reports) foreach (SmartReport r in scan.Reports) Keep(r);
            Apply(drives);
            if (round == healthRound && HealthUpdated != null) HealthUpdated();
        }

        // Saves a report. A full answer (for example from the administrator read) is not replaced by an empty one.
        static void Keep(SmartReport r)
        {
            lock (SmartByDisk)
            {
                SmartReport old;
                SmartByDisk.TryGetValue(r.Disk, out old);
                if (r.Replaces(old)) SmartByDisk[r.Disk] = r;
            }
        }

        static void Apply(List<DriveEntry> drives)
        {
            lock (SmartByDisk) foreach (DriveEntry d in drives) { SmartReport r; if (SmartByDisk.TryGetValue(d.Disk, out r)) d.Smart = r; }
        }

        // Reads SMART from USB disks, which needs administrator rights: starts this app again as an
        // elevated helper (Windows asks the user first). Returns null when it worked, else the reason.
        public static async System.Threading.Tasks.Task<string> ReadSmartAsAdmin(uint[] disks)
        {
            string file = Path.Combine(Path.GetTempPath(), "FileRescue-smart-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Environment.ProcessPath, "--smart \"" + file + "\" " + string.Join(" ", disks)) { UseShellExecute = true, Verb = "runas" };
                using (Process p = Process.Start(psi))
                    await System.Threading.Tasks.Task.Run(() => p.WaitForExit(60000));
            }
            catch (System.ComponentModel.Win32Exception) { return "Administrator rights were not given."; }
            if (!File.Exists(file)) return "The disk did not answer in time.";
            try { foreach (string line in File.ReadAllLines(file)) { SmartReport r = SmartReport.FromLine(line); if (r != null) Keep(r); } }
            finally { try { File.Delete(file); } catch { } }
            Apply(List);
            return null;
        }

        // The physical disks, each with its drive letters, for the Disk health dialog.
        public static SortedDictionary<uint, string> DiskLetters()
        {
            SortedDictionary<uint, string> m = new SortedDictionary<uint, string>();
            foreach (DriveEntry d in List)
                if (d.Disk != uint.MaxValue) m[d.Disk] = m.ContainsKey(d.Disk) ? m[d.Disk] + ", " + d.Letter + ":" : d.Letter + ":";
            return m;
        }

        public static SmartReport SmartOf(uint disk)
        {
            lock (SmartByDisk) { SmartReport r; return SmartByDisk.TryGetValue(disk, out r) ? r : null; }
        }

        public static DriveEntry Of(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            char c = char.ToUpperInvariant(path[0]);
            foreach (DriveEntry d in List) if (d.Letter[0] == c) return d;
            return null;
        }

        // True when two paths are on the same physical disk (e.g. two partitions of the failing drive).
        public static bool SameDisk(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (a.StartsWith(@"\\") || b.StartsWith(@"\\")) return false;   // a network share is never on the local failing disk
            if (char.ToUpperInvariant(a[0]) == char.ToUpperInvariant(b[0])) return true;
            DriveEntry x = Of(a), y = Of(b);
            return x != null && y != null && x.Disk != uint.MaxValue && x.Disk == y.Disk;
        }

        // The healthy drive with the most room that isn't on the source's physical disk.
        public static DriveEntry BestDestination(string source)
        {
            DriveEntry best = null;
            foreach (DriveEntry d in List)
            {
                if (d.Unhealthy || SameDisk(d.Root, source)) continue;
                if (best == null || d.Free > best.Free) best = d;
            }
            return best;
        }
    }
}

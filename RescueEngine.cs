// File Rescue - engine
// Copies files off a failing drive: survives bad sectors, verifies every copy,
// spots damaged files and repairs the simple cases. Fully offline.
// Written for C# 5 so Windows' built-in compiler can build it (no installs).

using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FileRescue
{
    // Windows API calls. They read the disk directly so that a bad sector does not stop the whole file.
    public static class Native
    {
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle h, IntPtr buffer, int count, out int read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPos, int method);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFileSizeEx(SafeFileHandle h, out long size);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll")]
        public static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenThread(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelSynchronousIo(IntPtr thread);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr h);
    }

    // Reads an original file straight from the disk, without Windows' file cache.
    // Through the cache, every small read near a damaged spot makes Windows fetch (and retry) a much
    // larger area around it - that is what makes a failing drive crawl for hours on one file.
    // Falls back to a normal FileStream if the drive doesn't allow direct reads.
    public class SourceReader : IDisposable
    {
        const int Cap = 1 << 20;
        string path;
        SafeFileHandle raw;
        IntPtr mem = IntPtr.Zero;
        FileStream fs;
        public long Length = -1;
        public bool Direct { get { return raw != null; } }

        // Testing only: pretend some spots are unreadable (and slow), without a damaged drive.
        public static Func<string, long, int, bool> SimulateBad;
        public static int SimulateDelayMs = 50;
        public static void SimulateSlowSpots(string nameContains, long after, int delayMs)
        {
            SimulateDelayMs = delayMs;
            SimulateBad = delegate (string p, long pos, int n) { return p.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0 && pos + n > after; };
        }

        public static SourceReader Open(string longPath)
        {
            SourceReader r = new SourceReader();
            r.path = longPath;
            SafeFileHandle h = Native.CreateFileW(longPath, 0x80000000, 7, IntPtr.Zero, 3, 0x20000000, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                h.Dispose();
                if (err == 2) throw new FileNotFoundException("The file was not found", longPath);
                if (err == 3) throw new DirectoryNotFoundException("The folder was not found");
                if (err == 5) throw new UnauthorizedAccessException(new System.ComponentModel.Win32Exception(err).Message);
                if (err != 87 && err != 50) throw new IOException(new System.ComponentModel.Win32Exception(err).Message, unchecked((int)0x80070000) | err);
                r.OpenStream();   // direct reads not supported here
                return r;
            }
            long size;
            r.mem = Native.VirtualAlloc(IntPtr.Zero, (UIntPtr)(uint)Cap, 0x3000, 0x04);
            if (r.mem == IntPtr.Zero || !Native.GetFileSizeEx(h, out size)) { h.Dispose(); r.Dispose(); r = new SourceReader(); r.path = longPath; r.OpenStream(); return r; }
            r.raw = h;
            r.Length = size;
            return r;
        }

        void OpenStream()
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            try { Length = fs.Length; } catch { }
        }

        // Bytes read, 0 at the end of the file, or -1 when the drive couldn't read this spot.
        public int Read(long pos, byte[] b, int count)
        {
            if (SimulateBad != null && SimulateBad(path, pos, count)) { Thread.Sleep(SimulateDelayMs); return -1; }
            if (raw != null)
            {
                long np;
                if ((pos & 4095) == 0 && count <= Cap && Native.SetFilePointerEx(raw, pos, out np, 0))
                {
                    int got;
                    if (Native.ReadFile(raw, mem, (count + 4095) & ~4095, out got, IntPtr.Zero))
                    {
                        if (got > count) got = count;
                        Marshal.Copy(mem, b, 0, got);
                        return got;
                    }
                    int err = Marshal.GetLastWin32Error();
                    if (err == 38) return 0;            // end of file
                    if (err != 87) return -1;           // unreadable spot (or the read was cancelled)
                }
                // this disk wants a different block size - carry on through the normal cache
                raw.Dispose(); raw = null;
                try { OpenStream(); } catch (IOException) { return -1; }
            }
            try
            {
                fs.Position = pos;
                int t = 0;
                while (t < count)
                {
                    int n = fs.Read(b, t, count - t);
                    if (n == 0) break;
                    t += n;
                }
                return t;
            }
            catch (IOException) { return -1; }
        }

        public void Dispose()
        {
            if (raw != null) { raw.Dispose(); raw = null; }
            if (fs != null) { fs.Dispose(); fs = null; }
            if (mem != IntPtr.Zero) { Native.VirtualFree(mem, UIntPtr.Zero, 0x8000); mem = IntPtr.Zero; }
        }
    }

    // Thrown to stop work on one file. The rescue then goes to the next file.
    public class SkipFileException : Exception
    {
        public bool Auto;
        public SkipFileException(bool auto) : base("skipped") { Auto = auto; }
    }

    // First pass: this file hit a bad or slow spot - set it aside for the end.
    public class DeferFileException : Exception
    {
        public DeferFileException(string why) : base(why) { }
    }

    // ------------------------------------------------------------------ data

    // One file found during a scan, with its size, dates and damage-check result.
    public class FileEntry
    {
        public string FullPath = "";
        public string RelPath = "";
        public string Folder = "";
        public string Name = "";
        public string Ext = "";
        public long Size;
        public DateTime Modified, Created, ModifiedUtc, CreatedUtc;
        public FileAttributes Attributes;
        public string Health = "";
        public string HealthDetail = "";
    }

    // One sub-folder shown in the folder tree.
    public class DirInfoLite
    {
        public string Name = "";
        public string FullPath = "";
        public bool Hidden;
    }

    // What a folder holds: its sub-folders and the count and size of its own files.
    public class ChildList
    {
        public List<DirInfoLite> Dirs = new List<DirInfoLite>();
        public int FileCount;
        public long FileBytes;
        public string Error;
    }

    // Totals for a scanned folder: file count, size, dates and unusual names.
    public class Summary
    {
        public int Files, Hidden, SystemFiles, ReadOnly, Empty, LongPaths, OddNames;
        public long Bytes;
        public DateTime Oldest = DateTime.MaxValue;
        public DateTime Newest = DateTime.MinValue;
        public FileEntry Largest;
    }

    // Count and size of the files of one type (one file extension).
    public class TypeStat
    {
        public string Ext = "";
        public int Count;
        public long Bytes;
    }

    // ------------------------------------------------------------------ helpers

    // Small shared helpers: long paths, sizes, names and folder checks.
    public static class Util
    {
        public static bool LongPathsOk = false;
        static readonly Dictionary<string, string> cats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
            "LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9" };

        static Util()
        {
            AddCat("Images", "jpg jpeg jpe jfif png gif bmp tif tiff webp heic heif avif raw cr2 cr3 nef arw dng orf rw2 psd psb svg ico");
            AddCat("Videos", "mp4 mov avi mkv wmv m4v 3gp 3g2 webm flv mts m2ts mpg mpeg vob");
            AddCat("Audio", "mp3 wav flac aac m4a ogg wma opus aiff");
            AddCat("Documents", "pdf doc docx docm dot dotx xls xlsx xlsm xlt xltx ppt pptx pptm pot potx txt rtf odt ods odp csv md epub pages key numbers msg eml pub vsd vsdx mpp");
            AddCat("Archives", "zip rar 7z tar gz tgz bz2 xz iso cab");
            AddCat("3D / CAD", "sldprt sldasm slddrw step stp iges igs stl obj fbx dwg dxf 3mf blend skp bip ksp c4d max 3ds f3d ipt iam x_t sat");
            AddCat("Design", "ai eps indd idml xd fig sketch afdesign afphoto cdr");
            AddCat("Code / data", "py js ts html htm css cs cpp c h java json xml yaml yml ps1 bat cmd sh ipynb sql db sqlite");
            AddCat("Programs", "exe msi dll sys apk appx msix jar");
            AddCat("Fonts", "ttf otf woff woff2");
        }

        static void AddCat(string name, string exts)
        {
            foreach (string e in exts.Split(' ')) cats["." + e] = name;
        }

        public static string Category(string ext)
        {
            string c;
            if (ext != null && cats.TryGetValue(ext, out c)) return c;
            return "Other";
        }

        public static void Init()
        {
            try
            {
                string probe = @"\\?\" + Environment.SystemDirectory + @"\kernel32.dll";
                LongPathsOk = new FileInfo(probe).Length > 0;
            }
            catch { LongPathsOk = false; }
        }

        // "\\?\" lets Windows handle paths longer than 260 characters and odd names.
        public static string Long(string p)
        {
            if (!LongPathsOk || string.IsNullOrEmpty(p)) return p;
            if (p.StartsWith(@"\\?\")) return p;
            if (p.StartsWith(@"\\")) return @"\\?\UNC\" + p.Substring(2);
            return @"\\?\" + p;
        }

        public static string Short(string p)
        {
            if (p == null) return "";
            if (p.StartsWith(@"\\?\UNC\")) return @"\\" + p.Substring(8);
            if (p.StartsWith(@"\\?\")) return p.Substring(4);
            return p;
        }

        public static string FormatSize(long b)
        {
            string[] u = { "bytes", "KB", "MB", "GB", "TB" };
            double v = b;
            int i = 0;
            while (Math.Abs(v) >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            if (i == 0) return b.ToString("N0") + " bytes";
            return v.ToString(Math.Abs(v) >= 100 ? "N0" : "N1") + " " + u[i];
        }

        // Make a file/folder name that Windows accepts everywhere.
        public static string SafeName(string name)
        {
            if (name == null) return "_unnamed";
            StringBuilder sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0) sb.Append('_');
                else sb.Append(c);
            }
            string r = sb.ToString().TrimEnd(' ', '.');
            if (r.Length == 0) r = "_unnamed";
            int dot = r.IndexOf('.');
            string stem = dot >= 0 ? r.Substring(0, dot) : r;
            if (Reserved.Contains(stem.TrimEnd(' '))) r = "_" + r;
            return r;
        }

        public static string SafeRelative(string rel)
        {
            if (string.IsNullOrEmpty(rel)) return "";
            string[] parts = rel.Split('\\');
            for (int i = 0; i < parts.Length; i++) parts[i] = SafeName(parts[i]);
            return string.Join("\\", parts);
        }

        public static bool IsDriveRoot(string p)
        {
            return p != null && p.Length == 3 && p[1] == ':' && p[2] == '\\';
        }

        public static string NormalizeFolder(string p)
        {
            p = Short(p);
            if (p.Length == 2 && p[1] == ':') p += "\\";
            p = Path.GetFullPath(p);
            if (!IsDriveRoot(p)) p = p.TrimEnd('\\');
            return p;
        }

        public static bool IsInside(string child, string parent)
        {
            string c = NormalizeFolder(child).TrimEnd('\\') + "\\";
            string p = NormalizeFolder(parent).TrimEnd('\\') + "\\";
            return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
        }

        public static string DirName(string p)
        {
            int i = p.LastIndexOf('\\');
            if (i <= 0) return p;
            if (i == 2 && p[1] == ':') return p.Substring(0, 3);
            return p.Substring(0, i);
        }

        public static string AttrText(FileAttributes a)
        {
            List<string> s = new List<string>();
            if ((a & FileAttributes.ReadOnly) != 0) s.Add("Read-only");
            if ((a & FileAttributes.Hidden) != 0) s.Add("Hidden");
            if ((a & FileAttributes.System) != 0) s.Add("System");
            if ((a & FileAttributes.Compressed) != 0) s.Add("Compressed");
            if ((a & FileAttributes.Encrypted) != 0) s.Add("Encrypted");
            return string.Join(", ", s.ToArray());
        }

        // Lists the sub-folders of one folder (used to build the tree lazily).
        public static ChildList ListChildren(string path)
        {
            ChildList r = new ChildList();
            bool root = IsDriveRoot(path);
            try
            {
                DirectoryInfo di = new DirectoryInfo(Long(path));
                foreach (FileSystemInfo fi in di.EnumerateFileSystemInfos())
                {
                    try
                    {
                        if ((fi.Attributes & FileAttributes.Directory) != 0)
                        {
                            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (Walker.SkipDirs.Contains(fi.Name)) continue;
                            DirInfoLite d = new DirInfoLite();
                            d.Name = fi.Name;
                            d.FullPath = Short(fi.FullName);
                            d.Hidden = (fi.Attributes & FileAttributes.Hidden) != 0;
                            r.Dirs.Add(d);
                        }
                        else
                        {
                            if (root && Walker.SkipFiles.Contains(fi.Name)) continue;
                            r.FileCount++;
                            r.FileBytes += ((FileInfo)fi).Length;
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex) { r.Error = ex.Message; }
            r.Dirs.Sort(delegate (DirInfoLite a, DirInfoLite b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); });
            return r;
        }

        public static Summary Summarize(List<FileEntry> files)
        {
            Summary s = new Summary();
            DateTime floor = new DateTime(1981, 1, 1);
            foreach (FileEntry f in files)
            {
                s.Files++;
                s.Bytes += f.Size;
                if ((f.Attributes & FileAttributes.Hidden) != 0) s.Hidden++;
                if ((f.Attributes & FileAttributes.System) != 0) s.SystemFiles++;
                if ((f.Attributes & FileAttributes.ReadOnly) != 0) s.ReadOnly++;
                if (f.Size == 0) s.Empty++;
                if (f.FullPath.Length >= 260) s.LongPaths++;
                if (SafeName(f.Name) != f.Name) s.OddNames++;
                if (f.Modified > floor)
                {
                    if (f.Modified < s.Oldest) s.Oldest = f.Modified;
                    if (f.Modified > s.Newest) s.Newest = f.Modified;
                }
                if (s.Largest == null || f.Size > s.Largest.Size) s.Largest = f;
            }
            return s;
        }

        public static List<TypeStat> TypeStats(List<FileEntry> files)
        {
            Dictionary<string, TypeStat> d = new Dictionary<string, TypeStat>(StringComparer.OrdinalIgnoreCase);
            foreach (FileEntry f in files)
            {
                string e = f.Ext.Length > 0 ? f.Ext : "(none)";
                TypeStat t;
                if (!d.TryGetValue(e, out t)) { t = new TypeStat(); t.Ext = e; d[e] = t; }
                t.Count++;
                t.Bytes += f.Size;
            }
            List<TypeStat> list = new List<TypeStat>(d.Values);
            list.Sort(delegate (TypeStat a, TypeStat b) { return b.Bytes.CompareTo(a.Bytes); });
            return list;
        }

        public static void SortFiles(List<FileEntry> files, int col, bool asc)
        {
            FileSorter s = new FileSorter();
            s.Col = col;
            s.Asc = asc;
            files.Sort(s);
        }
    }

    // Sorts the file table by the column that the user clicks. The Health column puts damaged files first.
    public class FileSorter : IComparer<FileEntry>
    {
        public int Col;
        public bool Asc = true;

        static int Rank(string h)
        {
            if (h == "Unreadable") return 0;
            if (h == "Damaged") return 1;
            if (h == "Damaged (fixable)") return 2;
            if (h == "OK") return 3;
            if (h == "Readable") return 4;
            return 5;
        }

        public int Compare(FileEntry a, FileEntry b)
        {
            int r;
            switch (Col)
            {
                case 1: r = string.Compare(a.Folder, b.Folder, StringComparison.CurrentCultureIgnoreCase); break;
                case 2: r = a.Size.CompareTo(b.Size); break;
                case 3: r = string.Compare(a.Ext, b.Ext, StringComparison.OrdinalIgnoreCase); break;
                case 4: r = string.Compare(Util.Category(a.Ext), Util.Category(b.Ext), StringComparison.Ordinal); break;
                case 5: r = a.ModifiedUtc.CompareTo(b.ModifiedUtc); break;
                case 6: r = a.CreatedUtc.CompareTo(b.CreatedUtc); break;
                case 7: r = ((int)a.Attributes).CompareTo((int)b.Attributes); break;
                case 8: r = Rank(a.Health).CompareTo(Rank(b.Health)); break;
                default: r = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); break;
            }
            if (r == 0 && Col != 0) r = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            return Asc ? r : -r;
        }
    }

    // ------------------------------------------------------------------ folder walking

    // Goes through a folder tree. It records folders it cannot open and continues.
    public static class Walker
    {
        public static readonly HashSet<string> SkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "System Volume Information", "$RECYCLE.BIN", "Config.Msi", "$WinREAgent", "$SysReset", "$Windows.~BT", "$Windows.~WS" };
        public static readonly HashSet<string> SkipFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "pagefile.sys", "swapfile.sys", "hiberfil.sys", "DumpStack.log.tmp" };


        // Walks a folder without stopping at unreadable spots: every problem is reported, then skipped.
        public static void Walk(string root, bool filesOnly, Action<FileEntry> onFile, Action<string> onDir,
                                Action<string, string> onError, Func<bool> cancel)
        {
            root = Util.NormalizeFolder(root);
            int rootLen = root.Length;
            Stack<string> stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                if (cancel != null && cancel()) return;
                string dir = stack.Pop();
                if (onDir != null) onDir(dir);
                bool atDriveRoot = Util.IsDriveRoot(dir);
                List<string> subdirs = new List<string>();
                IEnumerator<FileSystemInfo> en;
                try { en = new DirectoryInfo(Util.Long(dir)).EnumerateFileSystemInfos().GetEnumerator(); }
                catch (Exception ex) { if (onError != null) onError(dir, ex.Message); continue; }
                using (en)
                {
                    while (true)
                    {
                        FileSystemInfo fsi;
                        try
                        {
                            if (!en.MoveNext()) break;
                            fsi = en.Current;
                        }
                        catch (Exception ex) { if (onError != null) onError(dir, ex.Message); break; }
                        try
                        {
                            if ((fsi.Attributes & FileAttributes.Directory) != 0)
                            {
                                if (filesOnly) continue;
                                if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                if (SkipDirs.Contains(fsi.Name)) continue;
                                subdirs.Add(Util.Short(fsi.FullName));
                            }
                            else
                            {
                                if (atDriveRoot && SkipFiles.Contains(fsi.Name)) continue;
                                FileInfo fi = (FileInfo)fsi;
                                FileEntry fe = new FileEntry();
                                fe.FullPath = Util.Short(fi.FullName);
                                fe.Name = fi.Name;
                                fe.RelPath = fe.FullPath.Length > rootLen ? fe.FullPath.Substring(rootLen).TrimStart('\\') : fi.Name;
                                int slash = fe.RelPath.LastIndexOf('\\');
                                fe.Folder = slash > 0 ? fe.RelPath.Substring(0, slash) : "";
                                int dot = fi.Name.LastIndexOf('.');
                                fe.Ext = dot > 0 ? fi.Name.Substring(dot).ToLowerInvariant() : "";
                                fe.Size = fi.Length;
                                fe.ModifiedUtc = fi.LastWriteTimeUtc;
                                fe.CreatedUtc = fi.CreationTimeUtc;
                                fe.Modified = fe.ModifiedUtc.ToLocalTime();
                                fe.Created = fe.CreatedUtc.ToLocalTime();
                                fe.Attributes = fi.Attributes;
                                onFile(fe);
                            }
                        }
                        catch (Exception ex) { if (onError != null) onError(Util.Short(fsi.FullName), ex.Message); }
                    }
                }
                for (int i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
            }
        }
    }

    // Reads a folder in the background so the window stays responsive.
    public class FolderScanner
    {
        public string Root;
        public bool FilesOnly;
        public List<FileEntry> Files = new List<FileEntry>();
        public List<string> Errors = new List<string>();
        public volatile int FileCount, FolderCount;
        public volatile bool Done, CancelRequested;

        public FolderScanner(string root, bool filesOnly) { Root = root; FilesOnly = filesOnly; }

        public void Start()
        {
            Thread t = new Thread(delegate ()
            {
                try
                {
                    Walker.Walk(Root, FilesOnly,
                        delegate (FileEntry fe) { Files.Add(fe); FileCount++; },
                        delegate (string d) { FolderCount++; },
                        delegate (string p, string m) { lock (Errors) Errors.Add(p + "   -   " + m); },
                        delegate () { return CancelRequested; });
                }
                catch (Exception ex) { lock (Errors) Errors.Add(Root + "   -   " + ex.Message); }
                finally { Done = true; }
            });
            t.IsBackground = true;
            t.Start();
        }
    }

    // ------------------------------------------------------------------ damage detection

    // Result of a format check: is the file good, damaged, or repairable?
    public class Verdict
    {
        public bool Bad;
        public string Issue = "";
        public bool Repairable;
        public string RepairKind = "";
    }

    // Checks common file types (JPEG, PDF, ZIP, Office and more) for damage. It repairs the simple cases.
    public static class FormatChecker
    {
        static bool Is(string ext, string list) { return (" " + list + " ").Contains(" " + ext + " "); }

        static bool Eq(byte[] h, int off, params byte[] sig)
        {
            if (h == null || h.Length < off + sig.Length) return false;
            for (int i = 0; i < sig.Length; i++) if (h[off + i] != sig[i]) return false;
            return true;
        }

        static bool Asc(byte[] h, int off, string s) { return Eq(h, off, Encoding.ASCII.GetBytes(s)); }

        static int Find(byte[] data, byte[] pat, int start)
        {
            if (data == null) return -1;
            if (start < 0) start = 0;
            for (int i = start; i <= data.Length - pat.Length; i++)
            {
                int j = 0;
                while (j < pat.Length && data[i + j] == pat[j]) j++;
                if (j == pat.Length) return i;
            }
            return -1;
        }

        static int FindAsc(byte[] data, string s, int start) { return Find(data, Encoding.ASCII.GetBytes(s), start); }
        static int Last(byte[] d, int n) { return d.Length - n; }

        static bool AllZero(byte[] d)
        {
            for (int i = 0; i < d.Length; i++) if (d[i] != 0) return false;
            return true;
        }

        // Returns a friendly format name, or null when this type isn't checked.
        static string Inspect(string ext, byte[] head, byte[] tail, out bool headOk, out bool tailOk, out string fix)
        {
            headOk = true; tailOk = true; fix = "";
            if (Is(ext, ".jpg .jpeg .jpe .jfif"))
            {
                headOk = Eq(head, 0, 0xFF, 0xD8, 0xFF);
                tailOk = Find(tail, new byte[] { 0xFF, 0xD9 }, 0) >= 0;
                fix = "jpeg";
                return "JPEG photo";
            }
            if (ext == ".png") { headOk = Eq(head, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A); tailOk = FindAsc(tail, "IEND", Last(tail, 4096)) >= 0; return "PNG image"; }
            if (ext == ".gif") { headOk = Asc(head, 0, "GIF8"); tailOk = Find(tail, new byte[] { 0x3B }, Last(tail, 16)) >= 0; return "GIF image"; }
            if (ext == ".bmp") { headOk = Asc(head, 0, "BM"); return "BMP image"; }
            if (Is(ext, ".tif .tiff")) { headOk = Eq(head, 0, 0x49, 0x49, 0x2A, 0x00) || Eq(head, 0, 0x4D, 0x4D, 0x00, 0x2A); return "TIFF image"; }
            if (ext == ".webp") { headOk = Asc(head, 0, "RIFF") && Asc(head, 8, "WEBP"); return "WebP image"; }
            if (Is(ext, ".psd .psb")) { headOk = Asc(head, 0, "8BPS"); return "Photoshop file"; }
            if (Is(ext, ".mp4 .m4v .m4a .mov .3gp .3g2 .heic .heif .avif"))
            {
                string box = head.Length >= 8 ? Encoding.ASCII.GetString(head, 4, 4) : "";
                headOk = Is(box, "ftyp moov mdat free wide skip pnot uuid");
                return ext == ".heic" || ext == ".heif" || ext == ".avif" ? "HEIC photo" : "video/audio file";
            }
            if (Is(ext, ".mkv .webm")) { headOk = Eq(head, 0, 0x1A, 0x45, 0xDF, 0xA3); return "video file"; }
            if (Is(ext, ".avi .wav")) { headOk = Asc(head, 0, "RIFF"); return ext == ".avi" ? "AVI video" : "WAV audio"; }
            if (ext == ".mp3") { headOk = Asc(head, 0, "ID3") || (head.Length > 1 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0); return "MP3 audio"; }
            if (ext == ".flac") { headOk = Asc(head, 0, "fLaC"); return "FLAC audio"; }
            if (ext == ".ogg") { headOk = Asc(head, 0, "OggS"); return "OGG audio"; }
            if (ext == ".pdf")
            {
                headOk = FindAsc(head, "%PDF", 0) >= 0 && FindAsc(head, "%PDF", 0) < 1024;
                tailOk = FindAsc(tail, "%%EOF", Last(tail, 4096)) >= 0;
                fix = "pdf";
                return "PDF document";
            }
            if (Is(ext, ".zip .docx .xlsx .pptx .docm .xlsm .pptm .dotx .xltx .potx .odt .ods .odp .epub .jar .apk .xd .vsdx .3mf .kmz .cbz .idml .appx .msix"))
            {
                headOk = Asc(head, 0, "PK");
                tailOk = Find(tail, new byte[] { 0x50, 0x4B, 0x05, 0x06 }, 0) >= 0;
                return ext == ".zip" ? "ZIP archive" : "Office/ZIP-based file";
            }
            if (Is(ext, ".doc .xls .ppt .dot .xlt .pot .msg .vsd .pub .mpp .msi"))
            {
                headOk = Eq(head, 0, 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1);
                return "Office file";
            }
            if (ext == ".rtf") { headOk = Asc(head, 0, "{\\rtf"); return "RTF document"; }
            if (ext == ".rar") { headOk = Asc(head, 0, "Rar!"); return "RAR archive"; }
            if (ext == ".7z") { headOk = Eq(head, 0, 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C); return "7-Zip archive"; }
            if (Is(ext, ".gz .tgz")) { headOk = Eq(head, 0, 0x1F, 0x8B); return "GZip archive"; }
            if (Is(ext, ".exe .dll .sys")) { headOk = Asc(head, 0, "MZ"); return "program file"; }
            if (ext == ".ai") { headOk = FindAsc(head, "%PDF", 0) >= 0 || FindAsc(head, "%!PS", 0) >= 0; return "Illustrator file"; }
            if (ext == ".eps") { headOk = Asc(head, 0, "%!PS") || Eq(head, 0, 0xC5, 0xD0, 0xD3, 0xC6); return "EPS file"; }
            if (Is(ext, ".step .stp"))
            {
                headOk = FindAsc(head, "ISO-10303-21", 0) >= 0;
                tailOk = FindAsc(tail, "END-ISO-10303-21", Last(tail, 2048)) >= 0;
                return "STEP CAD file";
            }
            if (ext == ".dwg") { headOk = Asc(head, 0, "AC10"); return "DWG drawing"; }
            if (ext == ".blend") { headOk = Asc(head, 0, "BLENDER"); return "Blender file"; }
            return null;
        }

        public static bool Knows(string ext)
        {
            bool a, b; string f;
            return Inspect((ext ?? "").ToLowerInvariant(), new byte[0], new byte[0], out a, out b, out f) != null;
        }

        public static Verdict Check(string ext, long size, byte[] head, byte[] tail)
        {
            Verdict v = new Verdict();
            ext = (ext ?? "").ToLowerInvariant();
            if (!Knows(ext)) return v;
            if (size == 0) { v.Bad = true; v.Issue = "The file is empty (0 bytes)"; return v; }
            if (head.Length >= 64 && AllZero(head)) { v.Bad = true; v.Issue = "The start of the file is blank (zeroed), so it is damaged"; return v; }
            bool headOk, tailOk; string fix;
            string fmt = Inspect(ext, head, tail, out headOk, out tailOk, out fix);
            if (!headOk)
            {
                v.Bad = true;
                v.Issue = "The contents don't look like a " + fmt + " (damaged, or it is really a different type of file)";
                return v;
            }
            if (!tailOk)
            {
                v.Bad = true;
                v.Issue = "The end of the " + fmt + " is missing (the file is cut short)";
                v.Repairable = fix.Length > 0;
                v.RepairKind = fix;
            }
            return v;
        }

        public static string Repair(string longPath, string kind)
        {
            byte[] add = kind == "jpeg" ? new byte[] { 0xFF, 0xD9 } : Encoding.ASCII.GetBytes("\r\n%%EOF\r\n");
            using (FileStream fs = new FileStream(longPath, FileMode.Append, FileAccess.Write))
                fs.Write(add, 0, add.Length);
            if (kind == "jpeg") return "Added the missing end-of-photo marker so it opens; the bottom of the picture may be grey";
            return "Added the missing end-of-file marker so PDF readers can open it; the last pages may be missing";
        }

        // Reads the first 4 KB and last 64 KB of a file. Returns null when fine, or the error text.
        public static string ReadHeadTail(string longPath, out byte[] head, out byte[] tail)
        {
            head = new byte[0];
            tail = new byte[0];
            try
            {
                using (FileStream fs = new FileStream(longPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
                {
                    long len = fs.Length;
                    head = ReadAt(fs, 0, (int)Math.Min(len, 4096));
                    int tn = (int)Math.Min(len, 65600);
                    tail = ReadAt(fs, len - tn, tn);
                }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        static byte[] ReadAt(FileStream fs, long pos, int n)
        {
            byte[] b = new byte[n];
            fs.Position = pos;
            int t = 0;
            while (t < n)
            {
                int r = fs.Read(b, t, n - t);
                if (r == 0) break;
                t += r;
            }
            if (t < n) Array.Resize(ref b, t);
            return b;
        }
    }

    // Pre-copy health check of the files shown in the details panel.
    public class HealthChecker
    {
        FileEntry[] files;
        public int Total;
        public volatile int Checked, Problems;
        public volatile bool Done, CancelRequested;

        public HealthChecker(List<FileEntry> list) { files = list.ToArray(); Total = files.Length; }

        public void Start()
        {
            Thread t = new Thread(delegate ()
            {
                try
                {
                    foreach (FileEntry fe in files)
                    {
                        if (CancelRequested) break;
                        byte[] h, tl;
                        string err = FormatChecker.ReadHeadTail(Util.Long(fe.FullPath), out h, out tl);
                        if (err != null) { fe.Health = "Unreadable"; fe.HealthDetail = err.Trim(); Problems++; }
                        else
                        {
                            Verdict v = FormatChecker.Check(fe.Ext, fe.Size, h, tl);
                            if (v.Bad) { fe.Health = v.Repairable ? "Damaged (fixable)" : "Damaged"; fe.HealthDetail = v.Issue; Problems++; }
                            else { fe.Health = FormatChecker.Knows(fe.Ext) ? "OK" : "Readable"; fe.HealthDetail = ""; }
                        }
                        Checked++;
                    }
                }
                finally { Done = true; }
            });
            t.IsBackground = true;
            t.Start();
        }
    }

    // ------------------------------------------------------------------ optional AI helpers
    // Nothing in this section runs unless the user turns AI features on.

    // Files of one top-level folder, counted together for the AI summary.
    public class FolderGroup
    {
        public string Name = "";
        public int Files;
        public long Bytes;
        public DateTime Newest = DateTime.MinValue;
        public string TopTypes = "";
        public List<string> Samples = new List<string>();
    }

    // Makes the short text that the AI gets. It never sends file contents without the user seeing them first.
    public static class AiData
    {
        // Summarises a scanned folder by its first-level sub-folders (compact, so it costs few tokens).
        public static List<FolderGroup> GroupByTop(List<FileEntry> files)
        {
            Dictionary<string, FolderGroup> d = new Dictionary<string, FolderGroup>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Dictionary<string, long>> ex = new Dictionary<string, Dictionary<string, long>>(StringComparer.OrdinalIgnoreCase);
            foreach (FileEntry f in files)
            {
                int i = f.RelPath.IndexOf('\\');
                string top = i > 0 ? f.RelPath.Substring(0, i) : "(files directly in this folder)";
                FolderGroup g;
                if (!d.TryGetValue(top, out g)) { g = new FolderGroup(); g.Name = top; d[top] = g; ex[top] = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase); }
                g.Files++;
                g.Bytes += f.Size;
                if (f.Modified > g.Newest) g.Newest = f.Modified;
                if (g.Samples.Count < 8) g.Samples.Add(f.Name);
                string e = f.Ext.Length > 0 ? f.Ext.TrimStart('.') : "none";
                long v; ex[top].TryGetValue(e, out v); ex[top][e] = v + f.Size;
            }
            List<FolderGroup> list = new List<FolderGroup>(d.Values);
            foreach (FolderGroup g in list)
            {
                List<KeyValuePair<string, long>> kv = new List<KeyValuePair<string, long>>(ex[g.Name]);
                kv.Sort(delegate (KeyValuePair<string, long> a, KeyValuePair<string, long> b) { return b.Value.CompareTo(a.Value); });
                List<string> parts = new List<string>();
                for (int i = 0; i < kv.Count && i < 4; i++) parts.Add(kv[i].Key + " " + Util.FormatSize(kv[i].Value));
                g.TopTypes = string.Join(", ", parts.ToArray());
            }
            list.Sort(delegate (FolderGroup a, FolderGroup b) { return b.Bytes.CompareTo(a.Bytes); });
            return list;
        }

        // First bytes as hex plus any readable text near the start - enough for a diagnosis, tiny in tokens.
        public static string[] Peek(string path, int hexBytes, int textChars)
        {
            byte[] h, t;
            string err = FormatChecker.ReadHeadTail(Util.Long(path), out h, out t);
            if (err != null) return new string[] { "", "", err.Trim() };
            StringBuilder hex = new StringBuilder();
            for (int i = 0; i < h.Length && i < hexBytes; i++) hex.Append(h[i].ToString("X2")).Append(i % 2 == 1 ? " " : "");
            // like the classic "strings" tool: keep only runs of 5+ readable characters that contain letters
            StringBuilder txt = new StringBuilder();
            StringBuilder run = new StringBuilder();
            for (int i = 0; i <= h.Length && txt.Length < textChars; i++)
            {
                byte b = i < h.Length ? h[i] : (byte)0;
                if (b >= 32 && b < 127) { run.Append((char)b); continue; }
                if (run.Length >= 5)
                {
                    int letters = 0;
                    foreach (char c in run.ToString()) if (char.IsLetter(c)) letters++;
                    if (letters * 2 >= run.Length)
                    {
                        if (txt.Length > 0) txt.Append(" | ");
                        txt.Append(run.ToString().Trim());
                    }
                }
                run.Length = 0;
            }
            string s = txt.ToString();
            if (s.Length > textChars) s = s.Substring(0, textChars);
            return new string[] { hex.ToString().Trim(), s, "" };
        }
    }

    // One HTTPS request to the Claude API, run in the background so the window never freezes.
    public class AiCall
    {
        public string Url = "", ApiKey = "", Body = "", Beta = "";
        public volatile bool Done;
        public int Status;
        public string Response = "", Error = "";

        public void Start()
        {
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Start();
        }

        static string ReadAll(WebResponse r)
        {
            using (Stream s = r.GetResponseStream())
            using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
                return sr.ReadToEnd();
        }

        void Run()
        {
            try
            {
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
                catch { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(Url);
                        req.Method = "POST";
                        req.ContentType = "application/json";
                        req.Headers["x-api-key"] = ApiKey;
                        req.Headers["anthropic-version"] = "2026-10-21";
                        if (Beta.Length > 0) req.Headers["anthropic-beta"] = Beta;
                        req.Timeout = 600000;
                        req.ReadWriteTimeout = 600000;
                        byte[] b = Encoding.UTF8.GetBytes(Body);
                        req.ContentLength = b.Length;
                        using (Stream s = req.GetRequestStream()) s.Write(b, 0, b.Length);
                        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                        {
                            Status = (int)resp.StatusCode;
                            Response = ReadAll(resp);
                        }
                        Error = "";
                        return;
                    }
                    catch (WebException ex)
                    {
                        HttpWebResponse r = ex.Response as HttpWebResponse;
                        if (r == null) { Error = "Could not reach the Claude API (" + ex.Message + "). Check the internet connection."; return; }
                        Status = (int)r.StatusCode;
                        Response = ReadAll(r);
                        Error = "The Claude API answered with error " + Status;
                        bool retry = Status == 429 || Status == 529 || Status >= 500;
                        if (!retry) return;
                        Thread.Sleep(4000 * (attempt + 1));
                    }
                }
            }
            catch (Exception ex) { Error = ex.Message; }
            finally { Done = true; }
        }
    }

    // ------------------------------------------------------------------ the copy job

    // One ticked item on step 1: a folder, or only the files directly in a folder.
    public class SourceItem
    {
        public string Path;
        public bool FilesOnly;
        public SourceItem(string path, bool filesOnly) { Path = path; FilesOnly = filesOnly; }
    }

    // One file in a rescue: where it comes from, where it goes, and what happened to it.
    public class FileRecord
    {
        public string Source = "", SourceRoot = "", Ext = "";
        public string NormalDest = "", ProblemDest = "", Dest = "";
        public long Size, Counted, BadBytes;
        public DateTime ModifiedUtc, CreatedUtc;
        public FileAttributes Attributes;
        public string Status = "", Problem = "", Fix = "", Hash = "";
        public bool IsProblem, NameFixed, Done, KeptBoth, Abandoned;
        public string ReportFile = "";

        // Two-pass rescue: a file that hits a bad or very slow spot in the first pass is set aside
        // ("hard file") and tried again at the end, carrying on from ResumeAt.
        public volatile bool Deferred;
        public bool HardSkip;            // the user chose not to try it again
        public long ResumeAt;
        public string DeferReason = "";

        // Which list the file belongs in, for the window's file lists.
        public string Group()
        {
            if (!Done) return Deferred ? "Hard files (later)" : "Still to do";
            if (Abandoned) return "Skipped";
            if (Status == "Already copied" || Status.StartsWith("Skipped (already")) return "Already there";
            if (Status == "Failed") return "Could not be saved";
            if (IsProblem) return "Saved with problems";
            return "Copied";
        }
    }

    // Thrown when the old drive disconnects during the rescue.
    public class DriveGoneException : Exception
    {
        public DriveGoneException(string m) : base(m) { }
    }

    // Runs one rescue on a background thread. The window reads its counters and records to show progress.
    public class RescueJob
    {
        public const string ProblemFolderName = "_Problem Files";

        // settings
        public List<SourceItem> Sources = new List<SourceItem>();
        public string DestRoot = "";
        public bool Move, Verify = true, RecoverPartial = true, RepairFormats = true, FixNames = true, SkipExisting = true, ClearReadOnly;

        // live state, read by the window
        // What to do when a file already exists at the destination:
        //   "same"    - skip it when it's an identical copy (resume), otherwise replace it
        //   "skip"    - never touch a file that already exists
        //   "replace" - always copy again over the existing file
        //   "both"    - keep the existing file and save the new copy as "name (2).ext"
        public string ExistingMode = "same";
        public bool WriteReports = true;
        public int ReportsWritten;
        public volatile bool Paused;   // while true the rescue waits and nothing is read from the old drive
        HashSet<string> takenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Give up on a file once unreadable spots have cost this many minutes (0 = never).
        // What was read so far is kept in the problem folder.
        public int AutoSkipMinutes = 5;

        // Two passes: first everything that reads cleanly, then the "hard files" that hit bad or slow spots.
        public bool TwoPass = true;
        public double SlowReadSeconds = 5;     // a single read slower than this sets the file aside too
        public bool AutoTryHard;               // true = don't ask, go straight on to the hard files
        public volatile int Pass = 1, HardFiles;
        public volatile bool HardChoiceMade;
        public string HardListPath = "";
        public bool Copying { get { string p = Phase; return p == "Copying" || p == "Hard files"; } }
        long lastReadMs;
        int notReadyStreak, scanNotReady;
        public volatile int SkippedStuck;       // files skipped by you or automatically
        volatile string skipTarget = "";
        volatile bool inSourceIo;
        IntPtr workerThread = IntPtr.Zero;

        // live details of the file being copied
        public volatile string CurState = "";
        public volatile int CurFailedReads;
        public volatile bool CurDirect;
        long curSize, curPos, curBad, curBadMs, curStartTicks, lastGoodTicks;
        public long CurSize { get { return Interlocked.Read(ref curSize); } }
        public long CurPos { get { return Interlocked.Read(ref curPos); } }
        public long CurBad { get { return Interlocked.Read(ref curBad); } }
        public long CurBadMs { get { return Interlocked.Read(ref curBadMs); } }
        public DateTime CurStartedUtc { get { return new DateTime(Interlocked.Read(ref curStartTicks), DateTimeKind.Utc); } }
        public DateTime LastGoodReadUtc { get { return new DateTime(Interlocked.Read(ref lastGoodTicks), DateTimeKind.Utc); } }

        public volatile bool Finished, CancelRequested;
        public volatile string Phase = "Waiting", CurrentFile = "", FatalError = "";
        public volatile int TotalFiles, FilesDone, Copied, Skipped, Problems, Failed, NamesFixed, Deleted;
        long total, done, needed, free;
        public long TotalBytes { get { return Interlocked.Read(ref total); } }
        public long DoneBytes { get { return Interlocked.Read(ref done); } }
        public long NeededBytes { get { return Interlocked.Read(ref needed); } }
        public long FreeBytes { get { return Interlocked.Read(ref free); } }
        public List<FileRecord> Records = new List<FileRecord>();
        public ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
        public string ReportPath = "", LogPath = "";
        public DateTime StartedAt;

        List<string> fullLog = new List<string>();
        List<string> moveDirs = new List<string>();
        byte[] buf = new byte[1 << 20];
        string destFormat = "";

        void L(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + s;
            Log.Enqueue(line);
            lock (fullLog) fullLog.Add(line);
        }

        public void Start()
        {
            StartedAt = DateTime.Now;
            Thread t = new Thread(RunSafe);
            t.IsBackground = true;
            t.Start();
        }

        public string SummaryText()
        {
            return Copied.ToString("N0") + " copied, " + Skipped.ToString("N0") + " already there, " +
                   Problems.ToString("N0") + " with problems, " + SkippedStuck.ToString("N0") + " skipped (part kept where read), " + Failed.ToString("N0") + " could not be saved";
        }

        // Skip the file being copied now. What was read so far is kept in the problem folder.
        public bool SkipCurrent()
        {
            string f = CurrentFile;
            if (Finished || !Copying || string.IsNullOrEmpty(f)) return false;
            skipTarget = f;
            CurState = "Skipping - waiting for the drive to finish its current read attempt...";
            L("Skip requested for " + f);
            CancelSourceIo();
            return true;
        }

        public bool SkipPending { get { string s = skipTarget; return s.Length > 0 && s == CurrentFile; } }

        // Stop the whole rescue (also interrupts a read the drive is stuck on, where Windows allows it).
        public void RequestStop()
        {
            CancelRequested = true;
            CancelSourceIo();
        }

        void CancelSourceIo()
        {
            IntPtr t = workerThread;
            if (inSourceIo && t != IntPtr.Zero) { try { Native.CancelSynchronousIo(t); } catch { } }
        }

        public static string Dur(TimeSpan t)
        {
            if (t.TotalSeconds < 60) return Math.Max(0, (int)t.TotalSeconds) + " s";
            if (t.TotalMinutes < 60) return (int)t.TotalMinutes + " min " + t.Seconds + " s";
            return (int)t.TotalHours + " h " + t.Minutes + " min";
        }

        // Several lines describing the file being copied right now.
        public string CurrentDetails() { return CurrentDetails(0); }

        public string CurrentDetails(int maxFolderChars)
        {
            string f = CurrentFile;
            if (string.IsNullOrEmpty(f) || !Copying || Finished) return "";
            long size = Interlocked.Read(ref curSize), pos = Interlocked.Read(ref curPos);
            long badB = Interlocked.Read(ref curBad), badMs = Interlocked.Read(ref curBadMs);
            DateTime now = DateTime.UtcNow;
            TimeSpan on = now - new DateTime(Interlocked.Read(ref curStartTicks), DateTimeKind.Utc);
            TimeSpan sinceGood = now - new DateTime(Interlocked.Read(ref lastGoodTicks), DateTimeKind.Utc);
            int slash = f.LastIndexOf('\\');
            StringBuilder sb = new StringBuilder();
            sb.Append("File:        ").Append(f.Substring(slash + 1)).Append("    (").Append(Util.FormatSize(size)).Append(")\r\n");
            string folder = slash > 0 ? f.Substring(0, slash) : f;
            if (maxFolderChars > 10 && folder.Length > maxFolderChars)
                folder = folder.Substring(0, maxFolderChars / 3) + "..." + folder.Substring(folder.Length - (maxFolderChars - maxFolderChars / 3 - 3));
            sb.Append("Folder:      ").Append(folder).Append("\r\n");
            sb.Append("Progress:    ").Append(Util.FormatSize(pos)).Append(" of ").Append(Util.FormatSize(size));
            if (size > 0) sb.Append(" (").Append((100.0 * pos / size).ToString("N0")).Append("%)");
            sb.Append("   -   working on this file for ").Append(Dur(on)).Append("\r\n");
            sb.Append("Doing:       ").Append(Paused && !SkipPending ? "Paused - nothing is being read" : CurState);
            if (CurFailedReads > 0)
            {
                sb.Append("\r\nBad spots:   ").Append(CurFailedReads.ToString("N0")).Append(" failed reads, ")
                  .Append(Util.FormatSize(badB)).Append(" unreadable so far, ").Append(Dur(TimeSpan.FromMilliseconds(badMs)))
                  .Append(" lost waiting on them.\r\n             Last good read ").Append(Dur(sinceGood)).Append(" ago.");
                if (AutoSkipMinutes > 0)
                {
                    long left = AutoSkipMinutes * 60000L - badMs;
                    sb.Append(left > 0 ? " Auto-skip in about " + Dur(TimeSpan.FromMilliseconds(left)) + "." : " Skipping now.");
                }
            }
            return sb.ToString();
        }

        void RunSafe()
        {
            try
            {
                workerThread = Native.OpenThread(0x0001, false, Native.GetCurrentThreadId());   // lets Skip/Stop interrupt a stuck read
            }
            catch { }
            try
            {
                try { Run(); }
                finally
                {
                    // hard files that never got their second try: keep what was read
                    foreach (FileRecord r in HardList())
                    {
                        SavePartial(r, CancelRequested ? "Not tried again (rescue stopped)" : "Not tried again",
                            CancelRequested ? "The rescue was stopped before this file's second try" : "It was set aside for the second pass but not tried again",
                            r.NormalDest + ".rescue-tmp", r.ResumeAt, 0);
                        HardFiles--; FilesDone++;
                    }
                    if (HardListPath.Length > 0) WriteHardList();
                }
                if (Phase == "NoSpace") { }
                else if (CancelRequested) { Phase = "Cancelled"; L("Stopped by you. Press Start again later to continue - finished files will be skipped."); }
                else { Phase = "Done"; L("Finished: " + SummaryText()); }
            }
            catch (Exception ex)
            {
                FatalError = ex.Message;
                Phase = "Stopped";
                L("STOPPED: " + ex.Message);
            }
            finally
            {
                if (Phase != "NoSpace")
                {
                    try { WriteReport(); } catch (Exception ex) { L("Could not save the report: " + ex.Message); }
                }
                IntPtr t = workerThread;
                workerThread = IntPtr.Zero;
                if (t != IntPtr.Zero) Native.CloseHandle(t);
                CurState = "";
                Finished = true;
            }
        }

        string MapDest(string root, bool problem)
        {
            string drive = Path.GetPathRoot(root);
            string label = "";
            try { label = new DriveInfo(drive).VolumeLabel; } catch { }
            string top = Util.SafeName(drive.Substring(0, 1) + " drive" + (label.Length > 0 ? " (" + label + ")" : ""));
            string rest = root.Length > drive.Length ? root.Substring(drive.Length) : "";
            if (FixNames) rest = Util.SafeRelative(rest);
            string b = DestRoot.TrimEnd('\\') + "\\" + (problem ? ProblemFolderName + "\\" : "") + top;
            if (rest.Length > 0) b += "\\" + rest;
            return b;
        }

        static string Unique(string path, HashSet<string> taken)
        {
            if (taken.Add(path)) return path;
            int slash = path.LastIndexOf('\\');
            int dot = path.LastIndexOf('.');
            string stem = dot > slash + 1 ? path.Substring(0, dot) : path;
            string ext = dot > slash + 1 ? path.Substring(dot) : "";
            for (int i = 2; ; i++)
            {
                string p = stem + " (" + i + ")" + ext;
                if (taken.Add(p)) return p;
            }
        }

        static string AddSuffix(string path, string suffix)
        {
            int slash = path.LastIndexOf('\\');
            int dot = path.LastIndexOf('.');
            if (dot > slash + 1) return path.Substring(0, dot) + suffix + path.Substring(dot);
            return path + suffix;
        }

        void Run()
        {
            // ---- 1. list everything that was ticked
            Phase = "Scanning";
            DestRoot = Util.NormalizeFolder(DestRoot);
            Directory.CreateDirectory(Util.Long(DestRoot));
            string destDrive = Path.GetPathRoot(DestRoot);
            try { destFormat = new DriveInfo(destDrive).DriveFormat; } catch { }

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> taken = takenPaths;
            List<string> destDirs = new List<string>();

            foreach (SourceItem src in Sources)
            {
                if (CancelRequested) return;
                string root = Util.NormalizeFolder(src.Path);
                string destBase = MapDest(root, false);
                string probBase = MapDest(root, true);
                string rootCopy = root;
                L("Looking through " + root + (src.FilesOnly ? " (only the files directly inside)" : "") + " ...");
                int before = Records.Count;
                Walker.Walk(root, src.FilesOnly,
                    delegate (FileEntry fe)
                    {
                        scanNotReady = 0;   // the drive answered
                        if (!seen.Add(fe.FullPath)) return;
                        FileRecord r = new FileRecord();
                        r.Source = fe.FullPath;
                        r.SourceRoot = rootCopy;
                        r.Ext = fe.Ext;
                        r.Size = fe.Size;
                        r.ModifiedUtc = fe.ModifiedUtc;
                        r.CreatedUtc = fe.CreatedUtc;
                        r.Attributes = fe.Attributes;
                        string safeRel = FixNames ? Util.SafeRelative(fe.RelPath) : fe.RelPath;
                        r.NameFixed = safeRel != fe.RelPath;
                        string nd = Unique(destBase + "\\" + safeRel, taken);
                        r.NormalDest = nd;
                        r.ProblemDest = probBase + nd.Substring(destBase.Length);
                        Records.Add(r);
                        Interlocked.Add(ref total, fe.Size);
                    },
                    delegate (string d)
                    {
                        string rel = d.Length > rootCopy.Length ? d.Substring(rootCopy.Length).TrimStart('\\') : "";
                        if (FixNames) rel = Util.SafeRelative(rel);
                        destDirs.Add(rel.Length > 0 ? destBase + "\\" + rel : destBase);
                        if (!src.FilesOnly && !Util.IsDriveRoot(d)) moveDirs.Add(d);
                    },
                    delegate (string p, string m)
                    {
                        FileRecord r = new FileRecord();
                        r.Source = p;
                        r.SourceRoot = rootCopy;
                        r.Status = "Failed";
                        r.Problem = "Could not be read: " + m.Trim();
                        r.Done = true;
                        Records.Add(r);
                        Failed++;
                        L("Could not read " + p + " - " + m.Trim());
                        if (m.IndexOf("not ready", StringComparison.OrdinalIgnoreCase) >= 0) scanNotReady++; else scanNotReady = 0;
                    },
                    delegate () { WaitIfPaused(); return CancelRequested || scanNotReady >= 3; });
                if (scanNotReady >= 3)
                    throw new DriveGoneException("The old drive stopped responding while its folders were being listed (Windows: \"the device is not ready\"), so the rescue was paused to spare it. " +
                        "Let it cool down for 15-30 minutes, unplug it and plug it back in, then press Start - files already saved are skipped.");
                L("   found " + (Records.Count - before).ToString("N0") + " files");
            }
            int todo = 0;
            foreach (FileRecord r in Records) if (!r.Done) todo++;
            TotalFiles = todo;

            // ---- 2. make sure it fits
            Phase = "Checking space";
            long need = 0;
            foreach (FileRecord r in Records)
            {
                if (r.Done) continue;
                if (WillSkip(r)) continue;
                need += r.Size;
            }
            needed = need;
            try { free = new DriveInfo(destDrive).AvailableFreeSpace; } catch { free = 0; }
            if (free > 0 && need > free - (64L << 20))
            {
                Phase = "NoSpace";
                L("Not enough space: the ticked folders need " + Util.FormatSize(need) + " but " + destDrive + " has only " + Util.FormatSize(free) + " free.");
                return;
            }
            L("Copying " + TotalFiles.ToString("N0") + " files (" + Util.FormatSize(total) + ") to " + DestRoot);

            // ---- 3. copy
            Phase = "Copying";
            foreach (string d in destDirs)
            {
                try { Directory.CreateDirectory(Util.Long(d)); }
                catch (Exception ex) { L("Could not create folder " + d + " - " + ex.Message); }
            }

            foreach (FileRecord r in Records)
            {
                if (r.Done) continue;
                WaitIfPaused();
                if (CancelRequested) return;
                CurrentFile = r.Source;
                CurState = "Checking whether it's already in the destination";
                Interlocked.Exchange(ref curSize, r.Size);
                Interlocked.Exchange(ref curPos, 0);
                Interlocked.Exchange(ref curStartTicks, DateTime.UtcNow.Ticks);
                CurFailedReads = 0;

                if (WillSkip(r))
                {
                    string numbered = Mode == "both" && !AlreadyThere(r) ? IdenticalNumbered(r) : null;
                    bool identical = numbered != null || AlreadyThere(r);
                    r.Status = identical ? "Already copied" : "Skipped (already exists)";
                    if (!identical) r.Fix = "Not copied - a file with this name was already in the destination, and you chose to skip those";
                    r.Dest = numbered ?? ExistingCopy(r) ?? r.NormalDest;
                    r.Done = true;
                    Skipped++;
                    FilesDone++;
                    Finish(r);
                    continue;
                }
                if (Mode == "both" && ExistingCopy(r) != null)
                {
                    // keep what's there; save this one next to it with a number
                    string nn = NewName(r);
                    r.ProblemDest = Util.DirName(r.ProblemDest) + "\\" + nn.Substring(nn.LastIndexOf('\\') + 1);
                    r.NormalDest = nn;
                    r.KeptBoth = true;
                }
                if (destFormat == "FAT32" && r.Size > 4294967295L)
                {
                    Fail(r, "Too big for a FAT32 drive (4 GB limit). Use an NTFS or exFAT drive for this file.");
                    FilesDone++;
                    continue;
                }
                if (!CopyGuarded(r)) return;
                if (r.Deferred && !r.Done) { HardFiles++; continue; }   // set aside for the second pass
                FilesDone++;
            }
            CurrentFile = "";

            // ---- 4. second pass: the hard files, smallest first (most files back for the least strain)
            List<FileRecord> hard = HardList();
            if (hard.Count > 0 && !CancelRequested)
            {
                WriteHardList();
                L("First pass done. " + hard.Count.ToString("N0") + " hard file(s) (" + Util.FormatSize(HardBytes()) + ") hit bad or slow spots and were set aside - listed in " + HardListPath);
                if (!AutoTryHard)
                {
                    Phase = "Choosing";
                    L("Waiting for you to choose which hard files to try again...");
                    while (!HardChoiceMade && !CancelRequested) Thread.Sleep(200);
                    if (CancelRequested) return;
                }
                Pass = 2;
                Phase = "Hard files";
                hard.Sort(delegate (FileRecord a, FileRecord b) { return a.Size.CompareTo(b.Size); });
                int tryN = 0;
                foreach (FileRecord r in hard) if (!r.HardSkip) tryN++;
                L("Second pass: trying " + tryN.ToString("N0") + " hard file(s) again, smallest first, carrying on from where each one stopped.");
                foreach (FileRecord r in hard)
                {
                    if (r.Done) continue;
                    if (r.HardSkip)
                    {
                        SavePartial(r, "Not tried again", "You chose not to try this file again (to spare the drive)", r.NormalDest + ".rescue-tmp", r.ResumeAt, 0);
                        HardFiles--; FilesDone++;
                        continue;
                    }
                    WaitIfPaused();
                    if (CancelRequested) return;
                    CurrentFile = r.Source;
                    if (!CopyGuarded(r)) return;
                    HardFiles--; FilesDone++;
                }
                CurrentFile = "";
            }

            if (Move && !CancelRequested) RemoveEmptySourceFolders();
        }

        // Copies one file; false means the rescue was stopped.
        bool CopyGuarded(FileRecord r)
        {
            try { CopyOne(r, false); }
            catch (OperationCanceledException) { return false; }
            catch (SkipFileException sk) { SaveSkipped(r, sk.Auto, r.NormalDest + ".rescue-tmp", r.ResumeAt, 0); }
            catch (DriveGoneException) { throw; }
            catch (Exception ex)
            {
                int code = ex.HResult & 0xFFFF;
                if (code == 112 || code == 39) throw new Exception("The destination drive is full.");
                Fail(r, ex.Message);
            }
            if (skipTarget == r.Source) skipTarget = "";
            return true;
        }

        // Files set aside in the first pass that haven't been finished yet.
        public List<FileRecord> HardList()
        {
            List<FileRecord> l = new List<FileRecord>();
            int n = Records.Count;
            for (int i = 0; i < n; i++) { FileRecord r = Records[i]; if (r.Deferred && !r.Done) l.Add(r); }
            return l;
        }

        public long HardBytes()
        {
            long b = 0;
            foreach (FileRecord r in HardList()) b += r.Size;
            return b;
        }

        // "Hard files.txt": what was set aside and why - useful even if the drive dies before the second pass.
        void WriteHardList()
        {
            try
            {
                if (HardListPath.Length == 0) HardListPath = DestRoot.TrimEnd('\\') + "\\Hard files " + StartedAt.ToString("yyyy-MM-dd HH.mm") + ".txt";
                StringBuilder sb = new StringBuilder();
                sb.Append("File Rescue - hard files\r\n").Append(new string('=', 26)).Append("\r\n\r\n");
                sb.Append("These files hit an unreadable or very slow spot on the old drive during the first pass.\r\n");
                sb.Append("They were set aside so everything that reads cleanly could be saved first.\r\n");
                sb.Append("The part read so far is kept; a second try carries on from there.\r\n\r\n");
                foreach (FileRecord r in Records)
                {
                    if (!r.Deferred) continue;
                    sb.Append(r.Source).Append("\r\n");
                    sb.Append("    ").Append(Util.FormatSize(r.Size)).Append(", stopped at ").Append(Util.FormatSize(r.ResumeAt))
                      .Append(" - ").Append(r.DeferReason).Append("\r\n");
                    if (r.Done) sb.Append("    Result: ").Append(r.Status).Append("\r\n");
                    sb.Append("\r\n");
                }
                File.WriteAllText(Util.Long(HardListPath), sb.ToString(), new UTF8Encoding(true));
            }
            catch (Exception ex) { L("Could not write the hard-files list: " + ex.Message); }
        }

        // True when an earlier run already saved this file - in its normal place or the problem folder.
        // (A repaired copy can be a few bytes bigger than the original.)
        bool AlreadyThere(FileRecord r)
        {
            return SameFile(r.NormalDest, r) || SameFile(r.ProblemDest, r);
        }

        static bool SameFile(string path, FileRecord r)
        {
            try
            {
                FileInfo fi = new FileInfo(Util.Long(path));
                if (!fi.Exists) return false;
                long extra = fi.Length - r.Size;
                return extra >= 0 && extra <= 16 && Math.Abs((fi.LastWriteTimeUtc - r.ModifiedUtc).TotalSeconds) < 2.1;
            }
            catch { return false; }
        }

        void Fail(FileRecord r, string why)
        {
            r.Status = "Failed";
            r.Problem = why.Trim();
            r.Done = true;
            Failed++;
            Finish(r);
            L("FAILED   " + r.Source + " - " + r.Problem);
        }

        void Finish(FileRecord r)
        {
            long rest = r.Size - r.Counted;
            if (rest > 0) { Interlocked.Add(ref done, rest); r.Counted = r.Size; }
        }

        void WaitIfPaused() { while (Paused && !CancelRequested && !SkipPending) Thread.Sleep(200); }

        void CheckSkip(FileRecord r)
        {
            if (skipTarget.Length > 0 && skipTarget == r.Source) throw new SkipFileException(false);
            if (AutoSkipMinutes > 0 && Interlocked.Read(ref curBadMs) > AutoSkipMinutes * 60000L) throw new SkipFileException(true);
        }

        // One read from the old drive, timed: slow failed reads are what auto-skip counts.
        int SrcRead(SourceReader s, FileRecord r, long pos, byte[] b, int count)
        {
            CheckCancel();
            CheckSkip(r);
            long t0 = DateTime.UtcNow.Ticks;
            int n;
            inSourceIo = true;
            try { n = s.Read(pos, b, count); }
            finally { inSourceIo = false; }
            long t1 = DateTime.UtcNow.Ticks;
            lastReadMs = (t1 - t0) / 10000;
            if (n >= 0) Interlocked.Exchange(ref lastGoodTicks, t1);
            else
            {
                CheckCancel();          // a read cut short by Stop or Skip is not a bad spot
                CheckSkip(r);
                Interlocked.Add(ref curBadMs, (t1 - t0) / 10000);
                CurFailedReads++;
                CheckSkip(r);
            }
            return n;
        }

        void SaveSkipped(FileRecord r, bool auto, string tmp, long pos, long bad)
        {
            SavePartial(r, auto ? "Skipped (drive stuck)" : "Skipped by you",
                auto ? "Skipped automatically: the old drive spent more than " + AutoSkipMinutes + " min failing to read parts of this file"
                     : "Skipped by you while the old drive was struggling with it",
                tmp, pos, bad);
        }

        // Gives up on a file, keeping whatever was read (in the problem folder).
        void SavePartial(FileRecord r, string label, string why, string tmp, long pos, long bad)
        {
            string tmpL = Util.Long(tmp);
            r.Abandoned = true;
            r.BadBytes = bad;
            bool kept = false, keptOlder = false;
            try { if (pos > new FileInfo(tmpL).Length) pos = 0; } catch { pos = 0; }
            string final = r.ProblemDest;
            string finalL = Util.Long(final);
            long older = 0;
            try { FileInfo of = new FileInfo(finalL); if (of.Exists) older = of.Length; } catch { }
            if (older > 0 && older >= pos)
            {
                // an earlier run already saved more of this file - never swap it for a smaller piece
                r.Dest = final;
                kept = keptOlder = true;
                pos = older;
                bad = 0;
            }
            else if (pos - bad > 0)
            {
                try
                {
                    Directory.CreateDirectory(Util.Long(Util.DirName(final)));
                    PutInPlace(tmpL, finalL);
                    r.Dest = final;
                    kept = true;
                }
                catch (Exception ex) { L("Could not keep the partial copy of " + r.Source + " - " + ex.Message.Trim()); }
            }
            TryDelete(tmpL);
            r.BadBytes = bad;
            if (keptOlder) why = Join(why, "An earlier attempt had already saved more of it, so that copy was kept");
            r.Problem = Join(why, kept
                ? "Only the first " + Util.FormatSize(pos) + " of " + Util.FormatSize(r.Size) + " was read" + (bad > 0 ? " (" + Util.FormatSize(bad) + " of that was unreadable and is blank)" : "")
                : "Nothing usable was read before it was skipped");
            r.Fix = kept ? "Kept the part that was read, in the problem folder - the rest of the file is missing" : "Not saved";
            r.Status = label + (kept ? " - partly saved" : " - not saved");
            r.IsProblem = kept;
            r.Done = true;
            SkippedStuck++;
            Finish(r);
            L("SKIPPED  " + r.Source + " - " + r.Problem);
        }

        // First pass: set this file aside for the end, keeping what was read so far.
        void SetAside(FileRecord r, string why, long pos)
        {
            r.Deferred = true;
            r.ResumeAt = pos;
            r.DeferReason = why;
            r.Status = "Set aside for the end";
            L("LATER    " + r.Source + " - " + why + " (read " + Util.FormatSize(pos) + " of " + Util.FormatSize(r.Size) + " so far)");
        }

        void CheckCancel() { WaitIfPaused(); if (CancelRequested) throw new OperationCanceledException(); }

        string Mode { get { return ExistingMode == "same" && !SkipExisting ? "replace" : ExistingMode; } }

        static bool Exists(string p)
        {
            try { return !string.IsNullOrEmpty(p) && File.Exists(Util.Long(p)); } catch { return false; }
        }

        string ExistingCopy(FileRecord r)
        {
            if (Exists(r.NormalDest)) return r.NormalDest;
            if (Exists(r.ProblemDest)) return r.ProblemDest;
            return null;
        }

        bool WillSkip(FileRecord r)
        {
            string m = Mode;
            if (m == "skip") return ExistingCopy(r) != null;
            if (m == "replace") return false;
            if (AlreadyThere(r)) return true;   // "same" and "both": an identical copy is never duplicated
            return m == "both" && IdenticalNumbered(r) != null;
        }

        // For "keep both": an earlier run may already have saved this exact file as "name (2).ext".
        string IdenticalNumbered(FileRecord r)
        {
            string p = r.NormalDest;
            int slash = p.LastIndexOf('\\'), dot = p.LastIndexOf('.');
            string stem = dot > slash + 1 ? p.Substring(0, dot) : p;
            string ext = dot > slash + 1 ? p.Substring(dot) : "";
            string probDir = Util.DirName(r.ProblemDest);
            for (int i = 2; i < 1000; i++)
            {
                string c = stem + " (" + i + ")" + ext;
                string pc = probDir + "\\" + c.Substring(c.LastIndexOf('\\') + 1);
                bool e1 = Exists(c), e2 = Exists(pc);
                if (!e1 && !e2) return null;
                if (e1 && SameFile(c, r)) return c;
                if (e2 && SameFile(pc, r)) return pc;
            }
            return null;
        }

        string NewName(FileRecord r)
        {
            string p = r.NormalDest;
            int slash = p.LastIndexOf('\\'), dot = p.LastIndexOf('.');
            string stem = dot > slash + 1 ? p.Substring(0, dot) : p;
            string ext = dot > slash + 1 ? p.Substring(dot) : "";
            string probDir = Util.DirName(r.ProblemDest);
            for (int i = 2; ; i++)
            {
                string c = stem + " (" + i + ")" + ext;
                string pc = probDir + "\\" + c.Substring(c.LastIndexOf('\\') + 1);
                if (!Exists(c) && !Exists(pc) && takenPaths.Add(c)) return c;
            }
        }

        void CheckDrive(string root)
        {
            string drive = Path.GetPathRoot(root);
            if (!Directory.Exists(Util.Long(drive)))
                throw new DriveGoneException("The old drive (" + drive + ") stopped responding or was unplugged. Plug it back in and press Start again - files already copied will be skipped.");
        }

        void Put(FileStream dst, HashAlgorithm sha, FileRecord r, byte[] b, int n, ref bool allZero)
        {
            dst.Write(b, 0, n);
            sha.TransformBlock(b, 0, n, null, 0);
            if (allZero)
            {
                for (int i = 0; i < n; i++) if (b[i] != 0) { allZero = false; break; }
            }
            Interlocked.Add(ref done, n);
            Interlocked.Add(ref curPos, n);
            r.Counted += n;
        }

        static string Hex(byte[] h)
        {
            StringBuilder sb = new StringBuilder(h.Length * 2);
            foreach (byte x in h) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        static string HashFile(string longPath)
        {
            using (FileStream fs = new FileStream(longPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (SHA256 sha = SHA256.Create())
                return Hex(sha.ComputeHash(fs));
        }

        static string Join(string a, string b) { return a.Length == 0 ? b : a + "; " + b; }

        static void TryDelete(string longPath)
        {
            try { if (File.Exists(longPath)) { File.SetAttributes(longPath, FileAttributes.Normal); File.Delete(longPath); } } catch { }
        }

        // Puts the finished temp file at its final path.
        // If a file is already there, the old file moves aside first. If the move fails, the old file goes back.
        // Thus a failure never removes the old copy.
        static void PutInPlace(string tmpL, string finalL)
        {
            if (!File.Exists(finalL)) { File.Move(tmpL, finalL); return; }
            string old = finalL + ".rescue-old-" + Guid.NewGuid().ToString("N");   // a name no real file has
            TryDelete(old);
            File.SetAttributes(finalL, FileAttributes.Normal);
            File.Move(finalL, old);
            try { File.Move(tmpL, finalL); }
            catch { File.Move(old, finalL); throw; }
            TryDelete(old);
        }

        void CopyOne(FileRecord r, bool isRetry)
        {
            CheckCancel();
            string tmp = r.NormalDest + ".rescue-tmp";
            string tmpL = Util.Long(tmp);
            Directory.CreateDirectory(Util.Long(Util.DirName(r.NormalDest)));

            long startTicks = DateTime.UtcNow.Ticks;
            Interlocked.Exchange(ref curSize, r.Size);
            Interlocked.Exchange(ref curPos, 0);
            Interlocked.Exchange(ref curBad, 0);
            Interlocked.Exchange(ref curBadMs, 0);
            Interlocked.Exchange(ref curStartTicks, startTicks);
            Interlocked.Exchange(ref lastGoodTicks, startTicks);
            CurFailedReads = 0;
            CurState = "Opening the file on the old drive...";
            bool firstPass = TwoPass && Pass == 1;
            if (r.Deferred) r.Status = "";

            // second pass: carry on from where the first pass stopped, if that part is still there
            long resumeAt = 0;
            if (r.Deferred && r.ResumeAt > 0)
            {
                try { if (new FileInfo(tmpL).Length >= r.ResumeAt) resumeAt = r.ResumeAt; } catch { }
            }
            if (resumeAt == 0 && r.Counted > 0) { Interlocked.Add(ref done, -r.Counted); r.Counted = 0; }
            r.ResumeAt = resumeAt;

            // open the original (one retry - damaged drives sometimes answer the second time)
            SourceReader src = null;
            for (int attempt = 0; attempt < 2 && src == null; attempt++)
            {
                try
                {
                    inSourceIo = true;
                    try { src = SourceReader.Open(Util.Long(r.Source)); }
                    finally { inSourceIo = false; }
                }
                catch (FileNotFoundException) { CheckDrive(r.SourceRoot); Fail(r, "The file disappeared from the old drive"); return; }
                catch (DirectoryNotFoundException) { CheckDrive(r.SourceRoot); Fail(r, "The file's folder disappeared from the old drive"); return; }
                catch (UnauthorizedAccessException ex) { Fail(r, "Windows denied access (" + ex.Message.Trim() + ")"); return; }
                catch (IOException ex)
                {
                    if (CancelRequested) throw new OperationCanceledException();
                    if (SkipPending) throw new SkipFileException(false);
                    if ((ex.HResult & 0xFFFF) == 21 || ex.Message.IndexOf("not ready", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // "device not ready": the whole drive has stopped answering, not just one bad spot
                        if (++notReadyStreak >= 3)
                            throw new DriveGoneException("The old drive stopped responding (Windows: \"the device is not ready\") on " + notReadyStreak +
                                " files in a row, so the rescue was paused to spare it. Let it cool down for 15-30 minutes, unplug it and plug it back in, then press Start - files already saved are skipped.");
                    }
                    if (firstPass) { SetAside(r, "couldn't be opened (" + ex.Message.Trim() + ")", resumeAt); return; }
                    if (attempt == 1)
                    {
                        CheckDrive(r.SourceRoot);
                        Fail(r, "Could not open the file - the drive may be damaged at this spot (" + ex.Message.Trim() + ")");
                        return;
                    }
                    Thread.Sleep(300);
                }
            }

            notReadyStreak = 0;   // the drive answered
            long bad = 0, len = r.Size, pos = 0;
            bool allZero = true, loggedBad = false;
            int streak = 0;     // unreadable blocks in a row
            string hash;
            CurDirect = src.Direct;
            CurState = resumeAt > 0 ? "Second try - carrying on from " + Util.FormatSize(resumeAt) : "Reading";
            try
            {
                using (src)   // closed whatever happens below, even if the temp file can't be opened
                using (SHA256 sha = SHA256.Create())
                {
                    FileStream dst;
                    if (resumeAt > 0)
                    {
                        // fingerprint the part we already have (read from the healthy drive), then append
                        dst = new FileStream(tmpL, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16);
                        try
                        {
                            long p = 0;
                            while (p < resumeAt)
                            {
                                int k = dst.Read(buf, 0, (int)Math.Min(buf.Length, resumeAt - p));
                                if (k <= 0) break;
                                sha.TransformBlock(buf, 0, k, null, 0);
                                if (allZero) for (int i = 0; i < k; i++) if (buf[i] != 0) { allZero = false; break; }
                                p += k;
                            }
                            dst.SetLength(resumeAt);
                            dst.Position = resumeAt;
                        }
                        catch { dst.Dispose(); throw; }
                        pos = resumeAt;
                        Interlocked.Exchange(ref curPos, resumeAt);
                    }
                    else dst = new FileStream(tmpL, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                    using (dst)
                    {
                        if (src.Length >= 0) len = src.Length;
                        Interlocked.Exchange(ref curSize, len);
                        while (pos < len)
                        {
                            int want = (int)Math.Min(buf.Length, len - pos);
                            if (streak == 0)
                            {
                                int n = SrcRead(src, r, pos, buf, want);
                                if (n > 0)
                                {
                                    Put(dst, sha, r, buf, n, ref allZero);
                                    pos += n;
                                    if (n < want) len = pos;   // file ended early
                                    // first pass: a very slow read means a weak area - leave the rest for later
                                    if (firstPass && pos < len && lastReadMs > SlowReadSeconds * 1000)
                                        throw new DeferFileException("very slow to read (" + (lastReadMs / 1000.0).ToString("N1") + " s for one block)");
                                    continue;
                                }
                                if (n == 0) { len = pos; break; }
                                if (firstPass) throw new DeferFileException(pos == 0 ? "unreadable spot at the start of the file" : "unreadable spot after the first " + Util.FormatSize(pos));
                            }

                            // read error: go slowly, 4 KB at a time, and blank out what can't be read.
                            // Inside a bad area the steps grow (4 KB, 8 KB ... 1 MB) so the drive isn't
                            // asked to retry thousands of dead blocks one by one.
                            CheckDrive(r.SourceRoot);
                            if (!RecoverPartial)
                                throw new IOException("Read error at byte " + pos.ToString("N0") + " (bad sector). Turn on 'Rescue readable parts' to save the rest.");
                            if (!loggedBad) { L("Bad sectors in " + r.Source + " - saving what can be read..."); loggedBad = true; }
                            CurState = "Bad sectors here - reading carefully and skipping past dead spots";
                            long end = pos + want;
                            while (pos < end)
                            {
                                int bw = (int)Math.Min(4096, end - pos);
                                int m = SrcRead(src, r, pos, buf, bw);
                                if (m > 0)
                                {
                                    Put(dst, sha, r, buf, m, ref allZero);
                                    pos += m;
                                    streak = 0;
                                    if (m < bw) { end = pos; len = pos; }
                                }
                                else if (m == 0) { end = pos; len = pos; }
                                else
                                {
                                    int fill = (int)Math.Min(4096L << Math.Min(streak, 8), end - pos);
                                    Array.Clear(buf, 0, fill);
                                    Put(dst, sha, r, buf, fill, ref allZero);
                                    bad += fill;
                                    pos += fill;
                                    streak++;
                                    Interlocked.Exchange(ref curBad, bad);
                                }
                            }
                            if (streak == 0) CurState = "Reading";
                        }
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        hash = Hex(sha.Hash);
                        dst.Flush(true);
                    }
                }
            }
            catch (Exception ex)
            {
                if (ex is DeferFileException) { SetAside(r, ex.Message, pos); return; }   // the part read stays in the temp file
                SkipFileException sk = ex as SkipFileException;
                if (sk == null && ex is IOException && SkipPending) sk = new SkipFileException(false);
                if (sk != null) { SaveSkipped(r, sk.Auto, tmp, pos, bad); return; }
                bool stopping = ex is OperationCanceledException || (ex is IOException && CancelRequested);
                if (stopping && r.Deferred) { r.ResumeAt = pos; throw new OperationCanceledException(); }   // keep the part read
                TryDelete(tmpL);
                if (stopping) throw new OperationCanceledException();
                throw;
            }
            CurState = Verify ? "Double-checking the new copy" : "Checking the file";

            r.Hash = hash;
            r.BadBytes = bad;

            if (len > 0 && bad >= len)
            {
                TryDelete(tmpL);
                Fail(r, "No part of the file could be read (bad sectors)");
                return;
            }

            // verify: re-read the new copy (from the healthy drive) and compare fingerprints
            if (Verify)
            {
                string h2 = HashFile(tmpL);
                if (h2 != hash)
                {
                    TryDelete(tmpL);
                    if (!isRetry)
                    {
                        L("The copy of " + r.Source + " didn't match - copying it again");
                        Interlocked.Add(ref done, -r.Counted);
                        r.Counted = 0;
                        CopyOne(r, true);
                        return;
                    }
                    Fail(r, "The copy didn't match the original twice - the destination drive may have a problem");
                    return;
                }
            }

            // look for damage and fix what can be fixed
            if (bad > 0)
            {
                r.IsProblem = true;
                r.Status = "Partly recovered";
                r.Problem = Join(r.Problem, Util.FormatSize(bad) + " of " + Util.FormatSize(len) + " could not be read (bad sectors)");
                r.Fix = Join(r.Fix, "Saved all readable parts; the unreadable parts were filled with blanks");
            }
            if (allZero && len >= 4096 && bad == 0)
            {
                r.IsProblem = true;
                r.Status = "Damaged";
                r.Problem = Join(r.Problem, "The whole file is blank (all zeros) - its contents were already lost on the old drive");
                r.Fix = Join(r.Fix, "Nothing can bring it back offline");
            }
            else
            {
                byte[] h, t;
                if (FormatChecker.ReadHeadTail(tmpL, out h, out t) == null)
                {
                    Verdict v = FormatChecker.Check(r.Ext, len, h, t);
                    if (v.Bad)
                    {
                        r.IsProblem = true;
                        r.Problem = Join(r.Problem, v.Issue);
                        if (v.Repairable && RepairFormats)
                        {
                            r.Fix = Join(r.Fix, FormatChecker.Repair(tmpL, v.RepairKind));
                            if (r.Status.Length == 0) r.Status = "Repaired";
                        }
                        else
                        {
                            if (r.Status.Length == 0) r.Status = "Damaged";
                            r.Fix = Join(r.Fix, "Can't be fixed automatically - try opening it in its own app, which may offer to repair it");
                        }
                    }
                }
            }
            if (r.NameFixed)
            {
                r.Fix = Join(r.Fix, "Renamed - the original name had characters Windows can't use");
                NamesFixed++;
            }

            // put it in place
            string final = r.IsProblem ? r.ProblemDest : r.NormalDest;
            string finalL = Util.Long(final);
            Directory.CreateDirectory(Util.Long(Util.DirName(final)));
            PutInPlace(tmpL, finalL);
            r.Dest = final;
            try
            {
                File.SetCreationTimeUtc(finalL, r.CreatedUtc);
                File.SetLastWriteTimeUtc(finalL, r.ModifiedUtc);
                FileAttributes a = r.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
                if (ClearReadOnly) a &= ~FileAttributes.ReadOnly;
                if (a == 0) a = FileAttributes.Normal;
                File.SetAttributes(finalL, a);
            }
            catch { }

            Finish(r);
            r.Done = true;
            if (r.IsProblem)
            {
                Problems++;
                L("PROBLEM  " + r.Source + " - " + r.Problem);
            }
            else
            {
                if (r.Status.Length == 0) r.Status = r.KeptBoth ? "Copied (saved as a new copy)" : r.NameFixed ? "Copied (renamed)" : r.Deferred ? "Copied (on the second try)" : "Copied";
                Copied++;
            }

            if (Move)
            {
                if (r.IsProblem) L("   kept the original of " + r.Source + " because the copy has problems");
                else
                {
                    try
                    {
                        string sl = Util.Long(r.Source);
                        File.SetAttributes(sl, FileAttributes.Normal);
                        File.Delete(sl);
                        Deleted++;
                        r.Status = "Moved" + (r.NameFixed ? " (renamed)" : "");
                    }
                    catch (Exception ex) { L("Copied, but could not delete the original " + r.Source + " - " + ex.Message.Trim()); }
                }
            }
        }

        void RemoveEmptySourceFolders()
        {
            moveDirs.Sort(delegate (string a, string b) { return b.Length.CompareTo(a.Length); });
            foreach (string d in moveDirs)
            {
                try
                {
                    string dl = Util.Long(d);
                    bool empty;
                    using (IEnumerator<string> e = Directory.EnumerateFileSystemEntries(dl).GetEnumerator()) empty = !e.MoveNext();
                    if (empty) Directory.Delete(dl);
                }
                catch { }
            }
        }

        static void RemoveEmptyTree(string dir)
        {
            try
            {
                string dl = Util.Long(dir);
                if (!Directory.Exists(dl)) return;
                foreach (string sub in Directory.GetDirectories(dl)) RemoveEmptyTree(Util.Short(sub));
                if (Directory.GetFileSystemEntries(dl).Length == 0) Directory.Delete(dl);
            }
            catch { }
        }

        // Called after the user decides where damaged files should live.
        public int ResolveProblems(bool keepSeparate)
        {
            int moved = 0;
            string probRoot = DestRoot.TrimEnd('\\') + "\\" + ProblemFolderName;
            if (!keepSeparate)
            {
                foreach (FileRecord r in Records)
                {
                    if (!r.IsProblem || r.Dest.Length == 0 || r.Dest != r.ProblemDest) continue;
                    try
                    {
                        string target = r.NormalDest;
                        if (File.Exists(Util.Long(target))) target = AddSuffix(target, " (damaged copy)");
                        Directory.CreateDirectory(Util.Long(Util.DirName(target)));
                        File.Move(Util.Long(r.Dest), Util.Long(target));
                        r.Dest = target;
                        moved++;
                    }
                    catch (Exception ex) { L("Could not move " + r.Dest + " - " + ex.Message.Trim()); }
                }
                RemoveEmptyTree(probRoot);
                L("Put " + moved.ToString("N0") + " files with problems back with the other files.");
            }
            else
            {
                try
                {
                    File.WriteAllText(Util.Long(probRoot + "\\READ ME.txt"),
                        "The files in this folder had problems while they were being rescued from the old drive.\r\n" +
                        "Everything that could be read was saved, but these files may be incomplete or may not open.\r\n\r\n" +
                        "The rescue report (the .csv file next to this folder) says what was wrong with each file and what was done.\r\n" +
                        "Tip: open each file in the app it belongs to - Word, Excel, Photoshop and others can often repair their own files.\r\n",
                        new UTF8Encoding(true));
                }
                catch { }
                L("Kept the files with problems separate, in " + probRoot);
            }
            try { WriteReport(); } catch (Exception ex) { L("Could not update the report: " + ex.Message); }
            return moved;
        }

        // Writes "<file>.PROBLEM.txt" next to every damaged copy, and "<file>.NOT SAVED.txt" where a failed
        // file would have gone. Folders that couldn't be read are listed in "Unreadable folders.txt".
        public int WriteProblemReports()
        {
            int n = 0;
            StringBuilder folders = new StringBuilder();
            foreach (FileRecord r in Records)
            {
                if (!(r.IsProblem || r.Abandoned || r.Status == "Failed")) continue;
                try
                {
                    if (r.NormalDest.Length == 0)
                    {
                        folders.AppendLine(r.Source + "\r\n    " + r.Problem + "\r\n");
                        continue;
                    }
                    bool saved = r.Dest.Length > 0 && Exists(r.Dest);
                    string path = saved ? r.Dest + ".PROBLEM.txt" : r.NormalDest + ".NOT SAVED.txt";
                    Directory.CreateDirectory(Util.Long(Util.DirName(path)));
                    File.WriteAllText(Util.Long(path), ProblemText(r, saved), new UTF8Encoding(true));
                    r.ReportFile = path;
                    n++;
                }
                catch (Exception ex) { L("Could not write a problem report for " + r.Source + " - " + ex.Message); }
            }
            if (folders.Length > 0)
            {
                try
                {
                    File.WriteAllText(Util.Long(DestRoot.TrimEnd('\\') + "\\Unreadable folders.txt"),
                        "File Rescue - folders that could not be read\r\n" + new string('=', 48) + "\r\n\r\n" +
                        "The files inside these folders could not be listed, so they were not copied.\r\n" +
                        "Try again later (a failing drive sometimes answers on another attempt), or ask a data-recovery service.\r\n\r\n" + folders,
                        new UTF8Encoding(true));
                    n++;
                }
                catch { }
            }
            ReportsWritten = n;
            L("Wrote " + n.ToString("N0") + " problem report(s) (.txt) next to the files concerned.");
            return n;
        }

        static string Bullets(string s)
        {
            if (string.IsNullOrEmpty(s)) return "  - (nothing)\r\n";
            StringBuilder sb = new StringBuilder();
            foreach (string part in s.Split(new string[] { "; " }, StringSplitOptions.RemoveEmptyEntries)) sb.Append("  - ").Append(part.Trim()).Append("\r\n");
            return sb.ToString();
        }

        string ProblemText(FileRecord r, bool saved)
        {
            StringBuilder sb = new StringBuilder();
            string name = r.Source.Substring(r.Source.LastIndexOf('\\') + 1);
            sb.Append("File Rescue - problem report\r\n").Append(new string('=', 30)).Append("\r\n\r\n");
            sb.Append("File:             ").Append(name).Append("\r\n");
            sb.Append("Original place:   ").Append(r.Source).Append("\r\n");
            sb.Append("Saved as:         ").Append(saved ? r.Dest : "NOT SAVED - nothing could be copied").Append("\r\n");
            sb.Append("Result:           ").Append(r.Status).Append("\r\n");
            sb.Append("Size:             ").Append(Util.FormatSize(r.Size)).Append(" (").Append(r.Size.ToString("N0")).Append(" bytes)\r\n");
            if (r.ModifiedUtc.Year > 1980) sb.Append("Last changed:     ").Append(r.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")).Append(" (on the old drive)\r\n");
            if (r.BadBytes > 0) sb.Append("Unreadable part:  ").Append(Util.FormatSize(r.BadBytes)).Append(" (").Append((100.0 * r.BadBytes / Math.Max(1, r.Size)).ToString("N1")).Append("% of the file) - filled with blanks\r\n");
            if (r.Hash.Length > 0) sb.Append("Fingerprint:      SHA-256 ").Append(r.Hash).Append(" (of what was read)\r\n");
            sb.Append("Rescued on:       ").Append(StartedAt.ToString("yyyy-MM-dd HH:mm")).Append("\r\n\r\n");
            sb.Append("What is wrong:\r\n").Append(Bullets(r.Problem)).Append("\r\n");
            sb.Append("What was done:\r\n").Append(Bullets(r.Fix)).Append("\r\n");
            sb.Append("What you can try:\r\n");
            foreach (string tip in Tips(r, saved)) sb.Append("  - ").Append(tip).Append("\r\n");
            return sb.ToString();
        }

        static List<string> Tips(FileRecord r, bool saved)
        {
            List<string> t = new List<string>();
            string p = r.Problem.ToLowerInvariant();
            string ext = r.Ext;
            string cat = Util.Category(ext);
            if (r.Abandoned)
            {
                t.Add("This file sits on a badly damaged part of the old drive, which is why it was skipped. Rescue everything else first.");
                t.Add("Then try it once more on its own: tick just its folder, let the drive rest 15-30 minutes first, and set auto-skip to a longer time (or Never). Files already saved are skipped, so only this one is read.");
                t.Add("If it matters a lot, stop using the drive and ask a professional data-recovery service - every attempt on a dying area can make it worse.");
                if (saved && " .zip .7z .rar ".Contains(" " + ext + " ")) t.Add("The saved part may still hold some files: open it with 7-Zip (free) and extract what it can read.");
                t.Add("Look for another copy: your phone, email attachments, cloud storage (OneDrive, Google Drive) or an older backup.");
                return t;
            }
            if (!saved)
            {
                if (p.Contains("fat32")) t.Add("Save it to a drive formatted as NTFS or exFAT, then run the rescue again.");
                else if (p.Contains("denied")) t.Add("Run File Rescue as administrator (right-click it > Run as administrator) and rescue this folder again.");
                else
                {
                    t.Add("Try again later: a failing drive sometimes reads a file on another attempt. Run the rescue again - files already saved are skipped, so only the missing ones are retried.");
                    t.Add("Let the drive rest for 15-30 minutes between attempts, and plug it straight into the PC rather than through a USB hub.");
                    t.Add("If this file is very important, stop using the drive and ask a professional data-recovery service.");
                }
                t.Add("Look for another copy: your phone, email attachments, cloud storage (OneDrive, Google Drive) or an older backup.");
                return t;
            }
            t.Add("Work on a copy of this file, so the rescued version always stays as it is.");
            if (r.BadBytes > 0)
            {
                t.Add("Open it anyway - many files still work with small gaps (photos may show a grey band, videos may skip, documents may lose a few lines).");
                t.Add("Run the rescue again later with \"Replace it\" chosen for existing files: if the drive reads more of the file on a new attempt, you get a more complete copy.");
            }
            if (p.Contains("all zeros") || p.Contains("blank"))
                t.Add("The contents were already lost on the old drive. Look for another copy: your phone, email attachments, cloud storage or an older backup.");
            if (" .docx .docm .doc .xlsx .xlsm .xls .pptx .pptm .ppt ".Contains(" " + ext + " "))
                t.Add("Word / Excel / PowerPoint can often repair it: File > Open > Browse, select the file, click the small arrow next to Open and choose \"Open and Repair\".");
            if (" .zip .7z .rar ".Contains(" " + ext + " "))
                t.Add("Open it with 7-Zip (free) and extract whatever it can still read.");
            if (ext == ".pdf")
                t.Add("Open it in a PDF reader such as Microsoft Edge or Adobe Acrobat; if it still won't open, try a free PDF repair tool on a copy.");
            if (ext == ".jpg" || ext == ".jpeg" || ext == ".jfif")
                t.Add("Open it in Photos or any image viewer - the top part of the picture is usually fine.");
            if (cat == "Videos")
                t.Add("VLC media player (free) can often play damaged video files.");
            if (cat == "3D / CAD" || cat == "Design")
                t.Add("Open it in its own program (for example SolidWorks, KeyShot or Illustrator) - many can recover partly damaged files. Also check for auto-save or backup copies the program keeps.");
            if (p.Contains("don't look like"))
                t.Add("The file may simply have the wrong extension. If you know what it really is, try renaming a copy with the right extension.");
            return t;
        }

        static string Csv(string s)
        {
            if (s == null) s = "";
            if (s.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) >= 0) return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        void WriteReport()
        {
            if (Records.Count == 0) return;
            string stamp = StartedAt.ToString("yyyy-MM-dd HH.mm");
            if (ReportPath.Length == 0) ReportPath = DestRoot.TrimEnd('\\') + "\\Rescue report " + stamp + ".csv";
            if (LogPath.Length == 0) LogPath = DestRoot.TrimEnd('\\') + "\\Rescue log " + stamp + ".txt";
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Result,Original file,Saved as,Size (bytes),Size,Unreadable bytes,Problem,What was done,SHA-256 fingerprint");
            foreach (FileRecord r in Records)
            {
                string status = r.Done ? r.Status : "Not copied (stopped before this file)";
                sb.Append(Csv(status)).Append(',')
                  .Append(Csv(r.Source)).Append(',')
                  .Append(Csv(r.Dest)).Append(',')
                  .Append(r.Size).Append(',')
                  .Append(Csv(Util.FormatSize(r.Size))).Append(',')
                  .Append(r.BadBytes).Append(',')
                  .Append(Csv(r.Problem)).Append(',')
                  .Append(Csv(r.Fix)).Append(',')
                  .Append(r.Hash).AppendLine();
            }
            File.WriteAllText(Util.Long(ReportPath), sb.ToString(), new UTF8Encoding(true));
            lock (fullLog) File.WriteAllLines(Util.Long(LogPath), fullLog.ToArray(), new UTF8Encoding(true));
        }
    }

    // ------------------------------------------------------------------ disk health (SMART)

    // The health data one physical disk gives about itself (SMART), like CrystalDiskInfo shows.
    // A value of -1 means "the disk did not say".
    public class SmartReport
    {
        public uint Disk;
        public bool Available;
        public string Verdict = "";      // Good, Caution or Bad
        public string Model = "", Bus = "", Why = "";
        public int Temperature = -1, LifeLeft = -1;
        public long PowerOnHours = -1, Reallocated = -1, Pending = -1, Uncorrectable = -1;
        public List<string> Reasons = new List<string>();

        public string Short
        {
            get
            {
                if (!Available) return "Health unknown";
                return "Health: " + Verdict + (Temperature >= 0 ? ", " + Temperature + " \u00B0C" : "");
            }
        }

        public string Details
        {
            get
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Disk " + Disk + ": " + (Model.Length > 0 ? Model : "unknown model") + (Bus.Length > 0 ? " (" + Bus + ")" : ""));
                if (!Available) { sb.AppendLine("No health data. " + Why); return sb.ToString(); }
                sb.AppendLine("Health: " + Verdict);
                foreach (string r in Reasons) sb.AppendLine("   " + r);
                if (Temperature >= 0) sb.AppendLine("Temperature: " + Temperature + " \u00B0C");
                if (PowerOnHours >= 0) sb.AppendLine("Powered on: " + PowerOnHours.ToString("N0") + " hours");
                if (Reallocated >= 0) sb.AppendLine("Reallocated sectors: " + Reallocated.ToString("N0"));
                if (Pending >= 0) sb.AppendLine("Pending sectors: " + Pending.ToString("N0"));
                if (Uncorrectable >= 0) sb.AppendLine("Uncorrectable sectors: " + Uncorrectable.ToString("N0"));
                if (LifeLeft >= 0) sb.AppendLine("Life left: " + LifeLeft + "%");
                return sb.ToString();
            }
        }

        // One line of text, so that an elevated helper process can send the report back.
        public string ToLine()
        {
            return string.Join("\t", new string[] { Disk.ToString(), Available ? "1" : "0", Verdict, Clean(Model), Clean(Bus), Clean(Why),
                Temperature.ToString(), LifeLeft.ToString(), PowerOnHours.ToString(), Reallocated.ToString(), Pending.ToString(), Uncorrectable.ToString(),
                Clean(string.Join("|", Reasons.ToArray())) });
        }

        // True if this report should replace the old one for the same disk number. A full answer (for example from the
        // administrator read) is not replaced by an empty one, unless a different disk now has that number.
        public bool Replaces(SmartReport old) { return Available || old == null || !old.Available || old.Model != Model; }

        static string Clean(string s) { return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }

        public static SmartReport FromLine(string line)
        {
            string[] f = line.TrimEnd('\r').Split('\t');
            if (f.Length < 13) return null;
            SmartReport r = new SmartReport();
            try
            {
                r.Disk = uint.Parse(f[0]); r.Available = f[1] == "1"; r.Verdict = f[2]; r.Model = f[3]; r.Bus = f[4]; r.Why = f[5];
                r.Temperature = int.Parse(f[6]); r.LifeLeft = int.Parse(f[7]); r.PowerOnHours = long.Parse(f[8]);
                r.Reallocated = long.Parse(f[9]); r.Pending = long.Parse(f[10]); r.Uncorrectable = long.Parse(f[11]);
                if (f[12].Length > 0) r.Reasons.AddRange(f[12].Split('|'));
            }
            catch { return null; }
            return r;
        }
    }

    // Reads SMART health data. It sends only status commands to the disk: no file data is read.
    // Internal disks answer without administrator rights. A USB disk needs administrator rights,
    // because its health data must pass through the USB case (SAT pass-through).
    public static class Smart
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int got, IntPtr overlapped);

        const uint QueryProperty = 0x2D1400, PredictFailure = 0x2D1100, ScsiPassThrough = 0x4D004;

        static int Ioctl(SafeFileHandle h, uint code, byte[] inBuf, byte[] outBuf, out int got)
        {
            if (DeviceIoControl(h, code, inBuf, inBuf == null ? 0 : inBuf.Length, outBuf, outBuf.Length, out got, IntPtr.Zero)) return 0;
            return Marshal.GetLastWin32Error();
        }

        static SafeFileHandle Open(uint disk, uint access)
        {
            return Native.CreateFileW(@"\\.\PhysicalDrive" + disk, access, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        }

        // Reads every disk in the list. Writes one line per disk to a file (used by the elevated helper).
        public static void Save(string path, uint[] disks)
        {
            List<string> lines = new List<string>();
            foreach (uint d in disks) lines.Add(Read(d).ToLine());
            File.WriteAllLines(path, lines.ToArray());
        }

        public static SmartReport Read(uint disk)
        {
            SmartReport r = new SmartReport { Disk = disk };
            try
            {
                using (SafeFileHandle h = Open(disk, 0))
                {
                    if (h.IsInvalid) { r.Why = "Windows could not open the disk (error " + Marshal.GetLastWin32Error() + ")."; return r; }
                    int busType = Describe(h, r);
                    if (ReadNvme(h, r) || (busType != 7 && ReadAta(h, r))) return r;
                }
                if (ReadThroughUsb(disk, r)) return r;
            }
            catch (Exception ex) { r.Available = false; r.Why = ex.Message; }
            return r;
        }

        // Model name and connection type (USB, SATA, NVMe and so on).
        static int Describe(SafeFileHandle h, SmartReport r)
        {
            byte[] o = new byte[1024]; int got;
            if (Ioctl(h, QueryProperty, new byte[12], o, out got) != 0) return 0;
            r.Model = (Text(o, BitConverter.ToInt32(o, 12)) + " " + Text(o, BitConverter.ToInt32(o, 16))).Trim();
            int bus = BitConverter.ToInt32(o, 28);
            string[] names = { "", "SCSI", "ATAPI", "ATA", "1394", "SSA", "Fibre", "USB", "RAID", "iSCSI", "SAS", "SATA", "SD", "MMC", "Virtual", "Virtual", "Spaces", "NVMe" };
            r.Bus = bus < names.Length ? names[bus] : "";
            return bus;
        }

        static string Text(byte[] b, int at)
        {
            if (at <= 0 || at >= b.Length) return "";
            int end = Array.IndexOf(b, (byte)0, at); if (end < 0) end = b.Length;
            return Encoding.ASCII.GetString(b, at, end - at).Trim();
        }

        // NVMe disks: the health log page (page 2).
        static bool ReadNvme(SafeFileHandle h, SmartReport r)
        {
            byte[] q = new byte[48 + 512];
            BitConverter.GetBytes(50).CopyTo(q, 0);    // StorageDeviceProtocolSpecificProperty
            BitConverter.GetBytes(3).CopyTo(q, 8);     // NVMe
            BitConverter.GetBytes(2).CopyTo(q, 12);    // log page
            BitConverter.GetBytes(2).CopyTo(q, 16);    // page 2: SMART / health
            BitConverter.GetBytes(40).CopyTo(q, 24);   // data starts after the 40-byte header
            BitConverter.GetBytes(512).CopyTo(q, 28);
            byte[] o = new byte[q.Length]; int got;
            if (Ioctl(h, QueryProperty, q, o, out got) != 0 || got < 48 + 192) return false;
            const int L = 48;
            int warning = o[L], spare = o[L + 3], spareMin = o[L + 4], used = o[L + 5];
            long mediaErrors = (long)BitConverter.ToUInt64(o, L + 160);
            r.Available = true;
            int kelvin = BitConverter.ToUInt16(o, L + 1);
            r.Temperature = kelvin > 0 ? kelvin - 273 : -1;   // 0 = the disk does not report it
            r.PowerOnHours = (long)BitConverter.ToUInt64(o, L + 128);
            r.LifeLeft = Math.Max(0, 100 - used);
            r.Verdict = "Good";
            if (warning != 0) Bad(r, "The disk reports a critical warning (code " + warning + ").");
            if (spareMin > 0 && spare < spareMin) Bad(r, "Spare space is below the safe level (" + spare + "% left).");
            if (mediaErrors > 0) Caution(r, mediaErrors.ToString("N0") + " data errors the disk could not fix.");
            if (used >= 90) Caution(r, "The disk has used " + used + "% of its rated life.");
            return true;
        }

        // SATA and ATA disks: the SMART attribute table, through Windows' own failure check.
        static bool ReadAta(SafeFileHandle h, SmartReport r)
        {
            byte[] o = new byte[516]; int got;
            if (Ioctl(h, PredictFailure, null, o, out got) != 0 || got < 516) return false;
            byte[] data = new byte[512]; Array.Copy(o, 4, data, 0, 512);
            if (!Attributes(data, null, r)) return false;
            if (BitConverter.ToUInt32(o, 0) != 0) Bad(r, "The disk's own check says it is likely to fail soon.");
            return true;
        }

        // USB disks: SMART READ DATA and READ THRESHOLDS sent as ATA PASS-THROUGH (16) commands.
        static bool ReadThroughUsb(uint disk, SmartReport r)
        {
            using (SafeFileHandle h = Open(disk, 0xC0000000))
            {
                if (h.IsInvalid)
                {
                    int e = Marshal.GetLastWin32Error();
                    r.Why = e == 5 ? "Health data from this " + (r.Bus == "USB" ? "USB " : "") + "disk needs administrator rights." : "Windows could not open the disk (error " + e + ").";
                    return false;
                }
                byte[] values = AtaRead(h, 0xD0), limits = AtaRead(h, 0xD1);
                if (values == null || !Attributes(values, limits, r)) { r.Why = "The disk or its USB case does not give health data."; return false; }
                return true;
            }
        }

        static byte[] AtaRead(SafeFileHandle h, byte feature)
        {
            bool x64 = IntPtr.Size == 8;
            int head = x64 ? 56 : 44, cdb = x64 ? 36 : 28, sense = head, data = head + 32;
            byte[] b = new byte[data + 512];
            BitConverter.GetBytes((ushort)head).CopyTo(b, 0);   // Length
            b[6] = 16;                                          // CdbLength
            b[7] = 32;                                          // SenseInfoLength
            b[8] = 1;                                           // data comes from the disk
            BitConverter.GetBytes(512).CopyTo(b, 12);           // DataTransferLength
            BitConverter.GetBytes(10).CopyTo(b, 16);            // time-out in seconds
            if (x64) { BitConverter.GetBytes((long)data).CopyTo(b, 24); BitConverter.GetBytes(sense).CopyTo(b, 32); }
            else { BitConverter.GetBytes(data).CopyTo(b, 20); BitConverter.GetBytes(sense).CopyTo(b, 24); }
            byte[] c = { 0x85, 0x08, 0x0E, 0, feature, 0, 1, 0, 0, 0, 0x4F, 0, 0xC2, 0xA0, 0xB0, 0 };
            Array.Copy(c, 0, b, cdb, 16);
            int got;
            if (Ioctl(h, ScsiPassThrough, b, b, out got) != 0 || b[2] != 0) return null;   // b[2] = SCSI status
            byte[] o = new byte[512]; Array.Copy(b, data, o, 0, 512);
            return o;
        }

        // Reads the 30 attribute slots (12 bytes each, after a 2-byte version). Returns false if all are empty.
        static bool Attributes(byte[] v, byte[] limits, SmartReport r)
        {
            bool any = false, belowLimit = false;
            for (int i = 0; i < 30; i++)
            {
                int at = 2 + i * 12, id = v[at];
                if (id == 0) continue;
                any = true;
                int current = v[at + 3];
                long raw = BitConverter.ToUInt32(v, at + 5);          // the low 4 bytes: vendors use the top 2 for other data
                if (id == 9) r.PowerOnHours = raw;
                else if (id == 194 || (id == 190 && r.Temperature < 0)) r.Temperature = (int)(raw & 0xFF);
                else if (id == 5) r.Reallocated = raw;
                else if (id == 197) r.Pending = raw;
                else if (id == 198) r.Uncorrectable = raw;
                if (limits != null)
                    for (int k = 0; k < 30; k++)
                        if (limits[2 + k * 12] == id && limits[3 + k * 12] != 0 && current <= limits[3 + k * 12]) belowLimit = true;
            }
            if (!any) return false;
            r.Available = true;
            r.Verdict = "Good";
            if (belowLimit) Bad(r, "A health value is at or below the limit the maker set.");
            if (r.Reallocated > 0) Caution(r, r.Reallocated.ToString("N0") + " bad sectors were replaced with spare ones (reallocated).");
            if (r.Pending > 0) Caution(r, r.Pending.ToString("N0") + " sectors are unstable and wait to be replaced (pending). They are often unreadable.");
            if (r.Uncorrectable > 0) Caution(r, r.Uncorrectable.ToString("N0") + " sectors could not be read or fixed (uncorrectable).");
            return true;
        }

        static void Bad(SmartReport r, string why) { r.Verdict = "Bad"; r.Reasons.Add(why); }
        static void Caution(SmartReport r, string why) { if (r.Verdict != "Bad") r.Verdict = "Caution"; r.Reasons.Add(why); }
    }

    // Reads the health of several disks on a background thread. A failing disk can stop a command
    // for a long time, so the caller checks Done and gives up after its own time limit.
    public class SmartScan
    {
        public List<SmartReport> Reports = new List<SmartReport>();
        public volatile bool Done;

        public void Start(uint[] disks)
        {
            Thread t = new Thread(delegate ()
            {
                foreach (uint d in disks) { SmartReport r = Smart.Read(d); lock (Reports) Reports.Add(r); }
                Done = true;
            });
            t.IsBackground = true;
            t.Start();
        }

        public SmartReport Of(uint disk)
        {
            lock (Reports) foreach (SmartReport r in Reports) if (r.Disk == disk) return r;
            return null;
        }
    }
}

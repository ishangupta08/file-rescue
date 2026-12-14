using System;
using Microsoft.UI.Xaml;

namespace FileRescue.WinUI
{
    // Starts the app. It reads the --selftest arguments and opens the main window.
    public partial class App : Application
    {
        public static MainWindow Window;
        public static string[] SelfTest;   // --selftest <shot prefix> <source folder> <destination>

        public static void LogError(string what)
        {
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FileRescue-errors.txt"), DateTime.Now + "  " + what + "\r\n"); } catch { }
        }

        public App()
        {
            UnhandledException += (s, e) => { e.Handled = true; LogError(e.Message + " | " + e.Exception); };
            try { InitializeComponent(); }
            catch (Exception ex) { LogError("Start-up: " + ex); throw; }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            try { Launch(); }
            catch (Exception ex) { LogError("Launch: " + ex); throw; }
        }

        void Launch()
        {
            string[] a = Environment.GetCommandLineArgs();
            if (a.Length >= 3 && a[1] == "--smart")
            {
                // elevated helper: read the disks' health, write it to the file the main window gave, then quit
                try { System.Collections.Generic.List<uint> d = new System.Collections.Generic.List<uint>(); for (int i = 3; i < a.Length; i++) d.Add(uint.Parse(a[i])); Smart.Save(a[2], d.ToArray()); }
                catch (Exception ex) { LogError("SMART helper: " + ex.Message); }
                Exit();
                return;
            }
            if (a.Length >= 5 && a[1] == "--selftest")
            {
                SelfTest = new[] { a[2], a[3], a[4] };
                // pretend files with "stuck" in their name sit on a slow, damaged area after their first 512 KB
                SourceReader.SimulateSlowSpots("stuck", 512 << 10, 300);
            }
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            FileRescue.Util.Init();
            Window = new MainWindow();
            Window.Activate();
        }
    }
}

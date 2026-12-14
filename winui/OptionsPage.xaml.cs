using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FileRescue.WinUI
{
    // Step 3: rescue options. The safe values are set at the start.
    public sealed partial class OptionsPage : UserControl, IStep
    {
        readonly MainWindow win;
        RadioButtons how, existing, hard, giveUp;
        ToggleSwitch verify, recover, repair, names, reports, readOnly, twoPass;
        static readonly string[] ExistingModes = { "same", "skip", "replace", "both" };
        static readonly int[] GiveUp = { 2, 5, 15, 0 };

        public OptionsPage(MainWindow w)
        {
            win = w;
            InitializeComponent();
            Build();
        }

        public string Title { get { return "Options"; } }
        public string Sub { get { return "The safest settings are already chosen. Change them only if you need to."; } }
        public string NextText { get { return "Review and rescue"; } }
        public void OnShow() { }
        public string Footer() { return how.SelectedIndex == 1 ? "Move: originals are deleted after each checked copy." : "Copy: the old drive is only read, never changed."; }

        public string CanLeave()
        {
            AppState.Move = how.SelectedIndex == 1;
            AppState.Verify = verify.IsOn || AppState.Move;
            AppState.RecoverPartial = recover.IsOn;
            AppState.RepairFormats = repair.IsOn;
            AppState.FixNames = names.IsOn;
            AppState.WriteReports = reports.IsOn;
            AppState.ClearReadOnly = readOnly.IsOn;
            AppState.ExistingMode = ExistingModes[Math.Max(0, existing.SelectedIndex)];
            AppState.TwoPass = twoPass.IsOn;
            AppState.AutoTryHard = hard.SelectedIndex == 1;
            AppState.AutoSkipMinutes = GiveUp[Math.Max(0, giveUp.SelectedIndex)];
            return null;
        }

        void Build()
        {
            StackPanel c;

            c = Card("How to rescue");
            how = Radios(c, 0,
                "Copy (recommended)", "Reads the old drive and leaves it untouched. The safest choice for a failing drive.",
                "Move", "Deletes each original after its copy is checked. Files with problems are never deleted. This writes to the old drive, which adds strain.");
            how.SelectionChanged += (s, e) => { if (how.SelectedIndex == 1) verify.IsOn = true; verify.IsEnabled = how.SelectedIndex != 1; win.RefreshFooter(); };

            c = Card("Bad or slow spots on the old drive");
            twoPass = Toggle(c, true, "Save the easy files first (recommended)",
                "A file that hits an unreadable or very slow spot is set aside straight away, so the drive doesn't grind on it. Everything that reads cleanly is saved first, and the set-aside \"hard files\" are tried at the end.");
            hard = Radios(c, 0,
                "Then ask me which hard files to try", "You see the list with sizes and can untick files you don't need. Every retry strains a dying drive.",
                "Then try them all straight away", "Handy if you leave it running, for example overnight.");
            hard.Margin = new Thickness(48, 0, 0, 0);
            twoPass.Toggled += (s, e) => hard.IsEnabled = twoPass.IsOn;

            c = Card("Giving up on a hard file");
            giveUp = Radios(c, 1,
                "After 2 minutes of failed reads", "Gentlest on a badly failing drive.",
                "After 5 minutes of failed reads (recommended)", "Whatever was read is kept in the \"_Problem Files\" folder and the rescue moves on.",
                "After 15 minutes of failed reads", "Tries harder on each damaged file.",
                "Never", "Keeps trying until the whole file is read. You can still skip a file at any time.");

            c = Card("If a file is already in the destination");
            existing = Radios(c, 0,
                "Skip it if it's the same, otherwise replace it (recommended)", "Use this to carry on after a stop. Finished files are skipped, changed or incomplete ones are copied again.",
                "Always skip it", "Never touches a file that's already there.",
                "Replace it", "Always copies again. Useful for a second try at a partly saved file.",
                "Keep both", "Leaves the existing file and saves the new copy with a number, e.g. \"photo (2).jpg\".");

            c = Card("Checks and repairs");
            verify = Toggle(c, true, "Double-check every copy", "Reads each new copy back from the healthy drive and compares it with the original. Adds no strain to the old drive.");
            recover = Toggle(c, true, "Save the readable parts of damaged files", "When part of a file can't be read, keep the rest instead of giving up on the whole file.");
            repair = Toggle(c, true, "Repair cut-off photos and PDFs", "Adds the missing ending so they open again.");
            names = Toggle(c, true, "Fix names Windows can't use", "Renames files from Macs or phones that have characters Windows won't accept.");
            reports = Toggle(c, true, "Write a note for each file with problems", "Saves a .txt file next to it explaining what's missing and what you can try.");
            readOnly = Toggle(c, false, "Make the copies editable", "Removes the read-only setting some originals have.");

            c = Card("Optional AI help (needs the internet)");
            aiToggle = Toggle(c, Ai.Enabled, "Turn on AI help",
                "Adds two buttons: \"what to save first\" and \"explain damaged files\". Only a short text summary is sent to Anthropic's Claude, and only after you've seen the exact text and the cost. Copying, checking and repairing never use AI.");
            Button settings = new Button { Content = "AI settings", Style = (Style)MainWindow.Res("TertiaryButton"), HorizontalAlignment = HorizontalAlignment.Left };
            settings.Click += async (s, e) => await Ai.ShowSettings(win);
            c.Children.Add(settings);
            aiToggle.Toggled += async (s, e) =>
            {
                if (aiToggle.IsOn == Ai.Enabled) return;
                Ai.Enabled = aiToggle.IsOn;
                if (Ai.Enabled && Ai.Key.Length == 0) await Ai.ShowSettings(win);
                else { try { Ai.Save(); } catch { } }
            };
        }

        ToggleSwitch aiToggle;
        public void UpdateAi() { if (aiToggle != null && aiToggle.IsOn != Ai.Enabled) aiToggle.IsOn = Ai.Enabled; }

        StackPanel Card(string title)
        {
            Border b = new Border { Style = (Style)MainWindow.Res("Card") };
            StackPanel p = new StackPanel { Spacing = 12 };
            p.Children.Add(new TextBlock { Text = title, Style = (Style)MainWindow.Res("TitleText") });
            b.Child = p;
            Body.Children.Add(b);
            return p;
        }

        // RadioButtons with a title + one-line explanation per choice (pairs of strings)
        RadioButtons Radios(StackPanel host, int selected, params string[] pairs)
        {
            RadioButtons rb = new RadioButtons();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                StackPanel t = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
                t.Children.Add(new TextBlock { Text = pairs[i], FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14 });
                t.Children.Add(new TextBlock { Text = pairs[i + 1], Style = (Style)MainWindow.Res("MutedText"), FontSize = 13 });
                rb.Items.Add(new RadioButton { Content = t });
            }
            rb.SelectedIndex = selected;
            host.Children.Add(rb);
            return rb;
        }

        ToggleSwitch Toggle(StackPanel host, bool on, string title, string desc)
        {
            Grid g = new Grid { ColumnSpacing = 16 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel t = new StackPanel();
            t.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14 });
            t.Children.Add(new TextBlock { Text = desc, Style = (Style)MainWindow.Res("MutedText"), FontSize = 13 });
            ToggleSwitch ts = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ts, title);
            Grid.SetColumn(ts, 1);
            g.Children.Add(t); g.Children.Add(ts);
            host.Children.Add(g);
            return ts;
        }
    }
}

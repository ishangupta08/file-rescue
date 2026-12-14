using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FileRescue.WinUI
{
    // Optional AI help. Off unless the user turns it on; nothing is sent without the user seeing it first.
    // Settings are in %APPDATA%\FileRescue. The PowerShell window reads the same ai-settings.json, but it keeps its own key file (api-key.dat).
    public static class Ai
    {
        public static bool Enabled;
        public static string Model = "claude-opus-5-5";
        public static string Effort = "medium";
        public static string Key = "";
        public static bool KeyFromEnv, Remember;
        public static event Action Changed;

        public static readonly string[] Models = { "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5" };
        public static readonly string[] ModelNames = {
            "Claude Opus 5.5 - best answers ($4 in / $20 out per million tokens)",
            "Claude Sonnet 5.5 - cheaper ($2 in / $10 out per million tokens)",
            "Claude Haiku 5.5 - cheapest ($0.10 in / $0.50 out per million tokens)" };
        static readonly double[] PriceIn = { 4.00, 2.00, 0.10 };
        static readonly double[] PriceOut = { 20.00, 10.00, 0.50 };
        const int MaxOut = 16000;
        static bool busy;

        static string Dir { get { string ad = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); string d = Path.Combine(ad, "FileRescue"), was = Path.Combine(ad, "FolderRescue"); try { if (!Directory.Exists(d) && Directory.Exists(was)) Directory.Move(was, d); } catch { } return d; } }   // settings move over from the old name
        static int Index(string m) { for (int i = 0; i < Models.Length; i++) if (m != null && m.StartsWith(Models[i])) return i; return 0; }
        public static string ShortModel { get { return Model.Replace("claude-", "").Replace("-5-5", " 5.5"); } }
        public static string StateText { get { return !Enabled ? "AI help: off" : Key.Length == 0 ? "AI help: on, no API key yet" : "AI help: on (" + ShortModel + ")"; } }

        public static void Load()
        {
            if (App.SelfTest != null) { Enabled = true; Key = "selftest-no-network"; return; }
            try
            {
                string p = Path.Combine(Dir, "ai-settings.json");
                if (File.Exists(p))
                {
                    JsonNode n = JsonNode.Parse(File.ReadAllText(p));
                    if (n["Enabled"] != null) Enabled = n["Enabled"].GetValue<bool>();
                    string m = n["Model"] != null ? n["Model"].GetValue<string>() : null;
                    if (Array.IndexOf(Models, m) >= 0) Model = m;
                    string e = n["Effort"] != null ? n["Effort"].GetValue<string>() : null;
                    if (e == "low" || e == "medium" || e == "high") Effort = e;
                }
            }
            catch { }
            try
            {
                string kp = Path.Combine(Dir, "api-key.bin");
                if (File.Exists(kp)) { Key = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(kp), null, DataProtectionScope.CurrentUser)); Remember = true; }
            }
            catch { }
            if (Key.Length == 0)
            {
                string env = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
                if (!string.IsNullOrEmpty(env)) { Key = env; KeyFromEnv = true; }
            }
        }

        public static void Save()
        {
            if (App.SelfTest == null)
            {
                Directory.CreateDirectory(Dir);
                JsonObject o = new JsonObject { ["Enabled"] = Enabled, ["Model"] = Model, ["Effort"] = Effort };
                File.WriteAllText(Path.Combine(Dir, "ai-settings.json"), o.ToJsonString());
                string kp = Path.Combine(Dir, "api-key.bin");
                if (Remember && Key.Length > 0 && !KeyFromEnv) File.WriteAllBytes(kp, ProtectedData.Protect(Encoding.UTF8.GetBytes(Key), null, DataProtectionScope.CurrentUser));
                else if (!Remember && File.Exists(kp)) File.Delete(kp);
            }
            if (Changed != null) Changed();
        }

        // ------------------------------------------------------------ settings dialog

        public static async Task ShowSettings(MainWindow win)
        {
            StackPanel p = new StackPanel { Spacing = 12, Width = 560 };
            p.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)MainWindow.Res("MutedText"),
                Text = "Copying, damage checks and repairs never use AI or the internet.\n\nWhen you ask for AI help, a short text summary is sent to Anthropic's Claude API: folder and file names, sizes, file types, detected problems and, for damaged files, the first 32 bytes. Whole files are never uploaded. Before each request you see the exact text, the number of tokens and the cost, and nothing is sent until you press Send.\n\nYou need your own API key from console.anthropic.com; usage is billed to that account."
            });
            ToggleSwitch on = new ToggleSwitch { Header = "Turn on AI help", IsOn = Enabled };
            PasswordBox key = new PasswordBox { Header = "Claude API key", Password = Key, PlaceholderText = "sk-ant-..." };
            CheckBox rem = new CheckBox { IsChecked = Remember || Key.Length == 0, IsEnabled = !KeyFromEnv, Content = KeyFromEnv ? "Using the key from the ANTHROPIC_API_KEY environment variable" : "Remember the key on this PC (encrypted so only your Windows account can read it)" };
            ComboBox model = new ComboBox { Header = "Model", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (string s in ModelNames) model.Items.Add(s);
            model.SelectedIndex = Index(Model);
            ComboBox eff = new ComboBox { Header = "Effort - higher means more careful answers and more output tokens", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (string s in new[] { "low", "medium", "high" }) eff.Items.Add(s);
            eff.SelectedItem = Effort;
            p.Children.Add(on); p.Children.Add(key); p.Children.Add(rem); p.Children.Add(model); p.Children.Add(eff);
            ContentDialog d = new ContentDialog { Title = "AI help settings", Content = new ScrollViewer { Content = p, MaxHeight = 560 }, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
            d.Resources["ContentDialogMaxWidth"] = 700.0;
            if (await win.ShowDialog(d) != ContentDialogResult.Primary) return;
            string k = (key.Password ?? "").Trim();
            if (k != Key) { Key = k; KeyFromEnv = false; }
            Enabled = on.IsOn;
            Remember = rem.IsChecked == true;
            Model = Models[Math.Max(0, model.SelectedIndex)];
            Effort = (eff.SelectedItem as string) ?? "medium";
            try { Save(); win.Snack("AI settings saved.", InfoBarSeverity.Success); }
            catch (Exception ex) { await win.Message("Couldn't save the AI settings", ex.Message); }
        }

        // ------------------------------------------------------------ requests

        const string PlanSystem =
            "You help someone rescue files from a failing hard drive. The drive may stop working at any time, and the destination has limited free space, so the order of copying matters.\n" +
            "You get a summary of one folder: its sub-folders with file counts, sizes, newest change date, main file types and a few example file names.\n" +
            "Based only on that summary, write:\n" +
            "1. Rescue first - folders that look personal and irreplaceable (own documents, photos, projects, study or work files), most important first, with a one-line reason each.\n" +
            "2. Rescue next - useful but less critical.\n" +
            "3. Probably safe to skip - things that can be re-downloaded or reinstalled (installers, programs, games, caches, temporary files), with the reason.\n" +
            "4. Space check - whether \"Rescue first\" fits in the free space given, and what to drop if not.\n" +
            "Use plain, friendly language for a non-technical reader and keep it short. Use folder names exactly as given. When the summary doesn't show enough to judge a folder, say so instead of guessing.";

        const string DiagSystem =
            "You are a data-recovery expert helping a non-technical person whose old hard drive is failing.\n" +
            "A rescue tool found the files below damaged: for each one you get the name, size, the problem the tool detected, what the tool already did (if anything), and the first bytes of the file (as hex and as readable text).\n" +
            "For each file, in a few plain sentences: what probably happened, how likely it is that more can be recovered, and concrete next steps using free tools or the file's own app (for example Word or Excel \"Open and Repair\", 7-Zip, a photo editor), always working on a copy. If the first bytes show the file is really a different type than its name says, point that out.\n" +
            "Finish with a short summary of which files are worth trying to repair first. Don't claim more than the data supports.";

        // "What should I rescue first?" for a scanned folder
        public static Task Plan(MainWindow win, FolderScanner sc, long freeBytes)
        {
            List<FolderGroup> groups = AiData.GroupByTop(sc.Files);
            Summary sum = Util.Summarize(sc.Files);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Folder being rescued: " + sc.Root);
            sb.AppendLine("Total: " + sum.Files.ToString("N0") + " files, " + Util.FormatSize(sum.Bytes));
            if (freeBytes > 0) sb.AppendLine("Free space on the destination drive: " + Util.FormatSize(freeBytes));
            sb.AppendLine();
            sb.AppendLine("Sub-folders, largest first (name | files | size | newest change | main types | example names):");
            int shown = 0, restCount = 0; long restBytes = 0;
            foreach (FolderGroup g in groups)
            {
                if (shown >= 150) { restCount++; restBytes += g.Bytes; continue; }
                string newest = g.Newest > new DateTime(1981, 1, 1) ? g.Newest.ToString("yyyy-MM") : "-";
                sb.AppendLine("- " + g.Name + " | " + g.Files.ToString("N0") + " | " + Util.FormatSize(g.Bytes) + " | " + newest + " | " + g.TopTypes + " | " + string.Join("; ", g.Samples.GetRange(0, Math.Min(6, g.Samples.Count))));
                shown++;
            }
            if (restCount > 0) sb.AppendLine("...and " + restCount.ToString("N0") + " smaller folders (" + Util.FormatSize(restBytes) + " in total) not listed.");
            return Ask(win, "What to save first", PlanSystem, sb.ToString().TrimEnd(), 800, 3000);
        }

        // "Explain these damaged files": items = name, size, problem, what was done, file to peek at
        public static Task Explain(MainWindow win, List<string[]> items)
        {
            StringBuilder sb = new StringBuilder();
            int n = 0;
            foreach (string[] it in items)
            {
                if (n >= 40) { sb.AppendLine("...and " + (items.Count - 40) + " more damaged files not included."); break; }
                n++;
                sb.AppendLine("File " + n + ": " + it[0] + " (" + it[1] + ")");
                sb.AppendLine("  Problem found: " + it[2]);
                if (it[3].Length > 0) sb.AppendLine("  Already done: " + it[3]);
                if (it[4].Length > 0)
                {
                    string[] peek = AiData.Peek(it[4], 32, 160);
                    if (peek[0].Length > 0) sb.AppendLine("  First bytes (hex): " + peek[0]);
                    if (peek[1].Length > 0) sb.AppendLine("  Readable text near the start: " + peek[1]);
                }
                sb.AppendLine();
            }
            return Ask(win, "Explain " + n + " damaged file" + (n == 1 ? "" : "s"), DiagSystem, sb.ToString().TrimEnd(), 300 + 120 * n, Math.Min(MaxOut, 1500 + 300 * n));
        }

        static string Body(string system, string text, bool countOnly)
        {
            JsonObject b = new JsonObject
            {
                ["model"] = Model,
                ["system"] = system,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text })
            };
            if (!countOnly)
            {
                b["max_tokens"] = MaxOut;
                b["output_config"] = new JsonObject { ["effort"] = Effort };
                if (Model != "claude-haiku-5-5") b["fallbacks"] = "default";
            }
            return b.ToJsonString();
        }

        static Task<AiCall> Call(string url, string body, string beta)
        {
            AiCall c = new AiCall { Url = url, ApiKey = Key, Body = body, Beta = beta ?? "" };
            return Task.Run(async () => { c.Start(); while (!c.Done) await Task.Delay(150); return c; });
        }

        static string ApiError(AiCall c)
        {
            try { JsonNode n = JsonNode.Parse(c.Response); string m = n?["error"]?["message"]?.GetValue<string>(); if (m != null) return c.Error + ": " + m; } catch { }
            return c.Error;
        }

        static string Cost(double usd) { return usd < 0.005 ? "less than $0.01" : "$" + usd.ToString("N2"); }

        static async Task Ask(MainWindow win, string title, string system, string text, int lo, int hi)
        {
            if (busy) { win.Snack("An AI request is already running.", InfoBarSeverity.Informational); return; }
            if (Key.Length == 0) { await ShowSettings(win); if (Key.Length == 0) return; }
            busy = true;
            try
            {
                int? exact = null;
                if (App.SelfTest == null)
                {
                    win.Snack("Counting tokens (free, nothing is sent for an answer yet)...", InfoBarSeverity.Informational);
                    AiCall count = await Call("https://api.anthropic.com/v1/messages/count_tokens", Body(system, text, true), null);
                    if (count.Error.Length == 0) { try { exact = JsonNode.Parse(count.Response)["input_tokens"].GetValue<int>(); } catch { } }
                    else if (count.Status == 401 || count.Status == 403) { await win.Message("Your API key wasn't accepted", ApiError(count) + "\n\nCheck the key in AI settings."); return; }
                    else if (count.Status == 0) { await win.Message("Couldn't reach Claude", "AI help needs the internet; everything else in File Rescue works offline.\n\n" + count.Error); return; }
                }
                else MainWindow.SelfLog("AI PROMPT (" + title + "): " + text.Replace("\r\n", " | "));
                if (!await Confirm(win, title, system, text, exact, lo, hi)) { win.Snack("Cancelled. Nothing was sent.", InfoBarSeverity.Informational); return; }

                win.Snack("Claude is working on it - usually under a minute.", InfoBarSeverity.Informational);
                AiCall send = await Call("https://api.anthropic.com/v1/messages", Body(system, text, false), Model != "claude-haiku-5-5" ? "server-side-fallback-2026-07-01" : null);
                if (send.Error.Length > 0) { await win.Message("The AI request didn't work", ApiError(send)); return; }
                JsonNode r;
                try { r = JsonNode.Parse(send.Response); } catch { await win.Message("The AI answer couldn't be read", "Try again in a moment."); return; }
                StringBuilder answer = new StringBuilder();
                JsonArray content = r["content"] as JsonArray;
                if (content != null) foreach (JsonNode blk in content) if (blk?["type"]?.GetValue<string>() == "text") answer.AppendLine(blk["text"].GetValue<string>());
                string stop = r["stop_reason"]?.GetValue<string>() ?? "";
                string a = answer.ToString().Trim();
                if (stop == "refusal") a = "Claude declined to answer this request.";
                else if (stop == "max_tokens") a += "\n\n[The answer was cut off because it reached the length limit.]";
                long inT = r["usage"]?["input_tokens"]?.GetValue<long>() ?? 0, outT = r["usage"]?["output_tokens"]?.GetValue<long>() ?? 0;
                string usedModel = r["model"]?.GetValue<string>() ?? Model;
                int pi = Index(usedModel);
                double cost = (inT * PriceIn[pi] + outT * PriceOut[pi]) / 1e6;
                await ShowAnswer(win, title, "Answered by " + usedModel + "  ·  " + inT.ToString("N0") + " input + " + outT.ToString("N0") + " output tokens  ·  cost about " + Cost(cost), a);
            }
            finally { busy = false; }
        }

        // Shows exactly what will be sent, the token count and the cost. Nothing is sent unless the user presses Send.
        static async Task<bool> Confirm(MainWindow win, string title, string system, string text, int? exact, int lo, int hi)
        {
            int pi = Index(Model);
            int inTok = exact ?? (int)Math.Ceiling((system.Length + text.Length) / 3.5) + 20;
            double inCost = inTok * PriceIn[pi] / 1e6;
            double cLo = inCost + lo * PriceOut[pi] / 1e6, cHi = inCost + hi * PriceOut[pi] / 1e6, cMax = inCost + MaxOut * PriceOut[pi] / 1e6;
            Grid facts = new Grid { ColumnSpacing = 16, RowSpacing = 6 };
            facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            string[][] rows = {
                new[] { "Model", Model + " (effort: " + Effort + ")" },
                new[] { "Input", inTok.ToString("N0") + " tokens (" + (exact.HasValue ? "exact count from Anthropic" : "estimate") + ")" },
                new[] { "Answer", "usually " + lo.ToString("N0") + " - " + hi.ToString("N0") + " tokens, never more than " + MaxOut.ToString("N0") },
                new[] { "Cost", "usually " + Cost(cLo) + " - " + Cost(cHi) + "  ·  at most " + Cost(cMax) },
                new[] { "Sent to", "Anthropic (api.anthropic.com) over the internet. Only the text below." } };
            for (int i = 0; i < rows.Length; i++)
            {
                facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                TextBlock k = new TextBlock { Text = rows[i][0], Style = (Style)MainWindow.Res("MutedText") };
                TextBlock v = new TextBlock { Text = rows[i][1], Style = (Style)MainWindow.Res("BodyText"), FontWeight = i == 3 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal };
                Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
                facts.Children.Add(k); facts.Children.Add(v);
            }
            StackPanel p = new StackPanel { Spacing = 12, Width = 720 };
            p.Children.Add(facts);
            p.Children.Add(new TextBlock { Text = "Exactly what will be sent", Style = (Style)MainWindow.Res("TitleText") });
            p.Children.Add(new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 280,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
                Text = "[Instructions for Claude]\r\n" + system.Replace("\n", "\r\n") + "\r\n\r\n[Your data]\r\n" + text.Replace("\r\n", "\n").Replace("\n", "\r\n")
            });
            ContentDialog d = new ContentDialog { Title = "Send this to Claude? - " + title, Content = p, PrimaryButtonText = "Send", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, PrimaryButtonStyle = (Style)MainWindow.Res("PrimaryButton") };
            d.Resources["ContentDialogMaxWidth"] = 820.0;
            ContentDialogResult res = await win.ShowDialog(d);
            return App.SelfTest == null && res == ContentDialogResult.Primary;
        }

        static async Task ShowAnswer(MainWindow win, string title, string meta, string answer)
        {
            StackPanel p = new StackPanel { Spacing = 10, Width = 680 };
            p.Children.Add(new TextBlock { Text = meta, Style = (Style)MainWindow.Res("MutedText"), FontSize = 12 });
            p.Children.Add(new ScrollViewer { MaxHeight = 460, Content = new TextBlock { Text = answer, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Style = (Style)MainWindow.Res("BodyText") } });
            p.Children.Add(new TextBlock { Text = "AI can be wrong. Always work on a copy of a file when trying a repair.", Style = (Style)MainWindow.Res("MutedText"), FontSize = 12 });
            ContentDialog d = new ContentDialog { Title = title, Content = p, PrimaryButtonText = "Copy text", CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close, PrimaryButtonStyle = (Style)MainWindow.Res("SecondaryButton") };
            d.Resources["ContentDialogMaxWidth"] = 760.0;
            if (await win.ShowDialog(d) == ContentDialogResult.Primary)
            {
                Windows.ApplicationModel.DataTransfer.DataPackage dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(title + "\r\n" + meta + "\r\n\r\n" + answer.Replace("\n", "\r\n"));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                win.Snack("Copied.", InfoBarSeverity.Success);
            }
        }
    }
}

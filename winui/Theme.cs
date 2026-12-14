using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FileRescue.WinUI
{
    // Light / dark switch. Brushes in Theme.xaml are shared, so changing their colour repaints every page.
    // Dark values: Portfolio Design System (Figma MbWJQBo5kIcsOSIl6KKUuc), Theme collection, Dark mode.
    public static class Theme
    {
        public static string Pick = "system";   // "system" (follows Windows), "light" or "dark"
        public static bool Dark;
        static readonly UISettings ui = new UISettings();
        static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileRescue", "theme.txt");
        static readonly Dictionary<string, Color> light = new Dictionary<string, Color>();
        static readonly Dictionary<string, uint> dark = new Dictionary<string, uint> {
            { "MossBrush", 0xFFA8C3B1 },        // background/accent sage/300
            { "MossHoverBrush", 0xFFBBD1C2 },   // accent-hover sage/200
            { "MossEdgeBrush", 0xFF96B4A0 },    // shadow/offset-accent sage/400
            { "SandBrush", 0xFF23332B },        // background/selected sage/900
            { "PaperBrush", 0xFF121514 },       // background/page graphite/950
            { "SurfaceBrush", 0xFF262C29 },     // background/card graphite/800
            { "WhiteBrush", 0xFF262C29 },       // secondary button face = card
            { "LineBrush", 0x666F7A74 },        // border/subtle
            { "InkBrush", 0xFFE2E7E1 },         // text/primary mist/100
            { "EdgeInkBrush", 0xFFA3ACA6 },     // shadow/offset-ink graphite/300
            { "MutedBrush", 0xFFA3ACA6 },       // text/secondary graphite/300
            { "SuccessBrush", 0xFFA2CAA2 },     // green/300
            { "SuccessSoftBrush", 0x24A2CAA2 }, // success-subtle (14%)
            { "WarningBrush", 0xFFE0B587 },     // amber/300
            { "WarningSoftBrush", 0x24E0B587 },
            { "DangerBrush", 0xFFF3A79E },      // red/300
            { "DangerEdgeBrush", 0xFFE28379 },  // error-pressed red/400
            { "DangerSoftBrush", 0x24F3A79E },
            { "NeutralSoftBrush", 0xFF1E2220 }, // background/section graphite/850
            { "OnAccentBrush", 0xFF121514 },    // text/on-accent
        };

        public static void Load()
        {
            try { string s = File.ReadAllText(FilePath).Trim(); if (s == "light" || s == "dark" || s == "system") Pick = s; } catch { }
        }

        public static void Save()
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)); File.WriteAllText(FilePath, Pick); } catch { }
        }

        // Windows' own app mode (Settings > Personalisation > Colours)
        static bool SystemDark() { Color c = ui.GetColorValue(UIColorType.Background); return c.R < 128; }

        public static void Watch(Action changed) { ui.ColorValuesChanged += (s, e) => { if (Pick == "system") changed(); }; }

        public static void Apply()
        {
            Dark = Pick == "dark" || (Pick == "system" && SystemDark());
            foreach (KeyValuePair<string, uint> kv in dark)
            {
                SolidColorBrush b = (SolidColorBrush)Application.Current.Resources[kv.Key];
                if (!light.ContainsKey(kv.Key)) light[kv.Key] = b.Color;
                uint v = kv.Value;
                b.Color = Dark ? Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v) : light[kv.Key];
            }
        }
    }
}

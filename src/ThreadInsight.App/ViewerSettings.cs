// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ThreadInsight.App
{
    /// <summary>
    /// What the viewer remembers for the next start: the width of the thread explorer and which of
    /// its entries the user opened or closed. A text file in %LOCALAPPDATA%\ThreadInsight; a file that
    /// cannot be read or written is ignored.
    /// </summary>
    static class ViewerSettings
    {
        /// <summary>The window's text size (1: as designed; Settings), read by Load, written by Save.</summary>
        public static double TextScale = 1;
        public static double IoPanelWidth = 400; // the I/O panel's width on the workspace's right (as the user left it)

        /// <summary>The ribbon folded to its tabs; the theme as Windows'.</summary>
        public static bool RibbonMinimized, ThemeOfWindows;

        /// <summary>The window as it was left: the threads' part above the libraries (0..1), maximized, its size.</summary>
        public static bool Maximized;
        public static bool ShowAliases, AnimateAll;
        public static double ThreadsShare = 0.75;
        public static System.Windows.Size WindowSize;

        /// <summary>The last programs started from the viewer (File > Start program), the latest first.</summary>
        public static readonly List<ProgramStart> Programs = new List<ProgramStart>();

        static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThreadInsight", "viewer.settings");

        public static void Load(out double explorerWidth, Dictionary<string, bool> expanded, out bool recordFromStart, out bool dark)
        {
            explorerWidth = 0;
            recordFromStart = false;
            dark = false;
            try
            {
                if (!File.Exists(FilePath))
                    return;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0)
                        continue;
                    string name = line.Substring(0, eq), value = line.Substring(eq + 1);
                    if (name == "explorer-width")
                        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out explorerWidth);
                    else if (name == "record-from-start")
                        recordFromStart = value == "1";
                    else if (name == "theme")
                    {
                        dark = value == "dark";
                        ThemeOfWindows = value == "windows";
                    }
                    else if (name == "function-ids") // (an older viewer's "show-aliases" is not read: on by default there, its 1 was nobody's choice)
                        ShowAliases = value == "1";
                    else if (name == "animate-all")
                        AnimateAll = value == "1";
                    else if (name == "threads-share" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double share))
                        ThreadsShare = share;
                    else if (name == "window" && value.Split(',') is { Length: 3 } w && double.TryParse(w[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double wide) &&
                        double.TryParse(w[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double high) && wide > 0 && high > 0)
                    {
                        WindowSize = new System.Windows.Size(wide, high);
                        Maximized = w[2] == "max";
                    }
                    else if (name == "ribbon-minimized")
                        RibbonMinimized = value == "1";
                    else if (name == "text-size" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double percent) && percent >= 50 && percent <= 300)
                        TextScale = percent / 100;
                    else if (name == "io-panel-width" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double io) && io >= 200 && io <= 3000)
                        IoPanelWidth = io;
                    else if (name == "program" && ProgramStart.FromLine(value) is ProgramStart program)
                        Programs.Add(program);
                    else if (name == "open" || name == "closed")
                        expanded[value] = name == "open";
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
            }
        }

        public static void Save(double explorerWidth, Dictionary<string, bool> expanded, bool recordFromStart, bool dark)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var lines = new List<string> { "explorer-width=" + explorerWidth.ToString("0", CultureInfo.InvariantCulture), "record-from-start=" + (recordFromStart ? "1" : "0"), "theme=" + (ThemeOfWindows ? "windows" : dark ? "dark" : "light"),
                    "ribbon-minimized=" + (RibbonMinimized ? "1" : "0"),
                    "text-size=" + (TextScale * 100).ToString("0", CultureInfo.InvariantCulture),
                    "io-panel-width=" + IoPanelWidth.ToString("0", CultureInfo.InvariantCulture),
                    "function-ids=" + (ShowAliases ? "1" : "0"), "animate-all=" + (AnimateAll ? "1" : "0"),
                    "threads-share=" + ThreadsShare.ToString("0.00", CultureInfo.InvariantCulture) };
                if (WindowSize.Width > 0)
                    lines.Add(string.Format(CultureInfo.InvariantCulture, "window={0:0},{1:0},{2}", WindowSize.Width, WindowSize.Height, Maximized ? "max" : "normal"));
                lines.AddRange(Programs.Select(p => "program=" + p.Line));
                lines.AddRange(expanded.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Value ? "open=" : "closed=") + kv.Key));
                File.WriteAllLines(FilePath, lines);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
            }
        }
    }
}

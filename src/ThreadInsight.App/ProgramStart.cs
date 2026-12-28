// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace ThreadInsight.App
{
    /// <summary>A program the viewer starts (File > Start program…): its file, its arguments and its working folder ("": the file's own).</summary>
    sealed record ProgramStart(string File, string Arguments = "", string Folder = "")
    {
        const string Runtime = "ThreadInsightRuntime.dll";

        /// <summary>
        /// Where the hook runtime is: beside the viewer in the extension's folder, else where the extension installed it. Null:
        /// not found (the program is started all the same: it may have its own copy).
        /// </summary>
        public static string? RuntimeFolder()
        {
            foreach (string folder in new[]
            {
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "runtime")),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThreadInsight", "runtime"),
            })
                if (System.IO.File.Exists(Path.Combine(folder, Runtime)))
                    return folder;
            return null;
        }

        /// <summary>
        /// Starts it, with the runtime's folder first in its PATH: a DLL with hooks finds the runtime there, also in a program
        /// that has none itself, and nothing is copied into the program's folder. Throws as Process.Start does.
        /// </summary>
        public Process Start()
        {
            var info = new ProcessStartInfo(File, Arguments)
            {
                UseShellExecute = false,
                WorkingDirectory = Folder.Length > 0 ? Folder : Path.GetDirectoryName(File),
            };
            if (RuntimeFolder() is string runtime)
                info.Environment["PATH"] = runtime + ";" + (info.Environment.TryGetValue("PATH", out string? path) ? path : "");
            return Process.Start(info)!;
        }

        // A line of the viewer's settings; a tab is in no file name (in the arguments: a space).
        public string Line => string.Join("\t", File, Arguments.Replace('\t', ' '), Folder);

        public static ProgramStart? FromLine(string line) =>
            line.Split('\t') is { Length: 3 } parts && parts[0].Length > 0 ? new ProgramStart(parts[0], parts[1], parts[2]) : null;

        /// <summary>The program put first in the list of the last ones (once, whatever its arguments were before), at most eight.</summary>
        public void Remember(List<ProgramStart> last)
        {
            last.RemoveAll(p => string.Equals(p.File, File, StringComparison.OrdinalIgnoreCase));
            last.Insert(0, this);
            if (last.Count > 8)
                last.RemoveRange(8, last.Count - 8);
        }
    }
}

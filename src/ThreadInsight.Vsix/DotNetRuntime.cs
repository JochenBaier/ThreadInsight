// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace ThreadInsight.Vsix
{
    /// <summary>
    /// Whether the .NET the viewer runs on is there. Without it Windows' message box came instead of the viewer, and the program
    /// started without one. Looked for where the viewer's own start looks (apphost): DOTNET_ROOT, the place in the registry,
    /// Program Files.
    /// </summary>
    static class DotNetRuntime
    {
        public const string Name = ".NET 10 Desktop Runtime (x64)";
        // Microsoft's link to the newest 10.0 installer: the right file at once (its pages offer many).
        public const string Installer = "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe";

        public static bool Installed
        {
            get
            {
                try
                {
                    string shared = Path.Combine(Root(), "shared");
                    // A preview ("10.0.0-rc.1") does not do for a release.
                    bool Has(string framework) => Directory.Exists(Path.Combine(shared, framework)) &&
                        Directory.GetDirectories(Path.Combine(shared, framework), "10.*").Any(d => Path.GetFileName(d).IndexOf('-') < 0);
                    return Has("Microsoft.NETCore.App") && Has("Microsoft.WindowsDesktop.App");
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException || e is ArgumentException)
                {
                    return true; // can't be told: the viewer's own start says it
                }
            }
        }

        static string Root()
        {
            foreach (var variable in new[] { "DOTNET_ROOT_X64", "DOTNET_ROOT" })
                if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set)
                    return set;
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
            using (var key = machine.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64"))
                if (key?.GetValue("InstallLocation") is string { Length: > 0 } place)
                    return place;
            return Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        }
    }
}

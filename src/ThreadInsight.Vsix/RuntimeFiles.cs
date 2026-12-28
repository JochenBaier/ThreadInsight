// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ThreadInsight.Vsix
{
    /// <summary>The runtime's files, from the extension to the folder the projects point to.</summary>
    static class RuntimeFiles
    {
        /// <summary>
        /// Replaces the files that are missing or older there: all of them, or none (a DLL with the .lib and the build settings
        /// of another version would be a mix). Null: they are up to date; else why not.
        /// </summary>
        public static string? Install(string from, string to)
        {
            for (int tries = 1; ; tries++)
                try
                {
                    // One at a time: several Visual Studios opened after an update took each other's files away.
                    using (var alone = new Mutex(false, @"Local\ThreadInsightRuntimeFiles"))
                    {
                        if (!Wait(alone))
                            throw new IOException("Another Visual Studio is installing them.");
                        try
                        {
                            Replace(from, to);
                        }
                        finally
                        {
                            alone.ReleaseMutex();
                        }
                    }
                    return null;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // A build copies the DLL just now.
                    if (tries == 5)
                        return e.Message;
                    Thread.Sleep(200);
                }
        }

        static bool Wait(Mutex alone)
        {
            try
            {
                return alone.WaitOne(1000);
            }
            catch (AbandonedMutexException) // the one before ended in the middle: what it left is replaced now
            {
                return true;
            }
        }

        static void Replace(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string left in Directory.GetFiles(to, "*.old").Concat(Directory.GetFiles(to, "*.new")))
                Delete(left); // of an earlier time: a DLL that was in use then
            // Only by a newer one: a developer's own newer runtime (a build of this repository) is not replaced by an older bundled one.
            var files = Directory.GetFiles(from).Select(f => (Source: f, Target: Path.Combine(to, Path.GetFileName(f))))
                .Where(f => !File.Exists(f.Target) || File.GetLastWriteTimeUtc(f.Source) > File.GetLastWriteTimeUtc(f.Target)).ToList();
            string id = "." + Guid.NewGuid().ToString("N").Substring(0, 8);
            var moved = new List<(string Target, bool Before)>();
            try
            {
                foreach (var (source, target) in files)
                    File.Copy(source, target + id + ".new");
                foreach (var (_, target) in files)
                {
                    // Moved aside, not overwritten: Windows allows that also for a DLL a program has loaded.
                    bool before = File.Exists(target);
                    if (before)
                        File.Move(target, target + id + ".old");
                    moved.Add((target, before));
                    File.Move(target + id + ".new", target);
                }
            }
            catch
            {
                foreach (var (target, before) in moved)
                {
                    Delete(target);
                    if (before)
                        Try(() => File.Move(target + id + ".old", target));
                }
                foreach (var (_, target) in files)
                    Delete(target + id + ".new");
                throw;
            }
            foreach (var (target, before) in moved)
                if (before)
                    Delete(target + id + ".old");
        }

        static void Delete(string file) => Try(() =>
        {
            if (File.Exists(file))
                File.SetAttributes(file, FileAttributes.Normal); // a read-only one can't be deleted
            File.Delete(file);
        });

        static void Try(Action action)
        {
            try
            {
                action();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
            }
        }
    }
}

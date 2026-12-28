// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Runtime.InteropServices;
using ThreadInsight.Vsix;

// The extension's installation of the runtime: all files or none, also while a program has the old DLL loaded.
static class RuntimeInstall
{
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static void Check()
    {
        string root = Path.Combine(Path.GetTempPath(), "ThreadInsightChecks-" + Guid.NewGuid().ToString("N"));
        string from = Path.Combine(root, "extension"), to = Path.Combine(root, "installed");
        string[] names = { "a.targets", "b.dll", "c.lib" };
        IntPtr loaded = IntPtr.Zero;
        try
        {
            Directory.CreateDirectory(from);
            void Version(string text, int age)
            {
                foreach (string name in names)
                {
                    File.WriteAllText(Path.Combine(from, name), text);
                    File.SetLastWriteTimeUtc(Path.Combine(from, name), DateTime.UtcNow.AddDays(-age));
                }
            }
            string There() => string.Join(" ", names.Select(n => File.ReadAllText(Path.Combine(to, n))));
            string[] Others() => Directory.GetFiles(to).Select(f => Path.GetFileName(f)!).Except(names).ToArray();

            Version("1", 9);
            Require(RuntimeFiles.Install(from, to) == null && There() == "1 1 1", "the first installation");

            // The second file is a DLL that a program has loaded: it can't be overwritten.
            string dll = Path.Combine(to, "b.dll");
            DateTime old = File.GetLastWriteTimeUtc(dll);
            File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), dll, true);
            File.SetLastWriteTimeUtc(dll, old);
            loaded = NativeLibrary.Load(dll);
            Version("2", 8);
            string? problem = RuntimeFiles.Install(from, to);
            Require(problem == null && There() == "2 2 2", $"an update with the DLL loaded: {problem}, {There()}");
            NativeLibrary.Free(loaded);
            loaded = IntPtr.Zero;

            // The last one can be neither replaced nor moved: the others stay as they were.
            Version("3", 7);
            using (new FileStream(Path.Combine(to, "c.lib"), FileMode.Open, FileAccess.Read, FileShare.Read))
                problem = RuntimeFiles.Install(from, to);
            Require(problem != null && There() == "2 2 2", $"an update with a file blocked: {problem}, {There()}");
            Require(RuntimeFiles.Install(from, to) == null && There() == "3 3 3", "the update after it");
            Require(Others().Length == 0, "left there: " + string.Join(", ", Others()));

            // Read-only files there: replaced too, and nothing left.
            foreach (string name in names)
                File.SetAttributes(Path.Combine(to, name), FileAttributes.ReadOnly);
            Version("4", 6);
            Require(RuntimeFiles.Install(from, to) == null && There() == "4 4 4" && Others().Length == 0, "read-only files: " + There() + ", left " + string.Join(", ", Others()));

            // Several at the same moment (as many Visual Studios opened after an update).
            for (int round = 0; round < 25; round++)
            {
                foreach (string name in names)
                    File.SetLastWriteTimeUtc(Path.Combine(to, name), DateTime.UtcNow.AddDays(-20));
                using var go = new Barrier(8);
                var problems = new string?[8];
                var all = Enumerable.Range(0, 8).Select(i => new Thread(() => { go.SignalAndWait(); problems[i] = RuntimeFiles.Install(from, to); })).ToList();
                all.ForEach(x => x.Start());
                all.ForEach(x => x.Join());
                Require(problems.All(x => x == null), "8 at once: " + problems.FirstOrDefault(x => x != null));
                Require(names.All(n => File.Exists(Path.Combine(to, n))) && There() == "4 4 4" && Others().Length == 0, "8 at once: " + string.Join(", ", Directory.GetFiles(to)));
            }

            Version("0", 30);
            Require(RuntimeFiles.Install(from, to) == null && There() == "4 4 4", "an older version replaced a newer one");
        }
        finally
        {
            if (loaded != IntPtr.Zero)
                NativeLibrary.Free(loaded);
            Directory.Delete(root, true);
        }
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// A 32-bit program: the viewer says that this is why it can't be watched (it asked for a rebuild with hooks).
using System.Diagnostics;
using ThreadInsight.Core;

static class Programs32
{
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static void Told()
    {
        // Windows' own 32-bit ping, with a file of the runtime's name next to it.
        string windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "PING.EXE");
        string dir = Directory.CreateTempSubdirectory("threadinsight32").FullName, program = Path.Combine(dir, "ping32.exe"), runtime = Path.Combine(dir, "ThreadInsightRuntime.dll");
        File.Copy(windows, program);
        File.WriteAllText(runtime, "");
        using var p = Process.Start(new ProcessStartInfo(program, "-n 60 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            Require(!SharedBlock.Is32Bit(Environment.ProcessId), "this program is x64");
            Require(SharedBlock.Is32Bit(p.Id), "ping is a 32-bit program");
            Require(LiveSession.TryStart(p.Id, out string? problem) == null && problem == SharedBlock.Only64Bit, $"attached to: {problem}");
            Require(SharedBlock.FindProcesses().Any(f => f.Pid == p.Id && f.Problem == SharedBlock.Only64Bit), "in the list with the reason");
        }
        finally
        {
            p.Kill();
            p.WaitForExit();
            File.Delete(program);
            File.Delete(runtime);
            Directory.Delete(dir);
        }
    }
}

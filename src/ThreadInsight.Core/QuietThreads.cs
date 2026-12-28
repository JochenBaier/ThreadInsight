// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace ThreadInsight.Core
{
    /// <summary>
    /// The threads of a process that the runtime has not recorded: they ran no hooked code (the OS's
    /// thread pool, a DLL without hooks), were blocked since before the attach and called nothing
    /// hooked since, or got no slot. The pages showed nothing of them; now they are listed, named by
    /// their start function and thread name (where they are now is not known: that would take
    /// stopping them to walk their stacks).
    /// </summary>
    public static class QuietThreads
    {
        /// <summary>The process's thread ids (empty if it cannot be read).</summary>
        public static List<uint> Of(int pid)
        {
            var threads = new List<uint>();
            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            if (snapshot == new IntPtr(-1))
                return threads;
            try
            {
                var entry = new THREADENTRY32 { dwSize = (uint)Marshal.SizeOf<THREADENTRY32>() };
                for (bool ok = Thread32First(snapshot, ref entry); ok; ok = Thread32Next(snapshot, ref entry))
                    if (entry.th32OwnerProcessID == (uint)pid)
                        threads.Add(entry.th32ThreadID);
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return threads;
        }

        /// <summary>The process's first thread, the one that runs main (0: not known): the one created first.</summary>
        public static uint First(int pid)
        {
            uint first = 0;
            long earliest = long.MaxValue;
            foreach (uint id in Of(pid))
            {
                IntPtr thread = OpenThread(ThreadQueryLimitedInformation, false, id);
                if (thread == IntPtr.Zero)
                    return 0; // it could be this one
                if (GetThreadTimes(thread, out long created, out _, out _, out _) && created < earliest)
                    (first, earliest) = (id, created);
                CloseHandle(thread);
            }
            return first;
        }

        /// <summary>The address a thread of the process started at (its thread function; 0: not known, or it ended: Windows gives
        /// its id to a new thread soon, of any process).</summary>
        public static ulong StartAddress(int pid, uint threadId)
        {
            IntPtr thread = OpenThread(ThreadQueryInformation, false, threadId);
            if (thread == IntPtr.Zero)
                thread = OpenThread(ThreadQueryLimitedInformation, false, threadId);
            if (thread == IntPtr.Zero)
                return 0;
            try
            {
                if (GetProcessIdOfThread(thread) != (uint)pid)
                    return 0;
                const int ThreadQuerySetWin32StartAddress = 9;
                return NtQueryInformationThread(thread, ThreadQuerySetWin32StartAddress, out IntPtr start, IntPtr.Size, IntPtr.Zero) == 0
                    ? (ulong)start.ToInt64() : 0;
            }
            finally
            {
                CloseHandle(thread);
            }
        }

        /// <summary>Whether Windows started a thread for its thread pool: those start in ntdll (at the same address in each
        /// process), the program's own at the function it gave or in the C runtime. Not the thread a debugger starts to stop
        /// the program. Null: not known (it ended).</summary>
        public static bool? StartedByWindows(int pid, uint threadId)
        {
            ulong start = StartAddress(pid, threadId);
            return start == 0 || s_ntdll.Size == 0 ? null : start >= s_ntdll.Base && start - s_ntdll.Base < s_ntdll.Size && !s_noPool.Contains(start);
        }

        static readonly HashSet<ulong> s_noPool = new HashSet<ulong>(new[] { "DbgUiRemoteBreakin", "RtlUserThreadStart" }
            .Select(name => (ulong)GetProcAddress(GetModuleHandle("ntdll.dll"), name).ToInt64()));

        static readonly (ulong Base, ulong Size) s_ntdll = FindNtdll();
        static (ulong, ulong) FindNtdll()
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            foreach (System.Diagnostics.ProcessModule m in self.Modules)
                if (string.Equals(m.ModuleName, "ntdll.dll", StringComparison.OrdinalIgnoreCase))
                    return ((ulong)m.BaseAddress.ToInt64(), (ulong)m.ModuleMemorySize);
            return (0, 0);
        }

        /// <summary>
        /// "3 threads: TppWorkerThread ×2, thread_start (\"Logger\")": the quiet threads by their start
        /// function (and name), most first; empty when there are none.
        /// </summary>
        public static IReadOnlyList<string> Describe(int pid, IEnumerable<uint> threads, ICollection<uint> recorded, Func<ulong, string> startName)
        {
            var quiet = threads.Where(t => !recorded.Contains(t)).ToList();
            return quiet.Select(t =>
                {
                    ulong start = StartAddress(pid, t);
                    string name = start != 0 ? startName(start) : "start not known";
                    return ThreadNames.Of(t) is string own ? $"{name} (\"{own}\")" : name;
                })
                .GroupBy(n => n).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key).ToList();
        }

        const uint TH32CS_SNAPTHREAD = 0x4, ThreadQueryInformation = 0x0040, ThreadQueryLimitedInformation = 0x0800;

        [StructLayout(LayoutKind.Sequential)]
        struct THREADENTRY32
        {
            public uint dwSize, cntUsage, th32ThreadID, th32OwnerProcessID;
            public int tpBasePri, tpDeltaPri;
            public uint dwFlags;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll")] static extern bool Thread32First(IntPtr snapshot, ref THREADENTRY32 entry);
        [DllImport("kernel32.dll")] static extern bool Thread32Next(IntPtr snapshot, ref THREADENTRY32 entry);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr thread, out long created, out long ended, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
        [DllImport("kernel32.dll")] static extern uint GetProcessIdOfThread(IntPtr thread);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)] static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("ntdll.dll")] static extern int NtQueryInformationThread(IntPtr thread, int infoClass, out IntPtr info, int length, IntPtr returnLength);
    }
}

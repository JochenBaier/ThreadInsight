// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ThreadInsight.Core
{
    /// <summary>
    /// The names programs give their threads (SetThreadDescription), read from the threads themselves
    /// (Windows 10 1607 and later). Kept a few seconds per thread id: ids are reused by new threads.
    /// </summary>
    public static class ThreadNames
    {
        const uint ThreadQueryLimitedInformation = 0x0800;
        static readonly TimeSpan Keep = TimeSpan.FromSeconds(5);
        static readonly Dictionary<uint, (string? Name, DateTime At)> _names = new Dictionary<uint, (string?, DateTime)>();
        static bool _unavailable;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        static extern int GetThreadDescription(IntPtr thread, out IntPtr description);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr memory);

        /// <summary>A replay: the names as recorded (the threads are gone; their ids are other threads' now).</summary>
        public static Func<uint, string?>? Override { get; set; }

        /// <summary>A recording: told each name read.</summary>
        public static Action<uint, string?>? Seen { get; set; }

        /// <summary>The thread's name, null when it has none (or it cannot be read).</summary>
        public static string? Of(uint threadId)
        {
            if (Override != null)
                return threadId == 0 ? null : Override(threadId);
            string? name = Live(threadId);
            Seen?.Invoke(threadId, name);
            return name;
        }

        static string? Live(uint threadId)
        {
            if (threadId == 0 || _unavailable)
                return null;
            lock (_names)
            {
                var now = DateTime.UtcNow;
                if (_names.TryGetValue(threadId, out var known) && now - known.At < Keep)
                    return known.Name;
                string? name = Read(threadId);
                _names[threadId] = (name, now);
                if (_names.Count > 4096)
                    _names.Clear(); // many short-lived threads: start over
                return name;
            }
        }

        static string? Read(uint threadId)
        {
            IntPtr thread = OpenThread(ThreadQueryLimitedInformation, false, threadId);
            if (thread == IntPtr.Zero)
                return null;
            try
            {
                if (GetThreadDescription(thread, out IntPtr text) < 0 || text == IntPtr.Zero)
                    return null;
                try
                {
                    string? name = Marshal.PtrToStringUni(text);
                    return string.IsNullOrWhiteSpace(name) ? null : name!.Trim();
                }
                finally
                {
                    LocalFree(text);
                }
            }
            catch (EntryPointNotFoundException)
            {
                _unavailable = true; // Windows before 10 1607
                return null;
            }
            finally
            {
                CloseHandle(thread);
            }
        }
    }
}

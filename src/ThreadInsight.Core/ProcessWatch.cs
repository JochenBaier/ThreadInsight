// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ThreadInsight.Core
{
    /// <summary>How the watched process ended.</summary>
    public sealed class ProcessExit
    {
        public ProcessExit(uint? code, DateTime time)
        {
            Code = code;
            Time = time;
        }

        public uint? Code { get; }   // null: not known (no access to the process)
        public DateTime Time { get; } // local time

        public bool Failed => Code != null && Code != 0;

        /// <summary>"0", "3 (abort: std::terminate, unhandled C++ exception, abort())", "0xC0000005 (access violation)".</summary>
        public string CodeText => Code is uint c ? ProcessWatch.Describe(c) : "unknown";
    }

    /// <summary>
    /// A handle to the attached process, kept open from the start: it tells at once when the
    /// process ends, and with what exit code (which Windows keeps only for holders of a handle).
    /// </summary>
    public sealed class ProcessWatch : IDisposable
    {
        const uint Synchronize = 0x00100000, QueryLimitedInformation = 0x1000;
        // Closed once, however often Dispose is called: Windows soon gives a closed handle's number to another object, and the
        // second close took that one away: another program's claim, for example (ProgramClaim).
        readonly SafeProcessHandle _handle;

        ProcessWatch(SafeProcessHandle handle) => _handle = handle;

        /// <summary>null: the process cannot be opened (gone already, or no access).</summary>
        public static ProcessWatch? Open(int pid)
        {
            var handle = OpenProcess(Synchronize | QueryLimitedInformation, false, pid);
            if (!handle.IsInvalid)
                return new ProcessWatch(handle);
            handle.Dispose();
            return null;
        }

        public bool HasExited => WaitForSingleObject(_handle, 0) == 0;

        /// <summary>The exit code and time once the process ended, else null.</summary>
        public ProcessExit? Exit()
        {
            if (!HasExited)
                return null;
            // (Ended: a 259 is its own, not Windows' STILL_ACTIVE.)
            uint? code = GetExitCodeProcess(_handle, out uint c) ? c : (uint?)null;
            var time = GetProcessTimes(_handle, out _, out long exit, out _, out _) && exit != 0
                ? DateTime.FromFileTimeUtc(exit).ToLocalTime() : DateTime.Now;
            return new ProcessExit(code, time);
        }

        /// <summary>The exit code in words where Windows or the C runtime gives it a meaning.</summary>
        public static string Describe(uint code)
        {
            string? meaning = code switch
            {
                0 => null,
                3 => "abort: std::terminate, an unhandled C++ exception or abort()",
                0xC0000005 => "access violation",
                0xC00000FD => "stack overflow",
                0xC0000409 => "fail fast: stack buffer overrun, std::terminate or abort()",
                0xC0000374 => "heap corruption",
                0xC0000094 => "integer division by zero",
                0xC000008E => "floating point division by zero",
                0xC000001D => "illegal instruction",
                0xC0000017 => "out of memory",
                0xC0000135 => "a DLL was not found",
                0xC0000142 => "a DLL failed to initialize",
                0xC000013A => "Ctrl+C",
                0x80000003 => "breakpoint (DebugBreak, an assert)",
                0xE06D7363 => "unhandled C++ exception",
                0x40010004 => "ended by the debugger",
                _ => null,
            };
            string number = code > 0xFFFF ? $"0x{code:X8}" : code.ToString();
            return meaning != null ? $"{number} ({meaning})" : number;
        }

        public void Dispose() => _handle.Dispose();

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        [DllImport("kernel32.dll")]
        static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

        [DllImport("kernel32.dll")]
        static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    }
}

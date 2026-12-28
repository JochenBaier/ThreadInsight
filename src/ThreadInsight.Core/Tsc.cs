// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Runtime.InteropServices;

namespace ThreadInsight.Core
{
    // The CPU's time stamp counter, read in the viewer: the clock the events carry (the invariant TSC
    // is the same for all processes on the machine). "Now" from it needs no calibration and does not
    // follow wall clock steps; computing it from the wall clock and the runtime's 20 ms calibration
    // drifts by the calibration's error (1 % is 1 s after 2 minutes).
    public static class Tsc
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate ulong ReadTsc();

        static readonly ReadTsc? s_read = Create();

        // The counter now; null where it cannot be read (not x64, no executable memory).
        public static ulong? Now => s_read?.Invoke();

        static ReadTsc? Create()
        {
            if (IntPtr.Size != 8)
                return null;
            // rdtsc; shl rdx, 32; or rax, rdx; ret
            byte[] code = { 0x0F, 0x31, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09, 0xD0, 0xC3 };
            try
            {
                IntPtr memory = VirtualAlloc(IntPtr.Zero, (UIntPtr)code.Length, MemCommit | MemReserve, PageReadWrite);
                if (memory == IntPtr.Zero)
                    return null;
                Marshal.Copy(code, 0, memory, code.Length);
                if (!VirtualProtect(memory, (UIntPtr)code.Length, PageExecuteRead, out _))
                    return null;
                return Marshal.GetDelegateForFunctionPointer<ReadTsc>(memory);
            }
            catch (Exception)
            {
                return null;
            }
        }

        const uint MemCommit = 0x1000, MemReserve = 0x2000, PageReadWrite = 0x04, PageExecuteRead = 0x20;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint old);
    }
}

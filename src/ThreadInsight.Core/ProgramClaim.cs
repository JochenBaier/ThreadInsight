// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ThreadInsight.Core
{
    /// <summary>
    /// An event that says something by being there, as long as someone holds it; nobody sets it. Opened with no more rights than
    /// that takes: one of a viewer that runs as administrator can be held too (EventWaitHandle asks to set it as well: denied).
    /// </summary>
    static class HeldEvent
    {
        /// <param name="first">Made now: nobody else held it.</param>
        /// <exception cref="UnauthorizedAccessException">Someone holds it, and it can't be opened.</exception>
        public static SafeWaitHandle Make(string name, out bool first)
        {
            const uint ManualReset = 1, Synchronize = 0x00100000;
            const int AccessDenied = 5, AlreadyExists = 183;
            var handle = CreateEventExW(IntPtr.Zero, name, ManualReset, Synchronize);
            int error = Marshal.GetLastWin32Error();
            first = error != AlreadyExists;
            if (!handle.IsInvalid)
                return handle;
            handle.Dispose();
            throw error == AccessDenied ? new UnauthorizedAccessException($"Access to '{name}' is denied.") : (Exception)new Win32Exception(error);
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeWaitHandle CreateEventExW(IntPtr attributes, string name, uint flags, uint access);
    }

    /// <summary>
    /// This viewer has a program: it holds the program's event "Local\ThreadInsight_&lt;pid&gt;_viewer" (BlockLayout.WakeEvent; the
    /// program's hooks are awake meanwhile). Only the one that made the event has the claim (Windows lets one be the first),
    /// and only the claim's holder lets a program go on that stands at its start (lv::kWaitForViewerMs). There is no other way
    /// to do that, so nobody lets another viewer's program go on, however long a thread stands between two of its steps.
    /// A session keeps the claim until its last write into the program's memory (LiveSession.CloseBlock): given up sooner,
    /// another viewer took the program, and the old session's end switched its recording off.
    /// A viewer that crashes gives up its claims too: Windows closes the events.
    /// </summary>
    public sealed class ProgramClaim : IDisposable
    {
        readonly object _lock = new object();
        readonly int _pid;
        readonly bool _first; // false: the event was there already, another one has the claim
        SafeWaitHandle? _event; // null: given up, or handed over

        ProgramClaim(int pid, SafeWaitHandle made, bool first)
        {
            _pid = pid;
            _event = made;
            _first = first;
        }

        public int Pid => _pid;

        /// <summary>The program's claim; null: another one has it.</summary>
        public static ProgramClaim? TryTake(int pid)
        {
            try
            {
                var claim = Open(pid);
                if (claim._first)
                    return claim;
                claim.Dispose();
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null; // another viewer's, which lets nobody open it
            }
        }

        /// <summary>For a program attached to by hand. Null (with the problem): it stands at its start, and this viewer can't
        /// let it go on: another viewer has it, or its event can't be opened. Not attached to then: holding the event too,
        /// this viewer hid that the other one had ended (crashed), and the program stood for the whole 30 s.
        /// </summary>
        internal static ProgramClaim? ByHand(int pid, out string? problem)
        {
            problem = null;
            ProgramClaim claim;
            try
            {
                claim = Open(pid);
            }
            catch (UnauthorizedAccessException)
            {
                problem = "is shown by a viewer that runs as administrator: close that one, or start this viewer as administrator too";
                return null;
            }
            bool? stands = SharedBlock.StandsAtStart(pid);
            if (stands == false || stands == true && claim._first)
                return claim;
            claim.Dispose();
            problem = stands == true ? "is being loaded by another viewer (it stands at its start until then): try again in a moment"
                : "may stand at its start, and this viewer can't let it go on: try again in a moment (if it runs as administrator, start the viewer as administrator too)";
            return null;
        }

        /// <summary>The program's hooks are awake also if another one has the claim (a session of this viewer that still ends);
        /// LetGoOn does nothing then, the other one does it.</summary>
        internal static ProgramClaim Open(int pid)
        {
            var made = HeldEvent.Make(BlockLayout.WakeEvent(pid), out bool first);
            return new ProgramClaim(pid, made, first);
        }

        /// <summary>Lets a program go on that stands at its start and that nobody has the claim of.</summary>
        internal static void Release(int pid)
        {
            if (!SharedBlock.WaitsForViewer(pid))
                return; // (its hooks would be awake for a moment, for nothing)
            using (var claim = TryTake(pid))
            {
                if (claim == null)
                    return; // another viewer's
                BeforeRelease?.Invoke();
            }
        }
        /// <summary>For the start checks: called when Release has decided to let the program go on and has not done it yet.</summary>
        internal static Action? BeforeRelease;

        /// <summary>The program goes on if it stands at its start (and this is the claim).</summary>
        public void LetGoOn()
        {
            lock (_lock) // not while it is given up
                if (_first && _event != null)
                    SharedBlock.LetGoOn(_pid);
        }

        /// <summary>The same claim for a new owner (the session); this object has nothing any more, its Dispose does nothing.
        /// Null: it had nothing.</summary>
        internal ProgramClaim? HandOver()
        {
            lock (_lock)
            {
                if (_event == null)
                    return null;
                var moved = new ProgramClaim(_pid, _event, _first);
                _event = null;
                return moved;
            }
        }

        /// <summary>Gives the claim up. The program goes on if it still stands: it looks for the claim every 50 ms, and one
        /// held for less was not seen, nor missed (it stood for up to 5 s more).</summary>
        public void Dispose()
        {
            lock (_lock)
            {
                try
                {
                    LetGoOn();
                }
                finally
                {
                    _event?.Dispose();
                    _event = null;
                }
            }
        }
    }
}

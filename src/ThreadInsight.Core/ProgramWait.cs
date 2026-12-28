// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ThreadInsight.Core
{
    /// <summary>
    /// Waits for the next program with ThreadInsight hooks. While it exists a program that starts records its calls from the
    /// first one and stands still there until it is told to go on (lv::kWaitingViewerEvent, lv::kWaitForViewerMs).
    /// Several viewers may wait at once (Visual Studio's, one for each solution): a program is taken by one of them, the one
    /// that gets its claim (ProgramClaim).
    /// A program nobody takes goes on at once when it is clear that nobody will, else by itself after 5 s at most
    /// (lv::kViewerLooksMs): one this viewer can't read or can't let go on (another one may), and one that stood already when the other viewer
    /// began to wait. Not sooner: that other viewer may only be busy, and its program's start was lost.
    /// Following one program (the VS extension's viewer, --follow): only a program of that file is taken, the others go on at
    /// once; and the programs there before are those of the attach, not of the program's end, so one started again at once
    /// (before the viewer saw the end) is the next one too (missed, and another program taken).
    /// </summary>
    public sealed class ProgramWait : IDisposable
    {
        readonly HashSet<int> _known; // not the next one: there before the wait, or another viewer's
        SafeWaitHandle? _waiting; // null: a viewer that runs as administrator holds the event, and this one can't open it
        bool _over;
        readonly string? _program; // only a program of this file (its full path); null: any

        // The programs with a block now: not the next one. (Not every process there now: Windows soon gives an ended
        // process's id to a new one, and the program started next was never taken.) Listed before the event is there:
        // a program looks for the event before it makes its block, so one listed here does not wait for this viewer.
        public ProgramWait() : this(Programs())
        {
        }

        /// <param name="known">The programs that are not the next one.</param>
        /// <param name="program">Only a program of this file (its full path); null: any.</param>
        public ProgramWait(IEnumerable<int> known, string? program = null)
        {
            _known = new HashSet<int>(known);
            _program = program;
            Hold();
        }

        // The event is there already when it can't be opened: programs see that a viewer waits. Asked again at each look: the
        // other viewer may stop waiting.
        void Hold()
        {
            if (_waiting != null || _over)
                return;
            try
            {
                _waiting = HeldEvent.Make(SharedBlock.WaitingViewerEvent, out _);
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        public static List<int> Programs() =>
            SharedBlock.FindProcesses(diagnose: false).Where(p => p.Problem == null).Select(p => p.Pid).ToList();

        /// <summary>
        /// The program to attach to, if one has started: the first started of the new ones, not a child process it started
        /// right away (both can appear between two looks), and not one another viewer has taken. The waiting is over then, and
        /// the others go on at once, unless another viewer still waits (it takes one of them).
        /// </summary>
        /// <param name="claim">The program's claim: for LiveSession.TryStart, else to be disposed.</param>
        public bool Look(out int pid, out ProgramClaim? claim)
        {
            pid = 0;
            claim = null;
            Hold();
            var started = SharedBlock.FindProcesses(_known, diagnose: false);
            foreach (var p in started.Where(p => p.Problem == null && SharedBlock.IsReady(p.Pid)).OrderBy(p => StartTime(p.Pid)))
            {
                // One this viewer could not let go on is not taken (it stood for 30 s instead of 5). Asked again at the
                // next look: it may have been for a moment.
                if (SharedBlock.StandsAtStart(p.Pid) == null)
                    continue;
                // Another program than the one followed: not taken, and it goes on now if it stands (another viewer that
                // waits too may still attach to it, later than its start). Not when its file can't be told: taken then.
                if (_program != null && SharedBlock.ImagePath(p.Pid) is string image && !string.Equals(image, _program, StringComparison.OrdinalIgnoreCase))
                {
                    _known.Add(p.Pid);
                    ProgramClaim.Release(p.Pid);
                    continue;
                }
                // Before the waiting ends: the program goes on when it sees neither of the two.
                claim = ProgramClaim.TryTake(p.Pid);
                if (claim != null)
                {
                    pid = p.Pid;
                    break;
                }
                _known.Add(p.Pid);
            }
            if (claim == null)
                return false;
            try
            {
                Dispose();
                // (A viewer that begins to wait after this look may still take one of them, or finds it gone on.)
                if (!OthersWait())
                    foreach (var p in started)
                        if (p.Pid != pid)
                            ProgramClaim.Release(p.Pid);
            }
            catch
            {
                claim.Dispose(); // the caller does not get it
                claim = null;
                throw;
            }
            return true;
        }

        static bool OthersWait()
        {
            try
            {
                if (!EventWaitHandle.TryOpenExisting(SharedBlock.WaitingViewerEvent, out var handle))
                    return false;
                handle.Dispose();
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true; // a viewer that runs as administrator
            }
        }

        public void Dispose()
        {
            _over = true;
            _waiting?.Dispose();
            _waiting = null;
        }

        static DateTime StartTime(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                    return process.StartTime;
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is Win32Exception)
            {
                return DateTime.MaxValue; // ended already
            }
        }
    }
}

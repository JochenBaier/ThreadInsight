// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;

namespace ThreadInsight.Core
{
    // Who holds each Win32 mutex, from the events: the runtime's lock table has the critical sections and SRW locks only (their
    // owners are written by the lock calls), a mutex is taken by a wait. A wait that got it (signalled, abandoned, or all of
    // several), then ReleaseMutex calls of its owner, as many as it took it (it can take it again while it holds it). Only a
    // handle the runtime named a mutex when it was made or opened (CreateMutex, OpenMutex; not one made with its creator as its
    // owner): a wait on another object says nothing of an owner, and a handle value used again for an event after a close is
    // that event's then (the naming log). A mutex with a name is one object by it, whichever handle (CreateMutex and OpenMutex
    // of one name in two threads); one without is its handle as named when it was taken.
    // The threads' events are read slot by slot, not in their time order: a take older than the owner's is over already (it
    // was released before the owner got it), and a newer one means the owner released it (that release not read yet: kept in
    // _mutexesPassedOn until it is, else it was a release of a mutex not known, and what else the thread holds was forgotten,
    // a deadlock with it not seen).
    // Not known any more: the owner's events have a gap (lost, or from before the viewer came), or it released a mutex not
    // known as its own (another handle of it, DuplicateHandle; SignalObjectAndWait on a handle not known): what it holds is
    // not known then. ReleaseMutexWhenCallbackReturns counts as the release (made when the callback returns).
    internal sealed partial class StoryBuilder
    {
        sealed class MutexOwner
        {
            public int Slot;
            public uint Generation;
            public int Count;     // times taken and not released
            public ulong Since;   // when it got it (the latest wait that did)
        }
        readonly Dictionary<string, MutexOwner> _mutexOwners = new Dictionary<string, MutexOwner>(StringComparer.Ordinal);
        // Taken by another thread since (Until: when that one got it): how many releases of the thread that had it are still
        // to be read. Its takes from before Until read only now (it had taken it twice) are over too, also when the other
        // thread has given it back meanwhile (it was the owner again then, and its last release one of a mutex not known).
        readonly Dictionary<(string Key, int Slot, uint Generation), (int Count, ulong Until)> _mutexesPassedOn =
            new Dictionary<(string, int, uint), (int, ulong)>();
        void MutexPassedOn(string key, int slot, uint generation, int count, ulong until)
        {
            _mutexesPassedOn.TryGetValue((key, slot, generation), out var before); // none: 0, 0
            _mutexesPassedOn[(key, slot, generation)] = (before.Count + count, Math.Max(before.Until, until));
        }

        OsHandle? MutexAt(ulong handle, ulong tsc) => handle != 0 && HandleOfAt(handle, tsc) is OsHandle h && h.Kind == HandleKind.Mutex ? h : null;

        // The mutex a handle was at a time (null: not one): by its name ("Local\\x" is "x": the program's session), else the
        // handle as named then; also a name the runtime cut (100 characters: two such may be other mutexes). "Global\\x" is
        // another mutex than "x" (in a service, session 0, the same: not known here, a limit).
        string? MutexKey(ulong handle, ulong tsc)
        {
            if (MutexAt(handle, tsc) is not OsHandle named)
                return null;
            const string prefix = "mutex ";
            string name = named.Name.Length > prefix.Length ? named.Name.Substring(prefix.Length) : "";
            if (name.Length == 0 || name.Length >= MutexNameKept)
                return $"{handle:x} {named.Since}";
            return name.StartsWith(@"Local\", StringComparison.Ordinal) ? name.Substring(6) : name;
        }
        const int MutexNameKept = 100; // lv_os.cpp name_mutex: "mutex %.100s"

        // A wait got the mutex.
        void MutexTaken(int slot, uint generation, ulong handle, ulong tsc)
        {
            if (MutexKey(handle, tsc) is not string key)
                return;
            if (_mutexOwners.TryGetValue(key, out var owner))
            {
                if (owner.Slot == slot && owner.Generation == generation)
                {
                    owner.Count++;
                    if (tsc > owner.Since)
                        owner.Since = tsc;
                    return;
                }
                if (tsc < owner.Since)
                {
                    MutexPassedOn(key, slot, generation, 1, owner.Since); // another thread's take before the owner's: released already
                    return;
                }
                MutexPassedOn(key, owner.Slot, owner.Generation, owner.Count, tsc);
            }
            else if (_mutexesPassedOn.TryGetValue((key, slot, generation), out var passed) && tsc < passed.Until)
            {
                MutexPassedOn(key, slot, generation, 1, passed.Until);
                return;
            }
            _mutexesPassedOn.Remove((key, slot, generation)); // its releases from before are all read, those not seen too
            _mutexOwners[key] = new MutexOwner { Slot = slot, Generation = generation, Count = 1, Since = tsc };
        }

        // A thread released a mutex or will release it (a release by its owner does not fail). True: one not known as its own
        // (another handle of a mutex it holds?): what it holds is not known, once the call did not fail (one not its owner
        // made fails: nothing changes; Wakes.Returned). A release older than another thread's take is of an earlier take.
        bool MutexReleased(int slot, uint generation, ulong handle, ulong tsc)
        {
            if (MutexKey(handle, tsc) is not string key)
                return true;
            _mutexOwners.TryGetValue(key, out var owner);
            // (A thread's own events are in order: releases still to be read are of before it took the mutex again.)
            if (_mutexesPassedOn.TryGetValue((key, slot, generation), out var left))
            {
                if (left.Count > 1)
                    _mutexesPassedOn[(key, slot, generation)] = (left.Count - 1, left.Until);
                else
                    _mutexesPassedOn.Remove((key, slot, generation));
                return false;
            }
            if (owner == null)
                return true;
            if (owner.Slot == slot && owner.Generation == generation)
            {
                if (tsc >= owner.Since && --owner.Count <= 0)
                    _mutexOwners.Remove(key);
                return false;
            }
            return tsc >= owner.Since;
        }

        // A gap in the slot's events (or another thread has it): what it holds is not known any more.
        void ForgetMutexesOf(int slot)
        {
            if (_mutexesPassedOn.Count > 0)
                foreach (var passed in new List<(string Key, int Slot, uint Generation)>(_mutexesPassedOn.Keys))
                    if (passed.Slot == slot)
                        _mutexesPassedOn.Remove(passed);
            if (_mutexOwners.Count == 0)
                return;
            var gone = new List<string>();
            foreach (var kv in _mutexOwners)
                if (kv.Value.Slot == slot)
                    gone.Add(kv.Key);
            foreach (string key in gone)
                _mutexOwners.Remove(key);
        }

        // Who holds the mutex a wait waits for: null when it is not a mutex, its owner is not known, or the wait can end
        // otherwise. Only WaitForSingleObject, one object (WaitForMultipleObjects for any of several says only its first, and
        // another may end it; an Ex wait may be ended by an APC). Its time-out is not known: a cycle of waits with one ends then.
        MutexOwner? MutexOwnerOf(TreeFrame wait, FunctionInfo info) =>
            wait.Object != 0 && wait.AlsoOn == null && info.Method == "WaitForSingleObject"
            && MutexKey(wait.Object, wait.Start != 0 ? wait.Start : ulong.MaxValue) is string key && _mutexOwners.TryGetValue(key, out var owner) ? owner : null;
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;

namespace ThreadInsight.Core
{
    // How often each function is called, from the pair counts at two looks: what the early muting goes by (LiveSession.MuteEarly).
    // Counted per thread (slot and generation). The threads' counts were added up first and the sums compared: a thread that
    // ended took its whole count with it, and a hot function called by short threads was never seen.
    internal sealed class CallRates
    {
        sealed class Counts
        {
            public uint Generation;
            public bool Known; // its counts at a look before; false: it could not be read then
            public readonly Dictionary<(ulong Caller, ulong Callee), ulong> Pairs = new Dictionary<(ulong, ulong), ulong>();
        }
        readonly Dictionary<int, Counts> _slots = new Dictionary<int, Counts>();
        DateTime _at;
        bool _started;

        /// <summary>The next look only notes the counts: the ones noted are old.</summary>
        public void Restart()
        {
            _started = false;
            _slots.Clear();
        }

        /// <summary>Calls per second of each function called since the look before; null: no look before this one.</summary>
        public Dictionary<ulong, double>? Look(BlockSnapshot snapshot, DateTime now)
        {
            double seconds = (now - _at).TotalSeconds;
            var calls = _started && seconds > 0 ? new Dictionary<ulong, double>() : null;
            foreach (var kv in snapshot.Slots)
            {
                if (!_slots.TryGetValue(kv.Key, out var slot))
                    _slots[kv.Key] = slot = new Counts { Known = true }; // a new slot: its thread came since the look before
                if (slot.Generation != kv.Value.Generation)
                    slot.Pairs.Clear(); // another thread: its counts began at 0
                slot.Generation = kv.Value.Generation;
            }
            Counts? last = null;
            int lastSlot = -1;
            foreach (var e in snapshot.Edges) // slot by slot
            {
                if (e.Slot != lastSlot || last == null)
                {
                    lastSlot = e.Slot;
                    if (!_slots.TryGetValue(e.Slot, out last))
                        _slots[e.Slot] = last = new Counts { Known = true };
                }
                var pair = (e.Caller, e.Callee);
                last.Pairs.TryGetValue(pair, out ulong before);
                if (e.Count == before)
                    continue;
                last.Pairs[pair] = e.Count;
                if (calls != null && last.Known && e.Count > before)
                    calls[e.Callee] = (calls.TryGetValue(e.Callee, out double n) ? n : 0) + (e.Count - before);
            }
            foreach (int s in snapshot.Slots.Keys)
                _slots[s].Known = true;
            foreach (int s in snapshot.UnavailableSlots)
                if (!_slots.ContainsKey(s))
                    _slots[s] = new Counts(); // never read yet: what it counted so far is not of the next look
            if (calls != null)
                foreach (ulong f in new List<ulong>(calls.Keys))
                    calls[f] /= seconds;
            _at = now;
            _started = true;
            return calls;
        }
    }
}

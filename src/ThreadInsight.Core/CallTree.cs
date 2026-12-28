// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>A function in a thread's call tree: all its calls on the same path, merged.</summary>
    public sealed partial class CallTreeNode
    {
        public int Id { get; internal set; }
        public int Depth { get; internal set; }              // call depth in the thread (from the events)
        public string Function { get; internal set; } = "";
        /// <summary>The function's identity (its address as the model knows it; 0: none, a kind's root): the same function
        /// wherever it is called, also when its name changes (told apart from another of its name later).</summary>
        public ulong FunctionId { get; internal set; }
        /// <summary>The same for all copies of one function in the source (FunctionInfo.SourceIdentity; "": not known).</summary>
        public string SourceIdentity { get; internal set; } = "";
        /// <summary>The class it is a method of (FunctionInfo.Class; "": of none).</summary>
        public string Class { get; internal set; } = "";
        public string Key { get; internal set; } = "";      // the path of names from the thread's entry (stable)
        public long Count { get; internal set; }             // calls seen (0: running since before recording, or muted)
        public bool Returned { get; internal set; }          // a call of it was seen to return (also one whose start was lost)
        public double AverageMs { get; internal set; } = double.NaN; // of the calls that ended
        public double WaitShare { get; internal set; } = double.NaN; // of their time, spent waiting (0..1)
        public bool Waits { get; internal set; }             // it or something it called waited
        public double BusyShare { get; internal set; }       // of the last second (about), running in it, not waiting (0..1 per thread)
        public double TimeShare { get; internal set; }       // of the last second (about), in it, running or waiting (0..1 per thread)
        /// <summary>Of about the last 10 s: running in itself (not in its recorded calls, not waiting), in threads (1: one thread
        /// all the time; all the kind's threads together, not capped). Its unrecorded calls (muted, deeper than recorded) in it.
        /// Not CPU time: a call blocking where no wait is seen (Godot's SwapBuffers at vsync, in the driver) counts as running.</summary>
        public double RecentSelfBusy { get; internal set; }
        /// <summary>Of about the last 10 s: in it, running or waiting (inclusive), in threads: an OS wait's is the time waited.</summary>
        public double RecentTime { get; internal set; }
        public double RecentCallsPerSecond { get; internal set; } // its calls that ended, per second over about the last 10 s
        public double LastAgoMs { get; internal set; } = double.NaN; // since it was last called
        public bool IsLibrary { get; internal set; }
        public string Library { get; internal set; } = "";   // library code: which library (FunctionInfo.LibraryName), else ""
        public string Module { get; internal set; } = "";    // the exe or dll of its code ("" for OS calls)
        public string? SourceFile { get; internal set; }     // where it is in the source (null: not known)
        public int SourceLine { get; internal set; }         // ... the line it starts at
        public OsKind Os { get; internal set; }
        public string? Endpoint { get; internal set; }       // OS I/O: "reads clients on :47125"
        // OS I/O: what it read from or wrote to lately, by name ("socket 127.0.0.1:102", "files data\*.csv"):
        // a call can reach several (a log written to the console and a file).
        public IReadOnlyList<string> Endpoints { get; internal set; } = Array.Empty<string>();
        /// <summary>... each file and connection of its own, with its calls.</summary>
        public CallEndsNow EndCalls { get; internal set; } = CallEndsNow.None;
        /// <summary>Its count is the runtime's (it is called too often to be recorded call by call): more than its EndCalls'.</summary>
        public bool CountedOnly => MutedFrame;
        public string? WokenBy { get; internal set; }        // OS waits: the thread that ended the last wait
        public string? Wakes { get; internal set; }          // OS signals: the thread it woke last
        // OS waits: how many ended so, of those known (WaitsKnown; 0: a runtime that does not record it).
        public long WaitsKnown { get; internal set; }
        public long WaitsTimedOut { get; internal set; }
        public long WaitsAbandoned { get; internal set; }
        public long WaitsFailed { get; internal set; }
        /// <summary>"timed out: 312 of 401; abandoned mutex: 2"; null: none did, or not known.</summary>
        public string? WaitEnds
        {
            get
            {
                if (WaitsTimedOut + WaitsAbandoned + WaitsFailed == 0)
                    return null;
                var parts = new List<string>();
                if (WaitsTimedOut > 0)
                    parts.Add($"timed out: {WaitsTimedOut} of {WaitsKnown}");
                if (WaitsAbandoned > 0)
                    parts.Add($"abandoned mutex (its owner ended without releasing it): {WaitsAbandoned}");
                if (WaitsFailed > 0)
                    parts.Add($"failed: {WaitsFailed}");
                return string.Join("; ", parts);
            }
        }
        public bool Truncated { get; internal set; }         // at the recording depth: what it called is not known
        public bool Muted { get; internal set; }             // called too often to record: only known to be called
        public bool Unrecorded { get; internal set; }        // known from the runtime's pair table only: its caller's calls were not recorded
        public bool CallsNotRecorded { get; internal set; }  // its calls were not recorded (made while the recording depth was lower): Unrecorded rows
        public bool MutedFrame { get; internal set; }        // a muted function on the way to a recorded call: Count and AverageMs from the runtime's call pairs
        public bool MutedGuess { get; internal set; }        // ... and its count here is a guess: no pair of its own, or too few calls recorded before it was muted to split the pair's by
        public bool NoFunction { get; internal set; }        // the root of a thread kind without own entry: not a call
        // From the calls of it that were recorded from start to end (not a thread's never-ending loop):
        public long SeqCalls { get; internal set; }          // how many
        public long PresentIn { get; internal set; }         // of its caller's such calls, in how many it was called (at least once)
        public IReadOnlyList<int> LoopIds { get; internal set; } = Array.Empty<int>(); // calls of it that repeat (a loop: read ×10), by node id
        public int LoopMin { get; internal set; }            // ... how often per call, the fewest
        public int LoopMax { get; internal set; }            // ... and the most
        public bool LoopCut { get; internal set; }           // ... of a call with more calls than are kept in order: it repeated more often than that
        public double LoopShare { get; internal set; }       // ... in which share of its calls
        // A function that runs all the time (a thread's loop: it never returns): the calls it makes
        // every round, by node id, from the order of its first calls (pop, render, push ×N). Empty:
        // no round seen (alternatives picked at random: no group repeats).
        public IReadOnlyList<int> RoundIds { get; internal set; } = Array.Empty<int>();
        /// <summary>Its calls, also those only counted (muted), per second over about the last 10 s.</summary>
        public double CallsPerSecond { get; internal set; }

        /// <summary>
        /// All calls made below it, at every depth (the counts of its calls, of theirs, ...): a function that runs for long
        /// (main, a thread's loop) has one call, made long ago, however much goes on in it.
        /// </summary>
        public long CallsBelow { get; private set; }
        public double BelowAgoMs { get; private set; } = double.NaN; // since the last of them was made
        public double BelowPerSecond { get; private set; }           // ... and how many a second

        /// <summary>Code its thread ran before or after its entry (global objects of the program): listed with the entry's calls, not
        /// one of them.</summary>
        internal bool AroundEntry { get; set; }
        /// <summary>A call around the entry made by start-up code that has no row itself: a global object's destructor, called by
        /// the compiler's function for it.</summary>
        public bool OfStartup { get; internal set; }

        IReadOnlyList<CallTreeNode> _calls = Array.Empty<CallTreeNode>();
        /// <summary>Set when they are complete (their counts, times and own calls): the sums are made then.</summary>
        public IReadOnlyList<CallTreeNode> Calls
        {
            get => _calls;
            internal set
            {
                _calls = value;
                long below = 0;
                double ago = double.PositiveInfinity, perSecond = 0;
                foreach (var c in value)
                {
                    if (c.AroundEntry)
                        continue;
                    below += c.Count + c.CallsBelow;
                    perSecond += c.CallsPerSecond + c.BelowPerSecond;
                    if (c.LastAgoMs < ago) // (not when NaN)
                        ago = c.LastAgoMs;
                    if (c.BelowAgoMs < ago)
                        ago = c.BelowAgoMs;
                }
                CallsBelow = below;
                BelowPerSecond = perSecond;
                BelowAgoMs = double.IsPositiveInfinity(ago) ? double.NaN : ago;
            }
        }
    }

    /// <summary>A thread kind's call tree from its entry point, and where it is right now.</summary>
    public sealed class ThreadCallTree
    {
        public string Thread { get; internal set; } = "";
        public uint ThreadId { get; internal set; }
        public int Threads { get; internal set; }
        public string? SourceFile { get; internal set; }     // where its own entry function is (null: library code only)
        public string Namespace { get; internal set; } = ""; // ... and its namespace
        public string Module { get; internal set; } = "";    // ... and the exe or dll it is in ("" not known)
        public string? Name { get; internal set; }           // a thread's own name (SetThreadDescription), per thread
        public string EntryPath { get; internal set; } = "";  // for the dump: the frames from the thread's start to its entry, "name@depth > ..." 
        public CallTreeNode Root { get; internal set; } = new CallTreeNode();
        public IReadOnlyList<int> Current { get; internal set; } = Array.Empty<int>(); // node ids of its stack now, outermost first
        public bool EventsLost { get; internal set; }       // no stack now because its events were lost (its ring overflowed), no call since
        public string? WaitingIn { get; internal set; }      // the OS wait it is in now
        public DateTime? WaitingSince { get; internal set; } // ... since (null: since before recording)
        public DateTime LastEvent { get; internal set; }
        public int WaitingNode { get; internal set; }        // the node of the wait it is in now (0: not waiting)
        public int LongCall { get; internal set; }           // a call (not a wait) running for a while now (0: none)
        public double LongCallMs { get; internal set; }
        public bool Overdue { get; internal set; }           // its wait now lasts far longer than usual (not a sleep, GetMessage, accept)
        public bool Stuck { get; internal set; }             // overdue, waiting for an answer, a stuck thread or in a deadlock
        public double UsualWaitMs { get; internal set; } = double.NaN; // that wait, typically (median of the thread's recent waits there)
        public bool Deadlock { get; internal set; }          // the chain of whom it waits for comes back to it
        public bool Blocked { get; internal set; }           // it waits for a deadlock (the chain comes to one) and is not in it
        public bool DeadlockProven { get; internal set; }    // false: a step is a guess (who usually ends that wait), "probably"
        /// <summary>The deadlock in words ("" without one), the same wherever it is shown.</summary>
        public string DeadlockText => Deadlock ? DeadlockProven ? "deadlock" : "probably deadlocked"
            : Blocked ? DeadlockProven ? "blocked by a deadlock" : "probably blocked by a deadlock" : "";
        public string? HeldBy { get; internal set; }         // waiting for a lock: the kind of the thread that holds it
        public uint HeldById { get; internal set; }          // ... and its thread id
        public bool SlowCall { get; internal set; }          // LongCall is an own call far longer than usual (Overdue too)
        public double SlowUsualMs { get; internal set; } = double.NaN; // ... what it usually takes
        public IReadOnlyList<WaitChainStep> Chain { get; internal set; } = Array.Empty<WaitChainStep>(); // whom it waits for, and so on

        /// <summary>
        /// Per thread of this kind (by thread id): its status (last activity, wait, stuck), and its own
        /// call tree only for the threads asked for (DetailThreads), with the node ids of the merged
        /// tree, so arrows and highlights work the same.
        /// </summary>
        public IReadOnlyList<ThreadCallTree> PerThread { get; internal set; } = Array.Empty<ThreadCallTree>();
        public bool HasTree { get; internal set; } = true; // false: a per-thread entry without its tree

        /// <summary>A thread in a box of its own (StoryBuilder.SplitThreads): the kind it was taken out of, null: none.</summary>
        public string? SplitOf { get; internal set; }

        /// <summary>A call without what some threads made of it (own: their nodes of it): their counts and times taken out.</summary>
        public static CallTreeNode Without(CallTreeNode all, IEnumerable<CallTreeNode> own, int threads, int rest) => StoryBuilder.Without(all, own, threads, rest);

        // The name of a thread in its own box, its identity wherever boxes are (also in links; not in the thread tree): the kind and the
        // thread id.
        public const string SplitMark = " · T ";

        /// <summary>The name of a thread's own box ("Player::run · T 1234").</summary>
        public static string SplitName(string kind, uint threadId) => kind + SplitMark + threadId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>The kind of a thread, also of one in its own box: "Player::run" for "Player::run · T 1234".</summary>
        public static string WholeKind(string name) => IsSplitName(name, out var whole, out _) ? whole : name;

        /// <summary>Whether a kind's name is a thread's own box's (SplitName): its kind and thread id.</summary>
        public static bool IsSplitName(string name, out string kind, out uint threadId)
        {
            int at = name.LastIndexOf(SplitMark, StringComparison.Ordinal);
            if (at > 0 && uint.TryParse(name.Substring(at + SplitMark.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out threadId))
            {
                kind = name.Substring(0, at);
                return true;
            }
            kind = name;
            threadId = 0;
            return false;
        }
        public int TreeNodes { get; internal set; }          // calls (paths) in its merged tree
        public long TotalCalls { get; internal set; }        // calls its entry made (also without its tree)
        public long NotShown { get; internal set; }          // calls counted in their caller: the tree was full
    }

    /// <summary>
    /// A step of a wait chain: the thread that usually ends the previous wait, and what it does now
    /// (waits itself, runs), or where the chain ends (an endpoint that does not answer).
    /// </summary>
    public sealed class WaitChainStep
    {
        public string Thread { get; internal set; } = ""; // "" for an endpoint or an unknown end
        public int Node { get; internal set; }             // its row (the wait or the call it is in now), 0: none
        public string Text { get; internal set; } = "";
        public bool Waits { get; internal set; }
    }

    /// <summary>A signal (SetEvent, notify, PostMessage) that ended another thread's wait.</summary>
    public sealed class CallTreeLink
    {
        public string FromThread { get; internal set; } = "";
        public int FromNode { get; internal set; }
        public string ToThread { get; internal set; } = "";
        public int ToNode { get; internal set; }
        public string Label { get; internal set; } = "";
        public long Count { get; internal set; }
        public DateTime Last { get; internal set; }
    }

    // The call trees: per thread kind, the calls rebuilt from the enter/exit events, merged by path.
    // Calls whose callers were not seen (running since before recording, or muted hot functions)
    // are put below the caller the call graph knows best, up to the thread's entry.
    internal sealed partial class StoryBuilder
    {
        sealed class TreeNode
        {
            public TreeNode(int id, string kind, ulong function, TreeNode? parent, int depth)
            {
                Id = id;
                Kind = kind;
                Function = function;
                Parent = parent;
                Depth = depth;
            }

            public readonly int Id;
            public string Kind;             // changes with its function's name (RenameKind)
            public readonly ulong Function;
            public ulong EntryFunction;     // the root: the function the kind is named after, once entered
            public bool TakenOut;           // calls of it went to another kind with their thread: no row without calls
            public readonly TreeNode? Parent;
            public readonly int Depth;
            public readonly List<TreeNode> Children = new List<TreeNode>();
            // Its children by function, once it has many: looked up for every call (a Debug build's
            // function calling hundreds of different helpers made each call a long search).
            Dictionary<ulong, TreeNode>? _byFunction;
            public TreeNode? Child(ulong function)
            {
                if (_byFunction != null)
                    return _byFunction.TryGetValue(function, out var found) ? found : null;
                foreach (var c in Children)
                    if (c.Function == function)
                        return c;
                return null;
            }
            // A call seen the first time goes after the calls made before it in its caller's current call
            // (made since `since`, its start; 0: at the end): in the program's order also when its first
            // calls were not recorded (a parser without OS calls, recorded only once the depth reached
            // it, after the calls of the same handler that do I/O, which come later in the handler).
            public void AddChild(TreeNode child, ulong since = 0)
            {
                child.Made = Children.Count;
                if (since == 0)
                    Children.Add(child);
                else
                    Children.Insert(Children.FindLastIndex(c => c.LastTsc >= since) + 1, child);
                if (_byFunction != null)
                    _byFunction[child.Function] = child;
                else if (Children.Count > 8)
                {
                    _byFunction = new Dictionary<ulong, TreeNode>();
                    foreach (var c in Children)
                        _byFunction[c.Function] = c; // one child per function (added only when not found)
                }
            }
            public long Count, Completed;
            public ulong Ticks, WaitTicks;  // of the calls that ended
            public double Busy;             // running time (not waiting) of the calls that ended, fading over BusyWindow
            public double Time;             // all their time (running and waiting), fading the same way
            public ulong BusyAt, LastTsc;
            public double SelfBusy, Calls10;  // its own running time (not its recorded calls'), its ended calls: fading over RecentWindow
            public double Time10;             // all its time (running and waiting), fading the same way
            public ulong RecentAt;
            public ulong LastEntryTsc;      // its last recorded call (LastTsc: also its returns)
            public bool DeeperCut;          // it made calls deeper than MaxTreeDepth: not in the tree
            public bool Waits;
            public bool Returned;           // see CallTreeNode
            public bool First;              // it was the first call in a recorded call of its parent
            public long FirstCount;         // ... in how many
            // Which of its caller's other calls a thread had made before it made this one first (NoteEarlier), a bit for each by
            // its Made, for the first 64: Earlier. MadeAgain: those made again after that. Rare: see MadeBefore.
            public int Made, SeenMade;      // its number among its caller's calls; how many there were at its last call
            public ulong Earlier, MadeAgain, Rare;
            public int MostInThread;        // how often one thread made it, the most of them (counted up to FewCalls + 1)
            public bool AboveEntry;         // a frame the thread was in when it entered its entry (std::thread's _Invoke, the lambda)
            public bool Library;            // library code that is no OS call: not part of a loop (std::string's operator+ ×4)
            public long SeqCalls, PresentIn; // see CallTreeNode
            // The groups of its calls that repeated in a call of it, by their nodes' ids ("12,14"): the
            // group, in how many calls, how often per call (fewest, most).
            public Dictionary<string, (List<TreeNode> Group, long Calls, int Min, int Max)>? Loops;
            public List<TreeNode>? Round;   // see CallTreeNode.RoundIds
            public bool LoopCut;            // see CallTreeNode.LoopCut
            // The function its parent called next most often (and how often), the others when there were
            // several. It was the last one: a call made only sometimes (in 65 % of the calls) left the
            // order of its parent's calls and came back with every update, the rows switching places.
            public ulong Next;
            public long NextCount;
            public Dictionary<ulong, long>? OtherNext;
            public void AddNext(ulong function)
            {
                if (Next == 0 || Next == function)
                {
                    Next = function;
                    NextCount++;
                    return;
                }
                OtherNext ??= new Dictionary<ulong, long>();
                long n = (OtherNext.TryGetValue(function, out long had) ? had : 0) + 1;
                if (n <= NextCount)
                {
                    OtherNext[function] = n;
                    return;
                }
                OtherNext.Remove(function); // now the most often: it changes places with Next
                OtherNext[Next] = NextCount;
                Next = function;
                NextCount = n;
            }
            public long NextCountOf(ulong function) =>
                function == Next ? NextCount : OtherNext != null && OtherNext.TryGetValue(function, out long n) ? n : 0;
            // The functions it was called right before (no order).
            public IEnumerable<ulong> NextFunctions() =>
                Next == 0 ? Enumerable.Empty<ulong>() : OtherNext == null ? new[] { Next } : new[] { Next }.Concat(OtherNext.Keys);
            public IEnumerable<ulong> NextByCount() =>
                Next == 0 ? Enumerable.Empty<ulong>()
                : new[] { Next }.Concat(OtherNext?.OrderByDescending(kv => kv.Value).Select(kv => kv.Key) ?? Enumerable.Empty<ulong>());
            public ulong Object;            // OS calls: the handle of the last call
            public List<string>? Ends;      // OS I/O: the endpoints of its last calls (MaxEnds, each once)
            public CallEnds? EndCalls;      // ... its calls per file or connection
            public OtherThread WokenBy, Wakes; // OS waits: whose signal ended the last one; signals: whose wait the last one ended
            public long WaitsDecided;       // OS waits: ended, and known whether a signal of another thread ended them (Wakes.cs)
            public long Woken;              // ... those that one ended
            public long[]? WaitEnds;        // OS waits: how many ended so (by WaitEnd), where known
            public int MergedId;            // per-thread trees: the node on the same path in the merged tree
            public double[]? RecentWaits;    // OS waits and own calls: the last RecentWaitCount durations (ms), a ring
            public int RecentCount, RecentNext;

            public void AddWait(double ms)
            {
                RecentWaits ??= new double[RecentWaitCount];
                RecentWaits[RecentNext] = ms;
                RecentNext = (RecentNext + 1) % RecentWaitCount;
                RecentCount = Math.Min(RecentCount + 1, RecentWaitCount);
            }

            // Only the last durations of these threads' own calls (another thread's went).
            public void KeepWaitsOf(List<TreeNode> threads)
            {
                if (RecentWaits == null)
                    return;
                (RecentCount, RecentNext) = (0, 0);
                foreach (var t in threads)
                    for (int i = 0; i < t.RecentCount; i++)
                        AddWait(t.RecentWaits![i]);
            }

            // The calls of one thread (its own tree's node of this call) out of the merged ones.
            public void TakeOut(TreeNode own)
            {
                double rest = Count > 0 ? Math.Max(0, (double)(Count - own.Count) / Count) : 1;
                Count = Math.Max(0, Count - own.Count);
                Completed = Math.Max(0, Completed - own.Completed);
                FirstCount = Math.Max(0, FirstCount - own.FirstCount);
                First &= FirstCount > 0;
                Ticks -= Math.Min(Ticks, own.Ticks);
                WaitTicks -= Math.Min(WaitTicks, own.WaitTicks);
                (Busy, Time) = (Busy * rest, Time * rest);
                (SelfBusy, Calls10, Time10) = (SelfBusy * rest, Calls10 * rest, Time10 * rest);
                if (WaitEnds != null && own.WaitEnds != null)
                    for (int i = 0; i < WaitEnds.Length; i++)
                        WaitEnds[i] = Math.Max(0, WaitEnds[i] - own.WaitEnds[i]);
                if (EndCalls != null && own.EndCalls != null)
                {
                    EndCalls.TakeOut(own.EndCalls);
                    Ends?.RemoveAll(e => !EndCalls.Has(e));
                }
                if (own.Next != 0)
                {
                    var next = NextFunctions().ToDictionary(f => f, f => NextCountOf(f) - own.NextCountOf(f));
                    (Next, NextCount, OtherNext) = (0, 0, null);
                    foreach (var kv in next.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value))
                        if (Next == 0)
                            (Next, NextCount) = (kv.Key, kv.Value);
                        else
                            (OtherNext ??= new Dictionary<ulong, long>())[kv.Key] = kv.Value;
                }
                TakenOut = true; // no row while it has no calls of others
            }

            // The typical (median) of the recent waits; NaN without any.
            public double UsualWait()
            {
                if (RecentWaits == null || RecentCount == 0)
                    return double.NaN;
                var waits = RecentWaits.Take(RecentCount).OrderBy(w => w).ToList();
                return waits[waits.Count / 2];
            }
        }

        // Another thread, as a node notes it: by its slot and generation (Kind null: none).
        readonly struct OtherThread
        {
            public OtherThread(int slot, uint generation, ulong tsc, string kind) { Slot = slot; Generation = generation; Tsc = tsc; Kind = kind; }
            public readonly int Slot;
            public readonly uint Generation;
            public readonly ulong Tsc;   // the signal's
            public readonly string Kind; // its kind then
        }

        sealed class TreeFrame
        {
            public TreeNode Node = null!;
            public int Depth;
            public ulong Start;     // 0: started before recording (or not recorded)
            public ulong Object;
            public ulong WaitTicks; // waited below it during this call
            public TreeNode? LastChild;
            public List<TreeNode>? RoundWindow; // its calls after the first MaxCallSequence, while no round was found
            public int RoundTries;
            public TreeNode SlotNode = null!; // the same call in the thread's own tree
            public List<TreeNode>? Calls;   // the calls it made (in the merged tree), in order, while recorded
            public TreeNode? LastSlotChild;
            public bool Counted;            // restored after a gap, and it was on the stack before it: its start was counted
            public ulong Credited;          // its busy time and time are credited up to here (0: not yet; see CreditRunning)
            public ulong CreditedWait;      // ... and the time waited in it up to then
            public ulong ChildBusy;         // the busy time its recorded calls were credited during this call (own time: less this)
            public ulong CreditedChildBusy; // ... of it, taken off its own time up to then
            public ApcWait? Apcs;           // a wait in which APCs ran (QueueUserAPC (runs) right below it): woken by their queuers
            public List<ulong>? AlsoOn;     // a wait for all of several objects: the others (said right after its start)
            public ulong InsideTicks;       // the time of the calls that ran right below it and ended (an alertable wait's APCs)
            // A call without a node of its own (the tree full): Node (SlotNode) is its caller's, and the call is not one of its
            // caller's: not counted, timed or waited there (the caller showed 11 calls for 1 and a tenth of its time).
            // Counted in the tree's NotShown.
            public bool Spill, SlotSpill;
        }

        sealed class TreeSlot
        {
            public readonly List<TreeFrame> Stack = new List<TreeFrame>();
            public ulong LastTsc;
            // The calls in progress when events were lost: restored after the gap, the same calls
            // (their start counted already), until the next call starts.
            public HashSet<TreeNode>? BeforeGap;
            // APCs seen start (their token) right below a wait not on the stack (its start lost in a gap): taken by that wait
            // when it ends, if restored meanwhile.
            public List<(ulong Token, int Depth)>? ApcRuns;
            public (ulong Token, int Depth)? PoolRun; // a thread pool callback starts at this depth, its submit's token
        }

        const int MaxTreeNodes = 100_000; // per thread kind (and per thread): a Debug build calls many library helpers
        const int MaxTreeChildren = 5000; // a test loop may call hundreds of API functions from one switch
        // The thread's root: its start code before the entry (a program's static initializers: MariaDB has 4,998, which filled the
        // 5,000 and left no room for main: "entry not found", the whole thread's tree lost). Bounded by MaxTreeNodes.
        static int ChildLimit(TreeNode parent) => parent.Parent == null ? MaxTreeNodes : MaxTreeChildren;
        // Muted calls are shared out at a whole update only (what grew since the last one: see ShareMuted). A replay's moment
        // inside an update feeds part of its events with the pair counts of its end: shared there, a later slice saw no
        // growth, and a place's count depended on where the replay stopped before (7 calls or 1).
        internal bool SharesMutedCalls = true;
        const double BusyWindow = 1.0;     // seconds: the busy share is of about the last second
        const double LongCallMs = 100;     // a call running longer than this (not waiting) is highlighted
        const double StuckFactor = 10, MinStuckMs = 500, StuckWithoutHistoryMs = 2000;
        const int RecentWaitCount = 32;    // the waits a wait is compared with (per thread, per call)
        const int MaxEnds = 8;             // OS I/O: the endpoints a call keeps

        readonly Dictionary<string, TreeNode> _treeRoots = new Dictionary<string, TreeNode>();
        readonly Dictionary<int, TreeNode> _slotRoots = new Dictionary<int, TreeNode>(); // per thread (slot)
        readonly Dictionary<string, int> _treeSizes = new Dictionary<string, int>();
        readonly Dictionary<string, long> _treeDropped = new Dictionary<string, long>(); // per kind: calls without a node (tree full)
        readonly Dictionary<int, TreeSlot> _treeSlots = new Dictionary<int, TreeSlot>();
        readonly Dictionary<int, TreeNode> _treeNodes = new Dictionary<int, TreeNode>();
        // The merged nodes of a call by kind, function and depth: where it was seen before, to know its
        // callers again after a gap (events lost, a muted caller).
        readonly Dictionary<(string Kind, ulong Function, int Depth), List<TreeNode>> _byCall = new Dictionary<(string, ulong, int), List<TreeNode>>();

        // The callers of a call (function at depth) the thread kind's tree has seen it under, between
        // what is on the stack (top, or the kind's root) and the call, outermost first; the path the
        // call was made under most often, preferring one through the kind's entry. Null: not seen.
        // whole: only with all callers between them (as many as the depths tell).
        List<TreeNode>? KnownCallers(string kind, ulong function, int depth, TreeFrame? top, Func<ulong, FunctionInfo> info, bool whole = false)
        {
            var seen = ByCall(kind, function, depth);
            if (seen == null)
                return null;
            _evCounts[6] += seen.Count;
            var root = RootOf(kind);
            List<TreeNode>? best = null;
            (bool Entry, long Count) bestScore = (false, -1);
            foreach (var n in seen)
            {
                // Walked first without a list (a list per candidate: most do not fit, or are not the best).
                bool entry = false, fits = false;
                int length = 0;
                for (var a = n.Parent; a != null; a = a.Parent)
                {
                    if (top != null ? a == top.Node : a == root)
                    {
                        fits = true;
                        break;
                    }
                    if (a.AboveEntry || a == root)
                        break; // not under what is on the stack
                    entry |= a.Parent == root && info(a.Function).Display == kind;
                    length++;
                }
                if (!fits || whole && top != null && length != depth - 1 - top.Depth)
                    continue;
                var score = (entry || top != null, n.Count);
                if (best == null || score.Item1 && !bestScore.Entry || score.Item1 == bestScore.Entry && score.Count > bestScore.Count)
                {
                    var path = new List<TreeNode>(length);
                    var p = n.Parent;
                    for (int i = 0; i < length; i++, p = p!.Parent)
                        path.Add(p!);
                    path.Reverse();
                    best = path;
                    bestScore = score;
                }
            }
            return best;
        }

        // The callers missing between two functions (outermost first), so many of them, by the runtime's table of who calls
        // whom: the muted ones first (they are not recorded, so they are the ones missing), then the calls made most often.
        // Null: no such way. Kept until the table is read again.
        const int MaxWaySteps = 2000;
        readonly Dictionary<(ulong From, ulong To, int Missing), List<ulong>?> _ways = new Dictionary<(ulong, ulong, int), List<ulong>?>();
        List<ulong>? CallersBetween(ulong from, ulong to, int missing)
        {
            if (missing <= 0 || missing > 8)
                return null;
            if (_ways.TryGetValue((from, to, missing), out var kept))
                return kept;
            List<ulong>? best = null;
            (int Muted, long Calls) bestScore = (-1, -1);
            var way = new List<ulong>();
            int steps = 0;
            void Go(ulong caller, int muted, long calls)
            {
                if (!_pairCallees.TryGetValue(caller, out var callees))
                    return;
                foreach (var (callee, count) in callees)
                {
                    if (++steps > MaxWaySteps)
                        return;
                    if (way.Count == missing)
                    {
                        var score = (muted, Math.Min(calls, count));
                        if (callee == to && score.CompareTo(bestScore) > 0)
                            (best, bestScore) = (new List<ulong>(way), score);
                        continue;
                    }
                    if (callee == to || callee == from || way.Contains(callee))
                        continue;
                    way.Add(callee);
                    Go(callee, muted + (IsMuted?.Invoke(callee) == true ? 1 : 0), Math.Min(calls, count));
                    way.RemoveAt(way.Count - 1);
                }
            }
            Go(from, 0, long.MaxValue);
            return _ways[(from, to, missing)] = best;
        }
        readonly Dictionary<(int From, int To), (long Count, ulong Tsc)> _treeLinks = new Dictionary<(int, int), (long, ulong)>();
        int _nextNodeId;

        /// <summary>The caller the call graph knows best for a function of a thread kind (0: none).</summary>
        public Func<string, ulong, ulong>? CallerOf { get; set; }

        /// <summary>Whether the call graph has seen this caller call this function in a thread kind.</summary>
        public Func<string, ulong, ulong, bool>? KnownCall { get; set; }
        /// <summary>Whether the runtime is told not to record a function (muted: too hot).</summary>
        public Func<ulong, bool>? IsMuted { get; set; }
        /// <summary>Calls and their time (ticks) of a caller → callee pair in a thread kind, from the runtime's pair table (it counts muted calls too).</summary>
        public Func<string, ulong, ulong, (ulong Count, ulong Ticks)>? PairOf { get; set; }
        /// <summary>The same for one thread slot (its own tree).</summary>
        public Func<int, ulong, ulong, (ulong Count, ulong Ticks)>? SlotPairOf { get; set; }
        /// <summary>
        /// When the pair tables were read (time stamp counter): a recorded call made before it is in their counts, one made
        /// after it not yet. MaxValue: all recorded calls are (the default; the tables read with every update's events).
        /// </summary>
        public ulong PairTsc { get; set; } = ulong.MaxValue;

        TreeNode TreeRoot(string kind)
        {
            if (!_treeRoots.TryGetValue(kind, out var root))
                _treeRoots[kind] = root = new TreeNode(++_nextNodeId, kind, 0, null, -1);
            return root;
        }

        /// <summary>Threads (ids) whose own call tree the snapshot includes.</summary>
        public IReadOnlyCollection<uint> DetailThreads { get; set; } = Array.Empty<uint>();

        /// <summary>
        /// Threads shown in a box of their own (by id): each its own tree (from its start, its own counts), named
        /// ThreadCallTree.SplitName; its kind's tree without them (their counts taken out), for the kind's other threads.
        /// Links and lock owners follow. A thread that ends goes back to its kind's tree (its calls there all along).
        /// </summary>
        public IReadOnlyCollection<uint> SplitThreads { get; set; } = Array.Empty<uint>();

        // The threads in boxes of their own in the last trees (CallTrees): slot -> its name (SplitName). Links and lock
        // owners use it.
        Dictionary<int, string> _splitNames = new Dictionary<int, string>();
        // The links per pair of threads (slots): who woke whom, for the arrows of threads in boxes of their own.
        readonly Dictionary<(int From, int To, int FromSlot, int ToSlot), (long Count, ulong Tsc)> _slotLinks =
            new Dictionary<(int, int, int, int), (long, ulong)>();

        /// <summary>
        /// The thread kinds whose trees the view shows (null: all). Only theirs are copied for the
        /// view on each update; the others come with their status only (HasTree false): a program
        /// with large trees (a Debug build, many library calls) would spend most of an update on
        /// copying trees nobody looks at.
        /// </summary>
        public IReadOnlyCollection<string>? ShownKinds { get; set; }

        TreeNode SlotRoot(int slot, string kind)
        {
            if (!_slotRoots.TryGetValue(slot, out var root) || root.Kind != kind)
            {
                // Its old tree (a kind renamed): its muted bookkeeping with it (the new tree went on from the old one's pair
                // counts: 101 for 200).
                if (root != null)
                    ForgetMuted("#" + slot, root);
                _treeSizes.Remove("#" + slot);
                _slotRoots[slot] = root = new TreeNode(++_nextNodeId, kind, 0, null, -1) { MergedId = TreeRoot(kind).Id };
            }
            return root;
        }

        // The node of a call in a thread's own tree, next to the merged one (merged == parent's merged
        // node: the merged tree is full, so is this one).
        TreeNode SlotChild(TreeNode parent, ulong function, int depth, TreeNode merged, int slot, ulong since = 0)
        {
            if (merged.Id == parent.MergedId)
                return parent;
            if (parent.Child(function) is TreeNode known)
                return known;
            string key = "#" + slot;
            _treeSizes.TryGetValue(key, out int size);
            if (size >= MaxTreeNodes || parent.Children.Count >= ChildLimit(parent))
                return parent;
            _treeSizes[key] = size + 1;
            var node = new TreeNode(++_nextNodeId, parent.Kind, function, parent, depth) { MergedId = merged.Id };
            parent.AddChild(node, since);
            return node;
        }

        TreeNode TreeChild(TreeNode parent, ulong function, int depth, ulong since = 0)
        {
            if (parent.Child(function) is TreeNode known)
                return known;
            _treeSizes.TryGetValue(parent.Kind, out int size);
            if (size >= MaxTreeNodes || parent.Children.Count >= ChildLimit(parent))
            {
                _treeDropped.TryGetValue(parent.Kind, out long dropped);
                _treeDropped[parent.Kind] = dropped + 1;
                return parent; // full: counted in the caller
            }
            _treeSizes[parent.Kind] = size + 1;
            var node = new TreeNode(++_nextNodeId, parent.Kind, function, parent, depth);
            parent.AddChild(node, since);
            _treeNodes[node.Id] = node;
            if (!_byCall.TryGetValue((parent.Kind, function, depth), out var same))
                _byCall[(parent.Kind, function, depth)] = same = new List<TreeNode>();
            if (same.Count < 32)
                same.Add(node);
            return node;
        }

        // A call in a thread's own tree, made the first time or the first time since its caller got new calls: which of
        // the others the thread made before it, and which are new since (it is made again after those). In both trees.
        void NoteEarlier(TreeNode parent, TreeNode call, TreeNode merged)
        {
            bool first = call.SeenMade == 0;
            if (parent.Children.Count <= 64)
                foreach (var other in parent.Children)
                {
                    if (other == call || !_treeNodes.TryGetValue(other.MergedId, out var otherMerged) || otherMerged.Made > 63 || merged.Made > 63)
                        continue;
                    if (other.Made < call.Made)
                    {
                        if (!first)
                            continue;
                        call.Earlier |= 1ul << other.Made;
                        merged.Earlier |= 1ul << otherMerged.Made;
                    }
                    else if (other.Made >= call.SeenMade)
                    {
                        other.MadeAgain |= 1ul << call.Made;
                        otherMerged.MadeAgain |= 1ul << merged.Made;
                    }
                }
            call.SeenMade = parent.Children.Count;
        }

        // A step before the other: every thread made it before it made the other one first, and not again since (a connect
        // before the reads), only a few times so far (its row moved behind the reads at the second connect), or seldom
        // (connected again now and then). Seldom: an eighth of the other's calls, until it is half of them (the rows keep
        // their places). Maybe: made again as often as that; what is called next decides (InOrder).
        const int FewCalls = 5;
        static bool MadeBefore(TreeNode step, TreeNode other, out bool maybe)
        {
            maybe = false;
            if (step.Made > 63 || other.Made > 63)
                return false;
            ulong bit = 1ul << step.Made;
            if ((other.Earlier & bit) == 0 || (step.Earlier & 1ul << other.Made) != 0)
                return false;
            if ((other.MadeAgain & bit) == 0 || step.MostInThread <= FewCalls)
                return true;
            if (step.Count * 8 <= other.Count)
                other.Rare |= bit;
            else if (step.Count * 2 > other.Count)
                other.Rare &= ~bit;
            maybe = (other.Rare & bit) == 0;
            return !maybe;
        }

        const int MaxCallSequence = 1024, MaxRoundTries = 8;
        readonly HashSet<TreeNode> _distinctCalls = new HashSet<TreeNode>(); // CallsOfOne's, cleared each time
        readonly List<TreeNode> _ownCalls = new List<TreeNode>();            // ... its own and OS calls (a group taken from it is copied)
        static readonly List<ulong> NoChain = new List<ulong>();             // TreeEvent: no callers to guess (never added to)

        // One call of n recorded from start to end, with the calls it made in order: which of them it
        // made at all (the share of its calls in which a call is made: a step of it, or one way of
        // several), and the group of them that repeated most (a loop: read ×10, or read, write ×5).
        // Without sets and lists made per call (it ran 9.6 million times for MariaDB's 20 million events, most with one call
        // or none): the same answers.
        void CallsOfOne(TreeNode n, List<TreeNode>? calls)
        {
            n.SeqCalls++;
            if (calls == null || calls.Count == 0)
                return;
            if (calls.Count == 1)
            {
                calls[0].PresentIn++; // one call: no group repeats
                return;
            }
            if (calls.Count <= 16)
            {
                for (int i = 0; i < calls.Count; i++)
                {
                    bool before = false;
                    for (int j = 0; j < i && !before; j++)
                        before = calls[j] == calls[i];
                    if (!before)
                        calls[i].PresentIn++;
                }
            }
            else
            {
                _distinctCalls.Clear();
                foreach (var c in calls)
                    if (_distinctCalls.Add(c))
                        c.PresentIn++;
            }
            // Only its first MaxCallSequence calls are kept: a loop that filled them repeated more
            // often (a timer thread's wait and post, 5,000 times in a call of 9 minutes: "x512").
            if (calls.Count >= MaxCallSequence)
                n.LoopCut = true;
            // Loops of own and OS calls (the library calls left out; the list as it is when there are none).
            bool library = false;
            foreach (var c in calls)
                library |= c.Library;
            if (library)
            {
                _ownCalls.Clear();
                foreach (var c in calls)
                    if (!c.Library)
                        _ownCalls.Add(c);
                calls = _ownCalls;
            }
            var (bestStart, bestLength, bestTimes) = RepeatedGroup(calls);
            if (bestStart < 0)
                return;
            // A group known already: found without its list and key made (they were made for every call with a loop: MariaDB
            // with 50 clients allocated 277 MB a second). Node ids are unique: the same nodes, the same key.
            if (n.Loops != null)
            {
                string? knownKey = null;
                foreach (var kv in n.Loops)
                    if (SameGroup(kv.Value.Group, calls, bestStart, bestLength))
                    {
                        knownKey = kv.Key;
                        break;
                    }
                if (knownKey != null)
                {
                    var known = n.Loops[knownKey];
                    n.Loops[knownKey] = (known.Group, known.Calls + 1, Math.Min(known.Min, bestTimes), Math.Max(known.Max, bestTimes));
                    return;
                }
            }
            var group = calls.GetRange(bestStart, bestLength);
            string key = string.Join(",", group.Select(g => g.Id));
            n.Loops ??= new Dictionary<string, (List<TreeNode>, long, int, int)>();
            n.Loops[key] = (group, 1, bestTimes, bestTimes);
            if (n.Loops.Count > 16) // keep the most frequent ones
                foreach (var rare in n.Loops.OrderBy(l => l.Value.Calls).Take(n.Loops.Count - 8).Select(l => l.Key).ToList())
                    n.Loops.Remove(rare);
        }

        static bool SameGroup(List<TreeNode> group, List<TreeNode> calls, int start, int length)
        {
            if (group.Count != length)
                return false;
            for (int i = 0; i < length; i++)
                if (group[i] != calls[start + i])
                    return false;
            return true;
        }

        // The repeated group of calls covering the most calls (the shortest at the same coverage):
        // where it starts, its length, how often in a row. (-1, 0, 0): none.
        static (int Start, int Length, int Times) RepeatedGroup(List<TreeNode> calls, int maxLength = 6)
        {
            int bestStart = -1, bestLength = 0, bestTimes = 0;
            for (int length = 1; length <= maxLength && length * 2 <= calls.Count; length++)
                for (int i = 0; i + 2 * length <= calls.Count;)
                {
                    int times = 1;
                    while (i + (times + 1) * length <= calls.Count && Same(calls, i, i + times * length, length))
                        times++;
                    if (times >= 2 && times * length > bestTimes * bestLength)
                    {
                        bestStart = i;
                        bestLength = length;
                        bestTimes = times;
                    }
                    i += times >= 2 ? (times - 1) * length + 1 : 1;
                }
            return (bestStart, bestLength, bestTimes);
        }

        // A call that made MaxCallSequence calls (a thread's loop, which never returns): the group of
        // own and OS calls it repeats, when that is most of what it does, is its round: each of them a
        // step (pop, render, push). Alternatives picked at random repeat in no group.
        // final: none found is the answer (an empty round); else it is looked for again later.
        static void RoundOf(TreeNode n, List<TreeNode> calls, bool final = true)
        {
            var own = calls.Where(c => !c.Library).ToList();
            var (start, length, times) = RepeatedGroup(own, 12);
            if (start >= 0 && length * times >= own.Count / 2)
                n.Round = own.GetRange(start, length).Distinct().ToList();
            else if (final)
                n.Round = new List<TreeNode>();
        }

        static bool Same(List<TreeNode> calls, int a, int b, int length)
        {
            for (int k = 0; k < length; k++)
                if (calls[a + k] != calls[b + k])
                    return false;
            return true;
        }

        // A frame left without its exit event: a call that began before recording (the runtime writes
        // an exit only after its enter), or a guessed caller. A call at its depth or above shows it
        // ended by now: that is its last activity, else it would never be "ago" and never idle.
        static void Ended(List<TreeFrame> stack, ulong tsc)
        {
            var frame = stack[stack.Count - 1];
            stack.RemoveAt(stack.Count - 1);
            frame.Node.LastTsc = Math.Max(frame.Node.LastTsc, tsc);
            frame.SlotNode.LastTsc = Math.Max(frame.SlotNode.LastTsc, tsc);
            PassOnChildBusy(stack, frame);
            if (stack.Count > 0)
                stack[stack.Count - 1].InsideTicks += frame.Start == 0 ? frame.InsideTicks : tsc - Math.Min(tsc, frame.Start);
        }

        // A frame gone without its own time measured (no return seen, its start not seen): what its calls ran is the
        // frame above's calls' time too (else that one counted it as its own).
        static void PassOnChildBusy(List<TreeFrame> stack, TreeFrame frame)
        {
            if (stack.Count > 0)
                stack[stack.Count - 1].ChildBusy += frame.ChildBusy - Math.Min(frame.ChildBusy, frame.CreditedChildBusy);
            frame.CreditedChildBusy = frame.ChildBusy;
        }

        // ts: the slot's tree state, if the caller has it (null: looked up here, and given back).
        // How deep the trees go. Everything that reads a tree walks it recursively (the snapshot, the copies of the
        // trees kept, the page's boxes on the UI thread): 4,096 nested calls (the runtime's shadow stack) overflowed a
        // 1 MiB stack, the viewer ended. Far deeper than what is recorded (about 50).
        internal const int MaxTreeDepth = 256;

        // Without lambdas in TreeEvent: one that captured its event made a closure object for every event (3.5 GB of the 42 GB
        // the viewer allocated for 44 million MariaDB events); its local functions alone make none.
        static void RemoveDeeper(List<(ulong Token, int Depth)>? runs, int depth)
        {
            if (runs == null)
                return;
            for (int i = runs.Count - 1; i >= 0; i--)
                if (runs[i].Depth > depth)
                    runs.RemoveAt(i);
        }

        static bool OnStack(List<TreeFrame> stack, ulong function)
        {
            foreach (var f in stack)
                if (f.Node.Function == function)
                    return true;
            return false;
        }

        void TreeEvent(int slot, uint generation, string kind, RawEvent e, FunctionInfo info, Func<ulong, FunctionInfo> function, SignalCall? signal, ref TreeSlot? slotState)
        {
            var ts = slotState;
            if (ts == null && !_treeSlots.TryGetValue(slot, out ts))
                _treeSlots[slot] = ts = new TreeSlot();
            slotState = ts;
            ts.LastTsc = e.Tsc;
            var stack = ts.Stack;
            if (info.Os == OsKind.ApcRun)
            {
                // An APC starts to run in the wait it is called from (no frame, no row of its own): its queuer woke that wait.
                if (!e.IsExit && stack.Count > 0 && stack[stack.Count - 1].Depth == e.Depth - 1)
                    TakeApc(slot, generation, stack[stack.Count - 1], e.Object, function);
                else if (!e.IsExit && (ts.ApcRuns ??= new List<(ulong, int)>()).Count < 16)
                    ts.ApcRuns.Add((e.Object, e.Depth));
                return;
            }
            if (info.Os == OsKind.PoolRun)
            {
                // A thread pool callback starts right after it (no frame, no row of its own): the next call at its depth. Token 0:
                // one without a link starts, or a callback is over (one not recorded leaves no mark to the next one).
                if (!e.IsExit)
                    ts.PoolRun = e.Object != 0 ? (e.Object, e.Depth) : null;
                return;
            }
            (ulong Token, int Depth)? poolRun = null;
            if (!e.IsExit && ts.PoolRun != null)
            {
                // The callback, or not recorded (muted: a call below it comes first): either way the mark is used up.
                if (ts.PoolRun.Value.Depth == e.Depth)
                    poolRun = ts.PoolRun;
                ts.PoolRun = null;
            }
            if (!e.IsExit)
            {
                // A call at a wait's depth or above: the waits of APCs seen start without them on the stack are over.
                RemoveDeeper(ts.ApcRuns, e.Depth);
                while (stack.Count > 0 && stack[stack.Count - 1].Depth >= e.Depth)
                    Ended(stack, e.Tsc);
                // Deeper than the tree goes: its caller marked, the call not in the tree (its return finds no frame).
                if (e.Depth > MaxTreeDepth)
                {
                    if (stack.Count > 0)
                    {
                        stack[stack.Count - 1].Node.DeeperCut = true;
                        stack[stack.Count - 1].SlotNode.DeeperCut = true; // the thread's own tree too
                    }
                    return;
                }
                // A guessed caller (below) that does not call this: the guess was wrong (a function
                // called from two places as often), guess again.
                while (stack.Count > 0 && stack[stack.Count - 1].Start == 0 && KnownCall != null &&
                    !KnownCallKept(kind, stack[stack.Count - 1].Node.Function, e.Function))
                    stack.RemoveAt(stack.Count - 1);
                var top = stack.Count > 0 ? stack[stack.Count - 1] : null;
                var parent = top?.Node ?? RootOf(kind);
                var slotParent = top?.SlotNode ?? SlotRoot(slot, kind);
                // The thread's entry function (the kind is named after it), entered the first time: at the
                // root, whatever is on the stack below it (std::thread's _Invoke, invoke, the lambda). The
                // callers guessed for a thread that started before recording stop at the entry too, so
                // the threads of a kind have the same tree whether they started before or after.
                bool entry = info.Display == kind && !OnStack(stack, e.Function);
                if (entry)
                {
                    parent = RootOf(kind);
                    parent.EntryFunction = e.Function;
                    slotParent = SlotRoot(slot, kind);
                    foreach (var f in stack) // not calls of the thread's own: left out of its tree
                        f.Node.AboveEntry = f.SlotNode.AboveEntry = true;
                }
                else if (top == null || top.Depth < e.Depth - 1)
                {
                    _evCounts[0]++;
                    long g0 = Perf.DetailNow;
                    // Callers not seen (a gap: events lost, a muted caller): where the call was seen
                    // before, else from the call graph, up to what is on the stack or the entry.
                    // Below a frame on the stack: all of them, as many as are missing (the call was put right below the
                    // frame when its most frequent caller is another function: a row one level too high, and found there
                    // again from then on).
                    int between = top != null ? e.Depth - 1 - top.Depth : 0;
                    var known = KnownCallers(kind, e.Function, e.Depth, top, function, whole: top != null);
                    var way = known == null && top != null ? CallersBetween(top.Node.Function, e.Function, between) : null;
                    if (known == null && way == null && top != null)
                        known = KnownCallers(kind, e.Function, e.Depth, top, function);
                    if (known != null)
                        foreach (var a in known)
                        {
                            parent = a;
                            slotParent = SlotChild(slotParent, a.Function, a.Depth, a, slot);
                            stack.Add(new TreeFrame { Node = a, SlotNode = slotParent, Depth = a.Depth, Counted = ts.BeforeGap?.Contains(a) == true });
                        }
                    int missing = known != null ? 0 : e.Depth - 1 - (top?.Depth ?? -1);
                    var chain = missing > 0 ? new List<ulong>() : NoChain; // NoChain is never added to (chain.Count < missing)
                    bool connected = false; // the guess reaches what is on the stack
                    if (way != null)
                    {
                        chain.AddRange(way);
                        chain.Reverse(); // the nearest caller first
                        connected = true;
                    }
                    for (ulong f = e.Function; chain.Count < missing && chain.Count < 64;)
                    {
                        _evCounts[4]++;
                        ulong up = CallerOf?.Invoke(kind, f) ?? 0;
                        if (top != null && up == top.Node.Function)
                        {
                            connected = true;
                            break;
                        }
                        if (up == 0 || chain.Contains(up) || up == e.Function)
                            break;
                        chain.Add(up);
                        if (function(up).Display == kind)
                            break;
                        f = up;
                    }
                    // Below a frame on the stack, a guess that does not reach it is the most frequent
                    // caller of the call elsewhere (an OS call deeper than recorded: WaitForSingleObject's
                    // callers in the whole kind), not its caller here: the call goes right below the frame.
                    if (top != null && !connected && !(chain.Count > 0 && chain.Count == missing && KnownCall != null && KnownCall(kind, top.Node.Function, chain[chain.Count - 1])))
                        chain.Clear();
                    for (int i = chain.Count - 1; i >= 0; i--)
                    {
                        parent = TreeChild(parent, chain[i], e.Depth - 1 - i);
                        slotParent = SlotChild(slotParent, chain[i], e.Depth - 1 - i, parent, slot);
                        stack.Add(new TreeFrame { Node = parent, SlotNode = slotParent, Depth = e.Depth - 1 - i, Counted = ts.BeforeGap?.Contains(parent) == true });
                    }
                    _evTicks[10] += Perf.DetailNow - g0;
                }
                long p0 = Perf.DetailNow;
                var node = TreeChild(parent, e.Function, e.Depth, top != null && parent == top.Node ? top.Start : 0);
                node.Library = info.IsLibrary && info.Os == OsKind.None;
                var slotNode = SlotChild(slotParent, e.Function, e.Depth, node, slot, top != null && slotParent == top.SlotNode ? top.Start : 0);
                bool spill = node == parent, slotSpill = slotNode == slotParent; // the tree full: no node for it
                long p1 = Perf.DetailNow;
                _evTicks[3] += p1 - p0;
                // Both the merged node and the thread's own (an array of the two per call: 0.3 s for MariaDB's 10 million calls).
                if (!spill)
                    Called(node);
                if (!slotSpill)
                    Called(slotNode);
                if (poolRun is { Token: not 0 } run && !spill)
                    TakePoolRun(slot, generation, node, run.Token, e.Tsc);
                void Called(TreeNode called)
                {
                    called.Count++;
                    // The latest of all its threads (a merged node: threads are processed one after the other, an earlier
                    // thread's call processed later took it back).
                    called.LastTsc = Math.Max(called.LastTsc, e.Tsc);
                    called.LastEntryTsc = Math.Max(called.LastEntryTsc, e.Tsc);
                    if (info.Os != OsKind.None && e.Object != 0)
                    {
                        called.Object = e.Object;
                        // Its endpoints, named when it is called (a handle's value comes back for
                        // another socket after a close: by now it may have another name).
                        if ((OsKinds.IsInput(info.Os) || OsKinds.IsOutput(info.Os)) && HandleOfAt(e.Object, e.Tsc) is OsHandle used)
                        {
                            string end = used.Endpoint;
                            (called.EndCalls ??= new CallEnds()).Add(used, e.Tsc);
                            called.Ends ??= new List<string>();
                            if (called.Ends.Count == 0 || called.Ends[called.Ends.Count - 1] != end) // the latest last
                            {
                                called.Ends.Remove(end);
                                called.Ends.Add(end);
                                if (called.Ends.Count > MaxEnds)
                                    called.Ends.RemoveAt(0);
                            }
                        }
                    }
                }
                if (!slotSpill && slotNode.MostInThread <= FewCalls)
                {
                    slotNode.MostInThread++;
                    node.MostInThread = Math.Max(node.MostInThread, slotNode.MostInThread);
                }
                if (!spill && !slotSpill && slotNode.SeenMade != slotParent.Children.Count)
                    NoteEarlier(slotParent, slotNode, node);
                long p2 = Perf.DetailNow;
                _evTicks[4] += p2 - p1;
                var parentFrame = stack.Count > 0 ? stack[stack.Count - 1] : null;
                // Also for a frame whose start was not recorded (restored after a gap): its round
                // still shows in what it calls (whole calls are only the recorded ones, see the exit).
                if (parentFrame != null && node != parentFrame.Node)
                {
                    parentFrame.Calls ??= new List<TreeNode>();
                    if (parentFrame.Calls.Count < MaxCallSequence)
                    {
                        parentFrame.Calls.Add(node);
                        // A long call (or one that never returns): its rounds. Looked for from 64 calls on
                        // (64, 128, ... 1024): a slow loop (cpu_pool's workers, 3 calls a 38 ms tile) made
                        // 1024 calls only after 13 s; until a round was found its calls' counts told the
                        // rounds, a library call made twice a round doubled them.
                        int made = parentFrame.Calls.Count;
                        if (parentFrame.Node.Round == null && made >= 64 && (made & (made - 1)) == 0)
                            RoundOf(parentFrame.Node, parentFrame.Calls, made == MaxCallSequence);
                    }
                    else if (parentFrame.Node.Round is { Count: 0 } && parentFrame.RoundTries < MaxRoundTries)
                    {
                        // No round in its first calls (its start: cpu_pool's workers before the first tiles,
                        // now that the start is recorded): looked for again in its next calls.
                        (parentFrame.RoundWindow ??= new List<TreeNode>()).Add(node);
                        if (parentFrame.RoundWindow.Count == MaxCallSequence)
                        {
                            RoundOf(parentFrame.Node, parentFrame.RoundWindow);
                            parentFrame.RoundWindow.Clear();
                            parentFrame.RoundTries++;
                        }
                    }
                }
                long p3 = Perf.DetailNow;
                _evTicks[5] += p3 - p2;
                if (parentFrame != null && node != parentFrame.Node)
                {
                    if (parentFrame.LastChild != null)
                        parentFrame.LastChild.AddNext(e.Function);
                    else if (parentFrame.Start != 0)
                    {
                        node.First = true;
                        node.FirstCount++;
                    }
                    parentFrame.LastChild = node;
                }
                if (parentFrame != null && slotNode != parentFrame.SlotNode)
                {
                    if (parentFrame.LastSlotChild != null)
                        parentFrame.LastSlotChild.AddNext(e.Function);
                    else if (parentFrame.Start != 0)
                    {
                        slotNode.First = true;
                        slotNode.FirstCount++;
                    }
                    parentFrame.LastSlotChild = slotNode;
                }
                long p4 = Perf.DetailNow;
                _evTicks[6] += p4 - p3;
                stack.Add(new TreeFrame { Node = node, SlotNode = slotNode, Depth = e.Depth, Start = e.Tsc, Object = e.Object, Spill = spill, SlotSpill = slotSpill });
                ts.BeforeGap = null; // restored (or not) by now
                _evTicks[7] += Perf.DetailNow - p4;
                if (signal != null)
                    signal.Node = node;
                return;
            }

            if (e.IsWaitedObject)
            {
                if (stack.Count > 0 && stack[stack.Count - 1] is var waits && waits.Depth == e.Depth - 1)
                    (waits.AlsoOn ??= new List<ulong>()).Add(e.Object);
                return;
            }
            while (stack.Count > 0 && stack[stack.Count - 1].Depth > e.Depth)
                Ended(stack, e.Tsc);
            if (stack.Count == 0 || stack[stack.Count - 1].Depth != e.Depth)
            {
                RemoveDeeper(ts.ApcRuns, e.Depth); // their wait ended unseen: not taken by a later one
                return;
            }
            var frame = stack[stack.Count - 1];
            stack.RemoveAt(stack.Count - 1);
            var n = frame.Node;
            // A call without a node (the tree full: Node or SlotNode its caller's): nothing of it is its caller's own
            // (count, time, wait, its calls' order); its time is its caller's calls' as any call's.
            bool nOwn = !frame.Spill, slotOwn = !frame.SlotSpill && frame.SlotNode != n;
            n.LastTsc = Math.Max(n.LastTsc, e.Tsc); // returning is activity too
            if (n.Function == e.Function)
            {
                // A call whose start was lost (events lost, the start before the recording) and that
                // returns now: seen, it counts (else x0, as if it was never called, and a function
                // that ran once at the start looked like a loop that runs all the time).
                ReturnSeen(n);
                if (frame.SlotNode != n)
                    ReturnSeen(frame.SlotNode);
                void ReturnSeen(TreeNode c)
                {
                    if (frame.Start == 0 && !frame.Counted) // not a call whose start was seen before the gap
                        c.Count++;
                    c.Returned = true;
                }
            }
            long x0 = Perf.DetailNow;
            if (frame.Start != 0 && info.Os == OsKind.None && nOwn)
            {
                CallsOfOne(n, frame.Calls);
                _evCounts[1]++;
                _evCounts[2] += frame.Calls?.Count ?? 0;
            }
            long x1 = Perf.DetailNow;
            _evTicks[8] += x1 - x0;
            frame.SlotNode.LastTsc = Math.Max(frame.SlotNode.LastTsc, e.Tsc);
            bool wait = OsKinds.IsWait(info.Os) && info.Os != OsKind.Connect;
            // Less what ran inside it (APCs in an alertable wait: their time, their waits already in WaitTicks).
            ulong waited = wait && frame.Start != 0 ? e.Tsc - frame.Start : 0;
            waited -= Math.Min(waited, frame.InsideTicks);
            // Its time inside the caller's; a call whose start was lost passes on the time of its calls known.
            if (stack.Count > 0)
                stack[stack.Count - 1].InsideTicks += frame.Start == 0 ? frame.InsideTicks : e.Tsc - Math.Min(e.Tsc, frame.Start);
            if (ts.ApcRuns is { Count: > 0 } runs)
            {
                // APCs that started below this frame while it was not on the stack: its own if it is their wait; the others'
                // waits (deeper) are over.
                for (int i = 0; i < runs.Count; i++)
                    if (runs[i].Depth == frame.Depth + 1)
                        TakeApc(slot, generation, frame, runs[i].Token, function);
                RemoveDeeper(runs, frame.Depth);
            }
            if (frame.Start == 0)
            {
                PassOnChildBusy(stack, frame);
                if (n.Function == e.Function)
                {
                    CreditRecent(n, e.Tsc, 0, 0, 1);
                    if (frame.SlotNode != n)
                        CreditRecent(frame.SlotNode, e.Tsc, 0, 0, 1);
                }
            }
            if (frame.Start != 0)
            {
                // What was not credited while it ran (CreditRunning): from then on, less its waits since.
                ulong creditFrom = Math.Max(frame.Start, Math.Min(frame.Credited, e.Tsc));
                ulong waitedSince = frame.WaitTicks + waited - Math.Min(frame.WaitTicks + waited, frame.CreditedWait);
                ulong busy = e.Tsc - creditFrom - Math.Min(e.Tsc - creditFrom, waitedSince);
                ulong span = e.Tsc - creditFrom;
                // Its own: less what its recorded calls ran meanwhile; its running time to its caller's calls.
                ulong childBusy = frame.ChildBusy - Math.Min(frame.ChildBusy, frame.CreditedChildBusy);
                ulong self = busy - Math.Min(busy, childBusy);
                if (stack.Count > 0)
                    stack[stack.Count - 1].ChildBusy += busy;
                if (nOwn)
                {
                    CreditRecent(n, e.Tsc, self, span, 1);
                    Completed(n);
                }
                if (slotOwn)
                {
                    CreditRecent(frame.SlotNode, e.Tsc, self, span, 1);
                    Completed(frame.SlotNode);
                }
                void Completed(TreeNode c)
                {
                    c.Completed++;
                    c.Ticks += e.Tsc - frame.Start;
                    c.WaitTicks += frame.WaitTicks + waited;
                    // Several threads of a kind share the merged rows, and their events come thread
                    // by thread: a call that ended before the row's last update fades to that time
                    // instead of moving the row's clock back.
                    Credit(c, e.Tsc, busy, span);
                }
            }
            long x2 = Perf.DetailNow;
            _evTicks[9] += x2 - x1;
            if (!wait)
            {
                // An own call's duration: what a call of it in progress is compared with.
                if (frame.Start != 0 && info.Os == OsKind.None && !info.IsLibrary)
                {
                    if (nOwn)
                        n.AddWait(Ms(e.Tsc - frame.Start));
                    if (slotOwn)
                        frame.SlotNode.AddWait(Ms(e.Tsc - frame.Start));
                }
                return;
            }
            if (frame.Start != 0)
            {
                if (nOwn)
                    n.AddWait(Ms(waited));
                if (slotOwn)
                    frame.SlotNode.AddWait(Ms(waited));
            }
            n.Waits = true; // (a caller of a wait without a node waits too)
            frame.SlotNode.Waits = true;
            if (e.WaitEnd != WaitEnd.NotKnown && e.WaitEnd <= WaitEnd.AllAbandoned)
            {
                // A wait for all of several that got an abandoned mutex: abandoned, as the page says.
                int end = (int)(e.WaitEnd == WaitEnd.AllAbandoned ? WaitEnd.Abandoned : e.WaitEnd);
                if (nOwn)
                    (n.WaitEnds ??= new long[8])[end]++;
                if (slotOwn)
                    (frame.SlotNode.WaitEnds ??= new long[8])[end]++;
            }
            MaxWaitDepth = Math.Max(MaxWaitDepth, e.Depth - 1);
            foreach (var f in stack)
            {
                f.WaitTicks += waited;
                f.Node.Waits = true;
                f.SlotNode.Waits = true;
            }
            if (frame.Apcs != null)
                n.WaitsDecided++; // woken by the APCs that ran in it (their queuers linked in TakeApc), not by a signal on its object
            else if (!e.Failed)
                NoteWaitEnd(slot, generation, frame, e, info, Ms(waited));
        }

        // Busy time and time to a node at `at`. Several threads of a kind share the merged rows, and
        // their events come thread by thread: a call that ended before the row's last update fades
        // to that time instead of moving the row's clock back. busy and span ran over the `span` ticks up to `at`: faded as
        // spread over them (as CreditRecent). Added at their end, a call credited in pieces (CreditRunning, at each update or
        // step) had another share than credited at once: 0.58 % apart after steps.
        void Credit(TreeNode c, ulong at, ulong busyTicks, ulong spanTicks)
        {
            double window = _tscPerSecond * BusyWindow;
            double spread = spanTicks > 0 ? window * (1 - Math.Exp(-(double)spanTicks / window)) / spanTicks : 1;
            double busy = busyTicks * spread, span = spanTicks * spread;
            // The fade once for both (as Faded: no fade when the time does not move on).
            if (at >= c.BusyAt)
            {
                double fade = at > c.BusyAt ? Math.Exp(-(double)(at - c.BusyAt) / (_tscPerSecond * BusyWindow)) : 1;
                c.Busy = (at > c.BusyAt ? c.Busy * fade : c.Busy) + busy;
                c.Time = (at > c.BusyAt ? c.Time * fade : c.Time) + span;
                c.BusyAt = at;
            }
            else
            {
                double fade = Math.Exp(-(double)(c.BusyAt - at) / (_tscPerSecond * BusyWindow));
                c.Busy += busy * fade;
                c.Time += span * fade;
            }
        }

        // The calls running now get their busy time and time up to now: a long CPU-bound call showed
        // no busy time until it returned, then all of it at once in the last second's share.
        // Only threads alive now (threadIds: per slot, 0 when it ended): an ended thread's open frames
        // (it left with ExitThread, past its hooked frames) went on getting busy time for good.
        void CreditRunning(ulong now, Func<ulong, FunctionInfo> function, Dictionary<int, uint> threadIds)
        {
            foreach (var (slot, ts) in _treeSlots.Select(kv => (kv.Key, kv.Value)))
            {
                if (!threadIds.TryGetValue(slot, out uint thread) || thread == 0 || !HasCurrentThread(slot))
                    continue; // ended, or the stack is an older thread's (the slot's new thread not read yet)
                // The deepest first: a frame's own time is its time less its calls' (credited just before).
                // The waits in progress at or below a frame: their time so far is waiting, less what ran inside them and
                // ended (InsideTicks: an alertable wait's APCs) and the call running inside one now (as the wait's end
                // counts it; the deepest wait alone, all of its time, credited an APC's work as waiting).
                ulong waitingBelow = 0;
                for (int i = ts.Stack.Count - 1; i >= 0; i--)
                {
                    var f = ts.Stack[i];
                    var fos = function(f.Node.Function).Os;
                    if (f.Start != 0 && OsKinds.IsWait(fos) && fos != OsKind.Connect && now > f.Start)
                    {
                        // Inside it now: from the first call below it whose start is known; calls whose start was lost add the
                        // time of their calls that ended.
                        ulong inside = f.InsideTicks;
                        int j = i + 1;
                        for (; j < ts.Stack.Count && ts.Stack[j].Start == 0; j++)
                            inside += ts.Stack[j].InsideTicks;
                        ulong until = j < ts.Stack.Count ? Math.Min(Math.Max(ts.Stack[j].Start, f.Start), now) : now;
                        ulong inWait = until - f.Start;
                        waitingBelow += inWait - Math.Min(inWait, inside);
                    }
                    ulong from = Math.Max(f.Start, f.Credited);
                    if (f.Start == 0 || now <= from)
                    {
                        if (f.Start == 0)
                            PassOnChildBusy(ts.Stack.GetRange(0, i), f); // the frame above gets its calls' time
                        continue;
                    }
                    ulong waitedNow = f.WaitTicks + waitingBelow;
                    ulong waitedSince = waitedNow - Math.Min(waitedNow, f.CreditedWait);
                    ulong span = now - from, busy = span - Math.Min(span, waitedSince);
                    ulong childBusy = f.ChildBusy - Math.Min(f.ChildBusy, f.CreditedChildBusy);
                    ulong self = busy - Math.Min(busy, childBusy);
                    // Not to a caller's node a call without a node of its own has (the tree full).
                    if (!f.Spill)
                    {
                        Credit(f.Node, now, busy, span);
                        CreditRecent(f.Node, now, self, span, 0);
                    }
                    if (!f.SlotSpill && f.SlotNode != f.Node)
                    {
                        Credit(f.SlotNode, now, busy, span);
                        CreditRecent(f.SlotNode, now, self, span, 0);
                    }
                    f.Credited = now;
                    f.CreditedWait = waitedNow;
                    f.CreditedChildBusy = f.ChildBusy;
                    if (i > 0)
                        ts.Stack[i - 1].ChildBusy += busy;
                }
            }
        }

        // Own running time and ended calls of about the last 10 s (the left pane's hottest functions): faded as Credit.
        const double RecentWindow = 10.0;

        // selfBusy ran over the `span` ticks up to `at`: faded as spread over them (all of it at their end made a thread busy
        // for 60 s credited once 600 %). The span itself: its time (running and waiting).
        void CreditRecent(TreeNode c, ulong at, double selfBusy, ulong span, int calls)
        {
            double window = _tscPerSecond * RecentWindow;
            double spread = span > 0 ? window * (1 - Math.Exp(-(double)span / window)) / span : 1;
            double busy = selfBusy * spread, time = span * spread;
            if (at >= c.RecentAt)
            {
                double fade = at > c.RecentAt ? Math.Exp(-(double)(at - c.RecentAt) / (_tscPerSecond * RecentWindow)) : 1;
                c.SelfBusy = c.SelfBusy * fade + busy;
                c.Time10 = c.Time10 * fade + time;
                c.Calls10 = c.Calls10 * fade + calls;
                c.RecentAt = at;
            }
            else
            {
                double fade = Math.Exp(-(double)(c.RecentAt - at) / (_tscPerSecond * RecentWindow));
                c.SelfBusy += busy * fade;
                c.Time10 += time * fade;
                c.Calls10 += calls * fade;
            }
        }

        (double SelfBusy, double CallsPerSecond, double Time) RecentValues(TreeNode n, ulong now)
        {
            double fade = now > n.RecentAt ? Math.Exp(-(double)(now - n.RecentAt) / (_tscPerSecond * RecentWindow)) : 1;
            return (n.SelfBusy * fade / (_tscPerSecond * RecentWindow), n.Calls10 * fade / RecentWindow, n.Time10 * fade / (_tscPerSecond * RecentWindow));
        }

        double Faded(double value, ulong at, ulong now) =>
            now > at ? value * Math.Exp(-(double)(now - at) / (_tscPerSecond * BusyWindow)) : value;

        // A wall clock time (FILETIME, UTC) on the time stamp counter (the events' clock).
        ulong TscAt(long filetime) =>
            _startTsc + (ulong)Math.Max(0, (filetime - (long)_startFiletime) / 1e7 * _tscPerSecond);

        ulong _now; // the call trees' now: when their events were read
        // That moment as a time (the events' clock, as WaitingSince): what the page's "waits for 1.2 s" is measured to. Measured
        // to the time the page was drawn, a 12 ms wait grew by the page's delay (1.2 s).
        public DateTime StateTime => TimeOf(_now);
        public double ClockErrorMs { get; private set; } = double.NaN;

        // What a wait is compared with: the thread's own recent waits at this call (they follow changes
        // and do not mix threads of different rhythm), else those of all threads of its kind.
        static double UsualWait(TreeFrame wait) =>
            wait.SlotNode.RecentCount >= 3 ? wait.SlotNode.UsualWait() : wait.Node.UsualWait();

        // The OS wait a thread is in now (null: it is not waiting).
        TreeFrame? WaitNow(int slot, Func<ulong, FunctionInfo> function)
        {
            var top = CurrentStack(slot).LastOrDefault();
            var os = top != null ? function(top.Node.Function).Os : OsKind.None;
            return OsKinds.IsWait(os) && os != OsKind.Connect ? top : null;
        }

        // Overdue: a wait far longer than it usually takes. Never a sleep, and never a wait for work by
        // nature (a message loop's GetMessage, accept): waiting there long is being idle.
        bool IsOverdue(TreeFrame wait, OsKind os, ulong now)
        {
            if (wait.Start == 0 || now <= wait.Start || os == OsKind.Sleep || os == OsKind.Message || os == OsKind.Accept)
                return false;
            // Far longer than usual: 10 times the thread's typical wait there.
            double usual = UsualWait(wait);
            return Ms(now - wait.Start) >= (double.IsNaN(usual) ? StuckWithoutHistoryMs : Math.Max(MinStuckMs, StuckFactor * usual));
        }

        Dictionary<uint, int> _slotOfThread = new Dictionary<uint, int>(); // thread id -> slot, for the lock owners
        Dictionary<int, uint> _threadOfSlot = new Dictionary<int, uint>();

        static string Duration(double ms) =>
            ms >= 1000 ? (ms / 1000).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " s" :
            ms >= 1 ? ms.ToString("0", System.Globalization.CultureInfo.CurrentCulture) + " ms" :
            (ms * 1000).ToString("0", System.Globalization.CultureInfo.CurrentCulture) + " µs";

        List<TreeFrame> TreeStack(int slot) => _treeSlots.TryGetValue(slot, out var ts) ? ts.Stack : new List<TreeFrame>();

        // For where a thread is now (status, waits, stuck, busy time): the stack only if it is the slot's
        // current thread's. While the snapshot shows a new thread and the events still the old one's,
        // the old stack gave the new thread its status, its waits and busy time.
        List<TreeFrame> CurrentStack(int slot) => HasCurrentThread(slot) ? TreeStack(slot) : new List<TreeFrame>();
        bool HasStackNow(int slot) => _treeSlots.ContainsKey(slot) && HasCurrentThread(slot);

        void ForgetTreeStack(int slot)
        {
            if (_treeSlots.TryGetValue(slot, out var ts))
            {
                // A frame restored after the gap that was there before it is the same call (counted at
                // its start), unless it ended and was called again during the gap: rarer than a call
                // through the gap, which would count twice (x2: a start function looked like a loop).
                // Added up over gaps in a row without a call between them (a read whose events were all
                // overwritten: its stack was cleared by the gap before).
                ts.BeforeGap ??= new HashSet<TreeNode>();
                ts.BeforeGap.UnionWith(ts.Stack.Where(f => f.Start != 0 || f.Counted).Select(f => f.Node));
                ts.Stack.Clear();
                ts.PoolRun = null; // a pool callback's mark before the gap: the callback after it may be another's
            }
        }

        // readAt, readTsc: when the events were read (FILETIME, UTC; the time stamp counter, 0: not
        // known). The trees show the state then: taking the time after the update would make every
        // wait longer by the update's time. The counter is exact; the wall clock on it is only as good
        // as the runtime's calibration.
        // A thread kind's tree, gone (its name was a passing one: see RenamedKinds).
        void ForgetKind(string kind)
        {
            if (!_treeRoots.TryGetValue(kind, out var root))
                return;
            ForgetMuted(kind, root);
            _treeRoots.Remove(kind);
            _treeSizes.Remove(kind);
            ForgetKept(); // its root and lists
            _kindTrees.Remove(kind);
            _treeDropped.Remove(kind);
            var stack = new Stack<TreeNode>(root.Children);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                _treeNodes.Remove(n.Id);
                foreach (var c in n.Children)
                    stack.Push(c);
            }
            foreach (var key in _byCall.Keys.Where(k => k.Kind == kind).ToList())
                _byCall.Remove(key);
        }

        // Without calls since its threads were named otherwise (TakeOut), only counted ones too, nor below it.
        bool IsGone(TreeNode n) => n.TakenOut && n.Count == 0 && n.Children.All(IsGone) &&
            !(n.Parent != null && _mutedPlaces.TryGetValue((n.Parent.Id, n.Function), out var place) && place.Share > 0);

        void ForgetTreeSlot(int slot)
        {
            ForgetHistory(slot);
            if (_slotRoots.TryGetValue(slot, out var slotRoot))
                ForgetMuted("#" + slot, slotRoot);
            _treeSlots.Remove(slot);
            _slotRoots.Remove(slot);
            _treeSizes.Remove("#" + slot);
            foreach (var key in _slotLinks.Keys.Where(k => k.FromSlot == slot || k.ToSlot == slot).ToList())
                _slotLinks.Remove(key); // another thread's slot from now on
        }

        public IReadOnlyList<ThreadCallTree> CallTrees(Dictionary<int, string> slotKinds, Dictionary<int, uint> threadIds, Func<ulong, FunctionInfo> function,
            long readAt, ulong readTsc)
        {
            var result = new List<ThreadCallTree>();
            _unrecordedRows = 0; // the not-recorded rows' budget: per page build
            bool exact = readTsc > _startTsc;
            ClockErrorMs = exact ? ((double)TscAt(readAt) - readTsc) / _tscPerSecond * 1e3 : double.NaN;
            ulong now = _now = Math.Max(exact ? readTsc : TscAt(readAt), _treeSlots.Values.Select(s => s.LastTsc).DefaultIfEmpty(0UL).Max());
            using (Perf.Time("trees: credit running"))
                CreditRunning(now, function, threadIds);
            _threadOfSlot = threadIds;
            _slotOfThread = new Dictionary<uint, int>();
            foreach (var kv in threadIds)
                if (kv.Value != 0) // 0: its thread ended
                    _slotOfThread[kv.Value] = kv.Key;
            using (Perf.Time("trees: who waits for whom"))
                BuildWaitGraph(now, exact ? readTsc : 0, slotKinds, threadIds, function);
            // The threads asked for in boxes of their own that run and have a tree of their own: a box each.
            var splitNames = new Dictionary<int, string>();
            if (SplitThreads.Count > 0)
                foreach (var kv in slotKinds)
                    if (threadIds.TryGetValue(kv.Key, out uint splitId) && splitId != 0 && SplitThreads.Contains(splitId) && HasStackNow(kv.Key) &&
                        HasCurrentThread(kv.Key) && _slotRoots.ContainsKey(kv.Key))
                        splitNames[kv.Key] = ThreadCallTree.SplitName(kv.Value, splitId);
            _splitNames = splitNames;
            foreach (var (kind, root) in _treeRoots.Select(kv => (kv.Key, kv.Value)))
            {
                // Its threads now: a slot whose thread ended (thread id 0) is not one of them; what the
                // ended threads did stays in the merged tree.
                bool Alive(int s) => !threadIds.TryGetValue(s, out uint id) || id != 0;
                int threads = Math.Max(1, slotKinds.Count(s => s.Value == kind && Alive(s.Key)));
                // The thread's entry (its own function the thread kind is named after), else all it ran.
                var entry = Entry(root, kind, function) ?? root;
                var slots = slotKinds.Where(s => s.Value == kind && Alive(s.Key)).Select(s => s.Key).ToList();
                var home = Home(entry, function);
                bool shown = ShownKinds == null || ShownKinds.Contains(kind);
                // Threads in boxes of their own: their trees; the kind's box for the others, without their calls (what ended
                // threads did is only in the kind's tree). All of them in boxes of their own: no box for the kind.
                var ownBoxes = shown ? slots.Where(splitNames.ContainsKey).OrderBy(s => threadIds[s]).ToList() : new List<int>();
                var ownTrees = new List<ThreadCallTree>();
                if (ownBoxes.Count > 0)
                {
                    using (Perf.Time("trees: own boxes"))
                        foreach (int slot in ownBoxes)
                            ownTrees.Add(SplitTree(kind, slot, threadIds[slot], home, entry, function, now));
                    result.AddRange(ownTrees);
                    if (ownBoxes.Count == slots.Count)
                        continue;
                    slots = slots.Except(ownBoxes).ToList();
                }
                // The thread shown: a stuck one, else the one with the last event.
                int? latest;
                using (Perf.Time("trees: kind status"))
                {
                    latest = slots.Where(s => Urgency(s) > 0).OrderByDescending(Urgency).Select(s => (int?)s).FirstOrDefault()
                        ?? slots.Where(s => _waiters.TryGetValue(s, out var w) && w.Overdue).Select(s => (int?)s).FirstOrDefault()
                        ?? slots.Where(HasStackNow).OrderByDescending(s => _treeSlots[s].LastTsc).Select(s => (int?)s).FirstOrDefault();
                }
                CallTreeNode kindRoot;
                long kindStart = Perf.Now;
                using (Perf.Time("trees: kind trees"))
                    kindRoot = shown ? KindTreeOf(root, entry, kind, function, now, threads) : new CallTreeNode();
                if (ownTrees.Count > 0)
                    using (Perf.Time("trees: own boxes taken out"))
                        kindRoot = Without(kindRoot, ownTrees.Select(t => t.Root!), threads, slots.Count);
                Perf.AddTicks("trees: kind " + kind, Perf.Now - kindStart);
                var tree = new ThreadCallTree
                {
                    Thread = kind,
                    Threads = slots.Count,
                    SourceFile = home != null ? function(home.Function).SourceFile : null,
                    TreeNodes = _treeSizes.TryGetValue(kind, out int nodes) ? nodes : 0,
                    NotShown = _treeDropped.TryGetValue(kind, out long dropped) ? dropped : 0,
                    Namespace = home != null ? function(home.Function).Namespace : "",
                    // A thread without own code (asio's timer thread): the module of its first function.
                    Module = home != null ? function(home.Function).Module : entry.Function != 0 ? function(entry.Function).Module
                        : entry.Children.Select(c => function(c.Function).Module).FirstOrDefault(m => m.Length > 0) ?? "",
                    ThreadId = latest != null && threadIds.TryGetValue(latest.Value, out var id) ? id : 0,
                    Root = kindRoot,
                    HasTree = shown,
                    TotalCalls = Math.Max(0, entry.Children.Sum(c => c.Count) - ownTrees.Sum(t => t.TotalCalls)),
                };
                if (latest != null)
                    using (Perf.Time("trees: kind status"))
                        FillStatus(tree, latest.Value, now, function);
                else if (entry.LastTsc != 0)
                    tree.LastEvent = TimeOf(entry.LastTsc); // all its threads ended: when it last ran
                // Per thread: its status; its own tree when asked for.
                var perThread = new List<ThreadCallTree>();
                using var perThreadTime = Perf.Time("trees: per thread");
                foreach (int slot in slots.Where(HasStackNow))
                {
                    uint threadId = threadIds.TryGetValue(slot, out var t) ? t : 0;
                    var one = new ThreadCallTree { Thread = kind, Threads = 1, ThreadId = threadId, HasTree = false, Name = ThreadNames.Of(threadId) };
                    // Its own tree only if it is this thread's (a new thread whose first events were not
                    // read yet would get the old thread's).
                    if (DetailThreads.Contains(threadId) && HasCurrentThread(slot) && _slotRoots.TryGetValue(slot, out var slotRoot))
                    {
                        var slotEntry = Entry(slotRoot, kind, function) ?? slotRoot;
                        one.Root = TreeOf(slotRoot, slotEntry, kind, function, now, 1, true, slot);
                        one.HasTree = true;
                    }
                    if (_slotRoots.TryGetValue(slot, out var pathRoot))
                    using (Perf.Time("trees: per thread: entry path"))
                    {
                        var found = Entry(pathRoot, kind, function);
                        var path = new List<string>();
                        for (var p = found; p != null && p.Parent != null; p = p.Parent)
                            path.Insert(0, $"{(p.Function != 0 ? function(p.Function).Display : "?")}@{p.Depth}");
                        one.EntryPath = (found == null ? "(entry not found) " : "") + string.Join(" > ", path) +
                            $"   root children: {string.Join(", ", pathRoot.Children.Select(c => $"{(c.Function != 0 ? function(c.Function).Display : "?")}@{c.Depth}"))}";
                    }
                    using (Perf.Time("trees: per thread: status"))
                        FillStatus(one, slot, now, function);
                    perThread.Add(one);
                }
                tree.PerThread = perThread.OrderBy(p => p.ThreadId).ToList();
                result.Add(tree);
            }
            return result;
        }

        // A kind's tree without the calls of its threads in boxes of their own (their trees, with the kind tree's node ids):
        // their counts and times taken out, a call only they made left out. A copy: the kind's tree is kept for reuse. Its
        // shares were per thread of all (threads); now per thread of the others (rest). The averages are of the calls'
        // counts (the kind's tree has no more), near enough.
        internal static CallTreeNode Without(CallTreeNode all, IEnumerable<CallTreeNode> own, int threads, int rest)
        {
            var mine = new Dictionary<int, List<CallTreeNode>>();
            void Note(CallTreeNode n)
            {
                if (n.Id != 0)
                {
                    if (!mine.TryGetValue(n.Id, out var list))
                        mine[n.Id] = list = new List<CallTreeNode>();
                    list.Add(n);
                }
                foreach (var c in n.Calls)
                    Note(c);
            }
            foreach (var o in own)
                Note(o);
            rest = Math.Max(1, rest);
            double Share(double share, double taken) => Math.Max(0, Math.Min(1, (share * threads - taken) / rest));
            CallTreeNode? Copy(CallTreeNode n, bool top)
            {
                var copy = n.Copy();
                var calls = new List<CallTreeNode>();
                foreach (var c in n.Calls)
                    if (Copy(c, false) is CallTreeNode kept)
                        calls.Add(kept);
                copy.Calls = calls;
                if (n.Id == 0 || !mine.TryGetValue(n.Id, out var theirs))
                {
                    copy.BusyShare = Share(n.BusyShare, 0);
                    copy.TimeShare = Share(n.TimeShare, 0);
                    return copy;
                }
                long count = Math.Max(0, n.Count - theirs.Sum(t => t.Count));
                if (!top && count == 0 && n.Count > 0 && calls.Count == 0)
                    return null; // only they made this call
                double theirMs = theirs.Where(t => !double.IsNaN(t.AverageMs)).Sum(t => t.AverageMs * t.Count);
                copy.AverageMs = count > 0 && !double.IsNaN(n.AverageMs) ? Math.Max(0, (n.AverageMs * n.Count - theirMs) / count) : count > 0 ? n.AverageMs : double.NaN;
                copy.Count = count;
                copy.BusyShare = Share(n.BusyShare, theirs.Sum(t => t.BusyShare));
                copy.TimeShare = Share(n.TimeShare, theirs.Sum(t => t.TimeShare));
                copy.RecentSelfBusy = Math.Max(0, n.RecentSelfBusy - theirs.Sum(t => t.RecentSelfBusy));
                copy.RecentCallsPerSecond = Math.Max(0, n.RecentCallsPerSecond - theirs.Sum(t => t.RecentCallsPerSecond));
                copy.CallsPerSecond = Math.Max(0, n.CallsPerSecond - theirs.Sum(t => t.CallsPerSecond));
                copy.RecentTime = Math.Max(0, n.RecentTime - theirs.Sum(t => t.RecentTime));
                return copy;
            }
            return Copy(all, true)!;
        }

        // A thread in a box of its own: its own tree (from the thread's own pairs and events, with the merged tree's node ids, so
        // links and highlights work as in the merged box), its status, under its own name.
        ThreadCallTree SplitTree(string kind, int slot, uint threadId, TreeNode? home, TreeNode kindEntry, Func<ulong, FunctionInfo> function, ulong now)
        {
            var slotRoot = _slotRoots[slot];
            var slotEntry = Entry(slotRoot, kind, function) ?? slotRoot;
            string name = _splitNames[slot];
            var root = TreeOf(slotRoot, slotEntry, kind, function, now, 1, true, slot);
            ThreadCallTree Make() => new ThreadCallTree
            {
                Thread = name,
                SplitOf = kind,
                Threads = 1,
                ThreadId = threadId,
                Name = ThreadNames.Of(threadId),
                SourceFile = home != null ? function(home.Function).SourceFile : null,
                Namespace = home != null ? function(home.Function).Namespace : "",
                Module = home != null ? function(home.Function).Module : kindEntry.Function != 0 ? function(kindEntry.Function).Module : "",
                TreeNodes = _treeSizes.TryGetValue("#" + slot, out int nodes) ? nodes : 0,
                Root = root,
                TotalCalls = slotEntry.Children.Sum(c => c.Count),
            };
            var tree = Make();
            FillStatus(tree, slot, now, function);
            var one = Make(); // its thread, as a merged tree's PerThread entry
            FillStatus(one, slot, now, function);
            tree.PerThread = new[] { one };
            return tree;
        }

        // Where a thread is now: its stack (merged node ids), the wait it is in (overdue, stuck with the
        // chain of whom it waits for), or a call running for long.
        void FillStatus(ThreadCallTree tree, int slot, ulong now, Func<ulong, FunctionInfo> function)
        {
            var ts = _treeSlots[slot];
            tree.LastEvent = TimeOf(ts.LastTsc);
            tree.Current = ts.Stack.Select(f => f.Node.Id).ToList();
            tree.EventsLost = ts.Stack.Count == 0 && ts.BeforeGap != null; // cleared by the gap, not left by a return
            var top = ts.Stack.LastOrDefault();
            if (_waiters.TryGetValue(slot, out var waiter) && ReferenceEquals(waiter.Wait, top))
            {
                tree.WaitingIn = function(top.Node.Function).Display;
                tree.WaitingSince = top.Start != 0 ? TimeOf(top.Start) : (DateTime?)null;
                tree.WaitingNode = top.Node.Id;
                tree.UsualWaitMs = UsualWait(top);
                tree.Overdue = waiter.Overdue || waiter.Stuck;
                if (waiter.Owner != 0)
                {
                    tree.HeldBy = waiter.Next >= 0 && _splitNames.TryGetValue(waiter.Next, out var splitOwner) ? splitOwner // its own box
                        : waiter.Next >= 0 && _waitKinds.TryGetValue(waiter.Next, out var ownerKind) ? ownerKind : "?";
                    tree.HeldById = waiter.Owner;
                }
                if (waiter.Stuck)
                {
                    tree.Stuck = true;
                    tree.Deadlock = waiter.InCycle;
                    tree.Blocked = waiter.Blocked;
                    tree.DeadlockProven = waiter.Sure;
                    tree.Chain = WaitChain(waiter, now, function);
                }
            }
            else if (top != null && top.Start != 0 && now > top.Start && Ms(now - top.Start) >= LongCallMs)
            {
                // No event for a while and not in a wait: it computes in this call (or in calls too
                // deep or too hot to record).
                tree.LongCall = top.Node.Id;
                tree.LongCallMs = Ms(now - top.Start);
            }
            if (tree.Overdue || tree.Stuck)
                return;
            // An own call far longer than usual (10 times its median, at least 0.5 s), though the thread
            // runs or waits only briefly in it: a library that polls (many short selects) until its
            // answer comes. The innermost such call; red like a wait far longer than usual.
            for (int i = ts.Stack.Count - 1; i >= 0; i--)
            {
                var f = ts.Stack[i];
                var info = function(f.Node.Function);
                if (f.Start == 0 || now <= f.Start || info.IsLibrary || info.Os != OsKind.None)
                    continue;
                double usual = f.SlotNode.RecentCount >= 3 ? f.SlotNode.UsualWait() : f.Node.RecentCount >= 3 ? f.Node.UsualWait() : double.NaN;
                double ms = Ms(now - f.Start);
                if (double.IsNaN(usual) || ms < Math.Max(MinStuckMs, StuckFactor * usual))
                    continue;
                tree.LongCall = f.Node.Id;
                tree.LongCallMs = ms;
                tree.SlowCall = true;
                tree.SlowUsualMs = usual;
                tree.Overdue = true;
                break;
            }
        }

        public IReadOnlyList<CallTreeLink> CallTreeLinks(Func<ulong, FunctionInfo> function)
        {
            var links = MergedLinks(function);
            if (_splitNames.Count == 0)
                return links;
            // Threads in boxes of their own: their links, each end the box of its thread; the kind's links less theirs.
            var theirs = new Dictionary<(int From, int To), long>();
            var byThreads = new Dictionary<(string, int, string, int), (long Count, ulong Tsc)>();
            foreach (var l in _slotLinks)
            {
                if (!_treeNodes.TryGetValue(l.Key.From, out var from) || !_treeNodes.TryGetValue(l.Key.To, out var to))
                    continue;
                // Its own box's name, if its thread (the slot's now) has one for this kind.
                string? Own(int slot, string kind) =>
                    _splitNames.TryGetValue(slot, out var name) && ThreadCallTree.IsSplitName(name, out var k, out _) && k == kind ? name : null;
                string? fromOwn = Own(l.Key.FromSlot, from.Kind), toOwn = Own(l.Key.ToSlot, to.Kind);
                if (fromOwn == null && toOwn == null)
                    continue;
                theirs.TryGetValue((l.Key.From, l.Key.To), out long taken);
                theirs[(l.Key.From, l.Key.To)] = taken + l.Value.Count;
                var key = (fromOwn ?? from.Kind, l.Key.From, toOwn ?? to.Kind, l.Key.To);
                byThreads.TryGetValue(key, out var sum);
                byThreads[key] = (sum.Count + l.Value.Count, Math.Max(sum.Tsc, l.Value.Tsc));
            }
            var result = new List<CallTreeLink>();
            foreach (var l in links)
            {
                long left = l.Count - (theirs.TryGetValue((l.FromNode, l.ToNode), out long taken) ? taken : 0);
                if (left > 0)
                    result.Add(new CallTreeLink { FromThread = l.FromThread, FromNode = l.FromNode, ToThread = l.ToThread, ToNode = l.ToNode, Label = l.Label, Count = left, Last = l.Last });
            }
            foreach (var kv in byThreads)
                result.Add(new CallTreeLink
                {
                    FromThread = kv.Key.Item1, FromNode = kv.Key.Item2, ToThread = kv.Key.Item3, ToNode = kv.Key.Item4,
                    Label = LinkLabel(_treeNodes[kv.Key.Item2], function), Count = kv.Value.Count, Last = TimeOf(kv.Value.Tsc),
                });
            return result;
        }

        // Named after the own function that signalled (push), unless that is the loop itself.
        static string LinkLabel(TreeNode from, Func<ulong, FunctionInfo> function)
        {
            var own = Ancestors(from).FirstOrDefault(a => a.Function != 0 && !function(a.Function).IsLibrary && function(a.Function).Os == OsKind.None);
            return own != null && function(own.Function).Display != from.Kind
                ? FunctionInfo.WithoutTemplateArguments(function(own.Function).Method) + "()"
                : function(from.Function).Method;
        }

        List<CallTreeLink> MergedLinks(Func<ulong, FunctionInfo> function) =>
            _treeLinks.Where(l => _treeNodes.ContainsKey(l.Key.From) && _treeNodes.ContainsKey(l.Key.To))
                .Select(l =>
                {
                    var from = _treeNodes[l.Key.From];
                    return new CallTreeLink
                    {
                        FromThread = from.Kind, FromNode = from.Id, ToThread = _treeNodes[l.Key.To].Kind, ToNode = l.Key.To,
                        Label = LinkLabel(from, function), Count = l.Value.Count, Last = TimeOf(l.Value.Tsc),
                    };
                }).ToList();

        // The calls in the order the program makes them: each after the calls it was made right after ("called next"),
        // where they go round (a loop, or a function called between the others) from the call the round is entered by (its
        // first call in a recorded call; a loop running since before recording: a constructor, objects made at the top of
        // the loop body, else a wait for work, pop or accept), else as the tree has them (in the order they were made in a
        // call of their caller, AddChild). Counts decide only where a round starts: by the most frequent "called next", a
        // function called after each step had each step once as its next, any of them came first and the others went
        // after it backwards (Disconnect before Connect, a large program), and the rows changed places as the counts
        // went in and out of ties.
        // The work for one node's calls (calls looked at in the rounds), past which a round goes as the tree has it.
        const int MaxOrderWork = 200_000;

        List<TreeNode> InOrder(List<TreeNode> children, string kind, Func<ulong, FunctionInfo> function)
        {
            if (children.Count < 2)
                return children;
            int n = children.Count;
            var byFunction = new Dictionary<ulong, int>(n);
            for (int i = n - 1; i >= 0; i--)
                byFunction[children[i].Function] = i; // the first one of a function
            var next = new List<int>?[n];
            var before = new int[n]; // how many other calls it was called right after in a quarter of its calls or more
            var after = new int[n];  // ... and called right after it
            for (int i = 0; i < n; i++)
                foreach (ulong f in children[i].NextFunctions())
                    if (byFunction.TryGetValue(f, out int j) && j != i)
                    {
                        (next[i] ??= new List<int>()).Add(j);
                        long times = children[i].NextCountOf(f);
                        if (times * 4 >= children[j].Count)
                            before[j]++;
                        if (times * 4 >= children[i].Count)
                            after[i]++;
                    }
            // The steps before others (MadeBefore) lead to them too: "called next" alone does not tell a connect made in the
            // first of many calls, or whose next call was lost (Read came before Connect, a large program).
            List<int>?[]? steps = null;
            if (n <= 64)
            {
                ulong[]? ways = null; // the calls each leads to by "called next", over any others
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                        if (i != j && (MadeBefore(children[i], children[j], out bool maybe) || maybe && ((ways ??= Ways())[j] & 1ul << i) == 0))
                            ((steps ??= new List<int>?[n])[i] ??= new List<int>()).Add(j);
            }
            ulong[] Ways()
            {
                var to = new ulong[n];
                for (int i = 0; i < n; i++)
                    if (next[i] != null)
                        foreach (int j in next[i]!)
                            to[i] |= 1ul << j;
                for (int over = 0; over < n; over++)
                    for (int i = 0; i < n; i++)
                        if ((to[i] & 1ul << over) != 0)
                            to[i] |= to[over];
                return to;
            }
            var leads = steps == null ? next : Enumerable.Range(0, n).Select(i =>
                steps[i] == null ? next[i] : next[i] == null ? steps[i] : next[i]!.Union(steps[i]!).ToList()).ToArray();
            // A helper: called right after several calls and followed by several (a log or a trace after the steps, two
            // of them taking turns). It follows as soon as one of the calls before it is placed, not after all of them:
            // waiting for all, a step after its second use came before the steps after its first (connect, wait, log,
            // work for connect, log, work, trace, wait, log). A step after one of several
            // calls made sometimes still waits for all of them; a call after the loop once (a quarter of its calls) does not make one.
            bool Helper(int i) => before[i] >= 2 && after[i] >= 2;
            bool IsConstructor(TreeNode c)
            {
                var info = function(c.Function);
                if (info.IsLibrary || info.Os != OsKind.None)
                    return false;
                FunctionInfo.SplitClass(info.Lifeline, out _, out var shortClass);
                return shortClass.Length > 0 && info.Method == FunctionInfo.WithoutTemplateArguments(shortClass);
            }
            bool WaitsForWork(TreeNode c, int levels) =>
                OsKinds.IsWait(function(c.Function).Os) && _waitAnswers.TryGetValue((kind, c.Function), out var w) &&
                    w.Total >= 20 && w.Answers * 3 < w.Total * 2 ||
                levels > 0 && c.Children.Any(x => WaitsForWork(x, levels - 1));
            // Where a round nothing placed leads into starts (its calls in the tree's order). The wait for work nearest
            // the loop: select itself before dispatch, whose recv only reads what select found.
            int Head(List<int> round)
            {
                // Of its first calls in a recorded call, the one first most often: a call recorded only sometimes
                // (EnterCriticalSection only when it waits) is the first one then, a retry (connect again after work
                // failed) the first one of a call now and then.
                int most = -1;
                foreach (int i in round)
                    if (children[i].First && (most < 0 || children[i].FirstCount > children[most].FirstCount))
                        most = i;
                if (most >= 0)
                    return StepBefore(most, round);
                var calls = round.Select(i => children[i]).ToList();
                var head = calls.FirstOrDefault(c => c.First)
                    ?? calls.FirstOrDefault(c => IsConstructor(c) && !calls.Any(p => p.Next == c.Function && IsConstructor(p)))
                    ?? Enumerable.Range(0, 7).Select(levels => calls.FirstOrDefault(c => WaitsForWork(c, levels))).FirstOrDefault(c => c != null)
                    ?? calls[0];
                return round[calls.IndexOf(head)];
            }
            // The call, or the one of these that is a step before it, made in fewer of the calls (a connect in the first
            // call only).
            int StepBefore(int call, IEnumerable<int> of)
            {
                for (int tries = 0; steps != null && tries < n; tries++)
                {
                    int earlier = -1;
                    foreach (int i in of)
                        if (steps[i] != null && steps[i]!.Contains(call) && (earlier < 0 || children[i].FirstCount > children[earlier].FirstCount))
                            earlier = i;
                    if (earlier < 0)
                        break;
                    call = earlier;
                }
                return call;
            }
            var result = new List<TreeNode>(n);
            var reached = new long[n]; // how often called right after a call placed
            int work = 0;              // a dispatcher of hundreds of handlers in any order: rounds within rounds
            int lastPut = -1;
            var inSet = new int[n];   // the set being arranged (its number)
            var comp = new int[n];    // its round in that set
            int sets = 0;
            Arrange(Enumerable.Range(0, n).ToList(), -1);
            return result;

            // The calls of a set (in the tree's order), from its entry on (-1: none), without the calls back to it: its
            // rounds (strongly connected parts) in the order they lead into each other, the one first in the tree's order
            // first when several are free; a round's calls the same way from the call it was entered by.
            void Put(int i)
            {
                result.Add(children[i]);
                lastPut = i;
                if (next[i] != null)
                    foreach (int w in next[i]!)
                        reached[w] += children[i].NextCountOf(children[w].Function);
            }

            void Arrange(List<int> set, int entry)
            {
                int mark = ++sets;
                work += set.Count;
                foreach (int i in set)
                    inSet[i] = mark;
                bool Edge(int to) => inSet[to] == mark && to != entry;
                // Tarjan's strongly connected components, without recursion (a node can have thousands of calls).
                var rounds = new List<List<int>>();
                var order = new Dictionary<int, int>(set.Count);
                var low = new Dictionary<int, int>(set.Count);
                var onStack = new HashSet<int>();
                var stack = new Stack<int>();
                foreach (int root in set)
                {
                    if (order.ContainsKey(root))
                        continue;
                    var walk = new Stack<(int Node, int Next)>();
                    walk.Push((root, 0));
                    order[root] = low[root] = order.Count;
                    stack.Push(root);
                    onStack.Add(root);
                    while (walk.Count > 0)
                    {
                        work++;
                        var (v, k) = walk.Pop();
                        var calls = leads[v];
                        if (calls != null && k < calls.Count)
                        {
                            walk.Push((v, k + 1));
                            int w = calls[k];
                            if (!Edge(w))
                                continue;
                            if (!order.ContainsKey(w))
                            {
                                order[w] = low[w] = order.Count;
                                stack.Push(w);
                                onStack.Add(w);
                                walk.Push((w, 0));
                            }
                            else if (onStack.Contains(w))
                                low[v] = Math.Min(low[v], order[w]);
                            continue;
                        }
                        if (walk.Count > 0)
                        {
                            int up = walk.Peek().Node;
                            low[up] = Math.Min(low[up], low[v]);
                        }
                        if (low[v] == order[v])
                        {
                            var round = new List<int>();
                            int w;
                            do
                            {
                                w = stack.Pop();
                                onStack.Remove(w);
                                comp[w] = rounds.Count;
                                round.Add(w);
                            } while (w != v);
                            round.Sort();
                            rounds.Add(round);
                        }
                    }
                }
                // The rounds in the order they lead into each other.
                var waiting = new int[rounds.Count];
                var leadsTo = new List<int>?[rounds.Count];
                foreach (int v in set)
                    if (leads[v] != null)
                        foreach (int w in leads[v]!)
                            if (Edge(w) && comp[w] != comp[v])
                            {
                                (leadsTo[comp[v]] ??= new List<int>()).Add(comp[w]);
                                waiting[comp[w]]++;
                            }
                var free = new SortedSet<(int First, int Round)>();
                var key = new (int, int)[rounds.Count];
                for (int r = 0; r < rounds.Count; r++)
                {
                    // Not one that leads back to where the round starts: the end of a round after calls made sometimes
                    // (pop, log or trace, process: process after both).
                    if (rounds[r].Count == 1 && waiting[r] > 1 && Helper(rounds[r][0]) && !(entry >= 0 && next[rounds[r][0]]!.Contains(entry)))
                        waiting[r] = 1;
                    key[r] = (entry >= 0 && comp[entry] == r ? -1 : rounds[r][0], r);
                    if (waiting[r] == 0)
                        free.Add(key[r]);
                }
                while (free.Count > 0)
                {
                    // A free round the call placed last leads to first (a way stays together: the wait, then the lock
                    // taken again; not the other way after the same check), else the first in the tree's order.
                    (int, int)? led = null;
                    if (lastPut >= 0 && next[lastPut] != null)
                        foreach (int w in next[lastPut]!)
                            if (inSet[w] == mark && free.Contains(key[comp[w]]) && (led == null || key[comp[w]].CompareTo(led.Value) < 0))
                                led = key[comp[w]];
                    var pick = led ?? free.Min;
                    var (_, r) = pick;
                    free.Remove(pick);
                    var round = rounds[r];
                    if (round.Count == 1)
                    {
                        int i = round[0];
                        Put(i);
                    }
                    else if (work > MaxOrderWork)
                        foreach (int i in round) // too much to work out: as the tree has them
                            Put(i);
                    else
                    {
                        // Entered by the call made most often right after the calls placed (an init before a queue's loop:
                        // the lock taken, the queue looked at only when the lock was free at once), else its head. Or by a step
                        // before that call that can be the entry too (a connect), not one made later in the round (a wait).
                        int by = -1;
                        foreach (int i in round)
                            if (reached[i] > 0 && (by < 0 || reached[i] > reached[by]))
                                by = i;
                        Arrange(round, by >= 0 ? StepBefore(by, round.Where(i => reached[i] > 0 || children[i].First)) : Head(round));
                    }
                    if (leadsTo[r] != null)
                        foreach (int to in leadsTo[r]!)
                            if (--waiting[to] == 0)
                                free.Add((rounds[to][0], to));
                }
            }
        }

        static IEnumerable<TreeNode> Ancestors(TreeNode n)
        {
            for (var a = n; a != null; a = a.Parent)
                yield return a;
        }

        // The function a thread kind belongs to (for its folder and namespace): its entry if that is own
        // code, else (a thread pool of a library) the own function it runs most, as high up as possible.
        static TreeNode? Home(TreeNode entry, Func<ulong, FunctionInfo> function)
        {
            bool Own(TreeNode n) => n.Function != 0 && !function(n.Function).IsLibrary && function(n.Function).Os == OsKind.None;
            if (Own(entry))
                return entry;
            var level = entry.Children.ToList();
            for (int depth = 0; depth < 12 && level.Count > 0; depth++)
            {
                var own = level.Where(Own).OrderByDescending(n => n.Count).FirstOrDefault();
                if (own != null)
                    return own;
                level = level.SelectMany(n => n.Children).ToList();
            }
            return null;
        }

        // A thread kind's tree from its entry, and the calls its threads made outside the entry as
        // more calls of it: a pool thread's other callbacks, own code before or after the entry. So
        // a signal or wait in them has a node in the tree too.
        // slot: a thread's own tree (its muted calls from its own pairs); -1: a kind's.
        CallTreeNode TreeOf(TreeNode root, TreeNode entry, string kind, Func<ulong, FunctionInfo> function, ulong now, int threads, bool perThread, int slot = -1)
        {
            var totals = new FunctionTotals(root, slot);
            using (Perf.TimeDetail("trees: share muted calls"))
                ShareMuted(root, totals, now);
            var tree = Snapshot(entry, entry == root ? kind : "", function, now, threads, perThread, totals);
            if (entry == root)
                return tree;
            // Calls outside the entry: under the frames above it (the thread's start, a constructor
            // before the entry): "[before]"; else other callbacks on the thread: "[outside]".
            var outside = Outside(root, entry, function).Where(o => !IsGone(o.Node)).Select(o =>
            {
                var made = Snapshot(o.Node, kind + (o.Before ? "/[before]" : "/[outside]"), function, now, threads, perThread, totals);
                made.OfStartup = o.Startup;
                return made;
            }).ToList();
            // Not calls of an entry called once (main was said to have made what the global objects' constructors called); a
            // callback's thread: its other callbacks, rows of its box.
            bool callbacks = !double.IsNaN(tree.AverageMs) && tree.Count >= 2;
            foreach (var o in outside)
                o.AroundEntry = !callbacks || o.Key.StartsWith(kind + "/[before]/", StringComparison.Ordinal) || o.OfStartup || FlowAnalysis.IsStartup(o.Function);
            if (outside.Count > 0)
                tree.Calls = tree.Calls.Concat(outside).ToList();
            return tree;
        }

        // The first own or OS calls on the paths that do not lead to the entry (library frames on the
        // way are passed through, as in the call tree). A global object's constructor and destructor also when they are library
        // code (boost::asio's winsock_init_instance, a std::map in a namespace): the program's module has the object, and below
        // main (a DLL loaded with LoadLibrary) they are in the tree as well.
        static List<(TreeNode Node, bool Before, bool Startup)> Outside(TreeNode root, TreeNode entry, Func<ulong, FunctionInfo> function)
        {
            var onPath = new HashSet<TreeNode>();
            for (var p = entry; p != null; p = p.Parent)
                onPath.Add(p);
            var result = new List<(TreeNode, bool, bool)>();
            void Walk(TreeNode n, bool before, bool startup)
            {
                foreach (var c in n.Children)
                {
                    if (c == entry)
                        continue;
                    var info = c.Function != 0 ? function(c.Function) : null;
                    if (onPath.Contains(c) || info == null || c.AboveEntry ||
                        info.IsLibrary && info.Os == OsKind.None && !FlowAnalysis.IsGlobalObject(info.Display))
                        Walk(c, before || c.AboveEntry || onPath.Contains(c), startup || info != null && FlowAnalysis.IsStartup(info.Display));
                    else
                        result.Add((c, before, startup));
                }
            }
            Walk(root, false, false);
            return result;
        }

        static TreeNode? Entry(TreeNode root, string kind, Func<ulong, FunctionInfo> function)
        {
            var queue = new Queue<TreeNode>(root.Children);
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                if (function(n.Function).Display == kind)
                    return n;
                if (n.Depth < 8)
                    foreach (var c in n.Children)
                        queue.Enqueue(c);
            }
            return null;
        }

        // perThread: a thread's own tree, whose nodes show the ids of the merged tree.
        // Calls recorded in a tree per caller → function pair, and per function (caller 0); made when
        // first needed: most trees have no muted frame.
        // A function's callees by the pair table, as rows not recorded: down the program's own functions (a few levels,
        // no function twice on a path); a library function or OS call ends the way.
        List<CallTreeNode> Unrecorded(ulong caller, uint parentId, string parentKey, int depth, HashSet<ulong> path, Func<ulong, FunctionInfo> function)
        {
            var result = new List<CallTreeNode>();
            var known = PairCalleesInput(caller);
            if (known == null || path.Count > 8)
                return result;
            // The most called first (the budget), then as they were made first: by their counts, a read made often came before
            // the connect, and rows changed places as the counts grew.
            foreach (var (callee, count) in MostCalledFirst(known))
            {
                var ci = function(callee);
                uint id = (uint)((((ulong)parentId * 0x9E3779B1u) ^ callee) & 0x3FFFFFFF);
                string key = parentKey + "/" + ci.Display;
                var node = new CallTreeNode
                {
                    Id = -1 - (int)id, // stable across updates (fold keys)
                    Function = ci.Display, FunctionId = callee, SourceIdentity = ci.SourceIdentity, Class = ci.Class, Key = key, Unrecorded = true, Count = count, Returned = true,
                    IsLibrary = ci.IsLibrary, Os = ci.Os, Library = ci.Os == OsKind.None ? ci.LibraryName : "", Module = ci.Os == OsKind.None ? ci.Module : "",
                    SourceFile = ci.SourceFile, SourceLine = ci.SourceLine, Depth = depth,
                };
                _unrecordedRows++;
                if (!ci.IsLibrary && ci.Os == OsKind.None && _unrecordedRows < MaxUnrecordedRows && path.Add(callee))
                {
                    node.Calls = Unrecorded(callee, id, key, depth + 1, path, function);
                    path.Remove(callee);
                }
                result.Add(node);
            }
            if (result.Count < 2)
                return result;
            var order = CalleeOrder(caller);
            return result.OrderBy(c => order.TryGetValue(c.FunctionId, out int at) ? at : int.MaxValue).ToList();
        }

        // The calls of n that have no recorded call of their own, or were recorded only after others though the table has them
        // before those (a trace macro's call at the start of each function, muted most of the time), each right after the one
        // made first before it.
        void PlaceUnseen(List<CallTreeNode> calls, TreeNode n)
        {
            if (calls.Count < 2)
                return;
            List<CallTreeNode>? unseen = null;
            foreach (var c in calls)
                if (c.FunctionId != 0 && (c.Id <= 0 || n.Child(c.FunctionId) is { } own && (own.MostInThread == 0 || c.MutedFrame && RecordedLate(own))))
                    (unseen ??= new List<CallTreeNode>()).Add(c);
            bool RecordedLate(TreeNode own)
            {
                var made = CalleeOrderInput(n.Function);
                if (!made.TryGetValue(own.Function, out int at))
                    return false;
                foreach (var other in n.Children)
                    if (other.Made <= 63 && (own.Earlier & 1ul << other.Made) != 0 && made.TryGetValue(other.Function, out int otherAt) && at < otherAt)
                        return true;
                return false;
            }
            if (unseen == null)
                return;
            var order = CalleeOrderInput(n.Function);
            unseen.RemoveAll(c => !order.ContainsKey(c.FunctionId));
            if (unseen.Count == 0)
                return;
            var moving = new HashSet<CallTreeNode>(unseen);
            calls.RemoveAll(moving.Contains);
            foreach (var c in unseen.OrderBy(c => order[c.FunctionId]))
            {
                int own = order[c.FunctionId], after = -1, latest = -1;
                for (int i = 0; i < calls.Count; i++)
                    if (order.TryGetValue(calls[i].FunctionId, out int at) && at < own && at > latest)
                        (after, latest) = (i, at);
                calls.Insert(after + 1, c);
            }
        }

        sealed class FunctionTotals
        {
            /// <summary>Muted calls (caller → callee) made at some of their many places in the tree: no row at the places with none.</summary>
            public readonly HashSet<(ulong Caller, ulong Callee)> MadeElsewhere = new HashSet<(ulong, ulong)>();
            readonly TreeNode _root;
            Dictionary<(ulong Caller, ulong Function), long>? _counts;
            public FunctionTotals(TreeNode root, int slot)
            {
                _root = root;
                Slot = slot;
            }
            /// <summary>The thread slot whose own tree this is; -1: a thread kind's.</summary>
            public int Slot { get; }
            public long Of(ulong caller, ulong function)
            {
                if (_counts == null)
                {
                    _counts = new Dictionary<(ulong, ulong), long>();
                    void Add((ulong, ulong) key, long n) => _counts[key] = (_counts.TryGetValue(key, out long c) ? c : 0) + n;
                    var stack = new Stack<TreeNode>();
                    stack.Push(_root);
                    while (stack.Count > 0)
                    {
                        var n = stack.Pop();
                        if (n.Function != 0)
                        {
                            Add((0, n.Function), n.Count);
                            if (n.Parent != null && n.Parent.Function != 0)
                                Add((n.Parent.Function, n.Function), n.Count);
                        }
                        foreach (var child in n.Children)
                            stack.Push(child);
                    }
                }
                return _counts.TryGetValue((caller, function), out long count) ? count : 0;
            }
        }

        // A muted function's calls here are its pair's calls in the kind, split by the calls recorded at
        // each place before it was muted: with fewer than this recorded here (muted by the runtime
        // after a few calls) the split says nothing.
        const long MinRecordedToSplit = 100;

        CallTreeNode Snapshot(TreeNode n, string parentKey, Func<ulong, FunctionInfo> function, ulong now, int threads, bool perThread, FunctionTotals totals)
        {
            long t0 = Perf.DetailNow;
            var info = n.Function != 0 ? function(n.Function) : null;
            string name = info?.Display ?? parentKey; // no function: the kind's root, named after the kind
            string key = n.Parent == null || parentKey == "" ? name : parentKey + "/" + name;
            Perf.CountDetail("snapshot: nodes", 1);
            Perf.CountDetail("snapshot: key chars", key.Length);
            long t1 = Perf.DetailNow;
            Perf.AddDetail("snapshot: own: name and key", t1 - t0);
            List<TreeNode> ordered;
            using (Perf.TimeDetail("snapshot: order children"))
                ordered = InOrder(n.Children.Any(IsGone) ? n.Children.Where(c => !IsGone(c)).ToList() : n.Children, n.Kind, function);
            var calls = ordered.Select(c => Snapshot(c, key, function, now, threads, perThread, totals)).ToList();
            long t2 = Perf.DetailNow;
            var merged = perThread && _treeNodes.TryGetValue(n.MergedId, out var mergedNode) ? mergedNode : n; // who woke it: from the merged tree
            // Own functions it calls that are too hot to record (muted before it called them: no node): named, with the
            // calls of their pairs made here since (ShareMuted; none known: no count).
            if (info != null && !info.IsLibrary && MutedCalleesInput(n.Function) is List<ulong> muted)
                foreach (var m in muted)
                {
                    if (n.Child(m) != null)
                        continue;
                    long? known = MutedCountAt(n, m, null);
                    // None here, but at other places of this caller: no row. A helper with 481 such callees, called at 3,900
                    // places, had a row of each at each (2 million rows, gigabytes, the window stood for 20 s).
                    // Nor when nothing is left to guess: all its calls were recorded, at their places; or a catch block or another
                    // block an exception runs (a part of another function that called this one).
                    if ((known ?? 0) == 0 && (totals.MadeElsewhere.Contains((n.Function, m)) || function(m).Kind != CallKind.Normal ||
                        totals.Of(n.Function, m) is long recorded and > 0 && (ulong)recorded >= MutedPair(n, m, totals).Count))
                        continue;
                    long here = known ?? 0;
                    var (mutedAgo, mutedPerSecond) = MutedCalleeTimes(n, m, now);
                    calls.Add(new CallTreeNode
                    {
                        Id = 0, Function = function(m).Display, FunctionId = m, SourceIdentity = function(m).SourceIdentity, Class = function(m).Class, Key = key + "/" + function(m).Display, Muted = true,
                        Count = here, MutedFrame = here > 0, MutedGuess = here > 0, Returned = here > 0,
                        LastAgoMs = mutedAgo, CallsPerSecond = mutedPerSecond,
                    });
                }
            // A call deeper than the lowest recording depth with none recorded below it, where the pair table knows
            // what the function calls: its calls were not recorded (a program of a few ms, over before the viewer set
            // the depth: an asio callback's calls). Those callees, from the table: no order, no time.
            bool callsNotRecorded = false;
            // Only where its calls were not recorded when it was made: the depth then did not reach them (its last call),
            // and they would be recorded now (deeper now: else "record deeper"). All functions of the depth set for good
            // (MariaDB: 98,000 such rows, a 6 s page, 14 million events lost) were taken before.
            // Also a function muted as too hot (its calls are not recorded, only the pairs counted: manythreads' Connection::serve,
            // its handle() there only now and then).
            bool mutedNoCalls = n.Children.Count == 0 && n.Function != 0 && MutedInput(n.Function);
            if (info != null && !info.IsLibrary && info.Os == OsKind.None && n.Children.Count == 0
                && (mutedNoCalls || n.Depth >= MinRecordDepth && n.LastTsc != 0 && DepthAt(n.LastTsc) <= n.Depth && RaisedAfter(n.LastTsc, n.Depth))
                && _unrecordedRows < MaxUnrecordedRows && PairHasInput(n.Function))
            {
                var path = new HashSet<ulong> { n.Function };
                List<CallTreeNode> unrecorded;
                using (Perf.TimeDetail("snapshot: rows from the pair table"))
                    unrecorded = Unrecorded(n.Function, (uint)n.Id, key, n.Depth + 1, path, function);
                foreach (var c in unrecorded)
                {
                    if (calls.Any(x => x.Function == c.Function))
                        continue;
                    if (mutedNoCalls && totals.Of(n.Function, c.FunctionId) is long recorded && recorded >= c.Count) // all of them recorded, at other places
                    {
                        if (_inputs != null)
                            _inputs.AllRecorded[(n.Function, c.FunctionId)] = recorded;
                        continue;
                    }
                    calls.Add(c);
                    callsNotRecorded = true;
                }
            }
            // Those, and calls of which only what they call was recorded (muted before the first one here): not seen when they
            // are made; at their places by the runtime's table (they were the last ones, wherever they are made).
            if (n.Function != 0)
                PlaceUnseen(calls, n);
            string? endpoint = null;
            if (info != null && n.Object != 0 && (OsKinds.IsInput(info.Os) || OsKinds.IsOutput(info.Os)))
                endpoint = (info.Os == OsKind.Accept ? "accepts " : info.Os == OsKind.Connect ? "connects to " : OsKinds.IsOutput(info.Os) ? "writes " : "reads ") +
                    (n.Ends != null && n.Ends.Count > 0 ? n.Ends[n.Ends.Count - 1] : EndpointInput(n.Object) ?? "handle");
            // A muted function on the way to a recorded call (LevelDB's DBImpl::Write above WriteFile): no
            // events, so no count ("x0") and like a loop that never returned; or muted after a while, its
            // count stuck at the calls recorded until then (47,636 of millions). Its calls and time from the
            // runtime's pair table (per caller → callee in the kind), which counts muted calls too; it
            // returns (it is muted for being called thousands of times a second).
            bool isMuted = n.Function != 0 && n.Parent != null && PairOf != null && MutedInput(n.Function);
            // A thread's own tree: its own pairs (the kind's were the whole pool's, in each thread).
            var pair = !isMuted ? default : MutedPair(n, totals);
            // The pair table counts the pair in the whole kind. A caller called from many places
            // (SQLite's sqlite3_mutex_leave, called all over) gave each place all of them (x39,089
            // under a call made twice): each place gets its share, by the calls of the pair recorded
            // here before it was muted (by its caller's calls when none were recorded anywhere). A
            // place with none of them gets at least the calls recorded below it (cpu_pool: a frame's
            // 4 pixels under finishFrame, its printf recorded, got ~200,000 by its caller's share).
            // Since: the calls the pair grew by go to the places that ran (ShareMuted).
            long mutedCount = (long)pair.Count;
            if (isMuted && pair.Count > 0)
                mutedCount = MutedCountAt(n.Parent!, n.Function, n) ?? MutedShare(n, pair.Count, totals);
            // Muted is muted: also with no pair of its own (called from another muted function: the
            // tree has it under that one's caller, the runtime's table under the muted one; it was
            // "x0", not muted) and with a count no higher than the calls recorded (muted by the
            // runtime at once, after a few calls).
            bool mutedFrame = isMuted;
            mutedCount = Math.Max(mutedCount, n.Count);
            long t3 = Perf.DetailNow;
            Perf.AddDetail("snapshot: own: muted, endpoint, pair rows", t3 - t2);
            var (lastAgoMs, busyShare, timeShare) = TimeValues(n, now, threads);
            // A muted call's count goes on (the pair table); its last event stays: "2 min ago" while its count grew
            // Since when its count here last grew, if that is later.
            if (mutedFrame && pair.Count > 0)
                lastAgoMs = MutedAgo(MutedGrewAt(n), lastAgoMs, now);
            var result = new CallTreeNode
            {
                Id = perThread ? n.MergedId : n.Id,
                MutedFrame = mutedFrame,
                // A guess only when the pair's calls were split among places (one place: they are its own).
                MutedGuess = isMuted && (pair.Count == 0 || n.Count < MinRecordedToSplit && mutedCount < (long)pair.Count),
                Depth = n.Depth,
                Function = name,
                FunctionId = n.Function,
                SourceIdentity = info?.SourceIdentity ?? "",
                Class = info?.Class ?? "",
                Key = key,
                NoFunction = info == null,
                RoundIds = n.Round?.Select(r => r.Id).ToList() ?? (IReadOnlyList<int>)Array.Empty<int>(),
                Count = mutedFrame ? mutedCount : n.Count,
                Returned = n.Returned || mutedFrame,
                AverageMs = mutedFrame ? Ms(pair.Ticks) / pair.Count : n.Completed > 0 ? Ms(n.Ticks) / n.Completed : double.NaN,
                WaitShare = n.Ticks > 0 ? Math.Min(1, n.WaitTicks / (double)n.Ticks) : double.NaN,
                Waits = n.Waits,
                BusyShare = busyShare,
                TimeShare = timeShare,
                RecentSelfBusy = RecentValues(n, now).SelfBusy,
                RecentCallsPerSecond = RecentValues(n, now).CallsPerSecond,
                CallsPerSecond = RecentValues(n, now).CallsPerSecond + MutedPerSecond(n, now),
                RecentTime = RecentValues(n, now).Time,
                LastAgoMs = lastAgoMs,
                IsLibrary = info?.IsLibrary ?? false,
                Library = info != null && info.Os == OsKind.None ? info.LibraryName : "",
                Module = info != null && info.Os == OsKind.None ? info.Module : "",
                SourceFile = info?.SourceFile,
                SourceLine = info?.SourceLine ?? 0,
                Os = info?.Os ?? OsKind.None,
                Endpoint = endpoint,
                Endpoints = n.Ends?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>(),
                EndCalls = n.EndCalls?.Now ?? CallEndsNow.None,
                WokenBy = merged.WokenBy.Kind != null ? KindInput(merged.WokenBy) : null,
                Wakes = merged.Wakes.Kind != null ? KindInput(merged.Wakes) : null,
                WaitsKnown = n.WaitEnds?.Sum() ?? 0,
                WaitsTimedOut = n.WaitEnds?[(int)WaitEnd.TimedOut] ?? 0,
                WaitsAbandoned = n.WaitEnds?[(int)WaitEnd.Abandoned] ?? 0,
                WaitsFailed = n.WaitEnds?[(int)WaitEnd.Failed] ?? 0,
                // Cut off only if the function calls something (the pair table knows): a leaf recorded deeper than the
                // depth set later (a short program, recorded 48 deep at its start) is a leaf, not cut off.
                Truncated = n.DeeperCut || info != null && n.Children.Count == 0 && !info.IsLibrary && info.Os == OsKind.None && n.Depth >= RecordDepth
                    && (PairCalleesEmptyInput() || PairHasInput(n.Function)),
                CallsNotRecorded = callsNotRecorded,
                SeqCalls = merged.SeqCalls,
                PresentIn = merged.PresentIn,
                LoopIds = merged.Loops?.Values.OrderByDescending(l => l.Calls).Select(l => l.Group.Select(g => g.Id).ToList()).FirstOrDefault() ?? (IReadOnlyList<int>)Array.Empty<int>(),
                LoopMin = merged.Loops?.Values.OrderByDescending(l => l.Calls).Select(l => l.Min).FirstOrDefault() ?? 0,
                LoopMax = merged.Loops?.Values.OrderByDescending(l => l.Calls).Select(l => l.Max).FirstOrDefault() ?? 0,
                LoopCut = merged.LoopCut,
                LoopShare = merged.SeqCalls > 0 ? (merged.Loops?.Values.Max(l => l.Calls) ?? 0) / (double)merged.SeqCalls : 0,
                Calls = calls,
            };
            Perf.AddDetail("snapshot: own: node object", Perf.DetailNow - t3);
            _sources?.Add(result, n); // a kind's tree being built for reuse: whose time values it shows
            return result;
        }
    }
}

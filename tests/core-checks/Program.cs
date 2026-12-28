// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.IO.MemoryMappedFiles;
using ThreadInsight.Core;

// No viewer, symbol server, or instrumented process is needed. The fixture publishes the same
// shared-memory layout as the runtime and can leave a slot mid-take for deterministic checks.
var checks = new (string Name, Action Run)[]
{
    ("retry preserves the cursor; subsequent overrun is counted once", RetryAndOverrun),
    ("unavailable snapshots never publish a cached thread identity", UnavailableSnapshot),
    ("live tables remain tied to their generation during concurrent reuse", ConcurrentSnapshots),
    ("pending observations preserve cached totals until final retirement", FinalCounts),
    ("a later thread's final pairs in a slot leave the earlier thread's counts to ForgetSlot", LaterFinal),
    ("reuse after an unavailable observation retires the fallback once", ReusedCounts),
    ("markers and a published boundary split a mixed-generation batch", EventBoundaries),
    ("recording restart forgets the old read generation", RestartRecording),
    ("a delayed old tail keeps its kind until the new marker", DelayedTail),
    ("unknown or unseen threads have no current stack or busy credit", CurrentStacks),
    ("legacy generation-zero events still have a current stack", LegacyStack),
    ("an unavailable slot does not turn its whole count into one update's calls", UnavailableRates),
    ("cached pairs preserve but do not refresh object sharing", UnavailableObjects),
    ("loading into an observed unload gap invalidates former identities", ModuleReloadGap),
    ("a DLL loaded where one was unloaded: seen by the next update, not a second later", SwappedDlls.SeenInTheGap),
    ("a DLL loaded and unloaded between two full checks: its functions are forgotten", SwappedDlls.ShortlyThere),
    ("a DLL gone between two lookups: seen as gone, no full check at every update from then on", SwappedDlls.GoneBetweenLookups),
    ("other memory where a DLL was: not taken for a DLL", SwappedDlls.OtherMemoryThere),
    ("recovery after consecutive unavailable reads suppresses muting for exactly one update", RecoveryRate),
    ("a split of muted calls gives all of them and no more", MutedSplit),
    ("a muted call has a row only where it is made", MutedRowsWhereMade),
    ("calls given to places left out later are given back", MutedPlacesLeftOut),
    ("a catch block is named for what it is, not taken for its function entered again", CatchBlocks),
    ("a thread keeps its name when its functions overtake each other", KindsSettle),
    ("a program's exit code is shown, also 259", ExitCodes),
    ("a thread that runs only a timer of the Windows thread pool is one of the pool's", PoolTimerThreads),
    ("a thread named otherwise keeps its calls, and its old name is gone", RenamedKeepsCalls),
    ("a thread named otherwise takes its counted-only calls and its times along", RenamedTakesItsOwn),
    ("threads named otherwise after many others ended: their calls are kept", RenamedAfterMany),
    ("a thread of many files is named otherwise: its calls to files no longer kept one by one go with it", EarlierFilesTakenOut),
    ("the thread that made all calls only counted is named otherwise: none stays under the old name", RenamedWithAllMuted),
    ("no two blocks or lambdas are named alike", NamesApart),
    ("a muted call of few places keeps its rows without calls", MutedRowsOfFewPlaces),
    ("all names are asked before the program's files are closed", NamesBeforeFilesClosed),
    ("the runtime's files are installed all or not at all, also with the old DLL in use", RuntimeInstall.Check),
    ("events after the last read are seen as unread", UnreadNow),
    ("a slot left half taken at the end is lost at the next read", StuckSlotAtTheEnd),
    ("a thread's start place stays when its DLL is rebuilt", StartPlaceOfRebuiltDll),
    ("a muted place is exact only if it ended before the function's last recorded entry", MutedExactByEntry),
    ("a thread after another in its slot starts from its own muted pair counts", MutedSlotReuse),
    ("4,096 nested calls: a tree no deeper than its cap, built on a 1 MiB stack", DeepTree),
    ("events the runtime could not write count as lost, with or without events read", FailedWrites),
    ("the notice: updates that come seldom ask for less load, a quiet program does not", BusyNotice),
    ("a thread that came and went between two analyses gets its kind from its events", KindFromEvents),
    ("start-up events wait for their thread's kind; a thread of only start-up code is not 'left out'", HeldStartup),
    ("a read takes no more than its budget; the rest comes with the next read, nothing lost", ReadBudget),
    // Generations, budgets, held events, recording and its owner.
    ("a late close does not switch off a newer session's recording", DeferredCloseProbe),
    ("a kind renamed starts its slot tree's muted counts again", MutedRenameProbe),
    ("the calls below a function: all depths, since when, how many a second, also muted ones", CallsBelowSums),
    ("events held at the end are counted", PendingAtEndProbe),
    ("start-up code that runs longer than its events are held", LongStartupProbe),
    ("the main thread is main's before main runs; without a known main, not named after start-up code", MainThreadBeforeMain),
    ("the classes' source files from a .pdb; none from a cut one or another file", () => PdbFile.Check(Require)),
    ("a read cut by its budget keeps its events' generation", BudgetGenerationProbe),
    ("a slot always over the budget does not keep the others out", FairnessProbe),
    ("failed writes are counted after a read retried", FailedRetryProbe),
    ("a marker put in stays within the budget", MarkerBudgetProbe),
    ("held events come before the newer events of their thread", HeldOrderingProbe),
    ("what an initializer calls is start-up code too", StartupChildrenProbe),
    ("a thread's own tree says where it is cut off", SlotTruncationProbe),
    ("a call's last entry does not depend on the threads' order", LatestEntryOrderProbe),
    ("generations across budgets 1 to 20", BudgetBoundaryMatrixProbe),
    ("a marker overwritten during the look-ahead: the events count as lost", LookaheadOverwriteProbe),
    ("held events come before all of the update's reads of their thread", MultiBatchHeldProbe),
    ("recording and its owner change together", RecordingOwnerRaceProbe),
    ("replay settles held events after the last post-exit update", ReplayFinalProbe),
    ("replay settles held events at the end of a stopped recording", ReplayStoppedProbe),
    ("a marker erased before the generation start: the events count as lost", LookaheadErasedMarkerHeaderProbe),
    ("a marker erased before a marker still there: the events count as lost", LookaheadErasedMarkerRingProbe),
    ("held events before a gap come before the thread's newer calls", GapHeldProbe),
    ("events first held within an update of several reads stay in order", NewlyHeldMultiBatchProbe),
    ("a thread's kind after a gap, its held events held before it", Extra.GapDepth),
    ("the same with the events first held in that update", Extra.GapDepthNewlyHeld),
    ("an erased marker with no marker ahead: the events count as lost", Extra.LookaheadNoMarker),
    ("a read of lost events only, within an update, keeps its gap", () => LostReads.EmptyGap(false)),
    ("a read of lost events only, in an update of its own, keeps its gap", () => LostReads.EmptyGap(true)),
    ("a read in progress keeps the mapping; reads after the dispose throw", LostReads.RawLifetime),
    ("reads on four threads while the view is disposed (300 times)", LostReads.RawDisposeRace),
    ("a wait on the page is as long as at the page's moment, not when it is drawn", WaitGraph.WaitTimeOfPage),
    ("deadlocks of 1, 2, 8, 9, 16 and 1,000 threads", WaitGraph.Circles),
    ("a thread that waits for a deadlock is blocked by it, not in it", WaitGraph.Blocked),
    ("a deadlock is said once it is proven, not while the viewer is behind", WaitGraph.Proof),
    ("a forgotten answer: both probably deadlocked", WaitGraph.Answer),
    ("a client waiting for a pool's busy worker makes no deadlock with the idle one", WaitGraph.Pool),
    ("a wait's usual waker: summed over its places, none if other kinds wake it too", WaitGraph.Wakers),
    ("a circle of a lock and an event is a probable one", WaitGraph.Mixed),
    ("a lock held by a thread without recorded calls", WaitGraph.UnknownOwner),
    ("a critical section's owner after it was handed on", WaitGraph.SectionOwner),
    ("hide everywhere: a function's copies are one, others of its name are not", Copies.OneFunction),
    ("Qt: one library, whatever class or namespace of it", QtLibrary.OneName),
    ("libraries: a program's own folder beside Qt's is not Qt", QtLibrary.OwnFolderBesideQt),
    ("hide class: all instances of a class template are one class, and what is in its methods", Copies.OneClass),
    ("hide class: a class only its file knows is not another file's of its name", Copies.ClassOfOneFile),
    ("I/O panel: files in their folders, connections below, the sums", IoTrees.Folders),
    ("I/O panel: the calls of each file, a handle's value used again", IoTrees.CallsPerFile),
    ("I/O panel: thousands of files: the last ones kept, no call lost", IoTrees.ManyFiles),
    ("the runtime's handle names: long ones, and the table's layout before", IoTrees.Names),
    ("no proof of a deadlock from a ring that was not read yet", WaitGraph.NotReadYet),
    ("Win32 mutexes: owners from the events, a deadlock proven; released or not a mutex: none", WaitGraph.Mutexes),
    ("operators in names: their < and > are no template brackets", OperatorNames),
    ("events that could not be written count once, over the program's end", FailedAtTheEnd),
    ("events that could not be written before a viewer attached are not its losses", FailedBeforeAttaching),
    ("wakes: a ring that can't be read for long, then again: said which wakes may be wrong", ReadableAgain),
    ("gaps: in the events held for a thread's kind", Gaps.InHeldEvents),
    ("gaps: the same with random calls, losses and reads", Gaps.InHeldEventsRandom),
    ("gaps: events the runtime had no memory for, each loss at its place", Gaps.NotWritten),
    ("gaps: ... the place read before its count", Gaps.NotWrittenCountedLater),
    ("early muting: the calls of threads that end and begin between two looks", Gaps.CallsOfShortThreads),
    ("the copy from the shared memory stays within the array", Gaps.CopyWithinTheArray),
    ("wakes: up to when the rings are read: whole, cut by the budget, idle, not readable", ReadUpTo),
    ("wakes: random traces in random reads, link by link as the reference", Wakes.Reference),
    ("wakes: the same with how each wait ended (timed out, which of several objects, all of them)", Wakes.ReferenceWithEnds),
    ("wakes: a semaphore released once, two of three waits for it time out: one wake", Wakes.OneRelease),
    ("wakes: the objects of a wait for all of them are no calls, the last one signalled ended it", Wakes.WaitedObjects),
    ("wakes: a signal of a long wait for all of its objects is kept", Wakes.LongWaitForAll),
    ("wakes: a signal taken for one that happened, read later to have failed: said once", Wakes.FailedTooLate),
    ("wakes: a signal only taken for one that happened leaves the ones before it", Wakes.AssumedKeepsOthers),
    ("wakes: 255 to 40,000 signals or messages, in one update or in 41", Wakes.Many),
    ("wakes: the signal that ended the wait is read after an earlier one", Wakes.LaterRead),
    ("wakes: an update without events decides what it can", Wakes.Quiet),
    ("wakes: the newest signal failed, read later: the one before it", Wakes.Failed),
    ("wakes: a signal call that does not return holds up only its own waits", Wakes.NotReturned),
    ("wakes: a thread and the one before it in its slot are two", Wakes.SlotReuse),
    ("wakes: what a thread signals in its own wait did not end it", Wakes.OwnSignal),
    ("wakes: messages to a thread, not to the one before it in its slot", Wakes.MessagesAfterReuse),
    ("wakes: the signals of a thread whose kind is not known yet are waited for", Wakes.Held),
    ("wakes: a thread left out (only start-up code) signalled last: no other thread's wake", Wakes.LeftOut),
    ("wakes: objects that come and go leave nothing behind", Wakes.Forgotten),
    ("wakes: several APCs in one wait, one completion", Wakes.Apcs),
    ("wakes: an answer before the wait began says nothing about the waits that block", Wakes.BeforeTheWait),
    ("calls/s counts the last calls of threads that ended, once", EndedRate),
    ("a thread that ends while the analysis rests keeps its name", EndedName),
    ("an ended thread that started another: its kind gets another name", StarterRenamed),
    ("a thread no update saw, that started another and ended: it is known who it was", BriefStarter),
    ("a new thread with the number of an ended one is running", ReusedThreadNumber),
    ("the analysis rests also when main itself has no hooks", RestWithoutMain),
    ("the calls per second go on when a function is renamed", RenamedRates),
    ("the calls per second of the thread kinds add up to the whole program's", KindRates),
    ("what is kept of ended threads stays small, each counted once", ThreadHistory),
    ("a full tree: calls without a row are not their caller's calls", CallOrder.FullTree),
    ("call order: steps with a library call between them keep their order", CallOrder.Between),
    ("call order: a connect made before the first work stays before it", CallOrder.Before),
    ("call order: connected again, connect stays before the reads", CallOrder.Again),
    ("call order: a function counted only at its place, the calls below one too", CallOrder.CountedOnly),
    ("call tree: a call made by a function counted only is below it, not a level higher", CallOrder.MutedBetween),
    ("call order: a call made only sometimes in a loop stays at its place", CallOrder.Loops),
    ("call tree: kept while only the calls of other threads grow, with their counts; else built again", CallOrder.KeptTree),
    ("a 32-bit program: told so, not asked for a rebuild", Programs32.Told),
};
int failures = 0;
// An argument: only the checks with it in their name.
if (args.Length > 0)
    checks = checks.Where(c => c.Name.Contains(args[0], StringComparison.OrdinalIgnoreCase)).ToArray();
foreach (var check in checks)
{
    try { check.Run(); Console.WriteLine($"PASS  {check.Name}"); }
    catch (Exception e) { failures++; Console.WriteLine($"FAIL  {check.Name}: {e}"); }
}
Console.WriteLine($"{checks.Length - failures} of {checks.Length} passed");
return failures == 0 ? 0 : 1;

static void Require(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

static RawEvent Enter(ulong fn, ulong tsc = 10) => new() { Function = fn, Tsc = tsc, DepthAndKind = 2 };
static RawEvent Exit(ulong fn, ulong tsc = 20) => new() { Function = fn, Tsc = tsc, DepthAndKind = 3 };
static RawEvent Marker(uint generation, ulong tsc = 20) => new() { Object = generation, Tsc = tsc };
static FunctionInfo Fn(ulong fn) => FunctionInfo.From(new FunctionSymbol(fn, "checks",
    fn == 1 ? "Worker::run" : "Other::run", fn == 1 ? "Worker" : "Other", null, true), (_, _) => null);
static Dictionary<int, string> Kinds(string kind = "Worker::run") => new() { [0] = kind };
static Dictionary<int, uint> Generations(uint generation = 1) => new() { [0] = generation };
static SlotEvents Batch(uint generation, params RawEvent[] events) => new(0, 123, events, 0, generation);

static void RetryAndOverrun()
{
    using var f = new Fixture();
    f.Append(Enter(1)); f.Append(Exit(1));
    f.Taking(true);
    for (int i = 0; i < 3; i++)
        Require(f.Reader.ReadEvents().Count == 0 && f.Reader.EventsRead.Single().Value == 0,
            "a failed header read advanced the event cursor");
    f.Publish(2, 456, 2);
    f.Append(Marker(2));
    for (int i = 3; i < 14; i++) f.Append(Enter(2, (ulong)i + 10));
    var batch = f.Reader.ReadEvents().Single();
    Require(batch.Generation == 2 && batch.Lost == 7 && batch.Events.Length == 7,
        "overrun or generation recovery was incorrect");
    Require(f.Reader.ReadEvents().Count == 0, "loss was emitted twice");
    f.Append(Exit(2, 30));
    Require(f.Reader.ReadEvents().Single().Lost == 0, "loss was counted again after recovery");
}

static void UnavailableSnapshot()
{
    using var f = new Fixture();
    f.Pair(1, 100);
    Require(f.Reader.Read().Slots[0] == (123u, 1u), "initial identity missing");
    f.Taking(true);
    var missing = f.Reader.Read();
    Require(!missing.Slots.ContainsKey(0) && missing.Edges.Count == 0 && missing.UnavailableSlots.Contains(0),
        "mid-take snapshot reused an old identity");
    Require(missing.WithEdges(new()).UnavailableSlots.Contains(0), "canonicalization lost the unavailable flag");
    Require(f.Reader.ReadEndedSlot(0) == null, "accepted a mid-take final table");
    f.Publish(2, 456, 0);
    f.Pair(2, 200);
    var current = f.Reader.Read();
    Require(current.Slots[0] == (456u, 2u) && current.Edges.Single().Count == 200, "recovery failed");
    Require(f.Reader.ReadEndedSlot(0) == null, "accepted a live thread as ended");
    f.End();
    var final = f.Reader.ReadEndedSlot(0);
    Require(final?.Generation == 2 && final.Value.Edges.Single().Count == 200, "final counts missing");
}

static void ConcurrentSnapshots()
{
    using var f = new Fixture(tableSize: 4096);
    f.Pair(1, 1, fillTable: true);
    using var start = new ManualResetEventSlim();
    var writer = Task.Run(() =>
    {
        start.Wait();
        for (uint generation = 2; generation <= 150; generation++)
        {
            f.End(); f.Taking(true);
            f.Pair(generation, generation, fillTable: true);
            f.Publish(generation, generation + 122, 0);
            Thread.Yield();
        }
    });
    start.Set();
    try
    {
        do
        {
            var snapshot = f.Reader.Read();
            foreach (var edge in snapshot.Edges)
                Require(edge.Count == snapshot.Slots[edge.Slot].Generation,
                    "copied pairs were assigned to a different generation");
        } while (!writer.IsCompleted);
    }
    finally { writer.GetAwaiter().GetResult(); }
    Require(f.Reader.Read().Edges.All(e => e.Count == 150), "last table was not recovered");
}

static BlockSnapshot Snapshot(ulong? calls = null, uint generation = 1, uint thread = 123, bool unavailable = false)
{
    var edges = calls.HasValue ? new List<SlotEdge> { new(0, thread, new RawEdge { Callee = 1, Count = calls.Value }) } : new();
    return new BlockSnapshot(1, 1, thread == 0 ? 0u : 1u, 0, 0, edges,
        unavailable ? new() : new() { [0] = (thread, generation) }, unavailable ? new[] { 0 } : null);
}

static void FinalCounts()
{
    var flows = new FlowAnalysis();
    flows.Analyze(Snapshot(100), Kinds(), Fn, 1000, 1);
    for (int i = 0; i < 3; i++)
    {
        flows.Analyze(Snapshot(unavailable: true), new(), Fn, 1000, 1);
        Require(flows.Pair("Worker::run", 0, 1).Count == 100 && flows.KindOfSlot(0) == "Worker::run",
            "unavailable observation lost or prematurely retired the cached pair");
    }
    flows.RetireEnded(0, "Worker::run", Snapshot(1000, thread: 0).Edges);
    for (int i = 0; i < 3; i++)
    {
        flows.Analyze(Snapshot(thread: 0), new(), Fn, 1000, 1);
        Require(flows.Pair("Worker::run", 0, 1).Count == 1000, "final and cached counts were both retired");
    }
}

// The last analysis saw thread A (100 calls) in slot 0; A's end was missed, and B, a later thread of the slot, ended with
// 50 (the drainer took its final pairs). B's final adds to the kind without taking A's cached counts, which its slot's
// ForgetSlot retires: 150 (B's final erased A's 100).
static void LaterFinal()
{
    var flows = new FlowAnalysis();
    flows.Analyze(Snapshot(100), Kinds(), Fn, 1000, 1);
    flows.RetireEnded(0, "Worker::run", Snapshot(50, generation: 2, thread: 0).Edges, last: false);
    flows.ForgetSlot(0);
    flows.Analyze(Snapshot(generation: 3, thread: 0), new(), Fn, 1000, 1);
    Require(flows.Pair("Worker::run", 0, 1).Count == 150, $"A's and B's calls: {flows.Pair("Worker::run", 0, 1).Count}, not 150");
}

// A thread with 100 calls at the last update ends with 1,100; another starts and ends between two updates with 5,000
// (the drainer took its final pairs). Their calls in that second count in calls/s (it was 0: only running threads'
// pairs were compared), and not again in the next update.
static void EndedRate()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var model = new LiveModel(1000, 1, (ulong)now);
    static List<SlotEdge> Calls(int slot, ulong count) => new() { new(slot, 0, new RawEdge { Callee = 1, Count = count }) };
    model.EndedSlot = slot => slot == 0 ? (Calls(0, 1100), 1u) : null;
    bool taken = false;
    model.TakeEndedFinals = ended =>
    {
        if (taken || !ended(1, 1))
            return new();
        taken = true;
        return new() { (1, 1u, Calls(1, 5000)) };
    };
    var symbols = new ProbeSymbols();
    var running = new BlockSnapshot(0, 1, 1, 0, 0, Calls(0, 100).Select(e => new SlotEdge(0, 123, new RawEdge { Callee = 1, Count = e.Count })).ToList(),
        new() { [0] = (123u, 1u) });
    model.Update(running, symbols, false);
    var ended = new BlockSnapshot(1, 2, 0, 0, 0, new(), new() { [0] = (0u, 1u), [1] = (0u, 1u) });
    double rate = model.Update(ended, symbols, false).TotalRate;
    Require(Math.Abs(rate - 0.6 * 6000) < 1, $"calls/s with two threads that ended: {rate:0}, not {0.6 * 6000:0}");
    var later = new BlockSnapshot(2, 2, 0, 0, 0, new(), new() { [0] = (0u, 1u), [1] = (0u, 1u) });
    double after = model.Update(later, symbols, false).TotalRate;
    Require(Math.Abs(after - 0.4 * rate) < 1, $"calls/s an update later: {after:0}, not {0.4 * rate:0} (counted again)");
}

// Two kinds that run, one of two threads, and a thread that came and ended between two updates: the thread list's numbers and
// the status bar's are the same calls.
static void KindRates()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var model = new LiveModel(1000, 1, (ulong)now);
    static SlotEdge Call(int slot, ulong callee, ulong count) => new(slot, (uint)slot * 4 + 100, new RawEdge { Callee = callee, Count = count });
    bool taken = false;
    model.TakeEndedFinals = ended =>
    {
        if (taken || !ended(3, 1))
            return new();
        taken = true;
        return new() { (3, 1u, new() { Call(3, 1, 5000) }) };
    };
    var symbols = new RebuiltDll();
    ModelSnapshot Update(double at, bool third, params SlotEdge[] calls)
    {
        var slots = calls.GroupBy(c => c.Slot).ToDictionary(g => g.Key, g => (g.First().ThreadId, 1u));
        if (third)
            slots[3] = (0u, 1u);
        return model.Update(new BlockSnapshot(at, 3, 3, 0, 0, calls.ToList(), slots), symbols, true, Array.Empty<SlotEvents>(), now + (long)(at * 1e7), 0, ulong.MaxValue);
    }
    Update(0, false, Call(0, 1, 100), Call(1, 0x1000, 100), Call(2, 0x1000, 100));
    var second = Update(1, true, Call(0, 1, 1100), Call(1, 0x1000, 400), Call(2, 0x1000, 600));
    var rates = second.Story.CallRates;
    Require(rates.Count == 2 && Math.Abs(rates.Values.Max() - 0.6 * 6000) < 1 && Math.Abs(rates.Values.Min() - 0.6 * 800) < 1, $"calls/s per kind: {string.Join(", ", rates)}");
    Require(Math.Abs(rates.Values.Sum() - second.TotalRate) < 1, $"the kinds' sum {rates.Values.Sum():0}, the program's {second.TotalRate:0}");
    var third = Update(2, true, Call(0, 1, 1100), Call(1, 0x1000, 400), Call(2, 0x1000, 600));
    Require(Math.Abs(third.Story.CallRates.Values.Sum() - third.TotalRate) < 1 && third.TotalRate < second.TotalRate, "after a quiet second");
}

// Only a DLL has hooks: its functions run on the main thread, which is named after main all the same. That was a new name in every
// update, and the analysis of all pairs ran each time, however busy the viewer.
static void RestWithoutMain()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    foreach (bool hooks in new[] { true, false })
    {
        var model = new LiveModel(1000, 1, (ulong)now) { FlowsRest = 1000, MainThread = (100, 1) };
        var symbols = new TwoWorkers();
        ModelSnapshot last = null!;
        for (int i = 0; i < 10; i++)
        {
            var calls = new List<SlotEdge> { new(0, 100, new RawEdge { Caller = hooks ? 1ul : 0, Callee = 2, Count = 100ul * (ulong)(i + 1) }) };
            if (hooks)
                calls.Add(new(0, 100, new RawEdge { Callee = 1, Count = 1 }));
            last = model.Update(new BlockSnapshot(i, 1, 1, 0, 0, calls, new() { [0] = (100u, 1u) }), symbols, false, Array.Empty<SlotEvents>(), now + i * 10_000_000L, 0, ulong.MaxValue);
        }
        Require(model.FlowsRuns == 3, $"main with hooks: {hooks}: {model.FlowsRuns} analyses in 10 updates, not the first 3");
        Require(last.Story.CallRates.Keys.Single() == "main", $"main with hooks: {hooks}: the thread is {string.Join(", ", last.Story.CallRates.Keys)}");
    }
}

// A second Worker::run (of another DLL) shows up: both get their DLL's name with it, and the first one's calls/s go on.
static void RenamedRates()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var model = new LiveModel(1000, 1, (ulong)now);
    var symbols = new TwoWorkers();
    IReadOnlyDictionary<string, double> rates = null!;
    ulong count = 0;
    for (int i = 0; i < 12; i++)
    {
        var calls = new List<SlotEdge> { new(0, 100, new RawEdge { Callee = 3, Count = count += 1000 }) };
        var slots = new Dictionary<int, (uint, uint)> { [0] = (100u, 1u) };
        if (i == 11)
        {
            calls.Add(new(1, 104, new RawEdge { Callee = 4, Count = 10 }));
            slots[1] = (104u, 1u);
        }
        rates = model.Update(new BlockSnapshot(i, 2, 2, 0, 0, calls, slots), symbols, false, Array.Empty<SlotEvents>(), now + i * 10_000_000L, 0, ulong.MaxValue).Story.CallRates;
    }
    Require(rates.Count == 2 && rates.TryGetValue("Worker::run [app]", out double first) && Math.Abs(first - 1000) < 5, $"calls/s in the update of the new name: {string.Join(", ", rates)}");
}

// The program's own thread runs a function that is a callback of the pool too. It comes and ends while the analysis rests (a busy
// viewer): its last calls count for the name it was shown with, not for the pool.
static void EndedName()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var model = new LiveModel(1000, 1, (ulong)now) { FlowsRest = 1000 };
    FlowAnalysis.StartedByWindows = thread => thread == 100;
    static SlotEdge Call(int slot, uint thread, ulong count) => new(slot, thread, new RawEdge { Callee = 1, Count = count });
    bool ends = false, ended = false;
    model.TakeEndedFinals = ready =>
    {
        if (!ends || ended || !ready(1, 1))
            return new();
        ended = true;
        return new() { (1, 1u, new() { Call(1, 0, 1100) }) };
    };
    var symbols = new RebuiltDll();
    ModelSnapshot Update(double at, uint own, params SlotEdge[] calls) => model.Update(new BlockSnapshot(at, 2, 2, 0, 0, calls.ToList(),
        new() { [0] = (100u, 1u), [1] = (own, at < 4 ? 0u : 1u) }), symbols, false, Array.Empty<SlotEvents>(), now + (long)(at * 1e7), 0, ulong.MaxValue);
    for (int i = 0; i < 4; i++)
        Update(i, 0, Call(0, 100, 10));
    var shown = Update(4, 104, Call(0, 100, 10), Call(1, 104, 100)).Story.CallRates;
    Require(shown.Count == 1 && shown.Keys.Single() is var name && name != OsKinds.WindowsPool, $"the program's thread: {string.Join(", ", shown.Keys)}");
    ends = true;
    var rates = Update(5, 0, Call(0, 100, 10)).Story.CallRates;
    Require(ended && rates.Count == 1 && rates.TryGetValue(shown.Keys.Single(), out double rate) && Math.Abs(rate - (0.4 * 0.6 * 100 + 0.6 * 1000)) < 1, $"its last calls counted for: {string.Join(", ", rates)}");
    FlowAnalysis.ForgetPools();
}

// Two threads of a kind; one starts thread 300 and ends, the other gets another name then, and the old name is gone: the
// starter is told by the name there is.
static void StarterRenamed()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var os = new StartsOnly();
    var model = new LiveModel(1000, 1, (ulong)now) { Os = os, RunningThreads = new() { 100, 104, 300 } };
    os.Starts[300] = (100u, new ulong[] { 1 }, false);
    static SlotEdge Call(int slot, uint thread, ulong callee, ulong count) => new(slot, thread, new RawEdge { Callee = callee, Count = count });
    var symbols = new RebuiltDll();
    StoryView Update(double at, uint first, SlotEvents[] events, params SlotEdge[] calls) => model.Update(new BlockSnapshot(at, 2, 2, 0, 0, calls.ToList(),
        new() { [0] = (first, 1u), [1] = (104u, 1u) }), symbols, false, events, now + (long)(at * 1e7), (ulong)(at * 10) + 5).Story;
    var before = Update(0, 100, new[] { new SlotEvents(1, 104, new[] { In(1, 1, 1) }, 0, 1) }, Call(0, 100, 1, 1), Call(1, 104, 1, 1));
    Require(before.ThreadStarts[300].CreatorKind is string old && !before.HasEnded(100), $"the starter runs: {before.ThreadStarts[300].CreatorKind}");
    var after = Update(1, 0, Array.Empty<SlotEvents>(), Call(1, 104, 1, 1), Call(1, 104, 0x1000, 1),
        new SlotEdge(1, 104, new RawEdge { Caller = 0x1000, Callee = 2, Count = 1000 }));
    Require(after.Renamed.Any(r => r.Item1 == before.ThreadStarts[300].CreatorKind), $"no other name: {string.Join(", ", after.Renamed)}");
    Require(after.HasEnded(100) && !after.HasEnded(104) && after.ThreadStarts[300].CreatorKind == after.Renamed.Last().Item2,
        $"the starter that ended: {after.ThreadStarts[300].CreatorKind}, not {after.Renamed.Last().Item2}");
}

// A thread runs between two updates: only the drainer reads its slot, once. It starts thread 300 and ends; Windows' list, up to
// a second old, still has it. It has ended, and 300 is told as started by it. The next one in its slot ends before anything
// was read of it: not taken for the one before.
static void BriefStarter()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    using var f = new Fixture();
    f.Append(Enter(1));
    Require(f.Reader.ReadEvents().Count == 1, "its call is not read");
    f.Pair(1, 5);
    f.End();
    f.Reader.CaptureEnded();
    var os = new StartsOnly();
    os.Starts[300] = (123u, new ulong[] { 1 }, false);
    var model = new LiveModel(1000, 1, (ulong)now) { Os = os, RunningThreads = new() { 123, 456, 300 }, TakeEndedFinals = f.Reader.TakeFinals };
    var symbols = new RebuiltDll();
    var story = model.Update(f.Reader.Read(), symbols, false, Array.Empty<SlotEvents>(), now, 5).Story;
    Require(story.HasEnded(123) && story.ThreadStarts[300].CreatorKind != null,
        $"ended: {story.HasEnded(123)}, the starter's kind: {story.ThreadStarts[300].CreatorKind ?? "not known"}");
    f.Publish(2, 456, 5);
    f.End();
    f.Reader.CaptureEnded();
    Require(f.Reader.TakeFinals((_, _) => true).Single().Edges.All(e => e.ThreadId == 0), "the number of the thread before in the slot");
}

// Windows gives an ended thread's number to a new one, sooner or later. Thread 100 ends: ended, though the list of before still
// has it. A list without it, then one with it again: a new thread, without recorded calls, that started thread 300.
static void ReusedThreadNumber()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var os = new StartsOnly();
    os.Starts[300] = (100u, new ulong[] { 1 }, false);
    var model = new LiveModel(1000, 1, (ulong)now) { Os = os };
    var symbols = new RebuiltDll();
    bool Ended(double at, uint first, params uint[] list)
    {
        model.RunningThreads = new(list);
        return model.Update(new BlockSnapshot(at, 2, 2, 0, 0, new() { new SlotEdge(1, 300, new RawEdge { Callee = 1, Count = 1 }) },
            new() { [0] = (first, 1u), [1] = (300u, 1u) }), symbols, false, Array.Empty<SlotEvents>(), now + (long)(at * 1e7), (ulong)(at * 10) + 5).Story.HasEnded(100);
    }
    Require(!Ended(0, 100, 100, 300), "it runs");
    Require(Ended(1, 0, 100, 300), "it ended, the list is older");
    Require(Ended(2, 0, 300), "it ended, not in the list");
    Require(!Ended(3, 0, 100, 300), "a new thread with its number is taken for ended");
}

// 5,001 threads one after the other in one slot, each with 10 calls and ended at the next update: each one's last calls
// count once, also when the drainer gives one again (or late, out of order), and what is kept of them stays small (every
// thread was kept: 5,001 entries). And a kind whose threads come and go keeps one record.
static void ThreadHistory()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var model = new LiveModel(1000, 1, (ulong)now);
    static List<SlotEdge> Calls(ulong count) => new() { new(0, 0, new RawEdge { Callee = 1, Count = count }) };
    uint ended = 0;
    var pending = new List<uint>();
    model.TakeEndedFinals = isEnded =>
    {
        var taken = pending.Where(g => isEnded(0, g)).Select(g => (0, g, Calls(10))).ToList();
        pending.Clear();
        return taken;
    };
    var symbols = new ProbeSymbols();
    double total = 0;
    for (uint g = 1; g <= 5001; g++)
    {
        pending.Add(g);
        if (g % 7 == 0)
            pending.Add(g - 3); // given again, late
        ended = g;
        var snapshot = new BlockSnapshot(g, 1, 0, 0, 0, new(), new() { [0] = (0u, ended) });
        model.Update(snapshot, symbols, false);
        total += 10;
    }
    Require(model.RetiredEntries <= LiveModel.RetiredKept, $"ended threads kept: {model.RetiredEntries}");
    Require(model.RetiredCalls == 50_010, $"last calls of ended threads counted: {model.RetiredCalls:N0}, not 50,010");

    var c = new StoryBuilder(1000, 1, 1);
    for (uint g = 1; g <= 2000; g++)
        c.NoteContributor("many", 3, g);
    c.NoteContributor("one", 4, 7);
    c.NoteContributor("one", 4, 7);
    Require(c.ContributorsOf("many") == 2000 && c.ContributorsOf("one") == 1 && c.ContributorsOf("none") == 0, "threads per kind");
}

static void UnavailableRates()
{
    static FunctionInfo Own(ulong address) => FunctionInfo.From(
        new FunctionSymbol(address, "checks", "Worker::run", "Worker", "checks.cpp", true), (_, _) => null);
    // Two threads of a kind calling one function: one has made a million calls, both 100 more per
    // update (never hot: 2000 calls/s). While the busy one was unavailable, the kind's total fell
    // to the other's; back, its whole count was one update's calls, and the function muted for good.
    static BlockSnapshot Two(ulong first, ulong? second)
    {
        var edges = new List<SlotEdge> { new(0, 123, new RawEdge { Callee = 1, Count = first }) };
        var slots = new Dictionary<int, (uint, uint)> { [0] = (123, 1) };
        if (second.HasValue)
        {
            edges.Add(new(1, 124, new RawEdge { Callee = 1, Count = second.Value }));
            slots[1] = (124, 1);
        }
        return new BlockSnapshot(1, 2, 2, 0, 0, edges, slots, second.HasValue ? null : new[] { 1 });
    }
    var kinds = new Dictionary<int, string> { [0] = "Worker::run", [1] = "Worker::run" };
    var flows = new FlowAnalysis();
    flows.Analyze(Two(1000, 1_000_000), kinds, Own, 1000, 1);
    flows.Analyze(Two(1100, 1_000_100), kinds, Own, 1000, 1);
    Require(flows.HotFunctions.Count == 0, "steady threads were hot");
    var availableKinds = new Dictionary<int, string> { [0] = "Worker::run" };
    var unavailable = flows.Analyze(Two(1200, null), availableKinds, Own, 1000, 1).Single();
    Require(unavailable.Threads == 2 && unavailable.ActiveThreads == 1,
        "cached totals made an unavailable worker active");
    Require(availableKinds.Count == 1, "analysis published a cached kind as a current identity");
    Require(flows.HotFunctions.Count == 0 && flows.Pair("Worker::run", 0, 1).Count == 1200 + 1_000_100, "unavailable: hot, or its totals gone");
    flows.Analyze(Two(1300, 1_000_300), kinds, Own, 1000, 1);
    Require(flows.HotFunctions.Count == 0, "back from unavailable, its whole count was one update's calls");
    var idle = flows.Analyze(Two(1400, 1_000_300), kinds, Own, 1000, 1).Single();
    Require(idle.ActiveThreads == 1, "one worker's calls made its idle peer active");
}

static void UnavailableObjects()
{
    static FunctionInfo Method(ulong address) => FunctionInfo.From(
        new FunctionSymbol(address, "checks", "Queue::use", "Queue", "checks.cpp", true, true), (_, _) => null);
    static BlockSnapshot Shared(double time, ulong? first, ulong second, ulong obj = 0x10000)
    {
        var edges = new List<SlotEdge> { new(1, 124, new RawEdge { Callee = 1, Count = second, LastObject = obj }) };
        var slots = new Dictionary<int, (uint, uint)> { [1] = (124, 1) };
        if (first.HasValue)
        {
            edges.Add(new(0, 123, new RawEdge { Callee = 1, Count = first.Value, LastObject = obj }));
            slots[0] = (123, 1);
        }
        return new BlockSnapshot(time, 2, 2, 0, 0, edges, slots, first.HasValue ? null : new[] { 0 });
    }
    var kinds = new Dictionary<int, string> { [0] = "producer", [1] = "consumer" };
    var flows = new FlowAnalysis();
    var initial = flows.Analyze(Shared(1, 10, 10), kinds, Method, 1000, 1);
    Require(initial.Count == 2 && initial.All(f => f.SharedWith.Count == 0), "initial counts established recent sharing");
    var used = flows.Analyze(Shared(2, 11, 11), kinds, Method, 1000, 1);
    Require(used.All(f => f.SharedWith.Count == 1), "real calls did not establish sharing");
    var missingKinds = new Dictionary<int, string> { [1] = "consumer" };
    var missing = flows.Analyze(Shared(3, null, 12), missingKinds, Method, 1000, 1);
    Require(missing.Count == 2 && missing.All(f => f.SharedWith.Count == 1), "cached edges erased recent sharing");
    var expired = flows.Analyze(Shared(34, null, 13), missingKinds, Method, 1000, 31);
    Require(expired.All(f => f.SharedWith.Count == 0), "cached edges refreshed object use without calls");
    var recovered = flows.Analyze(Shared(35, 12, 14, 0x20000), kinds, Method, 1000, 1);
    Require(recovered.All(f => f.SharedWith.Count == 1), "recovery lost new object use");
}

static void ModuleReloadGap()
{
    var old = new (ulong Base, ulong End, string Name, string Path)[] { (0x10000, 0x20000, "plugin", @"swap\plugin.dll") };
    var empty = Array.Empty<(ulong Base, ulong End, string Name, string Path)>();
    Require(SymbolResolver.ChangedModuleRanges(old, old, _ => true).Count == 0, "unchanged module invalidated");
    Require(SymbolResolver.ChangedModuleRanges(old, empty, _ => true).Single() == (0x10000UL, 0x20000UL),
        "unloading did not invalidate the old identities");
    // The model can recache former identities from retained pairs during this gap. Loading the
    // same path/base/build must invalidate them too, not only when an old module is replaced.
    Require(SymbolResolver.ChangedModuleRanges(empty, old, _ => true).Single() == (0x10000UL, 0x20000UL),
        "loading after a gap retained the former identities");
    Require(SymbolResolver.ChangedModuleRanges(old, old, _ => false).Single() == (0x10000UL, 0x20000UL),
        "swapping builds without a gap did not invalidate the old identities");
}

static void RecoveryRate()
{
    // Two threads of a kind, 800 calls a second each (1,600 together: below the hot threshold).
    // Recovery accumulates multiple intervals. Suppress only that update, for own and library code.
    static FunctionInfo Own(ulong address) => FunctionInfo.From(
        new FunctionSymbol(address, "checks", "Worker::run", "Worker", "checks.cpp", true), (_, _) => null);
    static BlockSnapshot Two(ulong first, ulong? second)
    {
        var edges = new List<SlotEdge> { new(0, 123, new RawEdge { Callee = 1, Count = first }) };
        var slots = new Dictionary<int, (uint, uint)> { [0] = (123, 1) };
        if (second.HasValue)
        {
            edges.Add(new(1, 124, new RawEdge { Callee = 1, Count = second.Value }));
            slots[1] = (124, 1);
        }
        return new BlockSnapshot(1, 2, 2, 0, 0, edges, slots, second.HasValue ? null : new[] { 1 });
    }
    var kinds = new Dictionary<int, string> { [0] = "Worker::run", [1] = "Worker::run" };
    foreach (int missingReads in new[] { 1, 2, 4 })
        foreach (bool library in new[] { false, true })
        {
            Func<ulong, FunctionInfo> function = library ? Fn : Own;
            var flows = new FlowAnalysis();
            flows.Analyze(Two(0, 0), kinds, function, 1000, 1);
            ulong count = 800;
            flows.Analyze(Two(count, count), kinds, function, 1000, 1);
            Require(flows.HotFunctions.Count == 0, "1,600 calls a second were hot");
            for (int i = 0; i < missingReads; i++)
            {
                count += 800;
                flows.Analyze(Two(count, null), new() { [0] = "Worker::run" }, function, 1000, 1);
                Require(flows.HotFunctions.Count == 0, "hot while one thread was unavailable");
                if (library)
                    Require(flows.MuteCandidates.Single().CallsPerSecond == 800,
                        "consecutive unavailable reads changed the readable worker's rate");
            }
            count += 800;
            flows.Analyze(Two(count, count), kinds, function, 1000, 1);
            Require(flows.HotFunctions.Count == 0 && flows.MuteCandidates.Count == 0,
                $"recovery after {missingReads} unavailable reads allowed accumulated calls to cause muting");
            count += 3000;
            flows.Analyze(Two(count, count), kinds, function, 1000, 1);
            Require(flows.HotFunctions.Contains(1UL), "the first normal interval did not judge 6,000 calls/s hot");
            if (library)
                Require(flows.MuteCandidates.Single().CallsPerSecond == 6000,
                    "library candidates did not resume immediately after recovery");
            count += 800;
            flows.Analyze(Two(count, count), kinds, function, 1000, 1);
            Require(flows.HotFunctions.Count == 0, "the next steady interval was hot");
        }
}

static void ReusedCounts()
{
    var flows = new FlowAnalysis();
    flows.Analyze(Snapshot(100), Kinds(), Fn, 1000, 1);
    flows.Analyze(Snapshot(unavailable: true), new(), Fn, 1000, 1);
    flows.ForgetSlot(0);
    flows.Analyze(Snapshot(20, generation: 2), Kinds(), Fn, 1000, 1);
    Require(flows.Pair("Worker::run", 0, 1).Count == 120, "reuse lost or duplicated the old fallback");
    flows.RetireEnded(0, "Worker::run", Snapshot(30, generation: 2, thread: 0).Edges);
    flows.Analyze(Snapshot(generation: 2, thread: 0), new(), Fn, 1000, 1);
    Require(flows.Pair("Worker::run", 0, 1).Count == 130, "reuse/final totals were incorrect");
}

static void EventBoundaries()
{
    foreach (bool marker in new[] { false, true })
    {
        using var f = new Fixture();
        f.Append(Enter(1));
        Require(f.Reader.ReadEvents().Single().Generation == 1, "initial generation wrong");
        f.Append(Exit(1));
        f.Publish(2, 456, 2);
        if (marker) f.Append(Marker(2));
        f.Append(Enter(2));
        var batch = f.Reader.ReadEvents().Single();
        Require(batch.Generation == 1 && batch.Events.Length == 3 && batch.Events[0].IsExit &&
            batch.Events[1].IsNewThread && batch.Events[1].Object == 2 && batch.Events[2].Function == 2,
            "real or synthetic marker did not split the old tail from the new calls");
    }
}

static void RestartRecording()
{
    using var f = new Fixture();
    f.Append(Enter(1)); f.Reader.ReadEvents();
    f.Reader.SetRecording(false);
    f.Publish(2, 456, 1); // no marker when recording was off
    f.Reader.SetRecording(true);
    f.Append(Enter(2));
    var batch = f.Reader.ReadEvents().Single();
    Require(batch.Generation == 2 && batch.Events.Single().Function == 2, "recording restart retained the old owner");
}

static void DelayedTail()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.Process(new[] { Batch(1, Enter(1)) }, Kinds(), Fn, generations: Generations());
    story.Process(Array.Empty<SlotEvents>(), Kinds("Other::run"), Fn, generations: Generations(2));
    story.Process(new[] { Batch(1, Exit(1), Marker(2), Enter(2, 30)) }, Kinds("Other::run"), Fn, generations: Generations(2));
    var trees = story.CallTrees(Kinds("Other::run"), Generations(456), Fn, DateTime.UtcNow.ToFileTimeUtc(), 100);
    var old = trees.Single(t => t.Thread == "Worker::run");
    Require(old.Root.Returned && old.Root.Count == 1, "old tail lost its kind or stack");
    Require(trees.Single(t => t.Thread == "Other::run").Current.Count == 1, "new generation has no current stack");
}

static void CurrentStacks()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.Process(Array.Empty<SlotEvents>(), Kinds(), Fn, generations: Generations());
    Require(story.CallTrees(Kinds(), Generations(123), Fn, DateTime.UtcNow.ToFileTimeUtc(), 100).Count == 0,
        "a never-observed thread had a stack");
    story.Process(new[] { Batch(1, Enter(1)) }, Kinds(), Fn, generations: Generations());
    var before = story.CallTrees(Kinds(), Generations(123), Fn, DateTime.UtcNow.ToFileTimeUtc(), 100).Single();
    story.Process(Array.Empty<SlotEvents>(), Kinds(), Fn, generations: Generations(), unavailableSlots: new[] { 0 });
    var missing = story.CallTrees(Kinds(), Generations(123), Fn, DateTime.UtcNow.ToFileTimeUtc(), 500).Single();
    Require(missing.Current.Count == 0 && missing.PerThread.Count == 0 && missing.Root.BusyShare < before.Root.BusyShare,
        "unavailable identity kept a current stack or gained busy time");
    story.Process(Array.Empty<SlotEvents>(), Kinds(), Fn, generations: Generations(2));
    var next = story.CallTrees(Kinds(), Generations(456), Fn, DateTime.UtcNow.ToFileTimeUtc(), 600).Single();
    Require(next.Current.Count == 0 && next.PerThread.Count == 0, "unseen generation inherited the old stack");
}

static void LegacyStack()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.Process(new[] { Batch(0, Enter(1)) }, Kinds(), Fn);
    Require(story.CallTrees(Kinds(), Generations(123), Fn, DateTime.UtcNow.ToFileTimeUtc(), 100).Single().Current.Count == 1,
        "legacy recording lost current status");
}

// ---- muted counts
static RawEvent In(ulong fn, int depth, ulong tsc) => new() { Function = fn, Tsc = tsc, DepthAndKind = (ulong)depth << 1 };
static RawEvent Out(ulong fn, int depth, ulong tsc) => new() { Function = fn, Tsc = tsc, DepthAndKind = ((ulong)depth << 1) | 1 };
static FunctionInfo Named(ulong fn) => FunctionInfo.From(new FunctionSymbol(fn, "checks", fn switch
{
    1 => "Worker::run", 2 => "Worker::greet", 3 => "Worker::late", 4 => "Worker::hot", 5 => "Worker::loop",
    7 => "`dynamic initializer for 't_log''", _ => "Worker::other",
}, "Worker", null, true), (_, _) => null);
static CallTreeNode? Under(CallTreeNode n, string caller, string callee)
{
    if (n.Function == caller && n.Calls.FirstOrDefault(c => c.Function == callee) is CallTreeNode found)
        return found;
    foreach (var c in n.Calls)
        if (Under(c, caller, callee) is CallTreeNode deeper)
            return deeper;
    return null;
}

static void MutedSplit()
{
    long[] parts = StoryBuilder.Split(8, new double[] { 1, 1, 1, 1, 1 });
    Require(parts.Sum() == 8 && parts.All(p => p is 1 or 2), $"8 by five: {string.Join(",", parts)}");
    parts = StoryBuilder.Split(5, new double[] { 3, 0, 1 });
    Require(parts.Sum() == 5 && parts[1] == 0, $"5 by 3:0:1: {string.Join(",", parts)}");
    parts = StoryBuilder.Split(7, new double[] { 0, 0 });
    Require(parts.Sum() == 7, $"7 with no weights: {string.Join(",", parts)}");
    Require(StoryBuilder.Split(0, new double[] { 1, 2 }).Sum() == 0, "nothing to split gave calls");
}

// Worker::run, a thread's own function, catches what Worker::greet throws: the catch block runs below greet as a function of
// its own. Named like run, it was the thread's entry again: the calls after it hung elsewhere and the thread was gone.
static void CatchBlocks()
{
    static string Shown(string symbol) => FunctionInfo.From(new FunctionSymbol(9, "checks", symbol, null, "c:\\app\\worker.cpp", true), (_, _) => null).Display;
    foreach (var (symbol, name) in new[]
    {
        ("`step'::`1'::catch$0", "step (catch)"), ("`step'::`2'::dtor$1", "step (cleanup)"), ("`step'::`1'::fin$0", "step (finally)"),
        ("`step'::`1'::filt$0", "step (filter)"), ("main$catch$0", "main (catch)"), ("main$dtor$12", "main (cleanup)"), ("step$fin$0", "step (finally)"),
        ("``main'::`2'::<lambda_1>::operator()'::`1'::catch$0", "main (lambda 1) (catch)"), ("`main'::`2'::<lambda_1>::operator()", "main (lambda 1)"),
        ("step", "step"), ("catch$0", "catch$0"),
        // Of functions with quotes of their own in their names: a template given a lambda (its block was "each", the
        // function's own name), lambdas outside a function, compiled as C++17, in one another, an OpenMP region.
        ("each<`main'::`2'::<lambda_1> >", "each"), ("`each<`main'::`2'::<lambda_1> >'::`1'::catch$1", "each (catch)"),
        ("`each<`main'::`2'::<lambda_1> >'::`1'::dtor$0", "each (cleanup)"),
        ("``each<`main'::`2'::<lambda_1> >'::`2'::<lambda_3>::operator()'::`1'::catch$0", "each (lambda 3) (catch)"),
        ("`tools::<lambda_1>::operator()'::`1'::catch$1", "lambda #1 (catch)"), ("``open'::<lambda_line_12>::operator()'::`1'::catch$1", "open (lambda, line 12) (catch)"),
        ("``load'::`2'::<lambda_2>::operator()'::`2'::<lambda_1>::operator()", "load (lambda 2.1)"),
        ("```load'::`2'::<lambda_2>::operator()'::`2'::<lambda_1>::operator()'::`1'::catch$0", "load (lambda 2.1) (catch)"),
        // Classes in a function, or in a lambda; a conversion to a class as DbgHelp names its block.
        ("`main'::`2'::Worker::run", "main::Worker::run"), ("``main'::`2'::Worker::run'::`1'::catch$1", "main::Worker::run (catch)"),
        ("``open'::`2'::<lambda_1>::operator()'::`2'::Line::read", "open (lambda 1)::Line::read"),
        ("```main'::`2'::Worker::run'::`2'::<lambda_2>::operator()'::`1'::catch$0", "main::Worker::run (lambda 2) (catch)"),
        (" ?? ::HA::XZ::XZ::`Reader::operator ns::Text'::`1'::catch$0", "operator ns::Text (catch)"),
        // A global object's, by its name; coroutines; a template's conversion to any type; an unnamed namespace in another.
        ("`dynamic initializer for 'g_config''", "dynamic initializer for 'g_config'"), ("`dynamic atexit destructor for 'plant::g_log''", "dynamic atexit destructor for 'plant::g_log'"),
        ("``dynamic initializer for 'g_make'''::`2'::<lambda_1>::operator()", "dynamic initializer for 'g_make' (lambda 1)"),
        ("``dynamic initializer for 'g_make'''::<lambda_line_9>::operator()", "dynamic initializer for 'g_make' (lambda, line 9)"),
        ("count$_ResumeCoro$1", "count (coroutine)"), ("count$_DestroyCoro$2", "count (coroutine, destroyed)"), ("`count$_ResumeCoro$1'::`1'::catch$0", "count (coroutine) (catch)"),
        ("`start'::`2'::<lambda_1>$_ResumeCoro$1::operator()", "start (lambda 1) (coroutine)"),
        ("operator<int> int", "operator int"), ("operator<ns::Box<int> > ns::Box<int>", "operator ns::Box"), ("operator<", "operator<"), ("operator<<<int>", "operator<<"),
        ("A0x2e4bbfef::hidden", "hidden"),
        ("heat$omp$1", "heat (parallel region 1)"), ("`heat$omp$1'::`1'::catch$1", "heat (parallel region 1) (catch)"),
    })
        Require(Shown(symbol) == name, $"{symbol}: {Shown(symbol)}, not {name}");
    // The namespace of a class in a method of a class in an anonymous namespace: the PDB has the class with that one only.
    foreach (var (symbol, space) in new[] { ("`app::`anonymous namespace'::Host::go'::`2'::Step::run", "app"), ("``anonymous namespace'::Host::go'::`2'::Step::run", ""),
        ("`app::`anonymous namespace'::go'::`2'::Step::run", "app"), ("`app::Host<`anonymous namespace'::T>::go'::`2'::Step::run", "app") })
    {
        var step = FunctionInfo.From(new FunctionSymbol(1, "checks", symbol, null, "c:\\app\\host.cpp", true),
            (_, name) => name is "app::`anonymous-namespace'::Host::go" or "`anonymous-namespace'::Host::go" or "app::Host<`anonymous namespace'::T>::go" ? name.Substring(0, name.Length - 4) : null);
        Require(step.Namespace == space, $"{symbol}: in namespace \"{step.Namespace}\"");
    }

    static FunctionInfo Own(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f == 6 ? "`Worker::run'::`1'::catch$0" : "Worker::" + f switch
        { 1 => "run", 2 => "greet", 3 => "refund", _ => "archive" }, f == 6 ? null : "Worker", "c:\\app\\worker.cpp", true), (_, _) => "Worker");
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    var events = new List<RawEvent> { In(1, 1, 1) };
    ulong tsc = 2;
    for (int i = 0; i < 5; i++) // greet's and the catch block's returns: none
        events.AddRange(new[] { In(2, 2, tsc++), In(6, 3, tsc++), In(3, 4, tsc++), Out(3, 4, tsc++), In(4, 2, tsc++), Out(4, 2, tsc++) });
    var kinds = new Dictionary<int, string> { [0] = "Worker::run" };
    story.Process(new[] { new SlotEvents(0, 100, events.ToArray(), 0, 1) }, kinds, Own, generations: Generations(1));
    var tree = story.CallTrees(kinds, new Dictionary<int, uint> { [0] = 100 }, Own, DateTime.UtcNow.ToFileTimeUtc(), tsc).Single();
    Require(tree.Root.Function == "Worker::run" && tree.Root.Count == 1, $"the thread's function: {tree.Root.Function} x{tree.Root.Count}");
    Require(Under(tree.Root, "Worker::run", "Worker::greet")?.Count == 5 && Under(tree.Root, "Worker::run", "Worker::archive")?.Count == 5, "the calls before and after the catch");
    Require(Under(tree.Root, "Worker::greet", "Worker::run (catch)")?.Count == 5 && Under(tree.Root, "Worker::run (catch)", "Worker::refund")?.Count == 5, "the catch block's calls");

    // A block is never what a thread runs, whatever is called below it, nor is one in main the main function.
    static FunctionInfo Named(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch
    {
        1 => "std::thread::_Invoke<x>", 2 => "std::stoi", 3 => "``main'::`2'::<lambda_1>::operator()'::`1'::catch$0", 4 => "mend",
        5 => "`start'::`2'::<lambda_1>::operator()", 6 => "``start'::`2'::<lambda_1>::operator()'::`1'::catch$0", 7 => "prepare", _ => "main$catch$0",
    }, null, f <= 2 ? "c:\\vc\\include\\thread" : "c:\\app\\worker.cpp", true), (_, _) => null);
    static void Kind(string expected, string what, params (ulong Caller, ulong Callee, ulong Count)[] calls)
    {
        string? kind = FlowAnalysis.KindOf(calls.Select(c => new SlotEdge(0, 5, new RawEdge { Caller = c.Caller, Callee = c.Callee, Count = c.Count })).ToList(), Named);
        Require(kind == expected, $"{what}: {kind}, not {expected}");
    }
    Kind("mend", "a lambda of main inlined into the library's frames, its catch block below one", (0, 1, 1), (1, 2, 5), (2, 3, 5), (3, 4, 500));
    Kind("start (lambda 1)", "a lambda whose work is in its catch block", (0, 1, 1), (1, 5, 1), (5, 7, 1), (5, 6, 50), (6, 4, 500));
    Kind("prepare", "a lambda whose work is not", (0, 1, 1), (1, 5, 1), (5, 7, 1), (7, 4, 500), (5, 6, 1), (6, 4, 1));
    FlowAnalysis.ForgetPools();
    Kind("mend", "a catch block in main as a root next to the thread's", (0, 4, 1), (4, 7, 10), (0, 8, 1), (8, 7, 500));
}

static void PoolTimerThreads()
{
    const ulong Mark = 200, Work = 201, Tick = 202, Helper = 203, Own = 204;
    static FunctionInfo Named(ulong f) => f == Mark ? FunctionInfo.ForOs("thread pool callback (runs)", OsKind.PoolRun)
        : FunctionInfo.From(new FunctionSymbol(f, "checks", f switch { Work => "onWork", Tick => "onTick", Helper => "compute", _ => "run" }, null, "c:\\app\\jobs.cpp", true), (_, _) => null);
    static SlotEdge Call(int slot, ulong caller, ulong callee) => new(slot, (uint)slot + 100, new RawEdge { Caller = caller, Callee = callee, Count = 5 });
    static void Kinds(string what, SlotEdge[] calls, params (int Slot, string Kind)[] expected)
    {
        var kinds = FlowAnalysis.SlotKinds(new BlockSnapshot(1, 1, 1, 0, 0, calls.ToList()), Named);
        foreach (var (slot, kind) in expected)
            Require(kinds.TryGetValue(slot, out var its) && its == kind, $"{what}: thread {slot} is {its}, not {kind}");
    }
    var timer = new[] { Call(1, 0, Tick), Call(1, Tick, Helper) };
    var both = new[] { Call(2, 0, Mark), Call(2, 0, Work), Call(2, 0, Tick), Call(2, Tick, Helper) };
    FlowAnalysis.ForgetPools();
    Kinds("no pool seen yet", timer, (1, "onTick"));
    // In the same update as the thread the callback is known from, which comes after it.
    Kinds("next to a thread of the pool", timer.Concat(both).ToArray(), (1, OsKinds.WindowsPool), (2, OsKinds.WindowsPool));
    Kinds("that one ended", timer, (1, OsKinds.WindowsPool));
    // A thread of the program's own that calls it, or a function called below it only.
    Kinds("own threads", [Call(3, 0, Own), Call(3, Own, Tick), Call(4, 0, Helper), Call(5, 0, Own), Call(5, 0, Tick)], (3, "run"), (4, "compute"), (5, "run"));
    // Windows tells who started it: the program (with the callback as its function), or the pool (another timer's callback too).
    FlowAnalysis.StartedByWindows = thread => thread == 107;
    Kinds("who started it", [Call(6, 0, Tick), Call(7, 0, Tick), Call(7, 0, Own)], (6, "onTick"), (7, OsKinds.WindowsPool));
    // From its first callback on, no thread with a mark seen before (an idle server's timer).
    FlowAnalysis.ForgetPools();
    int asked = 0;
    FlowAnalysis.StartedByWindows = thread => { asked++; return thread == 101; };
    Kinds("only a timer", timer, (1, OsKinds.WindowsPool));
    Kinds("the program's own thread", [Call(6, 0, Tick)], (6, "onTick"));
    // Both keep their names when they end: Windows does not know them any more. Asked once each.
    FlowAnalysis.StartedByWindows = thread => { asked++; return null; };
    Kinds("ended, another callback last", [.. timer, Call(1, 0, Own)], (1, OsKinds.WindowsPool));
    Kinds("the program's own ended", [Call(6, 0, Tick)], (6, "onTick"));
    Require(asked == 2, $"Windows asked {asked} times for two threads");
    // One that ended before it could be asked: by its callback, known from the other thread.
    Kinds("ended at once", [Call(8, 0, Tick), Call(9, 0, Helper)], (8, OsKinds.WindowsPool), (9, "compute"));
    // Another thread in the slot is asked anew.
    FlowAnalysis.StartedByWindows = thread => false;
    new FlowAnalysis().ForgetSlot(1);
    Kinds("another thread in the slot", timer, (1, "onTick"));
    // A thread of another process: Windows gives the ids of ended threads to new ones, of any process.
    using (var self = System.Diagnostics.Process.GetCurrentProcess())
    {
        uint mine = QuietThreads.Of(self.Id)[0];
        Require(QuietThreads.StartAddress(self.Id, mine) != 0, "a thread of the process has a start address");
        Require(QuietThreads.StartAddress(self.Id + 4, mine) == 0 && QuietThreads.StartedByWindows(self.Id + 4, mine) == null, "a thread of another process was taken for the program's");
        using var ran = new ManualResetEventSlim();
        uint pool = 0;
        var wait = ThreadPoolThread(() => { pool = CurrentThreadId(); ran.Set(); Thread.Sleep(300); });
        Require(ran.Wait(5000) && QuietThreads.StartedByWindows(self.Id, pool) == true, "a thread of the Windows pool");
        GC.KeepAlive(wait);
        uint own = 0;
        var thread = new Thread(() => own = CurrentThreadId());
        thread.Start();
        thread.Join();
        Require(QuietThreads.StartedByWindows(self.Id, own) != true, "a thread of the program's own");
    }
    FlowAnalysis.ForgetPools();
    Kinds("another session", timer, (1, "onTick"));
}

[System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")] static extern uint CurrentThreadId();
[System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool TrySubmitThreadpoolCallback(PoolCallback callback, IntPtr context, IntPtr environment);
static PoolCallback ThreadPoolThread(Action run)
{
    PoolCallback callback = (_, _) => run();
    Require(TrySubmitThreadpoolCallback(callback, IntPtr.Zero, IntPtr.Zero), "the pool takes a callback");
    return callback;
}

// 259 is what Windows says for a program that still runs: one that ended with it was "exit code unknown".
static void ExitCodes()
{
    foreach (uint code in new uint[] { 0, 7, 259 })
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c pause & exit {code}")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
        using var watch = ProcessWatch.Open(p.Id)!;
        Require(watch.Exit() == null, "ended before it was let go on");
        p.StandardInput.WriteLine();
        p.WaitForExit();
        Require(watch.Exit()?.Code == code, $"exit code {watch.Exit()?.Code?.ToString() ?? "not known"}, not {code}");
    }
}

static void KindsSettle()
{
    static FunctionInfo Named(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch
    {
        101 => "std::thread::_Invoke<x>", 102 => "`start'::`2'::<lambda_1>::operator()", 103 => "read", 104 => "write", 105 => "leaf", 106 => "log",
        107 => "serve", 108 => "`main'::`2'::Worker::run", _ => "``start'::`2'::<lambda_1>::operator()'::`1'::catch$0",
    }, null, f == 101 ? "c:\\vc\\include\\thread" : "c:\\app\\worker.cpp", true), (_, _) => null);
    static void Kind(string expected, string what, int slot, params (ulong Caller, ulong Callee, ulong Count, ulong Ticks)[] calls)
    {
        string? kind = FlowAnalysis.KindOf(calls.Select(c => new SlotEdge(slot, (uint)slot + 100, new RawEdge { Caller = c.Caller, Callee = c.Callee, Count = c.Count, Ticks = c.Ticks })).ToList(), Named);
        Require(kind == expected, $"{what}: {kind}, not {expected}");
    }
    FlowAnalysis.ForgetPools();
    Kind("read", "read at first", 1, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 10, 9), (103, 105, 10, 9));
    Kind("read", "write overtook it", 1, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 10, 9), (103, 105, 10, 9), (102, 104, 50, 9), (104, 105, 50, 9));
    Kind("read", "its catch block overtook it", 1, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 10, 9), (103, 105, 10, 9), (102, 109, 90, 9));
    Kind("read", "another thread of the lambda, write ahead", 2, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 10, 9), (102, 104, 40, 9), (104, 105, 40, 9));
    Kind("write", "one that never read", 3, (0, 101, 1, 0), (101, 102, 1, 0), (102, 104, 50, 9), (104, 105, 50, 9));
    // The lambda inlined into the library's frame.
    Kind("read", "inlined", 4, (0, 101, 1, 0), (101, 103, 10, 9), (101, 104, 3, 9));
    Kind("read", "inlined, overtaken", 4, (0, 101, 1, 0), (101, 103, 10, 9), (101, 104, 30, 9));
    // Callbacks of code without hooks.
    Kind("read", "callbacks", 5, (0, 103, 10, 9), (103, 105, 10, 9), (0, 104, 3, 9));
    Kind("read", "callbacks, overtaken", 5, (0, 103, 10, 9), (103, 105, 10, 9), (0, 104, 30, 9), (104, 105, 90, 9));
    // Lines logged before the thread's own function: that one all the same, also once it is back.
    FlowAnalysis.ForgetPools();
    Kind("log", "only log so far", 6, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 3, 9));
    Kind("serve", "then the function it runs", 6, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 3, 9), (102, 107, 1, 0), (107, 105, 90, 9));
    Kind("serve", "that is back, more logged", 6, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 500, 9), (102, 107, 1, 9), (107, 105, 90, 9));
    // Two lines logged at the start do not name it for good, nor the lambda's other threads; log is called from everywhere.
    FlowAnalysis.ForgetPools();
    Kind("log", "two lines at the start", 8, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 2, 9), (106, 105, 6, 9));
    Kind("write", "then its loop", 8, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 2, 9), (106, 105, 3006, 9), (102, 104, 1000, 9), (104, 106, 1000, 9));
    Kind("write", "another thread, a line logged and one part written", 9, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 1, 9), (106, 105, 3, 9), (102, 104, 1, 9));
    FlowAnalysis.ForgetPools();
    Kind("log", "a pool's thread that logs", 1, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 5, 9));
    Kind("write", "one that logged once, both without calls", 2, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 1, 9), (102, 104, 500, 9));
    Kind("log", "the first one again", 1, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 6, 9), (102, 104, 9, 9));
    // One long call at the end is not what it is named after.
    Kind("read", "a loop", 3, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 500, 9));
    Kind("read", "the end", 3, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 500, 9), (102, 107, 1, 0), (107, 105, 900, 9));
    // A function that calls itself: all the calls below it are its own.
    FlowAnalysis.ForgetPools();
    Kind("log", "logged at the start", 10, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 5, 9), (106, 105, 15, 9));
    Kind("read", "then one that calls itself", 10, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 5, 9), (106, 105, 15, 9), (102, 103, 2, 9), (103, 103, 100000, 9), (103, 105, 100000, 9));
    // Many files loaded before the function it runs, which is not back yet.
    FlowAnalysis.ForgetPools();
    Kind("read", "12 files loaded", 11, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 12, 9), (103, 105, 120, 9));
    Kind("read", "the function it runs just started", 11, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 12, 9), (103, 105, 120, 9), (102, 107, 1, 0), (107, 105, 130, 9));
    Kind("serve", "twice the work done", 11, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 12, 9), (103, 105, 120, 9), (102, 107, 1, 0), (107, 105, 300, 9));
    // A DLL rebuilt and loaded again: named after the function in the build it calls now.
    FlowAnalysis.ForgetPools();
    {
        var old = FunctionInfo.From(new FunctionSymbol(120, "plugin", "scan", null, "c:\\app\\plugin.cpp", true), (_, _) => null);
        var now = FunctionInfo.From(new FunctionSymbol(121, "plugin", "scan", null, "c:\\app\\plugin.cpp", true), (_, _) => null);
        now.Distinguish(" [new]");
        string? Scan(params (ulong Caller, ulong Callee, ulong Count)[] calls) => FlowAnalysis.KindOf(calls.Select(c => new SlotEdge(16, 116,
            new RawEdge { Caller = c.Caller, Callee = c.Callee, Count = c.Count, Ticks = 9 })).ToList(), f => f == 120 ? old : f == 121 ? now : Named(f));
        Require(Scan((0, 101, 1), (101, 102, 1), (102, 120, 500)) == "scan", "the first build");
        old.Unloaded = true;
        Require(Scan((0, 101, 1), (101, 102, 1), (102, 120, 500), (102, 104, 3)) == "scan", "unloaded, no other build yet");
        Require(Scan((0, 101, 1), (101, 102, 1), (102, 120, 500), (102, 121, 2)) == "scan [new]", "the new build called");
    }
    // A second thread of the lambda, first seen when it is far ahead: the threads after it have the new name from the start.
    FlowAnalysis.ForgetPools();
    Kind("log", "the first thread logs", 12, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 3, 9));
    Kind("write", "the second one far ahead", 13, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 3, 9), (102, 104, 900, 9), (104, 105, 900, 9));
    Kind("write", "the third one", 14, (0, 101, 1, 0), (101, 102, 1, 0), (102, 106, 2, 9), (102, 104, 15, 9), (104, 105, 15, 9));
    // Another thread has the slot, with the same id.
    FlowAnalysis.ForgetPools();
    Kind("write", "the first thread", 15, (0, 101, 1, 0), (101, 102, 1, 0), (102, 104, 50, 9));
    Kind("read", "a loop", 3, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 500, 9));
    new FlowAnalysis().ForgetSlot(3);
    Kind("write", "the next one", 3, (0, 101, 1, 0), (101, 102, 1, 0), (102, 103, 1, 9), (102, 104, 8, 9));
    Kind("main::Worker::run", "a method of a class in main", 7, (0, 101, 1, 0), (101, 108, 1, 0), (108, 105, 90, 9));
    FlowAnalysis.ForgetPools();
}

// Threads that log first are named after log, then after their loop: all calls are in the new name's tree, those of a thread
// that keeps the old name stay there. With more events than are kept for that: the tree goes on under the new name.
static void RenamedKeepsCalls()
{
    static FunctionInfo Own(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch { 1 => "log", 2 => "work", _ => "part" }, null, "c:\\app\\worker.cpp", true), (_, _) => null);
    var ids = new Dictionary<int, uint> { [0] = 100, [1] = 101 };
    var generations = new Dictionary<int, uint> { [0] = 1, [1] = 1 };
    ulong tsc = 1;
    SlotEvents Calls(int slot, int logs, int works)
    {
        var events = new List<RawEvent>();
        for (int i = 0; i < logs; i++)
            events.AddRange(new[] { In(1, 1, tsc++), Out(1, 1, tsc++) });
        for (int i = 0; i < works; i++)
            events.AddRange(new[] { In(2, 1, tsc++), In(3, 2, tsc++), Out(3, 2, tsc++), Out(2, 1, tsc++) });
        return new SlotEvents(slot, 100 + (uint)slot, events.ToArray(), 0, 1);
    }
    foreach (int many in new[] { 300, 30_000 })
    {
        var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        Dictionary<string, ThreadCallTree> Trees(Dictionary<int, string> kinds) =>
            story.CallTrees(kinds, ids, Own, DateTime.UtcNow.ToFileTimeUtc(), tsc).ToDictionary(t => t.Thread);
        static long Count(CallTreeNode n, string f) => (n.Function == f ? n.Count : 0) + n.Calls.Sum(c => Count(c, f));
        var logs = new Dictionary<int, string> { [0] = "log", [1] = "log" };
        story.Process(new[] { Calls(0, 2, many), Calls(1, 3, 40) }, logs, Own, generations: generations);
        var one = new Dictionary<int, string> { [0] = "log", [1] = "work" };
        story.Process(new[] { Calls(1, 0, 60) }, one, Own, generations: generations);
        var trees = Trees(one);
        Require(Count(trees["log"].Root, "work") == many && Count(trees["log"].Root, "log") == 2, $"{many}: the thread that stays: work x{Count(trees["log"].Root, "work")}, log x{Count(trees["log"].Root, "log")}");
        Require(Count(trees["work"].Root, "work") == 100 && Count(trees["work"].Root, "part") == 100 && Count(trees["work"].Root, "log") == 3, $"{many}: the renamed one: work x{Count(trees["work"].Root, "work")}");
        Require(story.TakeKindsGone().Count == 0, $"{many}: log still has a thread");
        var both = new Dictionary<int, string> { [0] = "work", [1] = "work" };
        story.Process(new[] { Calls(0, 0, 5) }, both, Own, generations: generations);
        trees = Trees(both);
        if (many == 300)
        {
            Require(Count(trees["work"].Root, "work") == 405 && Count(trees["work"].Root, "log") == 5, $"both renamed: work x{Count(trees["work"].Root, "work")}, log x{Count(trees["work"].Root, "log")}");
            Require(!trees.ContainsKey("log") && story.TakeKindsGone().SequenceEqual(new[] { ("log", "work") }), "the old name is gone");
        }
        else // too many for the new name's tree, which there is already: none is lost
            Require(trees.Values.Sum(t => Count(t.Root, "work")) == many + 105, $"{many}: work x{trees.Values.Sum(t => Count(t.Root, "work"))} in all");
        // Alone, with too many events to make its tree again: the same tree under the new name.
        story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        var alone = new Dictionary<int, string> { [0] = "log" };
        story.Process(new[] { Calls(0, 2, many) }, alone, Own, generations: generations);
        alone = new Dictionary<int, string> { [0] = "work" };
        story.Process(new[] { Calls(0, 1, 7) }, alone, Own, generations: generations);
        var its = Trees(alone).Values.Single();
        Require(its.Thread == "work" && Count(its.Root, "work") == many + 7 && Count(its.Root, "log") == 3, $"{many}, alone: {its.Thread}, work x{Count(its.Root, "work")}, log x{Count(its.Root, "log")}");
        Require(story.TakeKindsGone().SequenceEqual(new[] { ("log", "work") }), $"{many}, alone: the old name is gone");
    }
    // The function a thread is named after gets another name: the tree and the thread's place in it stay.
    {
        var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        var work = Own(2);
        FunctionInfo Fn(ulong f) => f == 2 ? work : Own(f);
        story.Process(new[] { new SlotEvents(0, 100, new[] { In(2, 1, 1), In(3, 2, 2), Out(3, 2, 3) }, 0, 1) }, new() { [0] = "work" }, Fn, generations: generations);
        work.Distinguish(" [a.cpp]");
        FunctionInfo.Changed();
        var now = new Dictionary<int, string> { [0] = "work [a.cpp]" };
        story.Process(new[] { new SlotEvents(0, 100, new[] { In(3, 2, 4), Out(3, 2, 5) }, 0, 1) }, now, Fn, generations: generations);
        var tree = story.CallTrees(now, ids, Fn, DateTime.UtcNow.ToFileTimeUtc(), 6).Single();
        Require(tree.Thread == "work [a.cpp]" && tree.Root.Function == "work [a.cpp]" && tree.Root.Count == 1 && Under(tree.Root, "work [a.cpp]", "part")?.Count == 2,
            $"told apart: {tree.Thread}: {tree.Root.Function} x{tree.Root.Count}");
    }
}

// Of two threads named log, one is named work: the calls only counted (muted) go with it, and what the tree tells of the last
// call and of the first one is the staying thread's.
static void RenamedTakesItsOwn()
{
    static FunctionInfo Own(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch { 1 => "log", 2 => "work", 3 => "part", _ => "hot" }, null, "c:\\app\\worker.cpp", true), (_, _) => null);
    static long Count(CallTreeNode n, string f) => (n.Function == f ? n.Count : 0) + n.Calls.Sum(c => Count(c, f));
    var ids = new Dictionary<int, uint> { [0] = 100, [1] = 101 };
    var generations = new Dictionary<int, uint> { [0] = 1, [1] = 1 };
    var kinds = new Dictionary<int, string> { [0] = "log", [1] = "log" };
    var hot = new Dictionary<int, ulong> { [0] = 600, [1] = 400 }; // work > hot, muted: only the pairs' counts, by thread
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc()) { IsMuted = f => f == 4, DetailThreads = new uint[] { 100, 101 } };
    story.SlotPairOf = (slot, caller, callee) => (caller, callee) == (2ul, 4ul) ? (hot[slot], hot[slot]) : (0UL, 0UL);
    story.PairOf = (kind, caller, callee) => (caller, callee) == (2ul, 4ul) ? ((ulong)kinds.Where(k => k.Value == kind).Sum(k => (long)hot[k.Key]), 1) : (0UL, 0UL);
    story.SetMutedCallees(new Dictionary<ulong, List<ulong>> { [2] = new() { 4 } });
    // The staying thread: 6 calls of work; the other one: 4 in part, and the last one of all where the first thread's are.
    SlotEvents Calls(int slot, int works, ulong tsc)
    {
        var events = new List<RawEvent> { In(1, 1, tsc++), Out(1, 1, tsc++) };
        for (int i = 0; i < works; i++)
        {
            if (slot == 0)
                events.AddRange(new[] { In(2, 1, tsc++), Out(2, 1, tsc++) });
            else
                events.AddRange(new[] { In(3, 1, tsc++), In(2, 2, tsc++), Out(2, 2, tsc++), Out(3, 1, tsc++) });
        }
        if (slot == 1)
            events.AddRange(new[] { In(2, 1, tsc++), Out(2, 1, tsc++) });
        return new SlotEvents(slot, 100 + (uint)slot, events.ToArray(), 0, 1);
    }
    Dictionary<string, ThreadCallTree> Trees() => story.CallTrees(kinds, ids, Own, DateTime.UtcNow.ToFileTimeUtc(), 2000).ToDictionary(t => t.Thread);
    story.Process(new[] { Calls(0, 6, 10), Calls(1, 4, 1000) }, kinds, Own, generations: generations);
    long both = Count(Trees()["log"].Root, "hot");
    Require(both == 1000, $"together: hot x{both}");
    kinds[1] = "work";
    story.Process(new[] { new SlotEvents(1, 101, new[] { In(2, 1, 1900), Out(2, 1, 1901) }, 0, 1) }, kinds, Own, generations: generations);
    for (int update = 0; update < 3; update++) // the same later: no share is taken back from the wrong thread
    {
        var trees = Trees();
        CallTreeNode log = trees["log"].Root, work = trees["work"].Root;
        Require(Count(log, "hot") == 600 && Count(work, "hot") == 400, $"update {update}: hot x{Count(log, "hot")} and x{Count(work, "hot")}, not 600 and 400");
        Require(Count(log, "part") == 0 && !Rows(log).Any(n => n.Function == "part"), $"update {update}: part, the other thread's, has a row");
        double ago = Rows(log).Single(n => n.Function == "work").LastAgoMs;
        Require(ago > 1900, $"update {update}: work last called {ago} ms ago, by the thread that left");
    }
    static IEnumerable<CallTreeNode> Rows(CallTreeNode n) => n.Calls.SelectMany(Rows).Prepend(n);
}

// A call's 4,001 files: the oldest quarter is only a sum then. The thread that used the first one (and one still kept) goes.
static void EarlierFilesTakenOut()
{
    static OsHandle File(int i) => new OsHandle((ulong)i + 1, HandleKind.File, false, 0, $@"C:\shop\file{i}.dat", 0, false);
    var (all, own) = (new CallEnds(), new CallEnds());
    for (int i = 0; i <= 4000; i++)
        all.Add(File(i), (ulong)i + 1);
    own.Add(File(0), 1);
    own.Add(File(3999), 4000);
    static long Sum(CallEnds ends) => ends.Now.EarlierCalls + ends.Now.Ends.Sum(e => e.Count);
    Require(Sum(all) == 4001 && all.Now.EarlierCalls == 1000, $"before: {Sum(all)} calls, {all.Now.EarlierCalls} earlier");
    all.TakeOut(own);
    Require(Sum(all) == 3999 && all.Now.EarlierCalls == 999, $"after: {Sum(all)} calls, {all.Now.EarlierCalls} earlier, not 3,999 and 999");
}

// Two threads named log; one of them made all 500 calls of hot (muted: only counted), then it is named work.
static void RenamedWithAllMuted()
{
    static FunctionInfo Own(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch { 1 => "log", 2 => "work", _ => "hot" }, null, "c:\\app\\worker.cpp", true), (_, _) => null);
    static long Count(CallTreeNode n, string f) => (n.Function == f ? n.Count : 0) + n.Calls.Sum(c => Count(c, f));
    static bool Has(CallTreeNode n, string f) => n.Function == f || n.Calls.Any(c => Has(c, f));
    foreach (bool recorded in new[] { false, true }) // one call of hot recorded before it was muted: a row of its own
    {
        var ids = new Dictionary<int, uint> { [0] = 100, [1] = 101 };
        var generations = new Dictionary<int, uint> { [0] = 1, [1] = 1 };
        var kinds = new Dictionary<int, string> { [0] = "log", [1] = "log" };
        var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc()) { IsMuted = f => f == 4, DetailThreads = new uint[] { 100, 101 } };
        story.SlotPairOf = (slot, caller, callee) => slot == 1 && (caller, callee) == (1ul, 4ul) ? (500, 500) : (0UL, 0UL);
        story.PairOf = (kind, caller, callee) => kinds[1] == kind && (caller, callee) == (1ul, 4ul) ? (500, 500) : (0UL, 0UL);
        story.SetMutedCallees(new Dictionary<ulong, List<ulong>> { [1] = new() { 4 } });
        ulong tsc = 10;
        SlotEvents Calls(int slot)
        {
            var events = new List<RawEvent>();
            for (int i = 0; i < 10; i++)
            {
                events.Add(In(1, 1, tsc++));
                if (recorded && slot == 1 && i == 0)
                    events.AddRange(new[] { In(4, 2, tsc++), Out(4, 2, tsc++) });
                events.Add(Out(1, 1, tsc++));
            }
            return new SlotEvents(slot, 100 + (uint)slot, events.ToArray(), 0, 1);
        }
        CallTreeNode Tree(string kind) => story.CallTrees(kinds, ids, Own, DateTime.UtcNow.ToFileTimeUtc(), tsc).Single(t => t.Thread == kind).Root;
        story.Process(new[] { Calls(0), Calls(1) }, kinds, Own, generations: generations);
        Require(Count(Tree("log"), "hot") == 500, $"{recorded}: together: hot x{Count(Tree("log"), "hot")}");
        kinds[1] = "work";
        story.Process(new[] { new SlotEvents(1, 101, new[] { In(2, 1, tsc++), Out(2, 1, tsc++) }, 0, 1) }, kinds, Own, generations: generations);
        for (int update = 0; update < 3; update++)
            Require(Count(Tree("log"), "hot") == 0 && Count(Tree("work"), "hot") == 500, $"{recorded}, update {update}: hot x{Count(Tree("log"), "hot")} and x{Count(Tree("work"), "hot")}, not 0 and 500");
        Require(!recorded || !Has(Tree("log"), "hot"), "a row of hot without calls");
    }
}

// 30 threads with 20,000 events each end; then two new threads named log, one of them named work: its calls go with it. The
// ended ones' events took all the room there is for that.
static void RenamedAfterMany()
{
    static FunctionInfo Own(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch { 1 => "log", 2 => "work", _ => "job" }, null, "c:\\app\\worker.cpp", true), (_, _) => null);
    static long Count(CallTreeNode n, string f) => (n.Function == f ? n.Count : 0) + n.Calls.Sum(c => Count(c, f));
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    ulong tsc = 1;
    SlotEvents Calls(int slot, ulong f, int count) => new(slot, 100 + (uint)slot,
        Enumerable.Range(0, count).SelectMany(_ => new[] { In(f, 1, tsc++), Out(f, 1, tsc++) }).ToArray(), 0, 1);
    var kinds = new Dictionary<int, string>();
    var generations = new Dictionary<int, uint>();
    for (int slot = 0; slot < 30; slot++)
    {
        (kinds[slot], generations[slot]) = ("job", 1);
        story.Process(new[] { Calls(slot, 3, 10_000) }, kinds, Own, generations: generations);
    }
    (kinds[30], kinds[31], generations[30], generations[31]) = ("log", "log", 1, 1);
    story.Process(new[] { Calls(30, 1, 2), Calls(31, 1, 2) }, kinds, Own, generations: generations);
    story.Process(new[] { Calls(30, 2, 50), Calls(31, 2, 70) }, kinds, Own, generations: generations);
    kinds[31] = "work";
    story.Process(new[] { Calls(31, 2, 30) }, kinds, Own, generations: generations);
    var trees = story.CallTrees(kinds, kinds.Keys.ToDictionary(s => s, s => 100 + (uint)s), Own, DateTime.UtcNow.ToFileTimeUtc(), tsc).ToDictionary(t => t.Thread);
    Require(Count(trees["log"].Root, "work") == 50 && Count(trees["work"].Root, "work") == 100 && Count(trees["work"].Root, "log") == 2,
        $"work x{Count(trees["log"].Root, "work")} and x{Count(trees["work"].Root, "work")}, log x{Count(trees["work"].Root, "log")}");
    Require(Count(trees["job"].Root, "job") == 30 * 10_000, $"job x{Count(trees["job"].Root, "job")}");
}

// Two instances of a template with two catch blocks each, two blocks on one line, two lambdas on one line: each a name of its
// own, as the place where a thread was started shows them.
static void NamesApart()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var symbols = new BlockSymbols();
    var os = new StartsOnly();
    var model = new LiveModel(1000, 1, (ulong)now) { Os = os };
    List<string> Shown(uint first, ulong tsc) // the first time, a name can still change (the second one of it comes)
    {
        for (uint i = 0; i < BlockSymbols.Count; i++)
            os.Starts[first + i] = (123u, new ulong[] { 0x1000 + i }, false);
        var pairs = new BlockSnapshot(0, 1, 1, 0, 0, new List<SlotEdge> { new SlotEdge(0, 123, new RawEdge { Caller = 0, Callee = 1, Count = 1 }) }, new() { [0] = (123u, 1u) });
        var starts = model.Update(pairs, symbols, false, new[] { Batch(1, tsc == 5 ? new[] { In(1, 1, 1) } : Array.Empty<RawEvent>()) }, now, tsc).Story.ThreadStarts;
        return Enumerable.Range(0, BlockSymbols.Count).Select(i => starts[first + (uint)i].Site).ToList();
    }
    Shown(200, 5);
    string shown = string.Join(", ", Shown(300, 10));
    string expected = "weigh (catch) [line 10], weigh (catch) [line 12], weigh (catch)<double> [line 10], weigh (catch)<double> [line 12], " +
        "both (catch) [line 20], both (catch) [line 20] #2, pair (lambda, line 30), pair (lambda, line 30) #2, " +
        "load (catch) [line 40], load (catch) [line 40]"; // a header's function, its copies in two files
    Require(shown == expected, $"{shown}, not {expected}");
}

// late is called at 300 places; it calls hot (1,000 times) and loop (3 times), both muted, never recorded. Every place had a
// row of each, "x0" at most: 481 such callees at 3,900 places were 2 million rows. All calls stay counted.
static void MutedRowsWhereMade()
{
    // With a source file: own functions (a library's muted helpers have no rows).
    static FunctionInfo Own(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", "Worker::f" + f, "Worker", "c:\\app\\worker.cpp", true), (_, _) => null);
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.IsMuted = f => f is 4 or 5;
    story.PairOf = (kind, caller, callee) => (caller, callee) switch { (3, 4) => (1000, 1000), (3, 5) => (3, 3), _ => (0UL, 0UL) };
    story.SetMutedCallees(new Dictionary<ulong, List<ulong>> { [3] = new() { 4, 5 } });
    var events = new List<RawEvent> { In(1, 1, 1) };
    ulong tsc = 2;
    for (ulong f = 1000; f < 1300; f++)
        events.AddRange(new[] { In(f, 2, tsc++), In(3, 3, tsc++), Out(3, 3, tsc++), Out(f, 2, tsc++) });
    var kinds = new Dictionary<int, string> { [0] = "Worker::f1" };
    story.Process(new[] { new SlotEvents(0, 100, events.ToArray(), 0, 1) }, kinds, Own, generations: Generations(1));
    var tree = story.CallTrees(kinds, new Dictionary<int, uint> { [0] = 100 }, Own, DateTime.UtcNow.ToFileTimeUtc(), tsc).Single();
    var rows = new List<CallTreeNode>();
    void All(CallTreeNode n)
    {
        rows.Add(n);
        foreach (var c in n.Calls)
            All(c);
    }
    All(tree.Root);
    Require(rows.Count(r => r.FunctionId == 3) == 300, $"places of late: {rows.Count(r => r.FunctionId == 3)}");
    var hot = rows.Where(r => r.FunctionId == 4).ToList();
    var loop = rows.Where(r => r.FunctionId == 5).ToList();
    Require(hot.Sum(r => r.Count) == 1000 && hot.All(r => r.Count > 0) && hot.Count <= 200, $"hot: {hot.Count} rows, x{hot.Sum(r => r.Count)}");
    Require(loop.Sum(r => r.Count) == 3 && loop.All(r => r.Count > 0), $"loop: {loop.Count} rows, x{loop.Sum(r => r.Count)}");
}

// Function 3, called at many places (1000 and up), calls 4: muted, only counted (never recorded, unless asked for).
static (Action<IEnumerable<int>, int> Run, Func<List<CallTreeNode>> Rows) MutedPlaces(ulong count)
{
    static FunctionInfo Own(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", "Worker::f" + f, "Worker", "c:\\app\\worker.cpp", true), (_, _) => null);
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.IsMuted = f => f == 4;
    story.PairOf = (kind, caller, callee) => (caller, callee) == (3ul, 4ul) ? (count, count) : (0UL, 0UL);
    story.SetMutedCallees(new Dictionary<ulong, List<ulong>> { [3] = new() { 4 } });
    var kinds = new Dictionary<int, string> { [0] = "Worker::f1" };
    ulong tsc = 2;
    story.Process(new[] { new SlotEvents(0, 100, new[] { In(1, 1, 1) }, 0, 1) }, kinds, Own, generations: Generations(1));
    void Run(IEnumerable<int> places, int recorded)
    {
        var events = new List<RawEvent>();
        foreach (int place in places)
        {
            events.AddRange(new[] { In((ulong)(1000 + place), 2, tsc++), In(3, 3, tsc++) });
            for (int i = 0; i < recorded; i++)
                events.AddRange(new[] { In(4, 4, tsc++), Out(4, 4, tsc++) });
            events.AddRange(new[] { Out(3, 3, tsc++), Out((ulong)(1000 + place), 2, tsc++) });
        }
        story.Process(new[] { new SlotEvents(0, 100, events.ToArray(), 0, 1) }, kinds, Own, generations: Generations(1));
    }
    List<CallTreeNode> Rows()
    {
        var rows = new List<CallTreeNode>();
        void All(CallTreeNode n)
        {
            if (n.FunctionId == 4)
                rows.Add(n);
            foreach (var c in n.Calls)
                All(c);
        }
        All(story.CallTrees(kinds, new Dictionary<int, uint> { [0] = 100 }, Own, DateTime.UtcNow.ToFileTimeUtc(), tsc).Single().Root);
        return rows;
    }
    return (Run, Rows);
}

// Only the 200 places that ran last share a pair's calls. Others then run: the ones left out keep their shares. Their calls
// recorded late (at one place) were taken back from the 200 only: 1,250 calls shown of 1,000. And with none of the 200
// having calls, every place without calls had its row ("x0") again.
static void MutedPlacesLeftOut()
{
    var (run, rows) = MutedPlaces(1000);
    run(Enumerable.Range(0, 250), 0);
    Require(rows().Sum(r => r.Count) == 1000, $"first: x{rows().Sum(r => r.Count)}");
    run(Enumerable.Range(0, 50), 0);
    run(new[] { 900 }, 1000);
    long sum = rows().Sum(r => r.Count);
    Require(sum == 1000, $"1,000 calls recorded late: x{sum}");

    (run, rows) = MutedPlaces(1000);
    run(Enumerable.Range(0, 500), 0);
    rows();
    run(Enumerable.Range(0, 300), 0);
    var after = rows();
    Require(after.Sum(r => r.Count) == 1000 && after.All(r => r.Count > 0), $"others ran: {after.Count} rows, {after.Count(r => r.Count == 0)} without calls, x{after.Sum(r => r.Count)}");
}

static void MutedRowsOfFewPlaces()
{
    var (run, rows) = MutedPlaces(3);
    run(Enumerable.Range(0, 5), 0);
    Require(rows().Count == 5 && rows().Sum(r => r.Count) == 3, $"5 places, 3 calls: {rows().Count} rows, x{rows().Sum(r => r.Count)}");
}

// The program ended; a thread whose pair table is gone called two overloads (20, 21) and a lambda (22), in the events of the
// last update. Told apart after its files were closed: no parameters, no class.
static void NamesBeforeFilesClosed()
{
    var symbols = new ClosingSymbols();
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var model = new LiveModel(1000, 1, (ulong)now);
    static BlockSnapshot Pairs(uint thread) => new(0, 1, 1, 0, 0, thread == 0 ? new List<SlotEdge>()
        : new List<SlotEdge> { new SlotEdge(0, thread, new RawEdge { Caller = 0, Callee = 1, Count = 1 }) }, new() { [0] = (thread, 1u) });
    model.Update(Pairs(123), symbols, false, new[] { Batch(1, In(1, 1, 1)) }, now, 5);
    model.NameBeforeEnd = Array.Empty<ulong>();
    model.NamesTaken = () => symbols.Closed = true;
    model.Update(Pairs(0), symbols, true, new[] { Batch(1, In(20, 2, 6), Out(20, 2, 7), In(21, 2, 8), Out(21, 2, 9), In(22, 2, 9), Out(22, 2, 10), Out(1, 1, 11)) }, now, 12);
    Require(symbols.Closed && symbols.Asked >= 2, $"closed {symbols.Closed}, asked {symbols.Asked} times");
    Require(symbols.Late.Count == 0, "asked after the files were closed: " + string.Join(", ", symbols.Late));
}

// The program ended with one slot being taken: the other's events are read, then the rest is lost, however many events still
// wait to be analysed. A read that ended with its budget leaves the rest for the next one.
static void StuckSlotAtTheEnd()
{
    using var f = new FairFixture();
    for (int i = 0; i < 3; i++)
        f.Append(1, Enter(1));
    f.Append(0, Enter(1));
    f.Append(0, Enter(2));
    f.Taking(0, true);
    var first = f.Reader.ReadEventsAtEnd(2);
    var second = f.Reader.ReadEventsAtEnd(2);
    Require(first.Concat(second).Sum(b => b.Events.Length) == 3 && first.Concat(second).Sum(b => (long)b.Lost) == 0,
        $"{first.Concat(second).Sum(b => b.Events.Length)} of 3 events read, {first.Concat(second).Sum(b => (long)b.Lost)} lost");
    Require(f.Reader.AnyUnread(), "the half taken slot's events were taken as read");
    var third = f.Reader.ReadEventsAtEnd(2);
    Require(third.Sum(b => (long)b.Lost) == 2 && !f.Reader.AnyUnread(), $"{third.Sum(b => (long)b.Lost)} lost, not 2");
}

// A plugin starts thread 200, is replaced by another build at the same address, which starts 201 (from the same place in it).
static void StartPlaceOfRebuiltDll()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    var symbols = new RebuiltDll();
    var os = new StartsOnly();
    var model = new LiveModel(1000, 1, (ulong)now) { Os = os };
    string Starts(ulong tsc)
    {
        var pairs = new BlockSnapshot(0, 1, 1, 0, 0, new List<SlotEdge> { new SlotEdge(0, 123, new RawEdge { Caller = 0, Callee = 1, Count = 1 }),
            new SlotEdge(0, 123, new RawEdge { Caller = 1, Callee = 0x1010, Count = 1 }) }, new() { [0] = (123u, 1u) });
        var starts = model.Update(pairs, symbols, false, new[] { Batch(1, tsc == 5 ? new[] { In(1, 1, 1) } : Array.Empty<RawEvent>()) }, now, tsc).Story.ThreadStarts;
        return string.Join(", ", starts.OrderBy(s => s.Key).Select(s => $"{s.Key} in {s.Value.Site}"));
    }
    os.Starts[200] = (123u, new ulong[] { 0x1010 }, false);
    string before = Starts(5);
    symbols.Rebuild();
    os.Starts[201] = (123u, new ulong[] { 0x1010 }, false);
    string after = Starts(10);
    Require(before == "200 in Worker::start" && after == "200 in Worker::start, 201 in Worker::stop", $"{before}; rebuilt: {after}");
    os.Starts[200] = (123u, new ulong[] { 0x1010 }, false); // its id used again
    Require(Starts(15) == "200 in Worker::stop, 201 in Worker::stop", $"the id used again: {Starts(20)}");
}

static void UnreadNow()
{
    using var f = new Fixture();
    f.Append(Enter(1));
    f.Reader.ReadEvents();
    Require(!f.Reader.AnyUnread(), "all read, yet unread");
    f.Append(Exit(1)); // the last read says nothing about it
    Require(!f.Reader.LeftUnread && f.Reader.AnyUnread(), "an event after the last read is not seen");
    f.Reader.ReadEvents();
    Require(!f.Reader.AnyUnread(), "read, yet unread");
}

// Two threads of a kind. Thread 0: greet calls hot once (t 3) and ends at 5; late calls hot once recorded (t 15),
// then 9 more muted, and ends at 50. Thread 1: loop enters hot at 10 (before the muting) and it returns at 100. hot's
// last recorded entry is 15: greet's call is exact (1), late's is not (all 10 of its pair). By its last event (the
// return at 100) late's looked exact: 1.
static void MutedExactByEntry()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.IsMuted = f => f == 4;
    story.PairOf = (kind, caller, callee) => callee != 4 ? (0, 0) : caller switch { 2 => (1, 1), 3 => (10, 10), 5 => (1, 90), _ => (0UL, 0UL) };
    var kinds = new Dictionary<int, string> { [0] = "Worker::run", [1] = "Worker::run" };
    var gens = new Dictionary<int, uint> { [0] = 1, [1] = 1 };
    story.Process(new[]
    {
        new SlotEvents(0, 100, new[] { In(1, 1, 1), In(2, 2, 2), In(4, 3, 3), Out(4, 3, 4), Out(2, 2, 5),
            In(3, 2, 12), In(4, 3, 15), Out(4, 3, 16), Out(3, 2, 50) }, 0, 1),
        new SlotEvents(1, 101, new[] { In(1, 1, 1), In(5, 2, 9), In(4, 3, 10), Out(4, 3, 100), Out(5, 2, 101) }, 0, 1),
    }, kinds, Named, generations: gens);
    var tree = story.CallTrees(kinds, new Dictionary<int, uint> { [0] = 100, [1] = 101 }, Named, DateTime.UtcNow.ToFileTimeUtc(), 200)
        .Single(t => t.Thread == "Worker::run");
    long greet = Under(tree.Root, "Worker::greet", "Worker::hot")?.Count ?? -1;
    long late = Under(tree.Root, "Worker::late", "Worker::hot")?.Count ?? -1;
    Require(greet == 1, $"greet's one call before the muting: x{greet}");
    Require(late == 10, $"late's calls (one recorded, 9 muted): x{late}");
}

// A thread in slot 0 whose loop called hot 100 times (pair count of its slot), then the slot's next thread: its own
// pair counts start at 0 and it called hot 200 times. Kept by slot number, the new thread's count went on from the
// old one's: 101.
static void MutedSlotReuse()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    ulong pairCount = 100;
    story.IsMuted = f => f == 4;
    story.PairOf = (kind, caller, callee) => (0, 0);
    story.SlotPairOf = (slot, caller, callee) => caller == 5 && callee == 4 ? (pairCount, pairCount) : (0, 0);
    story.DetailThreads = new uint[] { 100, 200 };
    var kinds = Kinds();
    story.Process(new[] { new SlotEvents(0, 100, new[] { In(1, 1, 1), In(5, 2, 2), In(4, 3, 3), Out(4, 3, 4) }, 0, 1) },
        kinds, Named, generations: Generations(1));
    var first = story.CallTrees(kinds, new Dictionary<int, uint> { [0] = 100 }, Named, DateTime.UtcNow.ToFileTimeUtc(), 10)
        .Single().PerThread.Single(p => p.ThreadId == 100);
    long old = Under(first.Root, "Worker::loop", "Worker::hot")?.Count ?? -1;
    Require(old == 100, $"the first thread's calls: x{old}");
    pairCount = 200;
    story.Process(new[] { new SlotEvents(0, 200, new[] { Marker(2, 20), In(1, 1, 21), In(5, 2, 22), In(4, 3, 23), Out(4, 3, 24) }, 0, 2) },
        kinds, Named, generations: Generations(2));
    var next = story.CallTrees(kinds, new Dictionary<int, uint> { [0] = 200 }, Named, DateTime.UtcNow.ToFileTimeUtc(), 30)
        .Single().PerThread.Single(p => p.ThreadId == 200);
    long now = Under(next.Root, "Worker::loop", "Worker::hot")?.Count ?? -1;
    Require(now == 200, $"the next thread's own calls: x{now}");
}

// The runtime's shadow stack holds 4,096 calls: a recursion that deep overflowed the snapshot's stack.
static void DeepTree()
{
    const int Depth = 4096;
    var events = new List<RawEvent> { In(1, 1, 1) };
    for (int d = 2; d <= Depth; d++)
        events.Add(In(6, d, (ulong)d));
    for (int d = Depth; d >= 2; d--)
        events.Add(Out(6, d, (ulong)(2 * Depth - d)));
    Exception? failed = null;
    int deepest = 0;
    bool cut = false;
    var thread = new Thread(() =>
    {
        try
        {
            var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
            story.Process(new[] { new SlotEvents(0, 100, events.ToArray(), 0, 1) }, Kinds(), Named, generations: Generations(1));
            var tree = story.CallTrees(Kinds(), new Dictionary<int, uint> { [0] = 100 }, Named, DateTime.UtcNow.ToFileTimeUtc(), 3 * Depth).Single();
            var n = tree.Root;
            while (n.Calls.Count > 0)
            {
                n = n.Calls[0];
                deepest++;
            }
            cut = n.Truncated;
        }
        catch (Exception e) { failed = e; }
    }, 1024 * 1024);
    thread.Start();
    thread.Join();
    Require(failed == null, $"failed: {failed}");
    Require(deepest > 100 && deepest <= 260, $"tree depth {deepest}");
    Require(cut, "the deepest call kept is not marked cut off");
}

// The runtime counts the events it could not write (no memory for its ring): the reader adds them to the slot's lost
// events once, also in a read with no events.
static void BusyNotice()
{
    // MariaDB with one client: an update of 1 s, a pause of 2 s, nothing waits.
    var n = new LiveSession.DrainNumbers { UpdateEveryMs = LiveSession.UpdateEvery(1000, behind: false, 30_000_000), CallsPerSecond = 30_000_000 };
    Require(n.Overloaded(false), "new numbers every 3 s: no notice");
    string text = n.OverloadText();
    Require(text.Contains(30_000_000.ToString("N0")) && text.Contains("every 3 s") && text.Contains("reduce the program's load"), "the notice says: " + text);
    // Few calls, slow for its many functions: less load would change nothing (20 tiny queries a second were "too busy").
    Require(LiveSession.UpdateEvery(1000, behind: false, 20_000) == 0, "a quiet program: its updates count as too seldom");
    n.UpdateEveryMs = LiveSession.UpdateEvery(1000, behind: false, 3_000_000);
    Require(!n.Overloaded(false) && !n.Overloaded(true), "a quiet program gets the notice");
    // Quiet: looked at less often, but not much later than every 3 s; never more often than a busy one.
    Require(LiveSession.Pause(20, idle: false) == 40 && LiveSession.Pause(20, idle: true) == 160, "a small program's pauses");
    Require(LiveSession.Pause(700, idle: false) == 1400 && LiveSession.Pause(700, idle: true) == 3000, "a large program's pauses");
    Require(LiveSession.Pause(2000, idle: true) == 4000 && LiveSession.Pause(9000, idle: true) == 10_000, "a slow program's pauses");
    // Between the limits: it stays as it is, not on and off.
    n.UpdateEveryMs = 1_800;
    Require(!n.Overloaded(false) && n.Overloaded(true), "the notice comes and goes");
    n.UpdateEveryMs = 500;
    Require(!n.Overloaded(true), "fast again: the notice stays");
    // A few events wait for every other update: still the same text, not two in turns.
    n = new LiveSession.DrainNumbers { UpdateEveryMs = 6_000, BehindMs = 4_300, CallsPerSecond = 46_000_000, Waiting = 108_006, AnalysedPerSecond = 500_000, ReadPerSecond = 200_000 };
    Require(n.OverloadText().Contains("too busy") && n.OverloadText().Contains("every 6 s"), "two texts in turns: " + n.OverloadText());
    // Far behind: said as before, whatever the updates.
    n = new LiveSession.DrainNumbers { UpdateEveryMs = 3_000, BehindMs = 12_000, ReadPerSecond = 2_000_000 };
    Require(n.OverloadText().Contains("cannot keep up"), "behind: the notice does not say so");
}

static void FailedWrites()
{
    using var f = new Fixture();
    f.Append(Enter(1));
    f.Failed(2);
    var batch = f.Reader.ReadEvents().Single();
    Require(batch.Events.Length == 1 && batch.Lost == 2, $"with an event: {batch.Events.Length} events, {batch.Lost} lost");
    f.Failed(5);
    batch = f.Reader.ReadEvents().Single();
    Require(batch.Events.Length == 0 && batch.Lost == 3, $"none written since: {batch.Events.Length} events, {batch.Lost} lost");
    Require(f.Reader.ReadEvents().Count == 0, "the same failures counted again");
}

// No snapshot had generation 2 of slot 0 (it came and went, the slot's next thread is there now): its events were left
// out.
static void KindFromEvents()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.Process(new[] { new SlotEvents(0, 100, new[] { In(1, 1, 1), In(5, 2, 2), Out(5, 2, 3), Out(1, 1, 4) }, 0, 2) },
        new Dictionary<int, string>(), Named, generations: Generations(3));
    Require(story.UnknownKindEvents == 0, $"left out: {story.UnknownKindEvents}");
    var trees = story.CallTrees(new Dictionary<int, string>(), new Dictionary<int, uint>(), Named, DateTime.UtcNow.ToFileTimeUtc(), 10);
    Require(trees.Any(tr => tr.Thread.Contains("Worker::run")), $"trees: {string.Join(", ", trees.Select(tr => tr.Thread))}");
}

// A thread's first update saw only its thread_local's initializer (no kind yet): held, then in its tree with the next
// update's events. A thread that never ran more: counted apart, not as left out.
static void HeldStartup()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.Process(new[] { new SlotEvents(0, 100, new[] { In(7, 1, 1), Out(7, 1, 2) }, 0, 1) }, new Dictionary<int, string>(), Named, generations: Generations(1));
    story.Process(new[] { new SlotEvents(0, 100, new[] { In(1, 1, 3), In(5, 2, 4), Out(5, 2, 5) }, 0, 1) }, Kinds(), Named, generations: Generations(1));
    Require(story.UnknownKindEvents == 0 && story.StartupOnlyEvents == 0, $"left out {story.UnknownKindEvents}, start-up only {story.StartupOnlyEvents}");
    var other = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    for (int update = 0; update < 22; update++)
        other.Process(update == 0 ? new[] { new SlotEvents(0, 100, new[] { In(7, 1, 1), Out(7, 1, 2) }, 0, 1) } : Array.Empty<SlotEvents>(),
            new Dictionary<int, string>(), Named, generations: Generations(1));
    Require(other.UnknownKindEvents == 0 && other.StartupOnlyEvents == 2, $"only start-up: left out {other.UnknownKindEvents}, start-up only {other.StartupOnlyEvents}");
}

// The queue's room was checked before a read of all rings: a read now takes at most its budget.
static void ReadBudget()
{
    using var f = new Fixture();
    for (int i = 0; i < 6; i++)
        f.Append(i % 2 == 0 ? Enter(1, (ulong)(10 + i)) : Exit(1, (ulong)(10 + i)));
    var first = f.Reader.ReadEvents(4).Single();
    Require(first.Events.Length == 4 && first.Lost == 0, $"first read: {first.Events.Length} events, {first.Lost} lost");
    var rest = f.Reader.ReadEvents(4).Single();
    Require(rest.Events.Length == 2 && rest.Lost == 0 && rest.Events[0].Tsc == 14 && rest.Generation == first.Generation,
        $"second read: {rest.Events.Length} events from tsc {rest.Events.FirstOrDefault().Tsc}, {rest.Lost} lost, generation {rest.Generation}/{first.Generation}");
    Require(f.Reader.ReadEvents(4).Count == 0, "read again");
}

static void OperatorNames()
{
    foreach (var (name, plain, owner, method) in new[]
    {
        ("ns::A::operator<<", "ns::A::operator<<", "ns::A", "operator<<"),
        ("operator<<=", "operator<<=", null, "operator<<="),
        ("std::operator<<<std::char_traits<char> >", "std::operator<<", "std", "operator<<<std::char_traits<char> >"),
        ("ns::operator<<int>", "ns::operator<", "ns", "operator<<int>"),
        ("ns::operator<<-1>", "ns::operator<", "ns", "operator<<-1>"),
        ("ns::operator<<<lambda_1a2b> >", "ns::operator<", "ns", "operator<<<lambda_1a2b> >"),
        ("ns::operator<<<<lambda_1a2b> >", "ns::operator<<", "ns", "operator<<<<lambda_1a2b> >"),
        ("ns::operator<<<unnamed-type-g_x> >", "ns::operator<", "ns", "operator<<<unnamed-type-g_x> >"),
        ("ns::A<int>::operator<", "ns::A::operator<", "ns::A<int>", "operator<"),
        ("A::operator<=><int>", "A::operator<=>", "A", "operator<=><int>"),
        ("A::operator<=", "A::operator<=", "A", "operator<="),
        ("A::operator>>", "A::operator>>", "A", "operator>>"),
        ("A::operator->", "A::operator->", "A", "operator->"),
        ("A<int>::operator()<char>", "A::operator()", "A<int>", "operator()<char>"),
        ("ns::Call<&A::operator<<,int>::run", "ns::Call::run", "ns::Call<&A::operator<<,int>", "run"),
        ("ns::my_operator<int>::run", "ns::my_operator::run", "ns::my_operator<int>", "run"),
        ("operator_pool::run", "operator_pool::run", "operator_pool", "run"),
        ("A::operator bool", "A::operator bool", "A", "operator bool"),
    })
    {
        string without = FunctionInfo.WithoutTemplateArguments(name);
        FunctionInfo.SplitClass(name, out string? cls, out string m);
        if (without != plain || cls != owner || m != method)
            throw new InvalidOperationException($"{name}: '{without}', class '{cls}', method '{m}'");
    }
}

// The program ended while a thread took the slot: its last event and the failed ones are lost, once, however often the
// rings are read after it.
static void FailedAtTheEnd()
{
    using var f = new Fixture();
    f.FailedAt(0, 7);
    f.Append(Enter(1));
    f.Taking(true);
    ulong first = (ulong)f.Reader.ReadEvents().Sum(b => (long)b.Lost), lost = (ulong)f.Reader.TakeUnreadAsLost().Sum(b => (long)b.Lost);
    Require(first == 0 && lost == 8, $"{first} lost at the read, {lost} taken as lost, not 0 and 8");
    for (int again = 0; again < 3; again++)
    {
        lost = (ulong)f.Reader.ReadEvents().Concat(f.Reader.TakeUnreadAsLost()).Sum(b => (long)b.Lost);
        Require(lost == 0, $"read again after the end: {lost} more lost");
    }
}

static void FailedBeforeAttaching()
{
    using var f = new Fixture(recording: false);
    f.FailedAt(0, 7);
    f.Append(Enter(1));
    f.Reader.SetRecording(true);
    ulong lost = (ulong)f.Reader.ReadEvents().Sum(b => (long)b.Lost);
    Require(lost == 0, $"{lost} lost: those of before");
    f.FailedAt(0, 2);
    f.Append(Exit(1));
    lost = (ulong)f.Reader.ReadEvents().Sum(b => (long)b.Lost);
    Require(lost == 2, $"{lost} lost since, not 2");
    // A session that starts over in the same program.
    f.Reader.SetRecording(false);
    f.FailedAt(0, 6);
    f.Reader.SetRecording(true);
    lost = (ulong)f.Reader.ReadEvents().Sum(b => (long)b.Lost);
    Require(lost == 0, $"started over: {lost} lost again");
    // A program that records since its start, for a viewer that waited: those of before the first read are its losses.
    using var waited = new Fixture(recording: false);
    waited.RecordsAlready();
    waited.FailedAt(0, 7);
    waited.Append(Enter(1));
    waited.Reader.SetRecording(true);
    var batch = waited.Reader.ReadEvents().Single();
    Require(batch.Lost == 7 && batch.Events.Length == 1, $"since the start: {batch.Lost} lost, not 7; {batch.Events.Length} events");
}

// A signal in a ring that can't be read for over a second: the others' waits are decided without it. Read at last, it
// is too late for them: that is said. A ring that can be read again before that: nothing is missing.
static void ReadableAgain()
{
    foreach (bool tooLate in new[] { false, true })
    {
        using var f = new FairFixture();
        var story = new StoryBuilder(1000, Tsc.Now!.Value, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        var kinds = new Dictionary<int, string> { [0] = "Worker::run", [1] = "Worker::other" };
        var generations = new Dictionary<int, uint> { [0] = 1, [1] = 1 };
        FunctionInfo Os(ulong fn) => fn == 10 ? FunctionInfo.ForOs("SetEvent", OsKind.Signal) : fn == 20 ? FunctionInfo.ForOs("WaitForSingleObject", OsKind.Wait) : Named(fn);
        RawEvent Os1(ulong fn, bool exit) => new() { Tsc = Tsc.Now!.Value, Function = fn, Object = 555, DepthAndKind = 4 | (exit ? 1UL : 0) };
        void Update() => story.Process(f.Reader.ReadEvents(), kinds, Os, generations: generations, completeTo: f.Reader.CompleteTo, allReadTo: f.Reader.AllReadTo);
        f.Append(0, Enter(1, Tsc.Now!.Value)); f.Append(1, Enter(6, Tsc.Now!.Value));
        Update();
        f.Append(1, Os1(20, false));
        Thread.Sleep(1);
        f.Append(0, Os1(10, false)); f.Append(0, Os1(10, true));
        f.Append(1, Os1(20, true));
        f.Taking(0, true);
        Update();
        Require(f.Reader.AllReadTo == f.Reader.CompleteTo, "complete up to the same time at first");
        if (tooLate)
        {
            Thread.Sleep(1); // (a second is 1,000 ticks in the fixture)
            Update();
            Update();
            Require(f.Reader.AllReadTo < f.Reader.CompleteTo, "the ring that can't be read is not complete");
            Require(story.WakesTooLate == 0, "said before anything came too late");
        }
        f.Taking(0, false);
        Update();
        Update();
        Require(f.Reader.AllReadTo == f.Reader.CompleteTo, "all is read again");
        long links = story.CallTreeLinks(Os).Sum(l => l.Count);
        if (tooLate)
            Require(links == 0 && story.WakesTooLate == 1, $"read too late: {links} links, {story.WakesTooLate} said to be too late, not 1");
        else
            Require(links == 1 && story.WakesTooLate == 0, $"read in time: {links} links, {story.WakesTooLate} said to be too late");
    }
}

static void ReadUpTo()
{
    RawEvent At(ulong tsc) => Enter(1, tsc);
    using (var f = new Fixture())
    {
        ulong before = Tsc.Now!.Value;
        f.Append(At(Tsc.Now!.Value));
        f.Reader.ReadEvents();
        ulong whole = f.Reader.CompleteTo;
        Require(whole >= before && whole <= Tsc.Now!.Value, "a whole read is complete up to its start");
        f.Reader.ReadEvents();
        ulong idle = f.Reader.CompleteTo;
        Require(idle > whole, "a read without events is complete up to its start too");
        // Cut by the budget: up to the last event taken, until the rest is read.
        var times = Enumerable.Range(0, 4).Select(_ => Tsc.Now!.Value).ToArray();
        foreach (ulong t in times) f.Append(At(t));
        f.Reader.ReadEvents(2);
        Require(f.Reader.CompleteTo == times[1], $"cut after the second of 4: complete up to event {Array.IndexOf(times, f.Reader.CompleteTo) + 1}");
        f.Reader.ReadEvents(0);
        Require(f.Reader.CompleteTo == times[1], "a read without a budget reads nothing");
        f.Reader.ReadEvents(2);
        Require(f.Reader.CompleteTo > times[3], "all read again");
        // A slot being taken: not readable, up to the read before; for good: without it.
        ulong last = f.Reader.CompleteTo;
        f.Append(At(Tsc.Now!.Value));
        f.Taking(true);
        f.Reader.ReadEvents();
        Require(f.Reader.CompleteTo == last, "a slot that can't be read now is not complete");
        Thread.Sleep(1);
        f.Reader.ReadEvents();
        Require(f.Reader.CompleteTo > last, "a slot that can't be read for long holds up the others");
    }
    using (var f = new Fixture())
    {
        // An old thread's last events and the next thread's first ones in one read: the thread id read is the next one's.
        f.Append(Enter(1, 2)); f.Append(Exit(1, 3));
        f.Publish(2, 456, 4); f.Append(Marker(2, 5)); f.Append(Enter(2, 6));
        var read = f.Reader.ReadEvents().Single();
        Require(read.Generation == 1 && read.ThreadId == 456 && read.ThreadGeneration == 2,
            $"thread {read.ThreadId} said to be generation {read.ThreadGeneration}; the events begin with generation {read.Generation}");
    }
    using (var f = new FairFixture())
    {
        f.Append(0, At(Tsc.Now!.Value)); f.Append(0, At(Tsc.Now!.Value)); f.Append(1, At(Tsc.Now!.Value));
        f.Reader.ReadEvents(2);
        Require(f.Reader.CompleteTo == 1, "the second ring was never read: nothing is complete, and that is known");
    }
    using (var f = new FairFixture())
    {
        f.Reader.ReadEvents();
        ulong first = f.Reader.CompleteTo;
        f.Append(0, At(Tsc.Now!.Value)); f.Append(0, At(Tsc.Now!.Value)); f.Append(1, At(Tsc.Now!.Value));
        f.Reader.ReadEvents(2);
        Require(f.Reader.CompleteTo == first, "the budget ended before the second ring: it is complete up to the read before");
        f.Reader.ReadEvents(2);
        Require(f.Reader.CompleteTo > first, "both rings read");
    }
}

static void FailedRetryProbe()
{
    using var f = new Fixture();
    f.Append(Enter(1)); f.Failed(5); f.Taking(true);
    Require(f.Reader.ReadEvents().Count == 0, "mid-take read should retry");
    f.Taking(false);
    var batch = f.Reader.ReadEvents().Single();
    Require(batch.Lost == 5, $"failed writes lost during retry: expected 5, got {batch.Lost}");
}
static void MarkerBudgetProbe()
{
    using var f = new Fixture();
    f.Append(Enter(1)); f.Reader.ReadEvents();
    f.Append(Exit(1)); f.Publish(2, 456, 2); f.Append(Enter(2));
    var batch = f.Reader.ReadEvents(2).Single();
    Require(batch.Events.Length <= 2, $"budget 2 returned {batch.Events.Length} events (synthetic marker)");
}
// The main thread runs an initializer (7) that calls 6, the read starting inside it; then main (1). Its pairs say so.
static void MainThreadBeforeMain()
{
    long now = DateTime.UtcNow.ToFileTimeUtc();
    static BlockSnapshot Pairs(bool main) => new(0, 1, 1, 0, 0, new[] { (0ul, 7ul), (7ul, 6ul) }.Concat(main ? new[] { (0ul, 1ul) } : Array.Empty<(ulong, ulong)>())
        .Select(p => new SlotEdge(0, 123, new RawEdge { Caller = p.Item1, Callee = p.Item2, Count = 1 })).ToList(), new() { [0] = (123u, 1u) });
    foreach (ulong known in new ulong[] { 1, 0 })
    {
        var model = new LiveModel(1000, 1, (ulong)now) { MainThread = (123, known) };
        var symbols = new ProbeSymbols();
        var before = model.Update(Pairs(false), symbols, false, new[] { new SlotEvents(0, 123, new[] { In(6, 2, 2), Out(6, 2, 3) }, 0, 1) }, now, 10).Story;
        string kinds = string.Join(", ", before.CallTrees.Select(t => t.Thread));
        Require(kinds == (known != 0 ? "Worker::run" : ""), $"main {known}: before main it is '{kinds}'");
        Require(before.Starting.Thread == 123 && before.Starting.Kind == (known != 0 ? "Worker::run" : null), $"main {known}: starting {before.Starting}");
        var after = model.Update(Pairs(true), symbols, false, new[] { new SlotEvents(0, 123, new[] { Out(7, 1, 11), In(1, 1, 12), In(6, 2, 13), Out(6, 2, 14) }, 0, 1) }, now, 20).Story;
        Require(after.Starting.Thread == 0 && after.CallTrees.Single().Thread.Contains("Worker::run"), $"main {known}: main runs, starting {after.Starting}, kind {after.CallTrees.Single().Thread}");
        if (known != 0) // (else the probe's kind is a library thread's: a tree without an entry)
            Require(after.CallTrees.Single().Root.CallsBelow == 1, $"{after.CallTrees.Single().Root.CallsBelow} calls below main, it made 1");
        Require(after.UnknownKindEvents == 0, $"main {known}: {after.UnknownKindEvents} events left out");
    }
}
static void HeldOrderingProbe()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    var noKinds = new Dictionary<int, string>();
    story.Process(new[] { Batch(2, In(7,1,1), Out(7,1,2)) }, noKinds, Named, generations: Generations(3));
    story.Process(new[] { Batch(2, In(1,1,3), In(5,2,4)) }, noKinds, Named, generations: Generations(3));
    story.Process(new[] { Batch(2, Out(5,2,5), Out(1,1,6)) }, noKinds, Named, generations: Generations(3));
    var trees = story.CallTrees(noKinds, new(), Named, DateTime.UtcNow.ToFileTimeUtc(), 10);
    var tree = trees.Single(t => t.Thread.Contains("Worker::run"));
    var worker = tree.Root.Function == "Worker::run" ? tree.Root : tree.Root.Calls.Single(n => n.Function == "Worker::run");
    Require(worker.Returned, $"held startup replayed after worker enters: worker Returned={worker.Returned}, Count={worker.Count}");
}
static void StartupChildrenProbe()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    for (int i = 0; i < 22; i++)
        story.Process(i == 0 ? new[] { Batch(1, In(7,1,1), In(6,2,2), Out(6,2,3), Out(7,1,4)) } : Array.Empty<SlotEvents>(),
            new(), Named, generations: Generations());
    Require(story.UnknownKindEvents == 0 && story.StartupOnlyEvents == 4,
        $"initializer called a helper: left out {story.UnknownKindEvents}, startup {story.StartupOnlyEvents}");
}
static void SlotTruncationProbe()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc()) { RecordDepth = 4096, DetailThreads = new uint[] { 123 } };
    var events = new List<RawEvent> { In(1,1,1) };
    for (int d=2; d<=300; d++) events.Add(In(6,d,(ulong)d));
    story.Process(new[] { Batch(1, events.ToArray()) }, Kinds(), Named, generations: Generations());
    var tree = story.CallTrees(Kinds(), Generations(123), Named, DateTime.UtcNow.ToFileTimeUtc(), 400).Single();
    var merged = tree.Root; while(merged.Calls.Count > 0) merged=merged.Calls[0];
    var own = tree.PerThread.Single().Root; while(own.Calls.Count > 0) own=own.Calls[0];
    Require(merged.Truncated && own.Truncated, $"merged cut={merged.Truncated}; per-thread cut={own.Truncated}");
}
static void LatestEntryOrderProbe()
{
    long Make(bool reverse)
    {
        var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        story.IsMuted = f => f==4;
        story.PairOf = (kind,caller,callee) => callee==4 ? caller==5 ? (10UL,10UL) : (2UL,2UL) : (0UL,0UL);
        var late = new SlotEvents(0,123,new[] { In(1,1,1), In(3,2,1), In(5,3,2), In(4,4,3), Out(4,4,4), Out(5,3,100), Out(3,2,101) },0,1);
        var greet = new SlotEvents(1,124,new[] { In(1,1,1), In(2,2,7), In(5,3,8), In(4,4,9), Out(4,4,10), Out(5,3,15), Out(2,2,16) },0,1);
        var recent = new SlotEvents(2,125,new[] { In(1,1,1), In(6,2,20), In(4,3,21), Out(4,3,22), Out(6,2,23) },0,1);
        var early = new SlotEvents(3,126,new[] { In(1,1,1), In(6,2,1), In(4,3,2), Out(4,3,3), Out(6,2,4) },0,1);
        var kinds = Enumerable.Range(0,4).ToDictionary(i=>i,i=>"Worker::run");
        var gens = Enumerable.Range(0,4).ToDictionary(i=>i,i=>1u);
        story.Process(reverse ? new[] { late,greet,early,recent } : new[] { late,greet,recent,early }, kinds, Named, generations:gens);
        var root = story.CallTrees(kinds,Enumerable.Range(0,4).ToDictionary(i=>i,i=>(uint)(123+i)),Named,DateTime.UtcNow.ToFileTimeUtc(),110).Single().Root;
        return Under(root,"Worker::greet","Worker::loop")!.Calls.Single(n=>n.Function=="Worker::hot").Count;
    }
    long first=Make(false), second=Make(true);
    Require(first==second && first==1, $"same events, slot order AB gives greet x{first}; BA gives x{second}");
}
static void BudgetGenerationProbe()
{
    using var f = new Fixture();
    f.Append(Enter(1,1)); f.Append(Exit(1,2)); f.Append(Enter(1,3)); f.Append(Exit(1,4));
    f.Publish(2,456,4); f.Append(Marker(2,5)); f.Append(Enter(2,6));
    var first=f.Reader.ReadEvents(2).Single();
    Require(first.Generation == 1, $"first two intact generation-1 events got generation {first.Generation}");
}
static void FairnessProbe()
{
    using var f = new FairFixture();
    for(int i=0;i<6;i++) f.Append(0, Enter(1,(ulong)(i+1)));
    f.Append(1, Enter(2,1));
    int seenSecond=0;
    for(int i=0;i<100;i++)
    {
        seenSecond += f.Reader.ReadEvents(2).Count(b=>b.Slot==1);
        f.Append(0,Enter(1,(ulong)(7+i*2))); f.Append(0,Enter(1,(ulong)(8+i*2)));
    }
    Require(seenSecond>0, $"100 budgeted reads of busy slot 0: slot 1 read {seenSecond} times");
}

// Worker::run (called once) → loop ×3 → hot ×2 each; then hot is muted: only the pair table counts it (its calls below too).
static void CallsBelowSums()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc()); // 1,000 ticks a second
    var ids = new Dictionary<int, uint> { [0] = 123 };
    bool muted = false;
    ulong pair = 6;
    story.IsMuted = f => muted && f == 4;
    story.PairOf = (kind, caller, callee) => caller == 5 && callee == 4 ? (pair, pair) : (0, 0);
    ThreadCallTree Tree(ulong now) => story.CallTrees(Kinds(), ids, Named, DateTime.UtcNow.ToFileTimeUtc(), now).Single();
    static CallTreeNode Find(CallTreeNode n, string name) => All(n).First(x => x.Function == name);
    static IEnumerable<CallTreeNode> All(CallTreeNode n) => n.Calls.SelectMany(All).Prepend(n);
    var events = new List<RawEvent> { In(1, 1, 1) };
    ulong t = 1;
    for (int i = 0; i < 3; i++)
    {
        events.Add(In(5, 2, ++t));
        for (int j = 0; j < 2; j++) { events.Add(In(4, 3, ++t)); events.Add(Out(4, 3, ++t)); }
        events.Add(Out(5, 2, ++t));
    }
    story.Process(new[] { new SlotEvents(0, 123, events.ToArray(), 0, 1) }, Kinds(), Named, generations: Generations(1));
    var root = Tree(1000).Root;
    var run = Find(root, "Worker::run");
    var loop = Find(root, "Worker::loop");
    Require(run.CallsBelow == 9 && loop.CallsBelow == 6 && Find(root, "Worker::hot").CallsBelow == 0, $"below run {run.CallsBelow}, loop {loop.CallsBelow}");
    Require(run.BelowAgoMs > 900 && run.BelowAgoMs < 1000, $"the last call below run was {run.BelowAgoMs} ms ago");
    Require(run.BelowPerSecond > 0.7 && run.BelowPerSecond < 0.9, $"9 calls lately: {run.BelowPerSecond} a second");
    double later = Find(Tree(5000).Root, "Worker::run").BelowAgoMs; // nothing new: the kept tree with the times of now
    Require(later > 4900 && later < 5000, $"4 s later: {later} ms ago");
    // Muted: one more loop, its 1,000 calls of hot counted only.
    muted = true;
    Tree(5100);
    pair = 1006;
    story.Process(new[] { new SlotEvents(0, 123, new[] { In(5, 2, 6000), Out(5, 2, 6010) }, 0, 1) }, Kinds(), Named, generations: Generations(1));
    run = Find(Tree(6020).Root, "Worker::run");
    Require(run.CallsBelow == 1010, $"4 loops and 1,006 calls of hot: {run.CallsBelow}");
    Require(run.BelowAgoMs < 50 && run.BelowPerSecond > 90 && run.BelowPerSecond < 110, $"{run.BelowAgoMs} ms ago, {run.BelowPerSecond} a second");
    double quiet = Find(Tree(16020).Root, "Worker::run").BelowPerSecond;
    Require(quiet > 30 && quiet < 45, $"10 s later {quiet} a second");
}
static void MutedRenameProbe()
{
    var story=new StoryBuilder(1000,1,(ulong)DateTime.UtcNow.ToFileTimeUtc());
    ulong pairCount=100;
    story.IsMuted=f=>f==4; story.PairOf=(k,c,f)=>(0,0); story.SlotPairOf=(s,c,f)=>c==5 && f==4 ? (pairCount,pairCount):(0,0);
    story.DetailThreads=new uint[] {123};
    story.Process(new[] {Batch(1,In(1,1,1),In(5,2,2),In(4,3,3),Out(4,3,4))},Kinds(),Named,generations:Generations());
    var first=story.CallTrees(Kinds(),Generations(123),Named,DateTime.UtcNow.ToFileTimeUtc(),10).Single().PerThread.Single();
    Require(Under(first.Root,"Worker::loop","Worker::hot")!.Count==100,"first count wrong");
    pairCount=200;
    var renamed=Kinds("RenamedWorker::run");
    FunctionInfo Rename(ulong f)=>f==1?FunctionInfo.From(new FunctionSymbol(1,"checks","RenamedWorker::run","RenamedWorker",null,true),(_,_)=>null):Named(f);
    story.Process(new[] {Batch(1,In(1,1,20),In(5,2,21),In(4,3,22),Out(4,3,23))},renamed,Rename,generations:Generations());
    var next=story.CallTrees(renamed,Generations(123),Rename,DateTime.UtcNow.ToFileTimeUtc(),30).Single().PerThread.Single();
    long count=Under(next.Root,"Worker::loop","Worker::hot")!.Count;
    Require(count==200,$"kind rename retained slot's sharing baseline: expected 200, got {count}");
}
static void PendingAtEndProbe()
{
    var story=new StoryBuilder(1000,1,(ulong)DateTime.UtcNow.ToFileTimeUtc());
    story.Process(new[] {Batch(1, In(7,1,1),In(6,2,2),Out(6,2,3),Out(7,1,4))},new(),Named,generations:Generations());
    for(int i=0;i<3;i++) story.Process(Array.Empty<SlotEvents>(),new(),Named,generations:Generations());
    Require(story.HeldEvents==4,$"held while running: {story.HeldEvents}");
    story.FinishHeld(); // LiveSession, after the last updates of an ended program
    Require(story.HeldEvents==0 && story.UnknownKindEvents+story.StartupOnlyEvents==4,
        $"after the end: held={story.HeldEvents}, left out={story.UnknownKindEvents}, startup={story.StartupOnlyEvents}");
    // The thread ran nothing else: its calls are kept for "Static initialization".
    var init=story.StartupCalls(Named);
    Require(init.Count==1 && init[0].Function.Contains("t_log") && init[0].Count==1 && Math.Abs(init[0].AverageMs-3)<0.001 && init[0].Calls.Count==1 && init[0].Calls[0].Count==1,
        $"start-up calls: {string.Join(", ",init.Select(n=>$"{n.Function} x{n.Count} {n.AverageMs} ms, {n.Calls.Count} calls"))}");
}

// An initializer still running when its thread's events are given up (20 updates without a kind): its later calls and its return
// belong to it, also when the thread has a kind by then; what comes after it is the thread's.
static void LongStartupProbe()
{
    static string Text(IEnumerable<CallTreeNode> calls) => string.Join(", ", calls.Select(n => $"{n.Function} x{n.Count} {n.AverageMs} ms ({Text(n.Calls)})"));
    foreach (bool named in new[] { false, true })
    {
        var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        void Idle(int updates) { for (int i = 0; i < updates; i++) story.Process(Array.Empty<SlotEvents>(), new(), Named, generations: Generations()); }
        story.Process(new[] { Batch(1, In(7, 1, 10), In(2, 2, 20), Out(2, 2, 30)) }, new(), Named, generations: Generations());
        Idle(22);
        Require(Text(story.StartupCalls(Named)) == "dynamic initializer for 't_log' x1 NaN ms (Worker::greet x1 10 ms ())", $"given up: {Text(story.StartupCalls(Named))}");
        story.Process(new[] { Batch(1, In(3, 2, 5000), Out(3, 2, 5100)) }, new(), Named, generations: Generations());
        var rest = named ? new[] { Out(7, 1, 6010), In(1, 1, 6100), In(5, 2, 6110), Out(5, 2, 6120) } : new[] { Out(7, 1, 6010) };
        var kinds = named ? Kinds() : new Dictionary<int, string>();
        story.Process(new[] { Batch(1, rest) }, kinds, Named, generations: Generations());
        string text = Text(story.StartupCalls(Named));
        Require(text == "dynamic initializer for 't_log' x1 6000 ms (Worker::greet x1 10 ms (), Worker::late x1 100 ms ())", $"named {named}: {text}");
        Require(story.UnknownKindEvents == 0 && story.HeldEvents == 0, $"named {named}: {story.UnknownKindEvents} events left out, {story.HeldEvents} held");
        if (!named)
            continue;
        var tree = story.CallTrees(kinds, Generations(123), Named, DateTime.UtcNow.ToFileTimeUtc(), 6200).Single().Root;
        Require(tree.Function == "Worker::run" && Text(tree.Calls) == "Worker::loop x1 10 ms ()", $"the thread's own calls: {tree.Function} ({Text(tree.Calls)})");
    }
}

static void DeferredCloseProbe()
{
    using var f=new Fixture();
    var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
    var ctor=typeof(LiveSession).GetConstructor(flags,null,new[] {typeof(SharedBlock),typeof(ProgramClaim)},null)!;
    var session=(LiveSession)ctor.Invoke(new object[] {f.Reader,ProgramClaim.Open(f.Reader.Pid)});
    typeof(LiveSession).GetField("_stop",flags)!.SetValue(session,true);
    using var release=new ManualResetEventSlim(false);
    Exception? failed=null;
    var drain=new Thread(()=> { release.Wait(); try { typeof(LiveSession).GetMethod("Drain",flags)!.Invoke(session,null); } catch(Exception e) {failed=e;} });
    typeof(LiveSession).GetField("_drainer",flags)!.SetValue(session,drain);
    drain.Start();
    typeof(LiveSession).GetMethod("Close",flags)!.Invoke(session,null);
    using var next=SharedBlock.TryOpen(f.Reader.Pid)!;
    next.SetRecording(true,16);
    bool before=next.Recording;
    release.Set(); drain.Join();
    ((IDisposable)typeof(LiveSession).GetField("_claim",flags)!.GetValue(session)!).Dispose();
    Require(failed==null,"drainer failed: "+failed);
    Require(before && next.Recording,$"new attachment recording before old drain exits={before}; after={next.Recording}");
}

static void BudgetBoundaryMatrixProbe()
{
    for (int budget=1; budget<=20; budget++)
    foreach (bool finalMarker in new[] { false, true })
    {
        using var f = new Fixture(ringSize:128);
        ulong position=0, tsc=1;
        var expected = new List<(uint,ulong)>();
        for (uint generation=1; generation<=4; generation++)
        {
            if (generation>1)
            {
                f.Publish(generation, generation+123, position);
                if (generation<4 || finalMarker) { f.Append(Marker(generation,tsc++)); position++; }
            }
            for(int n=0;n<4;n++) { expected.Add((generation,tsc)); f.Append(Enter(generation,tsc++)); position++; }
        }
        var actual = new List<(uint,ulong)>();
        for(int attempt=0;attempt<100;attempt++)
        {
            var read=f.Reader.ReadEvents(budget);
            if(read.Count==0) break;
            Require(read.Sum(b=>b.Events.Length)<=budget, $"budget={budget}: read exceeded limit");
            foreach(var batch in read)
            {
                Require(batch.Lost==0,"static ring reported loss");
                uint generation=batch.Generation;
                foreach(var e in batch.Events)
                    if(e.IsNewThread) generation=(uint)e.Object;
                    else actual.Add((generation,e.Tsc));
            }
        }
        Require(actual.SequenceEqual(expected), $"budget={budget}, finalMarker={finalMarker}: identity or delivery differs");
    }
}

static void LookaheadOverwriteProbe()
{
    using var f = new Fixture(ringSize: 8192);
    for (int i=0; i<2000; i++) f.Append(Enter(1, (ulong)i+1));
    f.Publish(2,456,2000); f.Append(Marker(2,2001));
    for (int i=2001; i<4000; i++) f.Append(Enter(2,(ulong)i+1));
    f.Publish(3,789,4000); f.Append(Marker(3,4001));
    for (int i=4001; i<6000; i++) f.Append(Enter(3,(ulong)i+1));
    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    var raw = (RawView)typeof(SharedBlock).GetField("_events", flags)!.GetValue(f.Reader)!;
    var committed = (long[])typeof(RawView).GetField("_committed", flags)!.GetValue(raw)!;
    // A valid cache state: only the first page known. The first two events use that page;
    // lookahead must discover more pages, where its normal monitor gives a deterministic pause.
    Array.Clear(committed); committed[0] = 1;
    object gate = typeof(RawView).GetField("_lock", flags)!.GetValue(raw)!;
    List<SlotEvents>? read = null; Exception? failed = null;
    var reader = new Thread(() => { try { read = f.Reader.ReadEvents(2); } catch (Exception e) { failed=e; } });
    lock (gate)
    {
        reader.Start();
        Require(SpinWait.SpinUntil(() => (reader.ThreadState & ThreadState.WaitSleepJoin) != 0, 5000), "reader never reached lookahead pause");
        Require(f.Reader.EventsRead.Single().Value == 2, "pause was not after initial copy validation");
        // Real producer progression while the lookahead is paused: wrap past the old marker.
        for (int i=6000; i<10192; i++) f.Append(Enter(3,(ulong)i+1));
        f.Publish(4,999,10192); f.Append(Marker(4,10193));
    }
    reader.Join();
    Require(failed == null, $"reader failed: {failed}");
    var batch = read!.Single();
    // The message no longer reads Events[0] of an empty batch; an overwritten marker makes the
    // copied events lost (counted), not events of an unknown thread.
    Require(batch.Generation == 1 || batch.Events.Length == 0 && batch.Lost >= 2,
        $"copied generation-1 events ({batch.Events.Length}) returned as generation={batch.Generation}, lost={batch.Lost}");
}

static void MultiBatchHeldProbe()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    var noKinds = new Dictionary<int, string>();
    story.Process(new[] { Batch(2, In(7,1,1), Out(7,1,2)) }, noKinds, Named, generations: Generations(3));
    // TakeEvents concatenates several ring reads into one model update.
    story.Process(new[] { Batch(2, In(7,1,3), Out(7,1,4)), Batch(2, In(1,1,5), In(5,2,6)) },
        noKinds, Named, generations: Generations(3));
    int held = story.HeldEvents;
    story.Process(new[] { Batch(2, Out(5,2,7), Out(1,1,8)) }, noKinds, Named, generations: Generations(3));
    var tree = story.CallTrees(noKinds, new(), Named, DateTime.UtcNow.ToFileTimeUtc(), 10)
        .Single(t => t.Thread.Contains("Worker::run"));
    var worker = tree.Root.Function == "Worker::run" ? tree.Root : tree.Root.Calls.Single(n => n.Function == "Worker::run");
    Require(worker.Returned && held == 0, $"after kind-bearing update held={held}; completed worker Returned={worker.Returned}");
}

static void RecordingOwnerRaceProbe()
{
    // The flag and its owner change under one lock now, so "B wrote the flag, not yet
    // its owner" cannot be forced any more. Forced order instead: B's SetRecording(true) waits on the lock while the old
    // reader is disposed under it; afterwards B's recording must be on.
    using var f = new Fixture();
    using var next = SharedBlock.TryOpen(f.Reader.Pid)!;
    object owners = typeof(SharedBlock).GetField("s_recordingOwner", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
    Task<bool> enable;
    lock (owners)
    {
        enable = Task.Run(() => next.SetRecording(true));
        Thread.Sleep(200); // B waits on the lock
        f.CloseReader();   // the old reader (it switched recording on first) closes
    }
    Require(enable.GetAwaiter().GetResult() && next.Recording, $"SetRecording(true) completed successfully but Recording={next.Recording}");
    var old = SharedBlock.TryOpen(f.Reader.Pid)!;
    old.Dispose(); // a block that never switched recording on: not its owner
    Require(next.Recording, "a block that is not the owner switched recording off");
}

static void ReplayFinalProbe() => ReplaySettlementProbe(true);
static void ReplayStoppedProbe() => ReplaySettlementProbe(false);
static void ReplaySettlementProbe(bool exited)
{
    string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-core-checks");
    System.IO.Directory.CreateDirectory(folder);
    string path = System.IO.Path.Combine(folder, (exited ? "post-exit" : "stopped") + ".lvrec");
    long now = DateTime.UtcNow.ToFileTimeUtc();
    using var tap = new RecordTap(new ProbeSymbols(), null, _ => null);
    var header = new RecordingHeader { TscPerSecond = 1000, StartTsc = 1, StartFiletime = (ulong)now, RecordedAt = DateTime.UtcNow };
    var model = new LiveModel(1000, 1, (ulong)now);
    ModelSnapshot live;
    using (var writer = new RecordingWriter(path, header, tap))
    {
        var first = new[] { exited ? Batch(2, In(7,1,1), Out(7,1,2)) : Batch(2, In(7,1,1), In(6,2,2)) };
        var second = new[] { exited ? Batch(2, In(1,1,3), Out(1,1,4)) : Batch(2, Out(6,2,3), Out(7,1,4)) };
        var snapshot = Snapshot(generation: 3, thread: 0);
        foreach (var batch in new[] { first, second })
        {
            tap.BeginUpdate();
            writer.TakeEvents(batch);
            model.Update(snapshot, tap, exited, batch, now, batch.Last().Events.Last().Tsc);
            writer.WriteUpdate(tap, snapshot, exited, now, batch.Last().Events.Last().Tsc, 16, Array.Empty<string>(), null);
        }
        model.FinishHeld();
        live = model.Update(snapshot, tap, exited, Array.Empty<SlotEvents>(), now, 4);
    }
    using var replay = Replay.Load(path);
    var mid = replay.ShowAt(2); Console.WriteLine($"REPLAY exited={exited} midway startup={mid.Story.StartupOnlyEvents}, unknown={mid.Story.UnknownKindEvents}, held={mid.Story.HeldEvents}");
    var result = replay.ShowAt(replay.End); Console.WriteLine($"REPLAY final exited={exited}: live startup={live.Story.StartupOnlyEvents}, unknown={live.Story.UnknownKindEvents}; replay startup={result.Story.StartupOnlyEvents}, unknown={result.Story.UnknownKindEvents}, held={result.Story.HeldEvents}");
    Require(result.Story.HeldEvents == 0 && result.Story.UnknownKindEvents == live.Story.UnknownKindEvents && result.Story.StartupOnlyEvents == live.Story.StartupOnlyEvents,
        $"live: startup={live.Story.StartupOnlyEvents}, unknown={live.Story.UnknownKindEvents}; replay: startup={result.Story.StartupOnlyEvents}, unknown={result.Story.UnknownKindEvents}, held={result.Story.HeldEvents}");
}

static void LookaheadErasedMarkerHeaderProbe()
{
    using var f = new Fixture(ringSize: 8192);
    for (int i=0; i<2000; i++) f.Append(Enter(1, (ulong)i+1));
    f.Publish(2,456,2000); f.Append(Marker(2,2001));
    for (int i=2001; i<4000; i++) f.Append(Enter(2,(ulong)i+1));
    f.Publish(3,789,4000); f.Append(Marker(3,4001));
    for (int i=4001; i<6000; i++) f.Append(Enter(3,(ulong)i+1));
    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    var raw = (RawView)typeof(SharedBlock).GetField("_events", flags)!.GetValue(f.Reader)!;
    var committed = (long[])typeof(RawView).GetField("_committed", flags)!.GetValue(raw)!;
    // A valid cache state: only the first page known. The first two events use that page;
    // lookahead must discover more pages, where its normal monitor gives a deterministic pause.
    Array.Clear(committed); committed[0] = 1;
    object gate = typeof(RawView).GetField("_lock", flags)!.GetValue(raw)!;
    List<SlotEvents>? read = null; Exception? failed = null;
    var reader = new Thread(() => { try { read = f.Reader.ReadEvents(2); } catch (Exception e) { failed=e; } });
    lock (gate)
    {
        reader.Start();
        Require(SpinWait.SpinUntil(() => (reader.ThreadState & ThreadState.WaitSleepJoin) != 0, 5000), "reader never reached lookahead pause");
        Require(f.Reader.EventsRead.Single().Value == 2, "pause was not after initial copy validation");
        // Real producer progression while the lookahead is paused: wrap past the old marker.
        for (int i=6000; i<10192; i++) f.Append(Enter(3,(ulong)i+1));
        f.Append(Enter(3,10193));
    }
    reader.Join();
    Require(failed == null, $"reader failed: {failed}");
    var batch = read!.Single();
    // The message no longer reads Events[0] of an empty batch; an overwritten marker makes the
    // copied events lost (counted), not events of an unknown thread.
    Require(batch.Generation == 1 || batch.Events.Length == 0 && batch.Lost >= 2,
        $"copied generation-1 events ({batch.Events.Length}) returned as generation={batch.Generation}, lost={batch.Lost}");
}

static void LookaheadErasedMarkerRingProbe()
{
    using var f = new Fixture(ringSize: 8192);
    for (int i=0; i<2000; i++) f.Append(Enter(1, (ulong)i+1));
    f.Publish(2,456,2000); f.Append(Marker(2,2001));
    for (int i=2001; i<4000; i++) f.Append(Enter(2,(ulong)i+1));
    f.Publish(3,789,4000); f.Append(Marker(3,4001));
    for (int i=4001; i<5000; i++) f.Append(Enter(3,(ulong)i+1)); f.Publish(4,999,5000); f.Append(Marker(4,5001)); for (int i=5001; i<6000; i++) f.Append(Enter(4,(ulong)i+1));
    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    var raw = (RawView)typeof(SharedBlock).GetField("_events", flags)!.GetValue(f.Reader)!;
    var committed = (long[])typeof(RawView).GetField("_committed", flags)!.GetValue(raw)!;
    // A valid cache state: only the first page known. The first two events use that page;
    // lookahead must discover more pages, where its normal monitor gives a deterministic pause.
    Array.Clear(committed); committed[0] = 1;
    object gate = typeof(RawView).GetField("_lock", flags)!.GetValue(raw)!;
    List<SlotEvents>? read = null; Exception? failed = null;
    var reader = new Thread(() => { try { read = f.Reader.ReadEvents(2); } catch (Exception e) { failed=e; } });
    lock (gate)
    {
        reader.Start();
        Require(SpinWait.SpinUntil(() => (reader.ThreadState & ThreadState.WaitSleepJoin) != 0, 5000), "reader never reached lookahead pause");
        Require(f.Reader.EventsRead.Single().Value == 2, "pause was not after initial copy validation");
        // Real producer progression while the lookahead is paused: wrap past the old marker.
        for (int i=6000; i<10192; i++) f.Append(Enter(4,(ulong)i+1));
        f.Append(Enter(4,10193));
    }
    reader.Join();
    Require(failed == null, $"reader failed: {failed}");
    var batch = read!.Single();
    // The message no longer reads Events[0] of an empty batch; an overwritten marker makes the
    // copied events lost (counted), not events of an unknown thread.
    Require(batch.Generation == 1 || batch.Events.Length == 0 && batch.Lost >= 2,
        $"copied generation-1 events ({batch.Events.Length}) returned as generation={batch.Generation}, lost={batch.Lost}");
}

static void GapHeldProbe()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    var noKinds = new Dictionary<int, string>();
    story.Process(new[] { Batch(2, In(7,1,1), Out(7,1,2)) }, noKinds, Named, generations: Generations(3));
    // TakeEvents concatenates several ring reads into one model update.
    story.Process(new[] { new SlotEvents(0, 123, new[] { In(7,1,3), Out(7,1,4) }, 1, 2), Batch(2, In(1,1,5), In(5,2,6)) },
        noKinds, Named, generations: Generations(3));
    int held = story.HeldEvents;
    story.Process(new[] { Batch(2, Out(5,2,7), Out(1,1,8)) }, noKinds, Named, generations: Generations(3));
    var tree = story.CallTrees(noKinds, new(), Named, DateTime.UtcNow.ToFileTimeUtc(), 10)
        .Single(t => t.Thread.Contains("Worker::run"));
    var worker = tree.Root.Function == "Worker::run" ? tree.Root : tree.Root.Calls.Single(n => n.Function == "Worker::run");
    Require(worker.Returned && held == 0, $"after kind-bearing update held={held}; completed worker Returned={worker.Returned}");
}

static void NewlyHeldMultiBatchProbe()
{
    var story = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
    var noKinds = new Dictionary<int, string>();
    // No previous update: the prefix becomes held in the first batch below.
    // TakeEvents concatenates several ring reads into one model update.
    story.Process(new[] { Batch(2, In(7,1,3), Out(7,1,4)), Batch(2, In(1,1,5), In(5,2,6)) },
        noKinds, Named, generations: Generations(3));
    int held = story.HeldEvents;
    story.Process(new[] { Batch(2, Out(5,2,7), Out(1,1,8)) }, noKinds, Named, generations: Generations(3));
    var tree = story.CallTrees(noKinds, new(), Named, DateTime.UtcNow.ToFileTimeUtc(), 10)
        .Single(t => t.Thread.Contains("Worker::run"));
    var worker = tree.Root.Function == "Worker::run" ? tree.Root : tree.Root.Calls.Single(n => n.Function == "Worker::run");
    Require(worker.Returned && held == 0, $"after kind-bearing update held={held}; completed worker Returned={worker.Returned}");
}

delegate void PoolCallback(IntPtr instance, IntPtr context);

sealed class ProbeSymbols : ISymbols
{
    public FunctionSymbol Resolve(ulong fn) => new(fn, "checks", fn switch { 7 => "`dynamic initializer for 't_log''", 6 => "Worker::other", _ => "Worker::run" }, "Worker", null, true, offset: fn);
    public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules() => Array.Empty<(ulong, ulong)>();
    public IReadOnlyList<string> ModuleOrder => Array.Empty<string>();
    public string? ClassOfFunction(string module, string name) => null;
    public string Distinction(FunctionSymbol symbol, FunctionSymbol other) => "";
}

// A plugin at 0x1000: another function at the same address after Rebuild.
sealed class RebuiltDll : ISymbols
{
    uint build = 1;
    bool changed;
    public void Rebuild() => (build, changed) = (2, true);
    public FunctionSymbol Resolve(ulong fn) => fn < 0x1000
        ? new(fn, "app", "Worker::run", "Worker", "c:\\app\\worker.cpp", true, false, fn)
        : new(fn, "plugin", build == 1 ? "Worker::start" : "Worker::stop", "Worker", "c:\\app\\plugin.cpp", true, false, fn) { ModuleStamp = build };
    public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules()
    {
        bool now = changed;
        changed = false;
        return now ? new[] { (0x1000ul, 0x2000ul) } : Array.Empty<(ulong, ulong)>();
    }
    public IReadOnlyList<string> ModuleOrder => Array.Empty<string>();
    public string? ClassOfFunction(string module, string name) => null;
    public string Distinction(FunctionSymbol symbol, FunctionSymbol other) => "";
}
// main (1), a plugin's function (2) and two functions of one name in two modules (3, 4).
sealed class TwoWorkers : ISymbols
{
    public FunctionSymbol Resolve(ulong fn) => new(fn, fn == 4 ? "other" : "app", fn switch { 1 => "main", 2 => "Plugin::work", _ => "Worker::run" },
        fn switch { 1 => null, 2 => "Plugin", _ => "Worker" }, "c:\\app\\a.cpp", true, false, fn);
    public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules() => Array.Empty<(ulong, ulong)>();
    public IReadOnlyList<string> ModuleOrder => Array.Empty<string>();
    public string? ClassOfFunction(string module, string name) => null;
    public string Distinction(FunctionSymbol symbol, FunctionSymbol other) => $" [{symbol.Module}]";
}
sealed class BlockSymbols : ISymbols
{
    static readonly (string Name, int Line)[] s_functions =
    {
        ("`weigh<int>'::`1'::catch$0", 10), ("`weigh<int>'::`1'::catch$1", 12), ("`weigh<double>'::`1'::catch$0", 10), ("`weigh<double>'::`1'::catch$1", 12),
        ("`both'::`1'::catch$0", 20), ("`both'::`1'::catch$1", 20), ("`pair'::<lambda_line_30>::operator()", 30), ("`pair'::<lambda_line_30>::operator()", 30),
        ("`load'::`1'::catch$0", 40), ("`load'::`1'::catch$0", 40),
    };
    public static int Count => s_functions.Length;
    public FunctionSymbol Resolve(ulong fn) => fn < 0x1000
        ? new(fn, "app", "main", null, "c:\\app\\main.cpp", true, false, fn) { ModuleBase = 1, SourceLine = 1 }
        : new(fn, "app", s_functions[fn - 0x1000].Name, null, "c:\\app\\main.cpp", true, false, fn) { ModuleBase = 1, SourceLine = s_functions[fn - 0x1000].Line, CompilerName = s_functions[fn - 0x1000].Name + (s_functions[fn - 0x1000].Line == 30 ? fn : 0) };
    public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules() => Array.Empty<(ulong, ulong)>();
    public IReadOnlyList<string> ModuleOrder => Array.Empty<string>();
    public string? ClassOfFunction(string module, string name) => null;
    public string Distinction(FunctionSymbol symbol, FunctionSymbol other) => "";
}
sealed class StartsOnly : IOsState
{
    public readonly Dictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> Starts = new();
    public IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> Apis { get; } = new Dictionary<ulong, (OsKind, string)>();
    public IReadOnlyDictionary<ulong, OsHandle> Handles { get; } = new Dictionary<ulong, OsHandle>();
    public (bool Known, OsHandle? Handle) HandleAt(ulong handle, ulong tsc) => (false, null);
    public bool IsMuted(ulong function) => false;
    public bool IsSignal(ulong api) => false;
    public int MutedCount => 0;
    public int MutedMax => 512;
    public LockOwners ReadLockOwners(IReadOnlyCollection<ulong> sections) => new(new Dictionary<ulong, uint>(), 0, 0);
    public IReadOnlyDictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> ReadThreadStarts() => Starts;
}

// Notes what is asked after the program's files were closed.
sealed class ClosingSymbols : ISymbols
{
    public bool Closed;
    public int Asked;
    public readonly List<string> Late = new();
    readonly HashSet<ulong> named = new();
    void Note(string what)
    {
        Asked++;
        if (Closed)
            Late.Add(what);
    }
    public FunctionSymbol Resolve(ulong fn)
    {
        if (named.Add(fn))
            Note("the name of " + fn);
        return new(fn, "checks", fn switch { 22 => "`Reader::start'::`2'::<lambda_1>::operator()", >= 20 => "Reader::read", _ => "Worker::run" },
            "Worker", "c:\\app\\worker.cpp", true, false, fn);
    }
    public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules() => Array.Empty<(ulong, ulong)>();
    public IReadOnlyList<string> ModuleOrder => Array.Empty<string>();
    public string? ClassOfFunction(string module, string name) { Note("the class of " + name); return null; }
    public string Distinction(FunctionSymbol symbol, FunctionSymbol other) { Note("the overload " + symbol.Offset); return "(" + symbol.Offset + ")"; }
}

sealed class FairFixture : IDisposable
{
    readonly MemoryMappedFile file, eventsFile;
    readonly MemoryMappedViewAccessor view, events;
    readonly ulong[] written=new ulong[2];
    const int Ring=8, SlotSize=BlockLayout.SlotHeaderSize+4*BlockLayout.EdgeSize;
    public SharedBlock Reader { get; }
    public FairFixture()
    {
        int pid=1_100_000_000+Environment.ProcessId;
        file=MemoryMappedFile.CreateNew(BlockLayout.MappingName(pid), BlockLayout.HeaderSize+2*SlotSize);
        eventsFile=MemoryMappedFile.CreateNew(BlockLayout.EventsMappingName(pid),2*Ring*BlockLayout.EventSize);
        view=file.CreateViewAccessor(); events=eventsFile.CreateViewAccessor();
        view.Write(0,BlockLayout.Magic); view.Write(BlockLayout.VersionOffset,BlockLayout.Version);
        view.Write(BlockLayout.MaxThreads,2u); view.Write(BlockLayout.ThreadCount,2u); view.Write(BlockLayout.TableSize,4u);
        view.Write(BlockLayout.EventRingSize,(uint)Ring); view.Write(BlockLayout.TscPerSecond,1000UL); view.Write(BlockLayout.StartTsc,1UL);
        view.Write(BlockLayout.RecordEvents,16u);
        for(int s=0;s<2;s++) { view.Write(BlockLayout.HeaderSize+s*SlotSize+BlockLayout.SlotThreadId,(uint)(123+s)); view.Write(BlockLayout.HeaderSize+s*SlotSize+BlockLayout.SlotGeneration,1u); }
        Reader=SharedBlock.TryOpen(pid)!; Reader.SetRecording(true);
    }
    public void Taking(int s, bool on) { view.Write(BlockLayout.HeaderSize+s*SlotSize+BlockLayout.SlotTaking, on?1u:0u); Thread.MemoryBarrier(); }
    public void Append(int s,RawEvent e)
    {
        events.Write((s*Ring+(long)(written[s]%Ring))*BlockLayout.EventSize,ref e);
        view.Write(BlockLayout.HeaderSize+s*SlotSize+BlockLayout.SlotEventsWritten,++written[s]);
    }
    public void Dispose() { Reader.Dispose(); events.Dispose(); view.Dispose(); eventsFile.Dispose(); file.Dispose(); }
}

sealed class Fixture : IDisposable
{
    static int nextPid = 1_000_000_000 + Environment.ProcessId * 100;
    readonly MemoryMappedFile file, eventFile;
    readonly MemoryMappedViewAccessor view, events;
    readonly int tableSize;
    bool readerClosed;
    public void CloseReader() { if (!readerClosed) { readerClosed=true; Reader.Dispose(); } }
    ulong written;
    const long Slot = BlockLayout.HeaderSize;
    readonly int Ring;
    public SharedBlock Reader { get; }

    public Fixture(int tableSize = 4, int ringSize = 8, bool recording = true) // recording: since the program's start
    {
        this.tableSize = tableSize; Ring = ringSize;
        int pid = Interlocked.Increment(ref nextPid);
        file = MemoryMappedFile.CreateNew(BlockLayout.MappingName(pid), Slot + BlockLayout.SlotHeaderSize + tableSize * BlockLayout.EdgeSize);
        eventFile = MemoryMappedFile.CreateNew(BlockLayout.EventsMappingName(pid), Ring * BlockLayout.EventSize);
        view = file.CreateViewAccessor(); events = eventFile.CreateViewAccessor();
        view.Write(0, BlockLayout.Magic); view.Write(BlockLayout.VersionOffset, BlockLayout.Version);
        view.Write(BlockLayout.MaxThreads, 1u); view.Write(BlockLayout.ThreadCount, 1u);
        view.Write(BlockLayout.TableSize, (uint)tableSize); view.Write(BlockLayout.EventRingSize, (uint)Ring);
        view.Write(BlockLayout.TscPerSecond, 1000UL); view.Write(BlockLayout.StartTsc, 1UL);
        view.Write(BlockLayout.StartFiletime, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        view.Write(BlockLayout.RecordEvents, recording ? 16u : 0u);
        Publish(1, 123, 0);
        Reader = SharedBlock.TryOpen(pid) ?? throw new InvalidOperationException("fixture mapping did not open");
        if (recording)
            RequireRecording(Reader.SetRecording(true));
    }
    static void RequireRecording(bool on) { if (!on) throw new InvalidOperationException("fixture recording failed"); }
    public void RecordsAlready() => view.Write(BlockLayout.RecordEvents, 16u);
    public void Taking(bool on) { view.Write(Slot + BlockLayout.SlotTaking, on ? 1u : 0u); Thread.MemoryBarrier(); }
    public void Publish(uint generation, uint thread, ulong start)
    {
        Taking(true);
        view.Write(Slot + BlockLayout.SlotThreadId, thread);
        view.Write(Slot + BlockLayout.SlotGenerationStart, start);
        view.Write(Slot + BlockLayout.SlotGeneration, generation);
        Taking(false);
    }
    public void End() => view.Write(Slot + BlockLayout.SlotThreadId, 0u);
    ulong failed;
    /// <summary>As the runtime: the place first, then its count.</summary>
    public void FailedAt(ulong position, ulong count = 1)
    {
        long word = Slot + BlockLayout.SlotEventsFailedAt + (long)(position / BlockLayout.RingCommitEvents / 64) * 8;
        view.Write(word, view.ReadUInt64(word) | 1UL << (int)(position / BlockLayout.RingCommitEvents % 64));
        view.Write(Slot + BlockLayout.SlotEventsFailed, failed += count);
    }
    public void Failed(ulong count) => view.Write(Slot + BlockLayout.SlotEventsFailed, count);
    public void Pair(ulong function, ulong count, bool fillTable = false)
    {
        int n = fillTable ? tableSize : 1;
        var edge = new RawEdge { Callee = function, Count = count };
        for (int i = 0; i < n; i++) view.Write(Slot + BlockLayout.SlotHeaderSize + i * BlockLayout.EdgeSize, ref edge);
        view.Write(Slot + BlockLayout.SlotPairs, (uint)n);
    }
    public void Append(RawEvent e)
    {
        events.Write((long)(written % (ulong)Ring) * BlockLayout.EventSize, ref e);
        view.Write(Slot + BlockLayout.SlotEventsWritten, ++written);
    }
    public void Dispose()
    {
        CloseReader(); events.Dispose(); view.Dispose(); eventFile.Dispose(); file.Dispose();
    }
}

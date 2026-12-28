// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// The runtime and the viewer's reader together, without the window: a program with ThreadInsight hooks does what it does
// without them, and stands still at its start only for a viewer that takes it. Needs the test programs (tests/kinds)
// built into build\kinds, with the current build\integration\ThreadInsightRuntime.dll next to them; no viewer may be waiting meanwhile.
//
//   dotnet run --project tests/start-checks/StartChecks.csproj [build folder]
using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using ThreadInsight.Core;

if (args.Length == 2 && args[0] == "--second-viewer")
    return SecondViewer(int.Parse(args[1]));
if (args.Length == 2 && args[0] == "--crashing-viewer") // takes the program; to be killed
{
    using var held = ProgramClaim.TryTake(int.Parse(args[1]));
    Console.WriteLine(held != null ? "has it" : "does not have it");
    Console.ReadLine();
    return 0;
}
// The repository: the first folder above this program with src\ThreadInsight.Runtime in it (it runs from build\bin\StartChecks\...).
string root = AppContext.BaseDirectory;
while (!Directory.Exists(Path.Combine(root, "src", "ThreadInsight.Runtime")))
    root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root)) ?? throw new DirectoryNotFoundException("no src\\ThreadInsight.Runtime above " + AppContext.BaseDirectory);
string bin = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(root, @"build\kinds\Debug"));
if (EventWaitHandle.TryOpenExisting(SharedBlock.WaitingViewerEvent, out _))
{
    Console.WriteLine("A viewer is waiting for the next program: stop that first.");
    return 2;
}
string runtime = Path.Combine(root, @"build\integration\ThreadInsightRuntime.dll");
if (!File.ReadAllBytes(runtime).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(bin, "ThreadInsightRuntime.dll"))))
{
    Console.WriteLine($"Not the current ThreadInsightRuntime.dll in {bin}: copy {runtime} there first.");
    return 2;
}

int failures = 0;
void Check(string name, Func<string?> run)
{
    string? problem;
    try { problem = run(); }
    catch (Exception e) { problem = e.ToString(); }
    if (problem != null)
        failures++;
    Console.WriteLine($"{(problem == null ? "PASS" : "FAIL")}  {name}{(problem == null ? "" : ": " + problem)}");
}

Process Start(string name)
{
    var p = Process.Start(new ProcessStartInfo(Path.Combine(bin, name + ".exe")) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WorkingDirectory = bin })!;
    p.OutputDataReceived += (_, e) => { if (e.Data?.StartsWith("FAILED") == true) lock (p) Console.WriteLine("      " + e.Data); };
    p.BeginOutputReadLine();
    return p;
}
double Ran(Process p) // seconds, from its start to its end
{
    if (!p.WaitForExit(60_000))
    {
        End(p);
        throw new TimeoutException("a program did not end in 60 s");
    }
    return (p.ExitTime - p.StartTime).TotalSeconds;
}
string? Between(double seconds, double least, double most, string what = "it") =>
    seconds >= least && seconds <= most ? null : $"{what} ran {seconds:0.0} s, not {least:0.0} to {most:0.0} s";
(int Pid, ProgramClaim Taken) Take(ProgramWait wait)
{
    for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 10; Thread.Sleep(50))
        if (wait.Look(out int pid, out var taken))
            return (pid, taken!);
    throw new TimeoutException("no program seen");
}

const string Short = "deepshort"; // runs a few ms
Check("sockets and locks do what they do without the hooks", () =>
{
    using var p = Start("harmless");
    if (!p.WaitForExit(120_000))
    {
        p.Kill();
        return "it did not end";
    }
    return p.ExitCode == 0 ? null : $"exit code 0x{p.ExitCode:X}";
});
Check("DLLs with a hidden, erased or short header (copy protection): the program runs on, also without a caught exception", () =>
{
    using var p = Start("oddheaders");
    if (!p.WaitForExit(30_000))
    {
        p.Kill();
        return "it did not end";
    }
    return p.ExitCode == 0 ? null : $"exit code 0x{p.ExitCode:X}";
});
Check("no viewer: a program does not wait", () => { using var p = Start(Short); return Between(Ran(p), 0, 2); });
Check("two programs started while the viewer waits: one is taken and read, the other goes on at once", () =>
{
    using var wait = new ProgramWait();
    using var a = StartWaiting();
    using var b = StartWaiting();
    var (pid, taken) = Take(wait);
    using (taken) // (nothing in it any more once the session has it)
    {
        var (first, other) = pid == a.Id ? (a, b) : (b, a);
        if (!other.WaitForExit(2000))
            return "the other one did not go on";
        Thread.Sleep(7000); // longer than a program waits that nobody took (5 s): the one taken still waits
        if (!SharedBlock.WaitsForViewer(first.Id))
            return "the one taken did not wait for its reader";
        using var session = LiveSession.TryStart(pid, out _, claim: taken)!;
        session.RecordEvents = true;
        return first.WaitForExit(10_000) ? null : "the one taken did not go on";
    }
});
// A program that stands at its first call for a viewer.
Process StartWaiting()
{
    var p = Start(Short);
    for (var clock = Stopwatch.StartNew(); !SharedBlock.WaitsForViewer(p.Id); Thread.Sleep(5))
        if (clock.Elapsed.TotalSeconds > 4)
            throw new TimeoutException("a program did not wait for the viewer");
    return p;
}
Check("two viewers: the second takes the second program, the first does not let it go on", () =>
{
    using var first = new ProgramWait();
    using var a = StartWaiting();
    using var second = new ProgramWait(); // knows a
    using var b = StartWaiting();
    var (pidB, takenB) = Take(second);
    using (takenB)
    {
        var (pidA, takenA) = Take(first);
        using (takenA)
        {
            if (pidA != a.Id || pidB != b.Id)
                return "not the first program for the first viewer, the second for the second";
            Thread.Sleep(3000); // longer than a program waits that nobody took
            if (!SharedBlock.WaitsForViewer(a.Id) || !SharedBlock.WaitsForViewer(b.Id))
                return $"went on before its viewer read it: {(SharedBlock.WaitsForViewer(a.Id) ? "the second" : "the first")}";
        }
    }
    return a.WaitForExit(2000) && b.WaitForExit(2000) ? null : "they did not go on when the viewers were gone";
});
Check("two viewers that waited before two programs started: each takes one, a third program goes on", () =>
{
    using var first = new ProgramWait();
    using var second = new ProgramWait();
    using var a = StartWaiting();
    using var b = StartWaiting();
    using var c = StartWaiting();
    var (pid1, taken1) = Take(first);
    using (taken1)
    {
        if (!SharedBlock.WaitsForViewer(b.Id) || !SharedBlock.WaitsForViewer(c.Id))
            return "the first viewer let a program go on that the second could take";
        var (pid2, taken2) = Take(second);
        using (taken2)
        {
            if (pid1 != a.Id || pid2 != b.Id)
                return pid1 == pid2 ? "both took the same program" : "not the programs in the order they started";
            if (!c.WaitForExit(1000))
                return "the third program did not go on";
            if (!SharedBlock.WaitsForViewer(a.Id) || !SharedBlock.WaitsForViewer(b.Id))
                return "a taken program went on before its viewer read it";
        }
    }
    return a.WaitForExit(2000) && b.WaitForExit(2000) ? null : "they did not go on when the viewers were gone";
});
Check("a viewer begins to wait when another one has decided to let a program go on: it does not get that one", () =>
{
    using var first = new ProgramWait();
    var known = ProgramWait.Programs(); // the second viewer's list; it stands still before it begins to wait
    using var a = StartWaiting();
    using var b = StartWaiting();
    ProgramWait? second = null;
    ProgramClaim? claim = null;
    int pid = 0;
    ProgramClaim.BeforeRelease = () =>
    {
        second = new ProgramWait(known);
        second.Look(out pid, out claim);
    };
    try
    {
        var (_, taken) = Take(first);
        using (taken)
        {
            if (second == null)
                return "the first viewer let nothing go on";
            bool on = b.WaitForExit(1000); // (told to go on, it needs a moment)
            return claim != null && on ? "the second viewer's program went on before it read it"
                : claim == null && !on ? "the other program did not go on" : null;
        }
    }
    finally
    {
        ProgramClaim.BeforeRelease = null;
        second?.Dispose();
        claim?.Dispose();
    }
});
Check("only the viewer that has a program lets it go on", () =>
{
    using var wait = new ProgramWait();
    using var p = StartWaiting();
    var (pid, taken) = Take(wait);
    using (taken)
    {
        ProgramClaim.Release(pid);
        using (var byHand = ProgramClaim.Open(pid))
            byHand.LetGoOn();
        if (ProgramClaim.TryTake(pid) != null)
            return "it was taken twice";
        if (p.WaitForExit(500))
            return "another one let it go on";
        taken.LetGoOn();
        return p.WaitForExit(1000) ? null : "it did not go on";
    }
});
Check("a program this viewer can't read is left to another viewer that waits, else it goes on", () =>
{
    void Layout(Process p, uint version)
    {
        using var file = MemoryMappedFile.OpenExisting(BlockLayout.MappingName(p.Id), MemoryMappedFileRights.ReadWrite);
        using var header = file.CreateViewAccessor(0, BlockLayout.HeaderSize);
        header.Write(BlockLayout.VersionOffset, version);
    }
    using var first = new ProgramWait();
    using var second = new ProgramWait();
    using var a = StartWaiting();
    Layout(a, 99); // as the first viewer sees it
    if (first.Look(out _, out _))
        return "it took a program it can't read";
    Thread.Sleep(200);
    if (!SharedBlock.WaitsForViewer(a.Id))
        return "it let a program go on that another viewer may read";
    Layout(a, BlockLayout.Version);
    var (pid, taken) = Take(second);
    using (taken)
        if (pid != a.Id || !SharedBlock.WaitsForViewer(a.Id))
            return "the other viewer did not get it";
    if (!a.WaitForExit(2000)) // the first viewer could read it now
        return "it did not go on when its viewer was gone";
    using var b = StartWaiting();
    Layout(b, 99);
    using var c = StartWaiting();
    var (pidC, takenC) = Take(first);
    using (takenC)
        return pidC != c.Id ? "not the program it can read" : b.WaitForExit(1000) ? null : "the one nobody can read did not go on";
});
Check("detached while the session has not begun: the program goes on at once, and the next viewer gets it, however long the one before ends", () =>
{
    using var wait = new ProgramWait();
    using var p = Start("pingpong"); // runs on
    using var next = Viewer("--second-viewer", p);
    try
    {
        var (pid, taken) = Take(wait);
        var gate = Hidden("DbgHelpGate").GetValue(null)!;
        Task<string?> reads;
        lock (gate) // the session's thread stands here, as after a long symbol load of the session before
        {
            var session = LiveSession.TryStart(pid, out _, claim: taken)!;
            session.RecordEvents = true;
            if (!SharedBlock.WaitsForViewer(pid))
                return "it did not wait for its reader";
            var clock = Stopwatch.StartNew();
            var waits = Task.Run(() => { while (SharedBlock.WaitsForViewer(pid)) Thread.Sleep(5); return clock.Elapsed.TotalSeconds; });
            session.End();
            if (!waits.Wait(5000) || waits.Result > 1)
                return "it did not go on when the viewer detached";
            if (!LiveSession.WaitForEnding(1000))
                return "a session that never began waits for the one before";
            next.Start(); // takes the program as soon as it can, and reads it
            reads = next.StandardOutput.ReadLineAsync();
            if (!reads.Wait(10_000))
                return "the next viewer did not get the program";
        }
        if (reads.Result != "reads")
            return "the next viewer did not get the program: " + (reads.IsCompleted ? reads.Result : "nothing");
        Thread.Sleep(1500); // the first session is done by now
        next.StandardInput.WriteLine();
        string? records = Line(next, 10);
        return records == "records" ? null : "the session before switched the next viewer's recording off: " + records;
    }
    finally
    {
        End(next);
        End(p);
    }
});
foreach (bool reset in new[] { false, true })
Check($"detached while an update runs: the window goes on at once, the program is kept until it is done; {(reset ? "started over" : "attached to again")} meanwhile: the calls the threads are in are there", () =>
{
    using var p = Start("pingpong");
    using var update = new ManualResetEventSlim(false);
    try
    {
        if (!Ready(p))
            return "it did not start";
        // Until a page shows the threads' main functions, entered before any session: announced to the one that reads now
        // (not announced, they are only guessed from the pair tables: called 0 times, some of their calls missing).
        string? Frames(LiveSession session, int seconds, Action? then = null)
        {
            using var seen = new ManualResetEventSlim(false);
            string last = "no page";
            session.RecordEvents = true;
            session.SnapshotReady += s =>
            {
                var keys = s.Story.CallTrees.SelectMany(t => Below(t.Root)).Where(n => n.Count > 0 && !n.Unrecorded).Select(n => n.Key).ToList();
                last = string.Join(" | ", keys.Take(12));
                if (seen.IsSet || !keys.Any(k => k.EndsWith("Requester::run")) || !keys.Any(k => k.EndsWith("Responder::run")))
                    return;
                seen.Set();
                then?.Invoke(); // the update goes on when this does
            };
            return seen.Wait(seconds * 1000) ? null : last;
        }
        var first = LiveSession.TryStart(p.Id, out _)!;
        if (Frames(first, 15, () => update.Wait(20_000)) is string none)
            return "the first session does not show them: " + none;
        Thread.Sleep(300); // its drainer reads on
        var clock = Stopwatch.StartNew();
        first.End();
        double ms = clock.Elapsed.TotalMilliseconds;
        if (ms > 100)
            return $"the window stood for {ms:0} ms";
        if (LiveSession.WaitForEnding(300))
            return "closed while its update ran";
        using (var other = ProgramClaim.TryTake(p.Id)) // as another viewer does
            if (other != null)
                return "another viewer got the program before its last write";
        var second = LiveSession.TryStart(p.Id, out string? problem, reset: reset);
        if (second == null)
            return "declined: " + problem;
        Thread.Sleep(700); // the runtime looks every 200 ms: what is asked for now, the first session reads
        update.Set();
        string? missing = Frames(second, 15);
        second.End();
        if (missing != null)
            return "attached again, they are missing: " + missing;
        if (!LiveSession.WaitForEnding(5000))
            return "not closed";
        using (var block = SharedBlock.TryOpen(p.Id)!)
            if (block.Recording)
                return "the program still records";
        using var next = ProgramClaim.TryTake(p.Id);
        return next != null ? null : "another viewer does not get the program after it";
    }
    finally
    {
        update.Set();
        End(p);
    }
});
Check("the viewer took the program and its session fails at the start: on at once, and nothing of it is kept", () =>
{
    using var wait = new ProgramWait();
    var p = StartWaiting();
    var (pid, taken) = Take(wait);
    using (taken)
    {
        // A failure just before the program is told to go on: the session's second thread can't be started (it has run
        // already). Set while the session's first thread waits for the gate.
        var gate = Hidden("DbgHelpGate").GetValue(null)!;
        Exception? failure = null;
        LiveSession session;
        lock (gate)
        {
            session = LiveSession.TryStart(pid, out _, claim: taken)!;
            session.Failed += e => failure = e;
            var ended = new Thread(() => { });
            ended.Start();
            ended.Join();
            Hidden("_drainer").SetValue(session, ended);
        }
        using (session)
        {
            bool on = p.WaitForExit(5000); // the session is there still, as in the window
            if (failure is not ThreadStateException)
                return "the session did not fail as it should: " + (failure?.ToString() ?? "no failure");
            if (!on)
                return "it still waits";
        }
    }
    // An ended process can be opened as long as someone has a handle of it: the symbol reader's was never closed.
    p.Dispose();
    for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 5; Thread.Sleep(50))
        using (var still = ProcessWatch.Open(pid))
            if (still == null)
                return null;
    return "the session keeps a handle of the ended program";
});
Check("programs started while the viewer begins to wait: none stands still unseen (40 times)", () =>
{
    double longest = 0;
    int seen = 0;
    for (int i = 0; i < 40; i++)
    {
        Process? p = null;
        var starter = new Thread(() => { Thread.Sleep(i % 20); p = Start(Short); });
        starter.Start();
        Thread.Sleep(i * 7 % 60);
        using var wait = new ProgramWait();
        starter.Join();
        var clock = Stopwatch.StartNew();
        while (!p!.HasExited && clock.Elapsed.TotalSeconds < 35)
        {
            if (wait.Look(out int pid, out var taken))
            {
                seen++;
                taken!.LetGoOn();
                taken.Dispose();
                break;
            }
            Thread.Sleep(20);
        }
        longest = Math.Max(longest, Ran(p));
        p.Dispose();
    }
    Console.WriteLine($"      (seen as new: {seen} of 40; the longest ran {longest:0.0} s)");
    return seen == 0 ? "none was seen as new: nothing checked" : Between(longest, 0, 2, "the longest");
});
Check("the viewer stops waiting without a word (an older viewer): on after about 2 s", () =>
{
    using var waiting = new EventWaitHandle(false, EventResetMode.ManualReset, SharedBlock.WaitingViewerEvent);
    using var p = Start(Short);
    Thread.Sleep(500);
    waiting.Dispose();
    return Between(Ran(p), 1.5, 4);
});
Check("a viewer that waits and never looks (it hangs): on after about 5 s", () =>
{
    using var waiting = new EventWaitHandle(false, EventResetMode.ManualReset, SharedBlock.WaitingViewerEvent);
    using var p = Start(Short);
    return Between(Ran(p), 4.5, 7);
});
Check("the viewer took the program and crashed: on at once", () =>
{
    using var waiting = new ProgramWait();
    using var p = StartWaiting();
    var claim = new EventWaitHandle(false, EventResetMode.ManualReset, BlockLayout.WakeEvent(p.Id)); // all that Windows closes then
    Thread.Sleep(3000);
    if (p.HasExited)
        return "it did not wait while it was taken";
    claim.Dispose();
    return p.WaitForExit(1000) ? null : "it still waits";
});
Check("the viewer took the program and gave it up at once: on at once (20 times)", () =>
{
    using var waiting = new ProgramWait(); // another viewer waits on: the program would stand for 5 s
    for (int i = 0; i < 20; i++)
    {
        using var p = StartWaiting();
        ProgramClaim.TryTake(p.Id)!.Dispose();
        if (!p.WaitForExit(1000))
            return "it still waits";
    }
    return null;
});
Check("the session keeps its claim until its last write into the program", () =>
{
    using var p = Start("pingpong"); // runs on
    try
    {
        if (!Ready(p))
            return "it did not start";
        var session = LiveSession.TryStart(p.Id, out _)!;
        // Its thread first (it writes too): only closing the block is left.
        Hidden("_stop").SetValue(session, true);
        for (var clock = Stopwatch.StartNew(); !(bool)Hidden("_runEnded").GetValue(session)!; Thread.Sleep(5))
            if (clock.Elapsed.TotalSeconds > 20)
                return "its thread did not end";
        // The last write (the recording switched off) is made under this lock: held here, the session stands right before it.
        var write = typeof(SharedBlock).GetField("s_recordingOwner", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var closing = new Thread(session.Dispose);
        lock (write)
        {
            closing.Start();
            Thread.Sleep(500);
            if (!closing.IsAlive)
                return "it does not stand before its last write: nothing checked";
            using var other = ProgramClaim.TryTake(p.Id); // as another viewer does
            if (other != null)
                return "another viewer got the program before the last write";
        }
        if (!closing.Join(10_000))
            return "it was not closed";
        using var next = ProgramClaim.TryTake(p.Id);
        return next != null ? null : "another viewer does not get the program after the session";
    }
    finally
    {
        End(p);
    }
});
Check("a session disposed again, also by several threads at once, closes nothing of others", () =>
{
    using var p = Start("pingpong");
    try
    {
        if (!Ready(p))
            return "it did not start";
        var session = LiveSession.TryStart(p.Id, out _)!;
        session.RecordEvents = true;
        Thread.Sleep(500);
        Parallel.For(0, 4, _ => session.Dispose());
        var watch = ProcessWatch.Open(p.Id)!; // what the session has, without the session: that one closes it once only
        watch.Dispose();
        // So many that each handle number the session had is another object's now.
        string Name(int i) => $@"Local\ThreadInsight_StartChecks_{Environment.ProcessId}_{i}";
        var others = Enumerable.Range(0, 3000).Select(i => new EventWaitHandle(false, EventResetMode.ManualReset, Name(i))).ToList();
        session.Dispose();
        Parallel.For(0, 4, _ => session.Dispose());
        watch.Dispose();
        int gone = 0;
        for (int i = 0; i < others.Count; i++)
            if (EventWaitHandle.TryOpenExisting(Name(i), out var still))
                still.Dispose();
            else
                gone++;
        others.ForEach(o => o.Dispose());
        return gone == 0 ? null : $"{gone} of {others.Count} events of others were closed";
    }
    finally
    {
        End(p);
    }
});
Check("attached to by hand while another viewer loads it: declined, and on at once when that viewer crashes", () =>
{
    using var waiting = new ProgramWait();
    using var p = StartWaiting();
    using var other = Viewer("--crashing-viewer", p);
    other.Start();
    try
    {
        if (Line(other, 10) != "has it")
            return "the other viewer did not get it";
        using (var byHand = LiveSession.TryStart(p.Id, out string? problem))
        {
            if (p.WaitForExit(500))
                return "it went on before its viewer read it";
            other.Kill();
            if (!p.WaitForExit(1000))
                return "it still waits for the viewer that crashed" + (byHand != null ? " (attached to by hand)" : "");
            if (byHand != null)
                return "it was attached to by hand";
            if (problem?.Contains("another viewer") != true)
                return "declined, but for another reason: " + problem;
        }
        return null;
    }
    finally
    {
        End(other);
        End(p);
    }
});
Check("attached to again right after a detach at the program's start: not declined (20 times)", () =>
{
    for (int i = 0; i < 20; i++)
    {
        using var wait = new ProgramWait();
        using var p = Start("pingpong");
        try
        {
            var (pid, taken) = Take(wait);
            using (var session = LiveSession.TryStart(pid, out _, claim: taken)!)
                Thread.Sleep(i % 4 * 10);
            using var again = LiveSession.TryStart(pid, out string? problem, reset: true);
            if (again == null)
                return "declined: " + problem;
        }
        finally
        {
            End(p);
        }
    }
    return null;
});
Check("told to go on, but its thread has not run yet: attached to by hand", () =>
{
    // The program's side played here: its event is there still for a moment after it was told.
    using var p = Start("pingpong");
    try
    {
        if (!Ready(p))
            return "it did not start";
        using var reading = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_reading");
        using var old = ProgramClaim.TryTake(p.Id)!; // a session that still ends
        using (var early = ProgramClaim.ByHand(p.Id, out _))
            if (early != null)
                return "attached to before it was told";
        old.LetGoOn();
        using var byHand = ProgramClaim.ByHand(p.Id, out string? problem);
        return byHand != null ? null : "declined: " + problem;
    }
    finally
    {
        End(p);
    }
});
Check("a session that can't be made: the program goes on at once", () =>
{
    using var wait = new ProgramWait();
    using var p = StartWaiting();
    var (pid, taken) = Take(wait);
    LiveSession.AtConstruction = () => throw new InvalidOperationException("the check's");
    try
    {
        using (taken)
            LiveSession.TryStart(pid, out _, claim: taken);
        return "it was made: nothing checked";
    }
    catch (InvalidOperationException e) when (e.Message == "the check's")
    {
        return p.WaitForExit(1000) ? null : "it still waits";
    }
    finally
    {
        LiveSession.AtConstruction = null;
        End(p);
    }
});
Check("a look that fails after it took a program: the program goes on at once", () =>
{
    using var wait = new ProgramWait();
    using var a = StartWaiting();
    using var b = StartWaiting();
    ProgramClaim.BeforeRelease = () => throw new InvalidOperationException("the check's");
    ProgramClaim? claim = null;
    try
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 5 && !wait.Look(out _, out claim); Thread.Sleep(20)) { }
        return "it did not fail: nothing checked";
    }
    catch (InvalidOperationException e) when (e.Message == "the check's")
    {
        if (!a.WaitForExit(1000))
            return "it still waits";
        // The window waits anew, with another object (this one's waiting is over).
        ProgramClaim.BeforeRelease = null;
        using var again = new ProgramWait();
        using var c = StartWaiting();
        var (pid, taken) = Take(again);
        using (taken)
            return pid == c.Id ? null : "the next program was not taken by the wait after it";
    }
    finally
    {
        ProgramClaim.BeforeRelease = null;
        claim?.Dispose();
        End(a);
        End(b);
    }
});
Check("a claim that is empty, or another program's, is refused", () =>
{
    using var p = Start("pingpong");
    using var q = Start("pingpong");
    try
    {
        if (!Ready(p) || !Ready(q))
            return "they did not start";
        bool Refused(ProgramClaim claim)
        {
            try
            {
                LiveSession.TryStart(p.Id, out _, claim: claim)?.Dispose();
                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }
        var empty = ProgramClaim.TryTake(p.Id)!;
        empty.Dispose();
        if (!Refused(empty))
            return "an empty one was taken";
        using (var others = ProgramClaim.TryTake(q.Id)!)
        {
            if (!Refused(others))
                return "another program's was taken";
            using var lost = ProgramClaim.TryTake(q.Id);
            if (lost != null)
                return "the other program's claim was given up: it is its owner's still";
        }
        using var after = ProgramClaim.TryTake(p.Id);
        return after != null ? null : "the program is still claimed";
    }
    finally
    {
        End(p);
        End(q);
    }
});
// A program that runs as administrator may let others read only: its block looks as usual, but nobody else can let it go on.
Check("a program this viewer can't let go on: not taken (on after about 5 s); taken once it can", () =>
{
    using var wait = new ProgramWait();
    using var a = StartWaiting();
    Rights.ReadOnly(a.Id);
    for (int i = 0; i < 5; i++, Thread.Sleep(50))
        if (wait.Look(out _, out var wrong))
        {
            wrong!.Dispose();
            Rights.All(a.Id);
            return "it was taken";
        }
    Rights.All(a.Id); // not able to for a moment only
    var (pid, taken) = Take(wait);
    using (taken)
        if (pid != a.Id)
            return "not the program it can let go on now";
    if (!a.WaitForExit(1000))
        return "it did not go on when its claim was given up";
    using var waiting = new ProgramWait();
    using var b = StartWaiting();
    Rights.ReadOnly(b.Id);
    while (!b.HasExited && (DateTime.Now - b.StartTime).TotalSeconds < 4)
    {
        if (waiting.Look(out _, out var late))
        {
            late!.Dispose();
            return "the second one was taken";
        }
        Thread.Sleep(50);
    }
    return Between(Ran(b), 4, 7);
});
Check("attached to by hand, and this viewer can't let it go on: declined, also when the viewer that has it crashes", () =>
{
    using var waiting = new ProgramWait();
    using var a = StartWaiting();
    Rights.ReadOnly(a.Id);
    using (var alone = LiveSession.TryStart(a.Id, out string? why))
        if (alone != null || why?.Contains("administrator") != true)
            return alone != null ? "attached to, nobody else has it" : "declined, but for another reason: " + why;
    if (Ran(a) > 7)
        return "it waited longer than without a viewer";
    using var b = StartWaiting();
    using var other = Viewer("--crashing-viewer", b);
    other.Start();
    try
    {
        if (Line(other, 10) != "has it")
            return "the other viewer did not get it";
        Rights.ReadOnly(b.Id);
        using var byHand = LiveSession.TryStart(b.Id, out _);
        Thread.Sleep(300);
        other.Kill();
        return !b.WaitForExit(1000) ? "it still waits for the viewer that crashed" : byHand != null ? "attached to" : null;
    }
    finally
    {
        End(other);
        End(b);
    }
});
// Another viewer runs as administrator: others may read its events only, or not even open them.
Check("a viewer that runs as administrator waits too: this one waits beside it, and takes the program", () =>
{
    foreach (string rights in new[] { Rights.Read, Rights.None })
    {
        using var admins = new EventWaitHandle(false, EventResetMode.ManualReset, SharedBlock.WaitingViewerEvent);
        Rights.Event(SharedBlock.WaitingViewerEvent, rights);
        using var wait = new ProgramWait();
        // (An event it can't open tells a program nothing: it does not stand at its start then, and is taken as it runs.)
        using var p = rights == Rights.Read ? StartWaiting() : Start("pingpong");
        try
        {
            var (pid, taken) = Take(wait);
            using (taken)
                if (pid != p.Id)
                    return "not the program that was started";
            if (rights == Rights.Read && !p.WaitForExit(3000))
                return "it did not go on";
        }
        finally
        {
            End(p);
        }
    }
    return null;
});
Check("a viewer that runs as administrator has the program: attached to by hand beside it, or declined with the reason", () =>
{
    foreach (string rights in new[] { Rights.Read, Rights.None })
    {
        using var p = Start("pingpong");
        try
        {
            if (!Ready(p))
                return "it did not start";
            using var admins = new EventWaitHandle(false, EventResetMode.ManualReset, BlockLayout.WakeEvent(p.Id));
            Rights.Event(BlockLayout.WakeEvent(p.Id), rights);
            using var session = LiveSession.TryStart(p.Id, out string? why);
            if (rights == Rights.Read ? session == null : session != null || why?.Contains("administrator") != true)
                return (session != null ? "attached to" : "declined: " + why) + ", with the rights " + rights;
        }
        finally
        {
            End(p);
        }
    }
    return null;
});
// The events a program records for its waits, against what the program says: which object ended each, and the objects of a
// wait for all of them, known from its start on (a wait can last for hours).
Check("which socket or object ended a wait: select, WSAPoll, waits for all of several", () =>
{
    var said = new List<string>();
    using var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(bin, "readiness.exe"), "--runtime 60") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true } };
    p.Start();
    try
    {
        for (string? line; (line = p.StandardOutput.ReadLine()) != "ready"; said.Add(line))
            if (line == null)
                return "it ended: " + string.Join(" / ", said);
        using var awake = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_viewer"); // the hooks run
        using var block = SharedBlock.TryOpen(p.Id);
        if (block == null || !block.SetRecording(true, 48))
            return "no block";
        Thread.Sleep(1500);
        using var os = OsBlock.TryOpen(p.Id);
        os!.Refresh();
        var events = block.ReadEvents().GroupBy(b => b.Slot).SelectMany(g => g.SelectMany(b => b.Events)).ToList();
        if (p.HasExited)
            return p.StandardOutput.ReadToEnd();
        string Api(RawEvent e) => os.Apis.TryGetValue(e.Function, out var api) ? api.Name : "";
        var wrong = new List<string>();
        foreach (var words in said.Select(l => l.Split(' ')))
        {
            bool all = words[0] == "all";
            var handles = words.Skip(all ? 3 : 2).Select(ulong.Parse).ToArray();
            // Each call with all its events, from its start to its exit (nothing else runs in it).
            int calls = 0;
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].IsExit || events[i].Object != handles[0] || Api(events[i]) != words[1])
                    continue;
                int end = events.FindIndex(i + 1, e => e.IsExit && e.Depth == events[i].Depth);
                if (end < 0)
                    break;
                if (all && events[end].WaitEnd == WaitEnd.Signalled)
                    continue; // the program's wait for any of the same objects
                calls++;
                var others = events.GetRange(i + 1, end - i - 1).Select(e => e.IsWaitedObject ? e.Object : 0).ToArray();
                string? problem = !all
                    ? events[end].WaitEnd != WaitEnd.Signalled || events[end].Object != handles[1] ? $"ended by {events[end].Object} ({events[end].WaitEnd})" : null
                    : events[end].WaitEnd.ToString() != words[2] ? $"ended {events[end].WaitEnd}"
                    : !others.SequenceEqual(handles.Skip(1)) ? $"names {string.Join(" ", others)}, then {events[end].WaitEnd}"
                    // Named when the wait begins, not when it ends 2 ms later.
                    : events[end].WaitEnd == WaitEnd.TimedOut && events[end - 1].Tsc - events[i].Tsc > events[end].Tsc - events[end - 1].Tsc ? "its objects are named at its end" : null;
                if (problem != null)
                {
                    wrong.Add($"{string.Join(" ", words)}: {problem}");
                    calls = int.MaxValue;
                    break;
                }
            }
            if (calls < 5)
                wrong.Add($"{string.Join(" ", words)}: only {calls} calls seen");
        }
        return wrong.Count == 0 ? null : string.Join("\n      ", wrong.Prepend(""));
    }
    finally
    {
        End(p);
    }
});
// A thread's callers, found from inside any of the hooks: the walk took a byte of a hook's own code for a call, read where
// it "led", and ended there without one frame when that was no memory (one of 300 sessions attached again).
// cold: the viewer comes when the threads only wait (none of the nine was seen, they had no state).
Check("asked for their stacks again, all threads have their callers, whichever call comes first, and the calls' times are right; also a viewer that comes when they only wait", () =>
{
    foreach (bool cold in new[] { false, true })
        if (AllCallers(cold) is string wrong)
            return (cold ? "came when they only waited: " : "") + wrong;
    return null;
});
string? AllCallers(bool cold)
{
    using var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(bin, "readiness.exe"), "--waits") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true } };
    p.Start();
    try
    {
        if (Line(p, 10) is not string ready || !ready.StartsWith("ready ") || !uint.TryParse(ready[6..], out uint main))
            return "it did not start";
        if (cold)
        {
            p.StandardInput.WriteLine();
            if (Line(p, 10) != "only waits")
                return "it did not go on";
            Thread.Sleep(300);
        }
        using var awake = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_viewer"); // the hooks run
        using var block = SharedBlock.TryOpen(p.Id);
        if (block == null || !block.SetRecording(true, 48))
            return "no block";
        Thread.Sleep(1000);
        if (!cold)
        {
            p.StandardInput.WriteLine();
            if (Line(p, 10) != "only waits")
                return "it did not go on";
            Thread.Sleep(300);
        }
        using var os = OsBlock.TryOpen(p.Id);
        os!.Refresh();
        // Each thread's wait, how deep: 2, in the thread's function.
        Dictionary<int, string> Waits()
        {
            block.ReadEvents();
            Thread.Sleep(300);
            return block.ReadEvents().SelectMany(b => b.Events.Where(e => !e.IsExit && os.Apis.ContainsKey(e.Function)).Select(e => (b.Slot, Text: $"{os.Apis[e.Function].Name} at depth {e.Depth}")))
                .GroupBy(x => x.Slot).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(x => x.Text).Distinct()));
        }
        var before = Waits();
        if (before.Count != 9 || before.Values.Any(w => !w.EndsWith("at depth 2")))
            return $"{before.Count} threads at first: {string.Join("; ", before.Values)}";
        for (int again = 0; again < 3; again++)
        {
            block.SignalRewake();
            Thread.Sleep(600);
            var now = Waits();
            string lost = string.Join("; ", before.Where(b => now.GetValueOrDefault(b.Key) != b.Value).Select(b => $"{b.Value}, then {now.GetValueOrDefault(b.Key, "nothing")}"));
            if (lost != "")
                return "other callers than before: " + lost;
        }
        // A thread whose first hook since then starts a thread: where it was started from (nothing, when
        // the thread had no state yet).
        var known = os.ReadThreadStarts().Keys.ToHashSet();
        p.StandardInput.WriteLine();
        if (Line(p, 10) != "starts one")
            return "it did not start one";
        Thread.Sleep(300);
        var started = os.ReadThreadStarts().Where(s => !known.Contains(s.Key) && s.Value.Creator != main).ToList();
        if (started.Count != 1 || started[0].Value.Frames.Length == 0)
            return $"{started.Count} thread(s) started by the other thread, from {(started.Count == 0 ? "-" : started[0].Value.Frames.Length + " frame(s)")}";
        // Its main function returns now, its first hook since then: entered before the stack was made anew
        // (its time was its exit's minus a later start, 18,446,744,073,709,551,156 ticks). Main's own pair must be there
        // (without its state, nothing was checked).
        p.StandardInput.WriteLine();
        if (!p.WaitForExit(5000))
            return "it did not end";
        if (p.ExitCode != 0)
            return $"exit code {p.ExitCode}";
        var edges = block.Read().Edges;
        if (!edges.Any(e => e.ThreadId == main && e.Caller == 0)) // (its count 0: entered while the hooks slept)
            return "main is not counted";
        var wrong = edges.Where(e => e.Ticks > block.TscPerSecond * 3600).ToList();
        return wrong.Count == 0 ? null : $"{wrong.Count} calls took longer than an hour, e.g. {wrong[0].Ticks:N0} ticks";
    }
    finally
    {
        End(p);
    }
}
// The runtime without memory for its events (tests/fault, built here into build\fault): each one it can't write would leave its own last
// error to the program.
Check("waits and hooked functions keep the program's last error while the runtime can't get memory", () =>
{
    string fault = Path.Combine(root, @"tests\fault"), faultOut = Path.Combine(root, @"build\fault");
    using (var build = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{fault}\\build.cmd\" >nul") { UseShellExecute = false, CreateNoWindow = true })!)
    {
        build.WaitForExit();
        if (build.ExitCode != 0)
            return $"{fault}\\build.cmd failed";
    }
    using var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(faultOut, "readiness.exe"), "--last-error") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true } };
    p.StartInfo.Environment["LV_FAIL_ALLOC"] = "ring:1";
    p.Start();
    try
    {
        if (Line(p, 10) != "ready")
            return "it did not start";
        using var awake = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_viewer"); // the hooks run
        using var block = SharedBlock.TryOpen(p.Id);
        if (block == null || !block.SetRecording(true, 48))
            return "no block";
        Thread.Sleep(1500);
        p.StandardInput.WriteLine();
        string? said = Line(p, 30);
        if (said == null || !p.WaitForExit(5000) || p.ExitCode != 0)
            return $"it did not end as it should: {said ?? "nothing said"}, exit code {(p.HasExited ? p.ExitCode : "none, it still runs")}";
        long lost = block.ReadEvents().Sum(b => (long)b.Lost);
        return lost < 1000 ? $"only {lost} events could not be written: {said}"
            : said != "another last error, of 1000 each: one 0, any 0, all 0, all without waiting 0, all polled 0, SetEvent 0, own function 0, failed 0" ? said : null;
    }
    finally
    {
        End(p);
    }
});
// The runtime's cost for the program.
Process StartWith(string name, string arguments, List<string> said)
{
    var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(bin, name + ".exe"), arguments) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WorkingDirectory = bin } };
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (said) said.Add(e.Data); };
    p.Start();
    p.BeginOutputReadLine();
    return p;
}
Check("a reader that holds the program at its start and stops reading: a full ring waits about 0.1 s, once (it waited 100 Sleep(1), 1.5 s)", () =>
{
    // wideburst's burst 1 s after its start, recorded, its ring full: ms it took (-1: not said). gaveUp: the runtime ended
    // the hold itself (OsHeader::hold_when_full 0 again: a ring was full and the reader did not read in time).
    bool gaveUp = false;
    long Burst(bool hold)
    {
        var said = new List<string>();
        using var p = StartWith("wideburst", "--late 1 --runtime 2", said);
        try
        {
            using var awake = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_viewer");
            if (!Ready(p))
                return -1;
            using var block = SharedBlock.TryOpen(p.Id);
            using var os = OsBlock.TryOpen(p.Id);
            if (block == null || os == null || !block.SetRecording(true, 48))
                return -1;
            if (hold)
                os.SetHold(true); // and never reads
            using var osFile = MemoryMappedFile.OpenExisting($@"Local\ThreadInsight_{p.Id}_os", MemoryMappedFileRights.Read);
            using var osView = osFile.CreateViewAccessor(0, 64, MemoryMappedFileAccess.Read);
            for (var clock = Stopwatch.StartNew(); !p.HasExited; Thread.Sleep(5))
            {
                if (hold && osView.ReadUInt32(28) == 0)
                    gaveUp = true;
                if (clock.Elapsed.TotalSeconds > 30)
                    return -1;
            }
            p.WaitForExit();
        }
        finally
        {
            End(p);
        }
        lock (said)
            foreach (string line in said)
                if (System.Text.RegularExpressions.Regex.Match(line, @" in (\d+) ms") is { Success: true } m)
                    return long.Parse(m.Groups[1].Value);
        return -1;
    }
    long free = Burst(false), held = Burst(true);
    return free < 0 || held < 0 ? $"wideburst said no time ({free}, {held})"
        : !gaveUp ? "the runtime never ended the hold: no ring was full, or it did not wait"
        : held - free < 60 || held - free > 600 ? $"its burst took {held} ms with a reader that holds and does not read, {free} ms without: it waited {held - free} ms, not about 100" : null;
});
Check("a program no viewer looks at: the hooks take little memory (the views of the whole blocks took 224 MB for their page tables)", () =>
{
    var said = new List<string>();
    using var p = StartWith("lateburst", "--delay 4 --runtime 5", said);
    try
    {
        if (!Ready(p))
            return "it has no block";
        Thread.Sleep(500);
        p.Refresh();
        long mb = p.PrivateMemorySize64 >> 20;
        return mb > 40 ? $"it takes {mb} MB of private memory, not at most 40" : null;
    }
    finally
    {
        End(p);
    }
});
Check("a call after a caught exception, deeper on the stack: not below the one that threw, also beyond the recorded depth", () =>
{
    using var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(bin, "deepcatch.exe"), "--levels 200") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true } };
    p.Start();
    try
    {
        if (Line(p, 10) != "ready")
            return "it did not start";
        using var awake = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_viewer");
        if (!Ready(p))
            return "it has no block";
        Thread.Sleep(500); // the hooks notice the viewer
        p.StandardInput.WriteLine();
        if (Line(p, 10) != "done")
            return "it did not make its calls";
        using var block = SharedBlock.TryOpen(p.Id);
        if (block == null)
            return "it has no block";
        // cc_rounds calls itself 200 times; cc_work 300 times, and is called 150 times by each of the four cc_ functions.
        var edges = block.Read().Edges;
        var own = edges.Where(e => e.Caller != 0 && e.Caller == e.Callee).ToList();
        var work = own.OrderByDescending(e => e.Count).FirstOrDefault();
        if (own.Count != 2)
            return $"{own.Count} functions that call themselves, of {edges.Count()} pairs";
        string callers = string.Join(", ", edges.Where(e => e.Callee == work.Callee && e.Caller != e.Callee).Select(e => $"x{e.Count}"));
        return work.Count != 300 || callers != "x150, x150, x150, x150" ? $"cc_work by itself x{work.Count}, not x300; by others {callers}, not four times x150" : null;
    }
    finally
    {
        End(p);
    }
});
Check("a Windows call at the runtime's greatest depth is counted (the one in the 4,096th call was not)", () =>
{
    using var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(bin, "deepshort.exe"), "--signals") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true } };
    p.Start();
    try
    {
        if (Line(p, 10) != "ready")
            return "it did not start";
        using var awake = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_viewer");
        if (!Ready(p))
            return "it has no block";
        Thread.Sleep(500); // the hooks notice the viewer
        p.StandardInput.WriteLine();
        if (Line(p, 10) != "done")
            return "it did not make its calls";
        using var block = SharedBlock.TryOpen(p.Id);
        if (block == null)
            return "it has no block";
        var edges = block.Read().Edges;
        var signal = edges.Where(e => e.Caller != 0 && e.Caller == e.Callee).ToList(); // it calls itself
        if (signal.Count != 1)
            return $"{signal.Count} functions that call themselves, of {edges.Count()} pairs";
        long set = edges.Where(e => e.Caller == signal[0].Caller && e.Callee != e.Caller).Sum(e => (long)e.Count);
        return set != 40 ? $"SetEvent x{set}, not x40" : null;
    }
    finally
    {
        End(p);
    }
});
Check("256 threads that wait, the hooks awake: each takes little memory for them (a shadow stack of 4,096 frames committed whole, 240 KB each)", () =>
{
    long Private(bool awake)
    {
        var said = new List<string>();
        using var p = StartWith("manythreads", "--threads 256 --runtime 6", said);
        try
        {
            using var viewer = awake ? new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\ThreadInsight_{p.Id}_viewer") : null;
            if (!Ready(p))
                return -1;
            using var block = SharedBlock.TryOpen(p.Id);
            if (block == null)
                return -1;
            // Awake: until the threads have their state (a slot each); asleep: as long.
            var clock = Stopwatch.StartNew();
            while (block.Read().ActiveThreads < 256 && clock.Elapsed.TotalSeconds < 4)
                Thread.Sleep(50);
            var seen = block.Read();
            if (awake && (seen.ActiveThreads < 256 || seen.OverflowThreads != 0))
                return -2;
            if (!awake && seen.ActiveThreads != 0)
                return -3;
            Thread.Sleep(500);
            p.Refresh();
            return p.PrivateMemorySize64;
        }
        finally
        {
            End(p);
        }
    }
    long asleep = Private(false), awake = Private(true);
    if (asleep == -2 || awake == -2)
        return "awake, not all 256 threads had their state within 4 s (or some had no slot)";
    if (asleep == -3)
        return "asleep, threads had their state: the hooks were awake";
    if (asleep < 0 || awake < 0)
        return "manythreads has no block";
    long each = (awake - asleep) / 256 >> 10;
    return each > 80 ? $"{each} KB a thread with the hooks awake, not at most 80 ({asleep >> 20} MB asleep, {awake >> 20} MB awake)" : null;
});
Console.WriteLine(failures == 0 ? "All start checks passed." : $"{failures} start check(s) failed.");
return failures == 0 ? 0 : 1;

static bool Ready(Process p)
{
    for (var clock = Stopwatch.StartNew(); !SharedBlock.IsReady(p.Id); Thread.Sleep(5))
        if (clock.Elapsed.TotalSeconds > 5)
            return false;
    return true;
}
// Another viewer, in a process of its own (see the start of this file).
static Process Viewer(string mode, Process p) => new Process { StartInfo = new ProcessStartInfo(Environment.ProcessPath!, $"{mode} {p.Id}") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true } };
static string? Line(Process p, int seconds)
{
    var line = p.StandardOutput.ReadLineAsync();
    return line.Wait(seconds * 1000) ? line.Result : "nothing said in time";
}
static IEnumerable<CallTreeNode> Below(CallTreeNode n) => n.Calls.SelectMany(c => Below(c)).Prepend(n);
static FieldInfo Hidden(string name) => typeof(LiveSession).GetField(name, BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!;
static void End(Process p)
{
    try
    {
        p.Kill();
        p.WaitForExit();
    }
    catch (InvalidOperationException)
    {
        // ended, or never started
    }
}

// Another viewer, in a process of its own (who switched a program's recording on is known in each process for itself):
// takes the program when it can, says "reads" when it does, and after a line whether the program still records.
static int SecondViewer(int pid)
{
    ProgramClaim? claim = null;
    for (var clock = Stopwatch.StartNew(); (claim = ProgramClaim.TryTake(pid)) == null; Thread.Sleep(5))
        if (clock.Elapsed.TotalSeconds > 20)
            return 1;
    using var session = LiveSession.TryStart(pid, out _, claim: claim)!;
    int updates = 0;
    session.SnapshotReady += _ => updates++;
    session.RecordEvents = true;
    using var block = SharedBlock.TryOpen(pid)!;
    for (var clock = Stopwatch.StartNew(); updates < 5 || !block.Recording; Thread.Sleep(20))
        if (clock.Elapsed.TotalSeconds > 15)
            return 1;
    Console.WriteLine("reads");
    Console.ReadLine();
    Console.WriteLine(block.Recording ? "records" : "does not record");
    return 0;
}

// What others may do with a program's objects (this user made them: may change that, whatever it says).
static class Rights
{
    public static void ReadOnly(int pid) => Set(pid, "D:(A;;GRGX;;;WD)");
    public static void All(int pid) => Set(pid, "D:(A;;GA;;;WD)");

    // An event with these rights.
    public const string Read = "D:(A;;GRGX;;;WD)", None = "D:(A;;WD;;;WD)";
    public static void Event(string name, string rights) => Set(rights, (name, true));

    static void Set(int pid, string rights) =>
        Set(rights, new[] { "", "_events", "_os", "_reading" }.Select(part => ($@"Local\ThreadInsight_{pid}{part}", part == "_reading")).ToArray());

    static void Set(string rights, params (string Name, bool Event)[] objects)
    {
        const uint WriteDac = 0x40000;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(rights, 1, out IntPtr descriptor, IntPtr.Zero))
            throw new Win32Exception();
        foreach (var (name, isEvent) in objects)
        {
            IntPtr handle = isEvent ? OpenEventW(WriteDac, false, name) : OpenFileMappingW(WriteDac, false, name);
            if (handle == IntPtr.Zero || !SetKernelObjectSecurity(handle, 4 /*DACL*/, descriptor))
                throw new Win32Exception(Marshal.GetLastWin32Error(), name);
            CloseHandle(handle);
        }
        LocalFree(descriptor);
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out IntPtr descriptor, IntPtr size);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetKernelObjectSecurity(IntPtr handle, uint what, IntPtr descriptor);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenEventW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenFileMappingW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
}

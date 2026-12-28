// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// The I/O panel's tree (src/ThreadInsight.Core/IoTree.cs) and what it is made from: the calls per file (CallEnds.cs) and the names
// in the runtime's table, in its layout now and the one before (OsCalls.cs).
using System.IO.MemoryMappedFiles;
using System.Text;
using ThreadInsight.Core;

static class IoTrees
{
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    static IoNode End(IoEndKind kind, string name, long reads, long writes)
    {
        var end = new IoNode(IoNodeKind.End, name, $"{kind}:{name}", name, kind);
        if (reads > 0) end.Children.Add(new IoNode(IoNodeKind.Function, "load", end.Key + "|1", "load") { Reads = reads });
        if (writes > 0) end.Children.Add(new IoNode(IoNodeKind.Function, "save", end.Key + "|2", "save") { Writes = writes });
        return end;
    }
    static string Text(IEnumerable<IoNode> nodes, int level = 0) => string.Concat(nodes.Where(n => n.Kind != IoNodeKind.Function)
        .Select(n => $"{new string(' ', level)}{n.Name} {n.Reads}/{n.Writes}\n{Text(n.Children, level + 1)}"));

    // Folders with only one folder in them share a line, a drive is no line of its own, shares and paths cut off at their start
    // have their place; what is no file comes below.
    public static void Folders()
    {
        var tree = IoTree.Build(new[]
        {
            End(IoEndKind.Network, "socket 127.0.0.1:8080", 310, 305),
            End(IoEndKind.File, @"C:\shop\logs\shop.log", 0, 9310),
            End(IoEndKind.Console, "console", 0, 2),
            End(IoEndKind.File, @"C:\shop\data\orders.csv", 40, 80),
            End(IoEndKind.File, @"C:\shop\data\Catalog.db", 1200, 6),
            End(IoEndKind.File, @"c:\Shop\data\import\prices.json", 24, 0),
            End(IoEndKind.File, @"C:\Users\me\AppData\Shop\settings.ini", 3, 0),
            End(IoEndKind.File, @"\\server\share\in\a.txt", 1, 0),
            End(IoEndKind.File, "…ng\\part\\b.txt", 1, 0),
            End(IoEndKind.File, @"D:\top.txt", 0, 1),
            End(IoEndKind.File, "file", 0, 7),
            End(IoEndKind.Pipe, @"pipe \jobs", 5, 5),
        });
        string expected = string.Join("\n",
            @"\\server\share\in 1/0", " a.txt 1/0",
            @"C:\shop 1264/9396", " data 1264/86", "  import 24/0", "   prices.json 24/0", "  Catalog.db 1200/6", "  orders.csv 40/80", " logs 0/9310", "  shop.log 0/9310",
            @"C:\Users\me\AppData\Shop 3/0", " settings.ini 3/0",
            "D: 0/1", " top.txt 0/1",
            "…ng\\part 1/0", " b.txt 1/0",
            "file 0/7", "Pipes 5/5", @" pipe \jobs 5/5", "console 0/2", "Network 310/305", " socket 127.0.0.1:8080 310/305") + "\n";
        string Lines(string s) => string.Join("\n", s.Split('\n').Where(l => !l.StartsWith(' ')).OrderBy(l => l, StringComparer.Ordinal));
        string got = Text(tree);
        Require(Lines(got) == Lines(expected), "first level:\n" + got);
        foreach (var root in tree) // (the order of roots with signs in them depends on the culture)
            Require(expected.Contains(Text(new[] { root })), "not as expected:\n" + Text(new[] { root }));
        var data = tree.SelectMany(n => n.All()).Single(n => n.Name == "data");
        Require(data.Full == @"C:\shop\data", "a folder's path: " + data.Full);
        Require(tree.SelectMany(n => n.All()).Select(n => n.Key).Distinct().Count() == tree.SelectMany(n => n.All()).Count(), "two lines with one key");
    }

    // One WriteFile to two files and one ReadFile: each file has its own calls; a handle's value used again is the later file's.
    public static void CallsPerFile()
    {
        const ulong Run = 100, Write = 10, Handle = 500, Other = 501;
        FunctionInfo F(ulong f) => f == Write ? FunctionInfo.ForOs("WriteFile", OsKind.Write)
            : FunctionInfo.From(new FunctionSymbol(f, "checks", "Worker::run", "Worker", Environment.ProcessPath!, true), (_, _) => null);
        static RawEvent E(ulong t, ulong f, ulong o, int d, bool exit = false) => new() { Tsc = t, Function = f, Object = o, DepthAndKind = ((ulong)d << 1) | (exit ? 1UL : 0) };
        var first = new OsHandle(Handle, HandleKind.File, false, 0, @"C:\a\one.csv", 1);
        var again = new OsHandle(Handle, HandleKind.File, false, 0, @"C:\a\two.csv", 1000);
        var log = new OsHandle(Other, HandleKind.File, false, 0, @"C:\b\run.log", 1);
        var story = new StoryBuilder(1_000_000, 1, (ulong)DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc())
        {
            HandleAt = (h, t) => (true, h == Other ? log : h != Handle ? null : t < 1000 ? first : again),
        };
        var events = new List<RawEvent> { E(1, Run, 0, 1) };
        void Calls(ulong handle, ulong from, int n)
        {
            for (int i = 0; i < n; i++)
            {
                events.Add(E(from + (ulong)i * 2, Write, handle, 2));
                events.Add(E(from + (ulong)i * 2 + 1, Write, handle, 2, true));
            }
        }
        Calls(Handle, 10, 7);
        Calls(Other, 100, 3);
        Calls(Handle, 1000, 5);
        Calls(999, 2000, 2); // no name known
        var kinds = new Dictionary<int, string> { [0] = "Worker::run" };
        story.Process(new[] { new SlotEvents(0, 1, events.ToArray(), 0, 1) }, kinds, F, generations: new Dictionary<int, uint> { [0] = 1 }, completeTo: ulong.MaxValue);
        var tree = story.CallTrees(kinds, new Dictionary<int, uint> { [0] = 1 }, F, DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc(), 3000).Single();
        CallTreeNode? Find(CallTreeNode n) => n.Os == OsKind.Write ? n : n.Calls.Select(Find).FirstOrDefault(x => x != null);
        var call = Find(tree.Root) ?? throw new InvalidOperationException("no WriteFile in the tree");
        string got = string.Join(" ", call.EndCalls.Ends.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => $"{e.Name}={e.Count}"));
        Require(got == @"C:\a\one.csv=7 C:\a\two.csv=5 C:\b\run.log=3" && call.Count == 17, $"{got} of {call.Count}");
    }

    // Files that come and go: the last ones are kept, no call is lost from the sum.
    public static void ManyFiles()
    {
        var ends = new CallEnds();
        for (int i = 0; i < 20000; i++)
            for (int k = 0; k < 3; k++)
                ends.Add(new OsHandle(4, HandleKind.File, false, 0, $@"C:\out\{i}.txt"), (ulong)(i * 10 + k));
        var now = ends.Now;
        Require(now.Ends.Count <= CallEnds.Max && now.Ends.Count >= CallEnds.Max / 2, $"{now.Ends.Count} files kept");
        Require(now.Ends.Sum(e => e.Count) + now.EarlierCalls == 60000, "calls lost");
        Require(now.Ends.Any(e => e.Name == @"C:\out\19999.txt") && now.Ends.All(e => e.Name != @"C:\out\0.txt"), "not the last ones");
        ends.Add(new OsHandle(4, HandleKind.File, false, 0, @"C:\out\19999.txt"), 300000);
        Require(ends.Now.Version == now.Version && now.Ends.Single(e => e.Name == @"C:\out\19999.txt").Count == 3, "another count is not another file; a page's numbers changed after it was made");
    }

    // The names in the runtime's table: 271 characters now, 111 before; an entry written again is read again.
    public static void Names()
    {
        foreach (var (magic, size) in new[] { (0x3253564C, 576), (0x3153564C, 256) })
        {
            const int table = 64 + 64 * 64;
            using var file = MemoryMappedFile.CreateNew($"Local\\ThreadInsight_{Environment.ProcessId}_os", table + 2 * size + 1024 * 8 + 4096);
            using var view = file.CreateViewAccessor();
            view.Write(0, magic);
            view.Write(8, 2); // two places
            uint seq = 0;
            void Name(int place, ulong handle, string name)
            {
                long at = table + place * size;
                view.Write(at, handle);
                view.Write(at + 8, 1u); // a file
                var bytes = Encoding.Unicode.GetBytes(name + "\0");
                view.WriteArray(at + 24, bytes, 0, bytes.Length);
                view.Write(at + size - 8, 77UL);
                view.Write(at + 12, seq += 2);
            }
            string full = @"C:\" + new string('x', (size - 32) / 2 - 4); // as long as there is room for
            Name(0, 40, full);
            Name(1, 44, @"C:\short.txt");
            using var os = OsBlock.TryOpen(Environment.ProcessId) ?? throw new InvalidOperationException("no block");
            os.Refresh();
            Require(os.Handles[40].Name == full && os.Handles[44].Name == @"C:\short.txt" && os.Handles[40].Since == 77, $"layout {size}: {os.Handles[40].Name}");
            Name(1, 44, @"C:\b.txt");
            os.Refresh();
            Require(os.Handles[44].Name == @"C:\b.txt", $"layout {size}: named again, read {os.Handles[44].Name}");
        }
    }
}

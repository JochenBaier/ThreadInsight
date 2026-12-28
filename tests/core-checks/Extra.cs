// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Markers, gaps and held events: more core checks.
using ThreadInsight.Core;

static class Extra
{
    static RawEvent E(ulong f, int d, ulong t, bool exit = false) => new() { Function=f, Tsc=t, DepthAndKind=(uint)(d*2+(exit?1:0)) };
    static FunctionInfo F(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch { 7 => "`dynamic initializer for 't_log''", 1 => "Worker::run", _ => "Worker::loop" }, "Worker", null, true), (_,_)=>null);
    public static void GapDepth() => GapDepth(false);
    public static void GapDepthNewlyHeld() => GapDepth(true);
    static void GapDepth(bool newlyHeld)
    {
        var s = new StoryBuilder(1000,1,(ulong)DateTime.UtcNow.ToFileTimeUtc());
        var kinds = new Dictionary<int,string>();
        var gens = new Dictionary<int,uint> { [0]=3 };
        var prefix=new SlotEvents(0,123,new[] { E(7,1,1),E(7,1,2,true) },0,2);
        if(!newlyHeld) s.Process(new[] { prefix },kinds,F,generations:gens);
        // Missing entry at depth 1; the surviving worker calls start at depth 2 after a gap.
        var worker=new SlotEvents(0,123,new[] { E(1,2,5),E(5,3,6) },1,2);
        s.Process(newlyHeld ? new[] { prefix,worker } : new[] { worker },kinds,F,generations:gens);
        int held = s.HeldEvents;
        s.Process(new[] { new SlotEvents(0,123,new[] { E(5,3,7,true),E(1,2,8,true) },0,2) },kinds,F,generations:gens);
        var tree=s.CallTrees(kinds,new(),F,DateTime.UtcNow.ToFileTimeUtc(),10).Single(t=>t.Thread.Contains("Worker::run"));
        var run=Find(tree.Root,"Worker::run")!;
        var control=new StoryBuilder(1000,1,(ulong)DateTime.UtcNow.ToFileTimeUtc());
        control.Process(new[] { worker },kinds,F,generations:gens);
        control.Process(new[] { new SlotEvents(0,123,new[] { E(5,3,7,true),E(1,2,8,true) },0,2) },kinds,F,generations:gens);
        var controlRun=Find(control.CallTrees(kinds,new(),F,DateTime.UtcNow.ToFileTimeUtc(),10).Single().Root,"Worker::run")!;
        if(!controlRun.Returned) throw new Exception("control failed: the gap alone must not break these matched worker entries/exits");
        Console.WriteLine($"EXTRA gap depth newlyHeld={newlyHeld}: held after kind-bearing update={held}; completed Worker::run Returned={run.Returned}");
        Console.WriteLine($"EXTRA gap control: without delayed prefix replay, Worker::run Returned={controlRun.Returned}");
        if(held!=0 || !run.Returned) throw new Exception("kind pre-pass carried startup ancestry across a gap; prefix replayed after worker entries");
    }
    static CallTreeNode? Find(CallTreeNode n,string f) => n.Function==f ? n : n.Calls.Select(c=>Find(c,f)).FirstOrDefault(n=>n!=null);

    public static void LookaheadNoMarker()
    {
        using var f=new Fixture(ringSize:8192);
        for(int i=0;i<2000;i++) f.Append(E(1,1,(ulong)i+1));
        f.Publish(2,456,2000); f.Append(new RawEvent { Object=2,Tsc=2001 });
        for(int i=2001;i<4000;i++) f.Append(E(1,1,(ulong)i+1));
        f.Publish(3,789,0); // Legacy layout: no generation-start boundary available.
        f.Append(new RawEvent { Object=3,Tsc=4001 });
        for(int i=4001;i<6000;i++) f.Append(E(1,1,(ulong)i+1));
        var flags=System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var raw=(RawView)typeof(SharedBlock).GetField("_events",flags)!.GetValue(f.Reader)!;
        var committed=(long[])typeof(RawView).GetField("_committed",flags)!.GetValue(raw)!;
        Array.Clear(committed); committed[0]=1;
        object gate=typeof(RawView).GetField("_lock",flags)!.GetValue(raw)!;
        List<SlotEvents>? reads=null; Exception? error=null;
        var t=new Thread(()=> { try { reads=f.Reader.ReadEvents(2); } catch(Exception e) { error=e; } });
        lock(gate)
        {
            t.Start();
            if(!SpinWait.SpinUntil(()=>(t.ThreadState & System.Threading.ThreadState.WaitSleepJoin)!=0,5000)) throw new Exception("lookahead did not pause");
            if(f.Reader.EventsRead.Single().Value!=2) throw new Exception("paused before copy validation");
            for(int i=6000;i<14192;i++) f.Append(E(1,1,(ulong)i+1));
        }
        t.Join(); if(error!=null) throw error;
        var first=reads!.Single();
        if(first.Events.Length!=0 || first.Lost!=2) throw new Exception($"legacy erased markers: events={first.Events.Length}, lost={first.Lost}");
        ulong accounted=first.Lost;
        while(true)
        {
            var next=f.Reader.ReadEvents(1000); if(next.Count==0) break;
            foreach(var b in next) accounted+=b.Lost+(ulong)b.Events.Length;
        }
        if(accounted!=14192) throw new Exception($"lookahead loss and subsequent drain account for {accounted}/14192");
        Console.WriteLine("EXTRA no-marker lookahead: erased legacy markers rejected; subsequent loss/delivery total=14192/14192");
    }
}

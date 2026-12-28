// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Reads of lost events only, and the life of the mapping: more core checks.
using System.IO.MemoryMappedFiles;
using System.Reflection;
using ThreadInsight.Core;

static class LostReads
{
    static RawEvent E(ulong f, int d, ulong t, bool exit=false) => new() { Function=f, Tsc=t, DepthAndKind=(uint)(2*d+(exit?1:0)) };
    static FunctionInfo F(ulong f) => FunctionInfo.From(new FunctionSymbol(f,"checks",f==7 ? "`dynamic initializer for 't_log''" : f==1 ? "Worker::run" : "Worker::loop","Worker",null,true),(_,_)=>null);
    static SlotEvents B(ulong lost, params RawEvent[] e) => new(0,123,e,lost,2);
    static CallTreeNode? Find(CallTreeNode n) => n.Function=="Worker::run" ? n : n.Calls.Select(Find).FirstOrDefault(n=>n!=null);
    public static void EmptyGap(bool separate)
    {
        var s=new StoryBuilder(1000,1,(ulong)DateTime.UtcNow.ToFileTimeUtc());
        var kinds=new Dictionary<int,string>(); var gens=new Dictionary<int,uint> { [0]=3 };
        s.Process(new[] { B(0,E(7,1,1)) },kinds,F,generations:gens);
        var gap=B(1); var worker=B(0,E(1,2,5),E(5,3,6));
        if(separate) { s.Process(new[] { gap },kinds,F,generations:gens); s.Process(new[] { worker },kinds,F,generations:gens); }
        else s.Process(new[] { gap,worker },kinds,F,generations:gens);
        int held=s.HeldEvents;
        s.Process(new[] { B(0,E(5,3,7,true),E(1,2,8,true)) },kinds,F,generations:gens);
        var run=Find(s.CallTrees(kinds,new(),F,DateTime.UtcNow.ToFileTimeUtc(),10).Single().Root)!;
        Console.WriteLine($"ROUND5 empty gap separate={separate}: held={held}, returned={run.Returned}");
        if(held!=0 || !run.Returned) throw new Exception("loss-only batch lost its gap before kind resolution");
    }
    // Reads on four threads while the view is disposed, 300 times: each read returns or throws ObjectDisposedException;
    // a mapping unmapped under a read would end the process (the count and the flag were apart).
    public static void RawDisposeRace()
    {
        for (int round = 0; round < 300; round++)
        {
            using var file = MemoryMappedFile.CreateNew(null, 8192);
            var raw = RawView.Map(file.SafeMemoryMappedFileHandle, 8192, true);
            raw.Write(0, 7);
            int started = 0;
            Exception? wrong = null;
            var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
            {
                Interlocked.Increment(ref started);
                try
                {
                    while (true)
                        if (raw.ReadUInt32(0) != 7)
                            throw new Exception("a read gave another value");
                }
                catch (ObjectDisposedException) { }
                catch (Exception e) { wrong = e; }
            })).ToList();
            readers.ForEach(t => t.Start());
            SpinWait.SpinUntil(() => Volatile.Read(ref started) == 4);
            Thread.SpinWait(200 * (round % 7 + 1));
            raw.Dispose();
            readers.ForEach(t => t.Join());
            if (wrong != null)
                throw wrong;
            if ((IntPtr)typeof(RawView).GetField("_base", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(raw)! != IntPtr.Zero)
                throw new Exception("the mapping was kept after the last read");
        }
    }

    public static void RawLifetime()
    {
        using var file=MemoryMappedFile.CreateNew(null,8192);
        using var raw=RawView.Map(file.SafeMemoryMappedFileHandle,8192,true);
        raw.Write(4096,123);
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var bits=(long[])typeof(RawView).GetField("_committed",flags)!.GetValue(raw)!; Array.Clear(bits);
        var gate=typeof(RawView).GetField("_lock",flags)!.GetValue(raw)!;
        uint read=0; Exception? error=null;
        var thread=new Thread(()=> { try { read=raw.ReadUInt32(4096); } catch(Exception e) {error=e;} });
        lock(gate)
        {
            thread.Start();
            if(!SpinWait.SpinUntil(()=>(thread.ThreadState&ThreadState.WaitSleepJoin)!=0,5000)) throw new Exception("read did not pause");
            raw.Dispose(); raw.Dispose();
            if((IntPtr)typeof(RawView).GetField("_base",flags)!.GetValue(raw)! == IntPtr.Zero) throw new Exception("active mapping unmapped");
        }
        thread.Join();
        if(error!=null || read!=123) throw new Exception($"in-progress read failed: {error}, {read}");
        if((IntPtr)typeof(RawView).GetField("_base",flags)!.GetValue(raw)! != IntPtr.Zero) throw new Exception("mapping retained");
        Action[] reads={ ()=>raw.ReadUInt32(0), ()=>raw.ReadUInt64(0), ()=>raw.IsCommitted(0,4), ()=>raw.Write(0,1), ()=>raw.ReadArray(0,new uint[1],0,1) };
        foreach(var action in reads) { try {action();} catch(ObjectDisposedException) {continue;} throw new Exception("disposed access accepted"); }
        raw.Dispose();
    }
}


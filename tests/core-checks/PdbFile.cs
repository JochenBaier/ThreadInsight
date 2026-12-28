// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Text;
using ThreadInsight.Core;

/// <summary>PdbClasses: a small .pdb made here (no C++ build needed), cut into blocks that do not follow each other.</summary>
static class PdbFile
{
    const int Block = 512;

    public static void Check(Action<bool, string> require)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ThreadInsight-check-{Environment.ProcessId}.pdb");
        try
        {
            File.WriteAllBytes(path, Make(sourceLines: true));
            var files = PdbClasses.Read(path);
            require(files != null && files.Count == 4, $"{files?.Count.ToString() ?? "no"} classes, 4 have a source line");
            require(files!["shop::Cart"] == (@"C:\shop\cart.h", false) && files["shop::Item<int>"] == (@"C:\shop\item.h", false) && files["shop::Price"] == (@"C:\shop\item.h", false) &&
                files["shop::`anonymous-namespace'::Meter"].Several, // one in each of two files
                string.Join("; ", files.Select(f => f.Key + " in " + f.Value)));
            File.WriteAllBytes(path, Make(sourceLines: false));
            require(PdbClasses.Read(path) == null, "a .pdb without the classes' source lines: not told apart");
            var cut = Make(sourceLines: true);
            for (int length = 0; length < cut.Length; length += 100)
            {
                File.WriteAllBytes(path, cut.Take(length).ToArray());
                PdbClasses.Read(path); // no exception
            }
            File.WriteAllText(path, "not a pdb");
            require(PdbClasses.Read(path) == null, "a text file read as a .pdb");
        }
        finally
        {
            File.Delete(path);
        }
        require(PdbClasses.Read(path) == null, "a file that is not there");
    }

    static byte[] Make(bool sourceLines)
    {
        const string cart = @"C:\shop\cart.h", item = @"C:\shop\item.h";
        var names = Bytes(w => { w.Write(0xEFFEEFFE); w.Write(1); w.Write(200); w.Write((byte)0); Text(w, cart); Text(w, item); });
        int cartAt = 1, itemAt = cartAt + cart.Length + 1;
        var info = Bytes(w =>
        {
            w.Write(20000404); w.Write(1); w.Write(1); w.Write(new byte[16]);
            w.Write(14); Text(w, "/other"); Text(w, "/names"); // the streams' names
            w.Write(2); w.Write(4);                            // two of them, room for four
            w.Write(1); w.Write(0b1001); w.Write(0);           // places 0 and 3 used, none deleted
            w.Write(0); w.Write(9); w.Write(7); w.Write(5);    // "/other": 9, "/names": 5
        });
        // Types from 0x1000 on: a declaration of Cart, Cart, something else, a struct with a large size, a union.
        var types = Types(
            Record(0x1504, w => { w.Write((ushort)0); w.Write((ushort)0x80); w.Write(new byte[12]); w.Write((ushort)0); Text(w, "shop::Cart"); }),
            Record(0x1504, w => { w.Write((ushort)2); w.Write((ushort)0); w.Write(new byte[12]); w.Write((ushort)24); Text(w, "shop::Cart"); Text(w, ".?AVCart@shop@@"); }),
            Record(0x1203, w => w.Write(new byte[600])),
            Record(0x1505, w => { w.Write((ushort)2); w.Write((ushort)0); w.Write(new byte[12]); w.Write((ushort)0x8004); w.Write(70000); Text(w, "shop::Item<int>"); }),
            Record(0x1506, w => { w.Write((ushort)2); w.Write((ushort)0); w.Write(0); w.Write((ushort)8); Text(w, "shop::Price"); }),
            Meter(), Meter());
        static byte[] Meter() => Record(0x1505, w => { w.Write((ushort)1); w.Write((ushort)0); w.Write(new byte[12]); w.Write((ushort)4); Text(w, "shop::`anonymous-namespace'::Meter"); });
        byte[] Line(uint type, int file) => Record(0x1607, w => { w.Write(type); w.Write(file); w.Write(12); w.Write((ushort)1); });
        var ids = sourceLines
            ? Types(Record(0x1605, w => { w.Write(0); Text(w, "a text"); }), Line(0x1001, cartAt), Line(0x1003, itemAt), Line(0x1004, itemAt), Line(0x1005, cartAt), Line(0x1006, itemAt))
            : Types(Record(0x1605, w => { w.Write(0); Text(w, "a text"); }));
        return Msf(new byte[0], info, types, new byte[0], ids, names);
    }

    static byte[] Types(params byte[][] records) =>
        Bytes(w => { w.Write(20040203); w.Write(56); w.Write(0x1000); w.Write(0x1000 + records.Length); w.Write(new byte[40]); foreach (var r in records) w.Write(r); });

    static byte[] Record(ushort kind, Action<BinaryWriter> data)
    {
        var d = Bytes(data);
        int pad = -d.Length & 3;
        return Bytes(w => { w.Write((ushort)(2 + d.Length + pad)); w.Write(kind); w.Write(d); w.Write(new byte[pad]); });
    }

    // The streams' blocks from the last to the first, so that no two follow each other.
    static byte[] Msf(params byte[][] streams)
    {
        int next = 3 + streams.Sum(s => Blocks(s.Length)) + 1;
        var numbers = streams.Select(s => Enumerable.Range(0, Blocks(s.Length)).Select(_ => --next).ToArray()).ToArray();
        var directory = Bytes(w =>
        {
            w.Write(streams.Length);
            foreach (var s in streams) w.Write(s.Length == 0 ? -1 : s.Length);
            foreach (int n in numbers.SelectMany(n => n)) w.Write(n);
        });
        if (directory.Length > Block)
            throw new InvalidOperationException("the test's directory needs one block");
        var file = new byte[(4 + streams.Sum(s => Blocks(s.Length))) * Block];
        Bytes(w => { w.Write(Encoding.ASCII.GetBytes("Microsoft C/C++ MSF 7.00\r\n\x1a" + "DS\0\0\0")); w.Write(Block); w.Write(1); w.Write(file.Length / Block); w.Write(directory.Length); w.Write(0); w.Write(2); }).CopyTo(file, 0);
        BitConverter.GetBytes(3).CopyTo(file, 2 * Block);
        directory.CopyTo(file, 3 * Block);
        for (int s = 0; s < streams.Length; s++)
            for (int i = 0; i < numbers[s].Length; i++)
                Array.Copy(streams[s], i * Block, file, numbers[s][i] * Block, Math.Min(Block, streams[s].Length - i * Block));
        return file;
    }

    static int Blocks(int size) => (size + Block - 1) / Block;
    static void Text(BinaryWriter w, string text) { w.Write(Encoding.UTF8.GetBytes(text)); w.Write((byte)0); }
    static byte[] Bytes(Action<BinaryWriter> write)
    {
        var m = new MemoryStream();
        using (var w = new BinaryWriter(m))
            write(w);
        return m.ToArray();
    }
}

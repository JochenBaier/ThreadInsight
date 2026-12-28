// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ThreadInsight.Core
{
    /// <summary>
    /// Whether a program (.exe) itself is built with Thread::Insight, not only a library in it or a DLL it loads: its own
    /// functions call the runtime (/Gh). Not by its main function: MFC's, Qt's or a test framework's is a library's. Not by the
    /// runtime among its imports: a program that only links an enabled static library has it too. The .pdb tells which code comes from the
    /// program's own object files (from a library: the .lib is named with them). Read from the files, not from the process.
    /// </summary>
    public static class OwnCode
    {
        const int MostPerObject = 1 << 16, MostInAll = 1 << 23; // bytes of code looked through: the first hooked function ends it

        /// <summary>Null: not known (no .pdb that belongs to it, as of someone else's program).</summary>
        public static bool? HasThreadInsight(string exe)
        {
            try
            {
                using var file = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var image = new Image(file);
                if (OpenPdb(image, exe) is not FileStream opened)
                    return null;
                using (opened)
                    return Look(image, new PdbClasses.Msf(opened));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException ||
                e is IndexOutOfRangeException || e is OverflowException || e is OutOfMemoryException)
            {
                return null;
            }
        }

        static bool? Look(Image image, PdbClasses.Msf pdb)
        {
            var (first, end) = image.Imports("ThreadInsightRuntime.dll");
            if (first == end)
                return false;
            var dbi = pdb.Stream(3);
            int modules = 64, places = modules + BitConverter.ToInt32(dbi, 24), placesEnd = places + BitConverter.ToInt32(dbi, 28);
            var own = new HashSet<int>();
            for (int at = modules, number = 0; at + 64 < places; number++)
            {
                int name = at + 64, from = Array.IndexOf(dbi, (byte)0, name) + 1, next = Array.IndexOf(dbi, (byte)0, from) + 1;
                string source = Encoding.UTF8.GetString(dbi, from, next - 1 - from);
                if (source.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)) // (else a .lib, a .dll or the linker's own)
                    own.Add(number);
                at = (next + 3) & ~3;
            }
            int size = BitConverter.ToUInt32(dbi, places) == 0xEFFE0000 + 20140516 ? 32 : 28;
            var looked = new Dictionary<int, int>();
            int all = 0;
            const uint Code = 0x20;
            for (int at = places + 4; at + size <= placesEnd && all < MostInAll; at += size)
            {
                int module = BitConverter.ToUInt16(dbi, at + 16);
                if ((BitConverter.ToUInt32(dbi, at + 12) & Code) == 0 || !own.Contains(module))
                    continue;
                looked.TryGetValue(module, out int before);
                int length = Math.Min(BitConverter.ToInt32(dbi, at + 8), MostPerObject - before);
                if (length <= 0)
                    continue;
                looked[module] = before + length;
                all += length;
                uint start = image.Section(BitConverter.ToUInt16(dbi, at)) + BitConverter.ToUInt32(dbi, at + 4);
                var code = image.Read(start, length);
                for (int i = 0; i + 5 <= code.Length; i++)
                    if (code[i] == 0xE8 && image.JumpsTo(start + (uint)i + 5 + (uint)BitConverter.ToInt32(code, i + 1), first, end))
                        return true;
            }
            return all > 0 ? false : (bool?)null;
        }

        // The .pdb the program names, or the one of that name next to it; only if it belongs to this build.
        static FileStream? OpenPdb(Image image, string exe)
        {
            if (image.Pdb() is not (byte[] id, string path))
                return null;
            foreach (string place in new[] { path, Path.Combine(Path.GetDirectoryName(exe) ?? "", Path.GetFileName(path)) })
            {
                if (!File.Exists(place))
                    continue;
                var file = new FileStream(place, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                bool taken = false;
                try
                {
                    var info = new PdbClasses.Msf(file).Stream(1);
                    taken = info.Length >= 28;
                    for (int i = 0; i < 16 && taken; i++)
                        taken = info[12 + i] == id[i];
                    if (taken)
                        return file;
                }
                finally
                {
                    if (!taken)
                        file.Dispose();
                }
            }
            return null;
        }

        // An .exe file, read by the addresses its code has once loaded (from its base).
        sealed class Image
        {
            readonly FileStream _file;
            readonly byte[] _head = new byte[4096];
            readonly int _optional, _sections, _count;
            readonly Dictionary<uint, bool> _jumps = new Dictionary<uint, bool>();

            public Image(FileStream file)
            {
                _file = file;
                if (Fill(0, _head) < 1024 || _head[0] != 'M' || _head[1] != 'Z')
                    throw new IOException("not a program");
                int pe = BitConverter.ToInt32(_head, 0x3C);
                _optional = pe + 24;
                if (BitConverter.ToUInt16(_head, _optional) != 0x20B)
                    throw new IOException("not an x64 program");
                _count = BitConverter.ToUInt16(_head, pe + 6);
                _sections = _optional + BitConverter.ToUInt16(_head, pe + 20);
            }

            public uint Section(int number) => BitConverter.ToUInt32(_head, _sections + 40 * (number - 1) + 12);

            uint Directory(int number) => BitConverter.ToUInt32(_head, _optional + 112 + 8 * number);

            public byte[] Read(uint address, int length)
            {
                var data = new byte[length]; // (what the file does not have is 0, as when loaded)
                for (int i = 1; i <= _count; i++)
                {
                    int at = _sections + 40 * (i - 1);
                    uint start = Section(i), size = BitConverter.ToUInt32(_head, at + 16);
                    if (address >= start && address - start < size)
                    {
                        Fill(BitConverter.ToUInt32(_head, at + 20) + (long)(address - start), data);
                        break;
                    }
                }
                return data;
            }

            int Fill(long position, byte[] into)
            {
                _file.Position = position;
                int got = 0;
                for (int more; got < into.Length && (more = _file.Read(into, got, into.Length - got)) > 0; got += more)
                    ;
                return got;
            }

            string Text(uint address, int most)
            {
                var data = Read(address, most);
                int end = Array.IndexOf(data, (byte)0);
                return Encoding.UTF8.GetString(data, 0, end < 0 ? data.Length : end);
            }

            // Where the addresses of a DLL's functions stand once it is loaded.
            public (uint First, uint End) Imports(string dll)
            {
                for (uint at = Directory(1); at != 0; at += 20)
                {
                    var entry = Read(at, 20);
                    uint name = BitConverter.ToUInt32(entry, 12), slots = BitConverter.ToUInt32(entry, 16);
                    if (name == 0)
                        break;
                    if (!string.Equals(Text(name, 64), dll, StringComparison.OrdinalIgnoreCase))
                        continue;
                    uint end = slots;
                    while (BitConverter.ToUInt64(Read(end, 8), 0) != 0)
                        end += 8;
                    return (slots, end);
                }
                return default;
            }

            // Whether a call to this address ends in one of these functions: jmp [slot], maybe through the jump table of an
            // incremental link.
            public bool JumpsTo(uint target, uint first, uint end)
            {
                if (_jumps.TryGetValue(target, out bool known))
                    return known;
                uint at = target;
                var code = Read(at, 6);
                for (int i = 0; i < 2 && code[0] == 0xE9; i++)
                    code = Read(at += 5 + (uint)BitConverter.ToInt32(code, 1), 6);
                uint slot = at + 6 + (uint)BitConverter.ToInt32(code, 2);
                return _jumps[target] = code[0] == 0xFF && code[1] == 0x25 && slot >= first && slot < end;
            }

            // The id and the path of its .pdb.
            public (byte[] Id, string Path)? Pdb()
            {
                uint at = Directory(6);
                int size = BitConverter.ToInt32(_head, _optional + 112 + 8 * 6 + 4);
                for (int i = 0; at != 0 && i + 28 <= size && i < 28 * 16; i += 28)
                {
                    var entry = Read(at + (uint)i, 28);
                    uint data = BitConverter.ToUInt32(entry, 20);
                    if (BitConverter.ToUInt32(entry, 12) != 2 || data == 0) // IMAGE_DEBUG_TYPE_CODEVIEW
                        continue;
                    var record = Read(data, 24);
                    if (Encoding.ASCII.GetString(record, 0, 4) != "RSDS")
                        continue;
                    var id = new byte[16];
                    Array.Copy(record, 4, id, 0, 16);
                    return (id, Text(data + 24, 1024));
                }
                return null;
            }
        }
    }
}

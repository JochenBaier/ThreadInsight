// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ThreadInsight.Core
{
    /// <summary>
    /// The source file each class is declared in, read from a .pdb itself. DbgHelp does not tell it: all it offers is a pass
    /// over all symbols for a class's member functions (1.5 s for MariaDB's server.dll, 10 s for Godot), and the page stood
    /// still meanwhile. The .pdb has a record per class (LF_UDT_MOD_SRC_LINE): reading them and the classes' names takes a
    /// tenth of that and less.
    /// Its format: numbered streams, each cut into blocks (MSF); of those, 1 the names of streams, 2 the types, 4 the ids
    /// (with the classes' source lines), "/names" the file names.
    /// </summary>
    static class PdbClasses
    {
        /// <summary>Class -> file (Several: two of the name, in two files: one of them); null: not a .pdb as expected (or one without these records, as of /DEBUG:FASTLINK).</summary>
        public static Dictionary<string, (string File, bool Several)>? Read(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                return Read(new Msf(file));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException ||
                e is IndexOutOfRangeException || e is OverflowException || e is OutOfMemoryException)
            {
                return null; // (cut off, or of another kind: the indexes lead out of it)
            }
        }

        static Dictionary<string, (string File, bool Several)>? Read(Msf pdb)
        {
            int namesStream = NamedStream(pdb.Stream(1), "/names");
            if (namesStream < 0)
                return null;
            // The classes with a source line: type index -> its file's place in /names.
            var ids = pdb.Stream(4);
            var source = new Dictionary<uint, int>();
            foreach (var (_, at, _) in Records(ids, LF_UDT_MOD_SRC_LINE, LF_UDT_MOD_SRC_LINE))
                source[BitConverter.ToUInt32(ids, at)] = BitConverter.ToInt32(ids, at + 4);
            if (source.Count == 0)
                return null;
            var names = pdb.Stream(namesStream);
            var files = new Dictionary<int, string>();
            var types = pdb.Stream(2);
            var found = new Dictionary<string, (string File, bool Several)>(StringComparer.Ordinal);
            foreach (var (index, at, end) in Records(types, LF_CLASS, LF_UNION))
            {
                if (!source.TryGetValue(index, out int fileAt))
                    continue;
                int size = at + (BitConverter.ToUInt16(types, at - 2) == LF_UNION ? 8 : 16); // count, properties, fields (class: base, vtable)
                int name = size + NumberLength(BitConverter.ToUInt16(types, size));
                if (name >= end)
                    continue;
                if (!files.TryGetValue(fileAt, out string? sourceFile))
                    files[fileAt] = sourceFile = Text(names, 12 + fileAt, names.Length); // after its magic, version and size
                string cls = Text(types, name, end);
                found[cls] = (sourceFile, found.TryGetValue(cls, out var other) && (other.Several || !string.Equals(other.File, sourceFile, StringComparison.OrdinalIgnoreCase)));
            }
            return found;
        }

        const ushort LF_CLASS = 0x1504, LF_UNION = 0x1506, LF_UDT_MOD_SRC_LINE = 0x1607; // (0x1505: a struct)

        // The records of a type stream of kind `first` to `last`: index, where its data begins and ends.
        static IEnumerable<(uint Index, int At, int End)> Records(byte[] stream, ushort first, ushort last)
        {
            uint index = BitConverter.ToUInt32(stream, 8);
            for (int at = BitConverter.ToInt32(stream, 4); at + 4 <= stream.Length; index++)
            {
                int end = at + 2 + BitConverter.ToUInt16(stream, at);
                ushort kind = BitConverter.ToUInt16(stream, at + 2);
                if (kind >= first && kind <= last)
                    yield return (index, at + 4, Math.Min(end, stream.Length));
                if (end < at + 4)
                    yield break; // damaged
                at = end;
            }
        }

        // A number in a record: itself, or its type and then the number.
        static int NumberLength(ushort leaf) =>
            leaf < 0x8000 ? 2 : leaf == 0x8000 ? 3 : leaf <= 0x8002 ? 4 : leaf <= 0x8004 ? 6 : 10;

        static string Text(byte[] data, int at, int end)
        {
            int stop = Array.IndexOf(data, (byte)0, at, end - at);
            return Encoding.UTF8.GetString(data, at, (stop < 0 ? end : stop) - at);
        }

        // The number of a stream that has a name: a hash table of (name's place, stream) after the names.
        static int NamedStream(byte[] info, string name)
        {
            int names = 32, size = BitConverter.ToInt32(info, 28); // after version, time, age, id
            int at = names + size;
            int count = BitConverter.ToInt32(info, at);
            at += 8; // count, capacity
            at += 4 + 4 * BitConverter.ToInt32(info, at); // which places are used
            at += 4 + 4 * BitConverter.ToInt32(info, at); // which are deleted
            for (int i = 0; i < count; i++, at += 8)
                if (Text(info, names + BitConverter.ToInt32(info, at), at) == name)
                    return BitConverter.ToInt32(info, at + 4);
            return -1;
        }

        internal sealed class Msf
        {
            readonly FileStream _file;
            readonly int _blockSize;
            readonly int[] _sizes;
            readonly int[] _firstBlock; // per stream: where its blocks' numbers begin in the directory
            readonly byte[] _directory;

            public Msf(FileStream file)
            {
                _file = file;
                var head = new byte[56];
                ReadAt(0, head, 0, head.Length);
                if (Encoding.ASCII.GetString(head, 0, 24) != "Microsoft C/C++ MSF 7.00")
                    throw new IOException("not a .pdb");
                _blockSize = BitConverter.ToInt32(head, 32);
                if (_blockSize < 512 || _blockSize > 1 << 16)
                    throw new IOException("not a .pdb");
                int size = BitConverter.ToInt32(head, 44);
                var blocks = new byte[4 * Blocks(size)];
                ReadAt((long)BitConverter.ToUInt32(head, 52) * _blockSize, blocks, 0, blocks.Length);
                _directory = Join(blocks, 0, size);
                int count = BitConverter.ToInt32(_directory, 0);
                _sizes = new int[count];
                _firstBlock = new int[count];
                for (int i = 0, at = 4 + 4 * count; i < count; i++)
                {
                    _sizes[i] = Math.Max(0, BitConverter.ToInt32(_directory, 4 + 4 * i)); // -1: none
                    _firstBlock[i] = at;
                    at += 4 * Blocks(_sizes[i]);
                }
            }

            public byte[] Stream(int number) => Join(_directory, _firstBlock[number], _sizes[number]);

            int Blocks(int size) => (int)(((long)size + _blockSize - 1) / _blockSize);

            // The blocks whose numbers stand from `at` on; neighbours in one read.
            byte[] Join(byte[] numbers, int at, int size)
            {
                var data = new byte[size];
                int count = Blocks(size);
                for (int i = 0; i < count;)
                {
                    uint first = BitConverter.ToUInt32(numbers, at + 4 * i);
                    int run = 1;
                    while (i + run < count && run < 4096 && BitConverter.ToUInt32(numbers, at + 4 * (i + run)) == first + (uint)run)
                        run++;
                    int start = i * _blockSize;
                    ReadAt((long)first * _blockSize, data, start, Math.Min(run * _blockSize, size - start));
                    i += run;
                }
                return data;
            }

            void ReadAt(long position, byte[] into, int at, int count)
            {
                _file.Position = position;
                for (int got; count > 0; at += got, count -= got)
                    if ((got = _file.Read(into, at, count)) == 0)
                        throw new IOException("cut off");
            }
        }
    }
}

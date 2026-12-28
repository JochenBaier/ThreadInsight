// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ThreadInsight.Core
{
    /// <summary>
    /// A view of a section that commits nothing. The runtime only reserves its blocks (4096 slots: 5.4 GB of
    /// tables, 34 GB of rings) and commits what its threads use; .NET's MemoryMappedViewAccessor commits a
    /// reserved view whole, and every program the viewer watched took 39.5 GB of the system's commit (MariaDB
    /// under 50 clients: 98 % of it, the machine stalled). A page is read only once it is committed (asked once
    /// per region, VirtualQuery); before, it reads as zeros and <see cref="IsCommitted"/> says so.
    /// </summary>
    public sealed class RawView : IDisposable
    {
        IntPtr _base;
        readonly long _size;
        // Reads in progress and whether it is disposed, in one word (Disposed: the bit; the rest: the reads): unmapped once,
        // when it is disposed and no read is in progress. Disposed twice, it was unmapped twice (an address another view
        // may have by then), and a read after it went to freed memory: the viewer ended ("Internal CLR error").
        // Kept apart, a read that came between the last read's count reaching 0 and its look at the flag was unmapped
        // under. A read after the dispose throws ObjectDisposedException.
        int _state;
        const int Disposed = 1 << 30;
        readonly long[] _committed; // a bit per page known to be committed (they stay so while the section lives)
        readonly object _lock = new object();
        const int PageShift = 12;

        RawView(IntPtr address, long size)
        {
            _base = address;
            _size = size;
            _committed = new long[((size >> PageShift) + 64) / 64];
        }

        /// <summary>Maps <paramref name="size"/> bytes of the section from its start (read only, or read and write).</summary>
        public static RawView Map(SafeMemoryMappedFileHandle section, long size, bool write)
        {
            IntPtr address = MapViewOfFile(section, write ? FileMapWrite : FileMapRead, 0, 0, (UIntPtr)(ulong)size);
            if (address == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return new RawView(address, size);
        }

        public long Size => _size;

        void Enter()
        {
            int state;
            do
            {
                state = System.Threading.Volatile.Read(ref _state);
                if ((state & Disposed) != 0)
                    throw new ObjectDisposedException(nameof(RawView));
            }
            while (System.Threading.Interlocked.CompareExchange(ref _state, state + 1, state) != state);
        }

        void Exit()
        {
            if (System.Threading.Interlocked.Decrement(ref _state) == Disposed) // disposed, and this was the last read
                Unmap();
        }

        void Unmap()
        {
            IntPtr address = System.Threading.Interlocked.Exchange(ref _base, IntPtr.Zero);
            if (address != IntPtr.Zero)
                UnmapViewOfFile(address);
        }

        /// <summary>Whether all pages of the range are committed (readable).</summary>
        public bool IsCommitted(long offset, long length)
        {
            Enter();
            try
            {
                return Committed(offset, length);
            }
            finally
            {
                Exit();
            }
        }

        bool Committed(long offset, long length)
        {
            if (offset < 0 || length < 0 || offset + length > _size)
                return false;
            if (length == 0)
                return true;
            long first = offset >> PageShift, last = (offset + length - 1) >> PageShift;
            for (long page = first; page <= last; page++)
            {
                if ((System.Threading.Volatile.Read(ref _committed[page >> 6]) & (1L << (int)(page & 63))) != 0)
                    continue;
                // Not known yet: the region it is in, marked as far as it goes.
                if (VirtualQuery(new IntPtr(_base.ToInt64() + (page << PageShift)), out var info, (UIntPtr)(ulong)Marshal.SizeOf<MemoryInfo>()) == UIntPtr.Zero ||
                    info.State != MemCommit)
                    return false;
                long regionEnd = info.BaseAddress.ToInt64() + (long)info.RegionSize.ToUInt64() - _base.ToInt64();
                long end = Math.Min((regionEnd - 1) >> PageShift, (_size - 1) >> PageShift);
                lock (_lock)
                    for (long p = page; p <= end; p++)
                        _committed[p >> 6] |= 1L << (int)(p & 63);
                page = end;
            }
            return true;
        }

        public uint ReadUInt32(long offset)
        {
            Enter();
            try
            {
                return Committed(offset, 4) ? unchecked((uint)Marshal.ReadInt32(Add(offset))) : 0;
            }
            finally
            {
                Exit();
            }
        }

        public ulong ReadUInt64(long offset)
        {
            Enter();
            try
            {
                return Committed(offset, 8) ? unchecked((ulong)Marshal.ReadInt64(Add(offset))) : 0;
            }
            finally
            {
                Exit();
            }
        }

        public void Write(long offset, uint value)
        {
            Enter();
            try
            {
                if (Committed(offset, 4))
                    Marshal.WriteInt32(Add(offset), unchecked((int)value));
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>Copies count structs from the view; false (and zeros) if the range is not committed.</summary>
        internal bool ReadArray<T>(long offset, T[] array, int index, int count) where T : struct
        {
            // The copy itself checks nothing: a wrong place wrote over the viewer's memory.
            if (index < 0 || count < 0 || count > array.Length - index)
                throw new ArgumentOutOfRangeException(nameof(count), $"{count} items at {index} of an array of {array.Length}");
            if (offset < 0)
                throw new ArgumentOutOfRangeException(nameof(offset));
            int size = Marshal.SizeOf<T>();
            long bytes = (long)size * count;
            if (count == 0)
                return true;
            Enter();
            try
            {
                if (!Committed(offset, bytes))
                {
                    Array.Clear(array, index, count);
                    return false;
                }
                var pin = GCHandle.Alloc(array, GCHandleType.Pinned);
                try
                {
                    CopyMemory(new IntPtr(pin.AddrOfPinnedObject().ToInt64() + (long)index * size), Add(offset), (UIntPtr)(ulong)bytes);
                }
                finally
                {
                    pin.Free();
                }
                return true;
            }
            finally
            {
                Exit();
            }
        }

        IntPtr Add(long offset) => new IntPtr(_base.ToInt64() + offset);

        public void Dispose()
        {
            int state;
            do
            {
                state = System.Threading.Volatile.Read(ref _state);
                if ((state & Disposed) != 0)
                    return; // disposed before
            }
            while (System.Threading.Interlocked.CompareExchange(ref _state, state | Disposed, state) != state);
            if (state == 0) // no read in progress: now; else the last one does it
                Unmap();
        }

        const uint FileMapWrite = 0x2, FileMapRead = 0x4, MemCommit = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryInfo
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public uint PartitionId; // padding on x64 (WORD + alignment)
            public UIntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
            public uint Alignment;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr MapViewOfFile(SafeMemoryMappedFileHandle section, uint access, uint offsetHigh, uint offsetLow, UIntPtr size);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool UnmapViewOfFile(IntPtr address);

        [DllImport("kernel32.dll")]
        static extern UIntPtr VirtualQuery(IntPtr address, out MemoryInfo info, UIntPtr length);

        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
        static extern void CopyMemory(IntPtr destination, IntPtr source, UIntPtr length);
    }
}

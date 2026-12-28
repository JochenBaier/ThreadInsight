// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// DLLs that come and go between the viewer's full checks of the module list (one a second), with this process as the program:
// the functions at their addresses are asked for again at once, else a new DLL's have the names of the one before.
using System.Runtime.InteropServices;
using ThreadInsight.Core;

static class SwappedDlls
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string file);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string file);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAlloc(IntPtr address, nint size, uint type, uint protect);
    [DllImport("kernel32.dll")] static extern bool VirtualFree(IntPtr address, nint size, uint type);

    const string Dll = "cabinet.dll"; // a small one of Windows, not in use here

    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    static ulong Load()
    {
        IntPtr module = LoadLibraryW(Dll);
        Require(module != IntPtr.Zero, $"{Dll} not loaded");
        return (ulong)module.ToInt64();
    }

    static void Unload(ulong module)
    {
        Require(FreeLibrary((IntPtr)(long)module) && GetModuleHandleW(Dll) == IntPtr.Zero, $"{Dll} still loaded");
    }

    static bool Changed(SymbolResolver symbols, ulong module)
    {
        symbols.CheckModules();
        return symbols.TakeChangedModules().Any(m => m.Base == module);
    }

    /// <summary>Seen by an update while no DLL is there: the next one at its place is seen by the first update after it.</summary>
    public static void SeenInTheGap()
    {
        Require(GetModuleHandleW(Dll) == IntPtr.Zero, $"{Dll} in use here");
        ulong module = Load();
        using var symbols = new SymbolResolver(Environment.ProcessId);
        Require(symbols.StampOf(module) != 0, "no build stamp"); // as the lookup of a function in it does
        Require(!Changed(symbols, module), "nothing changed yet");
        Unload(module);
        Require(Changed(symbols, module), "unloaded: not seen");
        Require(!Changed(symbols, module), "still nothing there: changed again");
        Require(Load() == module, "loaded elsewhere: this check needs the same place");
        try
        {
            Require(Changed(symbols, module), "loaded after the gap: not seen at once");
            Require(!Changed(symbols, module), "loaded once: seen twice");
        }
        finally { Unload(module); }
    }

    /// <summary>Loaded and unloaded between two full checks: gone, too.</summary>
    public static void ShortlyThere()
    {
        Require(GetModuleHandleW(Dll) == IntPtr.Zero, $"{Dll} in use here");
        using var symbols = new SymbolResolver(Environment.ProcessId);
        ulong module = Load();
        symbols.LoadModules(); // as the lookup of a function in it does
        uint stamp = symbols.StampOf(module);
        Unload(module);
        Require(stamp != 0, "no build stamp");
        Require(Changed(symbols, module), "unloaded: not seen");
        Require(!Changed(symbols, module), "unloaded once: seen twice");
    }

    static int FullChecks(SymbolResolver symbols, int updates, Action<int>? before = null)
    {
        int full = 0;
        for (int i = 0; i < updates; i++)
        {
            before?.Invoke(i);
            int was = symbols.ListReads;
            symbols.CheckModules();
            full += symbols.ListReads - was;
        }
        return full;
    }

    /// <summary>A lookup saw it, the next one read the list without it, both between two checks.</summary>
    public static void GoneBetweenLookups()
    {
        Require(GetModuleHandleW(Dll) == IntPtr.Zero, $"{Dll} in use here");
        using var symbols = new SymbolResolver(Environment.ProcessId);
        ulong module = Load();
        symbols.LoadModules();
        uint stamp = symbols.StampOf(module);
        Unload(module);
        Require(stamp != 0, "no build stamp");
        symbols.LoadModules();
        Require(Changed(symbols, module), "unloaded: not seen");
        int full = FullChecks(symbols, 20);
        Require(full <= 1, $"{full} full checks in the next 20 updates"); // 1: a second has passed
    }

    public static void OtherMemoryThere()
    {
        Require(GetModuleHandleW(Dll) == IntPtr.Zero, $"{Dll} in use here");
        ulong module = Load();
        using var symbols = new SymbolResolver(Environment.ProcessId);
        Require(symbols.StampOf(module) != 0, "no build stamp");
        Unload(module);
        Require(Changed(symbols, module), "unloaded: not seen");
        IntPtr memory = VirtualAlloc((IntPtr)(long)module, 0x1000, 0x3000 /*reserve, commit*/, 4 /*read, write*/);
        Require((ulong)memory.ToInt64() == module, "no memory at the DLL's place: this check needs it");
        try
        {
            int full = FullChecks(symbols, 20, i => Marshal.WriteInt32(memory, 8, i % 2 * 5));
            Require(full <= 1, $"{full} full checks in 20 updates");
        }
        finally { VirtualFree(memory, 0, 0x8000 /*release*/); }
    }
}

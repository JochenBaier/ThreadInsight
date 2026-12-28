// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Collections.Generic;

namespace ThreadInsight.Core
{
    /// <summary>
    /// What the model asks the program's symbols (SymbolResolver, DbgHelp on the live process), or a
    /// recording's answers to it (Replay).
    /// </summary>
    public interface ISymbols
    {
        FunctionSymbol Resolve(ulong address);
        /// <summary>Address ranges of modules loaded, unloaded or replaced since the last call.</summary>
        IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules();
        /// <summary>The program's modules in the order they were loaded.</summary>
        IReadOnlyList<string> ModuleOrder { get; }
        string? ClassOfFunction(string module, string name);
        string Distinction(FunctionSymbol symbol, FunctionSymbol other);
    }

    /// <summary>
    /// What the model reads from the runtime's OS block (OsBlock: hooked OS functions, handles, locks,
    /// thread starts, muted functions), or a recording's state of it (Replay).
    /// </summary>
    public interface IOsState
    {
        IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> Apis { get; }
        IReadOnlyDictionary<ulong, OsHandle> Handles { get; }
        (bool Known, OsHandle? Handle) HandleAt(ulong handle, ulong tsc);
        bool IsMuted(ulong function);
        /// <summary>An OS function that may be muted: a signal (kOsApiThin in lv_shared.h).</summary>
        bool IsSignal(ulong api);
        int MutedCount { get; }
        int MutedMax { get; }
        /// <param name="sections">The critical sections waited for now.</param>
        LockOwners ReadLockOwners(IReadOnlyCollection<ulong> sections);
        IReadOnlyDictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> ReadThreadStarts();
    }
}

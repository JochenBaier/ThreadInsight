// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ThreadInsight.Core
{
    public sealed class FunctionSymbol
    {
        public FunctionSymbol(ulong address, string module, string name, string? className, string? sourceFile, bool resolved,
            bool isInstanceMethod = false, ulong offset = 0)
        {
            IsInstanceMethod = isInstanceMethod;
            Offset = offset;
            Address = address;
            Module = module;
            Name = name;
            ClassName = className;
            SourceFile = sourceFile;
            Resolved = resolved;
        }

        public ulong Address { get; }
        public ulong Offset { get; }       // from the module's base (its RVA): the same wherever the module is loaded
        internal ulong ModuleBase { get; set; }
        internal uint TypeIndex { get; set; }  // its function type in the PDB (parameters)
        public string Module { get; }
        public string Name { get; }        // undecorated, e.g. "Physics::step"
        /// <summary>Its name as the compiler gave it: of a C++17 lambda with its hash ("&lt;lambda_584eb…&gt;"), not its line.</summary>
        internal string CompilerName { get => _compilerName ?? Name; set => _compilerName = value; }
        string? _compilerName;
        /// <summary>The object file its code is from (null: not known): a static function of a header has a copy in each.</summary>
        internal string? Unit => UnitOf?.Invoke();
        internal Func<string?>? UnitOf { get; set; }
        /// <summary>The file a class of its module is declared in, by the class's name in the PDB (null: not known, or two of
        /// the name in two files).</summary>
        internal Func<string, string?>? ClassFileOf { get; set; }
        public string? ClassName { get; }  // from the PDB type info; null for free functions
        public bool IsInstanceMethod { get; } // non-static member function: rcx at entry is `this`
        public string? SourceFile { get; } // null when there is no line information
        public int SourceLine { get; internal set; } // the line of its start in SourceFile (0: not known)
        public bool Resolved { get; }
        /// <summary>Its module was built on this PC, or no module of the program was (a build from
        /// elsewhere as a whole): code whose source is missing here is still the program's own.</summary>
        public bool ModuleBuiltHere { get; internal set; } = true;
        /// <summary>Its module's build stamp (its link time and the id of its debug information, from the program's memory;
        /// 0: not read): a DLL rebuilt and loaded again has other functions at the same offsets.</summary>
        public uint ModuleStamp { get; internal set; }
    }

    /// <summary>
    /// Resolves addresses in another process with DbgHelp. DbgHelp is not thread-safe: use one
    /// instance from one thread only.
    /// </summary>
    public sealed class SymbolResolver : IDisposable, ISymbols
    {
        const uint SYMOPT_UNDNAME = 0x2, SYMOPT_DEFERRED_LOADS = 0x4, SYMOPT_LOAD_LINES = 0x10, SYMOPT_FAIL_CRITICAL_ERRORS = 0x200;
        const int SymbolInfoSize = 88, MaxName = 2000, LineInfoSize = 40; // MaxName: MAX_SYM_NAME

        readonly int _pid;
        readonly IntPtr _process;
        readonly IntPtr _symbol = Marshal.AllocHGlobal(SymbolInfoSize + MaxName * 2);
        readonly IntPtr _line = Marshal.AllocHGlobal(LineInfoSize);
        readonly Dictionary<ulong, FunctionSymbol> _cache = new Dictionary<ulong, FunctionSymbol>();
        readonly Dictionary<string, string?> _ownerClasses = new Dictionary<string, string?>();
        readonly Stopwatch _sinceRefresh = Stopwatch.StartNew();
        List<(ulong Base, ulong End, string Name, string Path)> _modules = new List<(ulong, ulong, string, string)>();
        // Lookup can refresh _modules too. Only CheckModules advances this baseline, so those
        // refreshes cannot hide a load/unload from the model's address-cache invalidation.
        List<(ulong Base, ulong End, string Name, string Path)> _checkedModules = new List<(ulong, ulong, string, string)>();
        readonly Dictionary<ulong, int> _reloads = new Dictionary<ulong, int>(); // per module base: its symbols loaded again
        List<string> _moduleFiles = new List<string>(); // their file names ("dbclient.dll"), same order

        public SymbolResolver(int pid)
        {
            _pid = pid;
            _process = OpenProcess(0x0400 /*QUERY_INFORMATION*/ | 0x0010 /*VM_READ*/, false, pid);
            if (_process == IntPtr.Zero)
            {
                int denied = Marshal.GetLastWin32Error();
                Dispose();
                throw new InvalidOperationException($"Cannot open process {pid} (error {denied}).");
            }
            try
            {
                Initialize();
            }
            catch
            {
                Dispose(); // nobody has the object to do it
                throw;
            }
        }

        void Initialize()
        {
            SymSetOptions(SYMOPT_UNDNAME | SYMOPT_DEFERRED_LOADS | SYMOPT_LOAD_LINES | SYMOPT_FAIL_CRITICAL_ERRORS);
            // Invading the process, dbghelp reads its module list. A program loading DLLs right now (at
            // its start, "Attach to next new process" attaches then) changes the list meanwhile: it fails
            // with STATUS_INFO_LENGTH_MISMATCH (0xC0000004, -1073741820), and the viewer showed nothing (in
            // about one check round of twenty). Again a moment later; else without the list, read then.
            bool ready = false;
            int error = 0;
            for (int i = 0; i < 20 && !ready; i++)
            {
                ready = SymInitializeW(_process, null, true);
                if (!ready)
                {
                    error = Marshal.GetLastWin32Error();
                    SymCleanup(_process);
                    System.Threading.Thread.Sleep(50);
                }
            }
            if (!ready)
            {
                if (!SymInitializeW(_process, null, false))
                    throw new InvalidOperationException($"SymInitialize failed for process {_pid} (error {error}, then {Marshal.GetLastWin32Error()}).");
                SymRefreshModuleList(_process);
            }
            LoadModules();
            _checkedModules = _modules;
        }

        /// <summary>
        /// Loads the symbols of the program's own modules (the exe's folder) now; else each loads at
        /// its first lookup, in the viewer's first update. Called while the program waits at its start.
        /// </summary>
        public void Preload()
        {
            if (_modules.Count == 0 || string.IsNullOrEmpty(_modules[0].Path))
                return;
            string? folder = Path.GetDirectoryName(_modules.FirstOrDefault(m => m.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Path ?? _modules[0].Path);
            foreach (var m in _modules.Where(m => folder != null && string.Equals(Path.GetDirectoryName(m.Path), folder, StringComparison.OrdinalIgnoreCase)))
                Lookup(m.Base + 0x1000); // a lookup in a module loads its symbols (deferred loads)
        }

        /// <summary>
        /// The program's main function (main, wmain, WinMain or wWinMain), as the runtime names it: the return address of its
        /// _penter call. 0: none found, or it has no hooks (MFC's WinMain: the program's own functions come below it).
        /// Found from the exe's entry point, down the C runtime's start code (mainCRTStartup, __scrt_common_main_seh, invoke_main),
        /// by address. Not by name: DbgHelp reads all symbols of the exe for a name that is not there (WinMain in a console
        /// program), 1 to 1.6 s each with a .pdb of 300 to 500 MB, while the program ran and the page was empty.
        /// </summary>
        public ulong ProgramMain()
        {
            var exe = _modules.FirstOrDefault(m => m.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            var header = new byte[0x400];
            if (exe.Name == null || _released || !ReadProcessMemory(_process, new IntPtr((long)exe.Base), header, header.Length, out _))
                return 0;
            uint pe = BitConverter.ToUInt32(header, 0x3C);
            if (pe > header.Length - 0x2C)
                return 0;
            var seen = new HashSet<ulong>();
            var queue = new Queue<(ulong Address, int Depth)>();
            queue.Enqueue((exe.Base + BitConverter.ToUInt32(header, (int)pe + 0x28), 0)); // AddressOfEntryPoint
            while (queue.Count > 0)
            {
                var (at, depth) = queue.Dequeue();
                ulong function = ThroughJumps(at);
                if (function < exe.Base || function >= exe.End || !seen.Add(function) || StartOf(function, out uint size) is not string name)
                    continue;
                if (name == "main" || name == "wmain" || name == "WinMain" || name == "wWinMain")
                {
                    if (HookCall(function) is ulong id && id != 0)
                        return id;
                }
                else if (depth > 0 && !IsRuntimeStart(name)) // (0: the entry point, maybe the program's own)
                    continue;
                var code = new byte[Math.Min(size == 0 ? 1024 : size, 8192)];
                if (depth >= 8 || !ReadProcessMemory(_process, new IntPtr((long)function), code, code.Length, out _))
                    continue;
                for (int i = 0; i + 5 <= code.Length; i++)
                    if (code[i] == 0xE8 || code[i] == 0xE9) // call, or a jump as the last call
                    {
                        ulong target = function + (ulong)i + 5 + (ulong)(long)BitConverter.ToInt32(code, i + 1);
                        if (target >= exe.Base && target < exe.End)
                            queue.Enqueue((target, depth + 1));
                    }
            }
            return 0;
        }

        // The C runtime's functions between the entry point and main, and Qt's between its WinMain and main.
        static bool IsRuntimeStart(string name) =>
            name.EndsWith("mainCRTStartup", StringComparison.OrdinalIgnoreCase) || name.StartsWith("__scrt_common_main", StringComparison.Ordinal) ||
            name == "invoke_main" || name.StartsWith("qtEntryPoint", StringComparison.Ordinal);

        // The function that starts at this very address: its name and size (null: none does).
        string? StartOf(ulong address, out uint size)
        {
            Marshal.WriteInt32(_symbol, 0, SymbolInfoSize);
            Marshal.WriteInt32(_symbol, 80, MaxName);
            bool found = SymFromAddrW(_process, address, out ulong into, _symbol) && into == 0;
            size = found ? (uint)Marshal.ReadInt32(_symbol, 28) : 0;
            return found ? NameOf(_symbol) : null;
        }

        // Through the jump table of an incremental link.
        ulong ThroughJumps(ulong target)
        {
            var jump = new byte[5];
            for (int i = 0; i < 2 && ReadProcessMemory(_process, new IntPtr((long)target), jump, jump.Length, out _) && jump[0] == 0xE9; i++)
                target += 5 + (ulong)(long)BitConverter.ToInt32(jump, 1);
            return target;
        }

        // The return address of a function's call of _penter, right after its prolog (a Debug build fills its frame first).
        ulong HookCall(ulong function)
        {
            var code = new byte[256];
            if (!ReadProcessMemory(_process, new IntPtr((long)function), code, code.Length, out _))
                return 0;
            for (int i = 0; i + 5 <= code.Length; i++)
                if (code[i] == 0xE8 && IsPenter(function + (ulong)i + 5 + (ulong)(long)BitConverter.ToInt32(code, i + 1)))
                    return function + (ulong)i + 5;
            return 0;
        }

        bool IsPenter(ulong target) => StartOf(ThroughJumps(target), out _)?.TrimStart('_') == "penter";

        public int Refreshes { get; private set; }

        /// <summary>
        /// The program has ended and its last page is made: DbgHelp's files closed. It keeps the .pdb files open, and the
        /// program's next build could not write them as long as the viewer showed the ended program. What was resolved so far
        /// is still answered (from the caches here); anything else has no name (the files may belong to another build by then).
        /// </summary>
        public void ReleaseFiles()
        {
            if (_released)
                return;
            _released = true;
            SymCleanup(_process);
        }
        bool _released;

        public FunctionSymbol Resolve(ulong address)
        {
            // Not found: tried again after the next refresh of the module list (at most once a second),
            // MaxTries times. Before, a function of a DLL loaded within a second of the last refresh (a
            // delay-loaded DLL right after the attach) stayed without a name for good.
            // In no module known: a module loaded since the list was read (its code ran, so it is
            // loaded): the list read again right away (at most every 100 ms, the first time at once).
            // Else the name came a second later, and a thread kind named after the address meanwhile.
            double wait = _cache.TryGetValue(address, out var symbol) && symbol.Module != "?" ? 1 : Refreshes == 0 ? 0 : 0.1;
            if (_released && symbol == null)
                Perf.Count("symbols: not known at the end", 1);
            if (_released)
                return symbol ?? (_cache[address] = new FunctionSymbol(address, ModuleAt(address), $"0x{address:X}", null, null, false));
            if (symbol != null &&
                (symbol.Resolved || !_unresolved.TryGetValue(address, out var tried) ||
                 tried.Tries >= MaxTries || tried.Refresh == Refreshes && _sinceRefresh.Elapsed.TotalSeconds <= wait))
                return symbol;
            symbol = Lookup(address);
            wait = symbol.Module != "?" ? 1 : Refreshes == 0 ? 0 : 0.1;
            if (!symbol.Resolved && _sinceRefresh.Elapsed.TotalSeconds > wait)
            {
                // Probably in a DLL loaded after we attached.
                SymRefreshModuleList(_process);
                LoadModules();
                Refreshes++;
                _sinceRefresh.Restart();
                symbol = Lookup(address);
                // Still none in a module of the process: DbgHelp took the module while it was being
                // loaded (a delay-loaded DLL right after the attach) and keeps it without symbols. Its
                // symbols loaded again (a few times at most: a module without a PDB stays without).
                if (!symbol.Resolved && ReloadModule(address))
                    symbol = Lookup(address);
            }
            _cache[address] = symbol;
            if (symbol.Resolved)
                _unresolved.Remove(address);
            else
                _unresolved[address] = (Refreshes, (_unresolved.TryGetValue(address, out var before) ? before.Tries : 0) + 1);
            return symbol;
        }
        const int MaxTries = 10;
        readonly Dictionary<ulong, (int Refresh, int Tries)> _unresolved = new Dictionary<ulong, (int, int)>();

        /// <summary>
        /// Reads the module list again (at most once a second). Changed ranges, including newly loaded
        /// modules, lose their cached symbols and former identities. TakeChangedModules tells which.
        /// </summary>
        public void CheckModules()
        {
            if (_released)
                return;
            // At every update: the known modules' build stamps (a few small reads each). A plugin swapped right
            // away (unloaded, its next build loaded at once) had its new thread named after the old
            // build's functions until the next full check, a second later; renamed then, the old
            // kind's tree went with it.
            bool swapped = _stamps.Any(kv => ReadStamp(kv.Key) != kv.Value);
            // The same with a moment between the two in which an update came: the place of the unloaded one had no stamp to
            // compare any more, and the next build's functions had the old names until the full check. (Mapped, but not in the
            // module list yet: again at the next updates, MaxTries times.)
            foreach (ulong place in _left.Keys.ToList())
                if (ReadStamp(place) == 0)
                    _left[place] = 0;
                else if (_left[place] < MaxTries)
                {
                    _left[place]++;
                    swapped = true;
                }
            if (!swapped && _sinceCheck.Elapsed.TotalSeconds < 1)
                return;
            _sinceCheck.Restart();
            var beforeLoad = _modules;
            LoadModules();
            if (ReferenceEquals(beforeLoad, _modules))
                return; // the process ended: the list stays
            // Loaded and unloaded since the last check (a lookup read the list meanwhile): was there, too.
            var before = _checkedModules.Concat(_seen.Values.Where(m => !_checkedModules.Any(c => c.Base == m.Base) && !_modules.Any(n => n.Base == m.Base))).ToList();
            _seen.Clear();
            var changed = ChangedModuleRanges(before, _modules,
                b => !_stamps.TryGetValue(b, out uint stamp) || ReadStamp(b) == stamp);
            foreach (var m in _modules)
                _left.Remove(m.Base);
            _checkedModules = _modules;
            foreach (var old in changed)
            {
                _changed.Add((old.Base, old.End));
                if (!_modules.Any(m => m.Base == old.Base))
                    _left[old.Base] = 0;
                bool In(ulong a) => a >= old.Base && a < old.End;
                foreach (ulong a in _cache.Keys.Where(In).ToList())
                    _cache.Remove(a);
                foreach (ulong a in _unresolved.Keys.Where(In).ToList())
                    _unresolved.Remove(a);
                foreach (ulong a in _codeNames.Keys.Where(In).ToList())
                    _codeNames.Remove(a);
                foreach (var key in _fileLines.Keys.Where(k => k.Item1 == old.Base).ToList())
                    _fileLines.Remove(key);
                _builtHere.Remove(old.Base);
                foreach (var key in _classSource.Keys.Where(k => k.Item1 == old.Base).ToList())
                    _classSource.Remove(key); // another build there: its classes' files anew
                _classMembers.Remove(old.Base);
                _classFiles.Remove(old.Base);
                _stamps.Remove(old.Base);
                _reloads.Remove(old.Base);
                SymUnloadModule64(_process, old.Base);
            }
            // Of none in the list (loaded and gone in the middle of a lookup): else a full check at every update from now on.
            foreach (ulong gone in _stamps.Keys.Where(b => !_modules.Any(m => m.Base == b)).ToList())
                _stamps.Remove(gone);
            if (_changed.Count > 0)
            {
                SymRefreshModuleList(_process);
                Refreshes++;
            }
        }

        internal static List<(ulong Base, ulong End)> ChangedModuleRanges(
            IReadOnlyList<(ulong Base, ulong End, string Name, string Path)> before,
            IReadOnlyList<(ulong Base, ulong End, string Name, string Path)> after, Func<ulong, bool> sameStamp)
        {
            var changed = before.Where(old => !after.Any(m => m.Base == old.Base && m.End == old.End &&
                    string.Equals(m.Path, old.Path, StringComparison.OrdinalIgnoreCase)) || !sameStamp(old.Base))
                .Select(m => (m.Base, m.End)).ToList();
            // During an unload gap, the still-present pair tables can cache their former identities
            // again. A new module must invalidate that range even when no module occupied it at the
            // previous check (and even when its symbols were already resolved by a lookup).
            changed.AddRange(after.Where(m => !before.Any(b => b.Base == m.Base)).Select(m => (m.Base, m.End)));
            return changed;
        }
        // Every module in a list read since the last check, by its base.
        readonly Dictionary<ulong, (ulong Base, ulong End, string Name, string Path)> _seen = new Dictionary<ulong, (ulong, ulong, string, string)>();
        readonly Dictionary<ulong, int> _left = new Dictionary<ulong, int>(); // where a module was unloaded, none loaded since: tries
        readonly Stopwatch _sinceCheck = Stopwatch.StartNew();
        readonly List<(ulong Base, ulong End)> _changed = new List<(ulong, ulong)>();

        /// <summary>Address ranges of modules loaded, unloaded or replaced since the last call.</summary>
        public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules()
        {
            if (_changed.Count == 0)
                return Array.Empty<(ulong, ulong)>();
            var changed = _changed.ToList();
            _changed.Clear();
            return changed;
        }

        /// <summary>The program's modules (exe, dlls) in the order they were loaded (as Windows lists them).</summary>
        public IReadOnlyList<string> ModuleOrder => _moduleFiles.ToList();

        internal int ListReads { get; private set; } // for the checks

        internal void LoadModules()
        {
            ListReads++;
            try
            {
                using (var p = Process.GetProcessById(_pid))
                {
                    var modules = p.Modules.Cast<ProcessModule>().ToList();
                    _moduleFiles = modules.Select(m => m.ModuleName).ToList();
                    _modules = modules
                        .Select(m => ((ulong)m.BaseAddress.ToInt64(), (ulong)m.BaseAddress.ToInt64() + (ulong)m.ModuleMemorySize,
                            Path.GetFileNameWithoutExtension(m.ModuleName), m.FileName))
                        .ToList();
                    foreach (var m in _modules)
                        _seen[m.Base] = m;
                }
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
            {
                // The process has exited; keep the modules we know.
            }
        }

        bool ReloadModule(ulong address)
        {
            foreach (var m in _modules)
                if (address >= m.Base && address < m.End)
                {
                    _reloads.TryGetValue(m.Base, out int done);
                    if (done >= 3 || string.IsNullOrEmpty(m.Path))
                        return false;
                    _reloads[m.Base] = done + 1;
                    SymUnloadModule64(_process, m.Base);
                    return SymLoadModuleExW(_process, IntPtr.Zero, m.Path, null, m.Base, (uint)(m.End - m.Base), IntPtr.Zero, 0) != 0;
                }
            return false;
        }

        string ModuleAt(ulong address)
        {
            foreach (var m in _modules)
                if (address >= m.Base && address < m.End)
                    return m.Name;
            return "?";
        }

        // For tests (THREADINSIGHT_SLOW_NAMES=ms,count): each of the first `count` names takes that many ms more (a slow PC, a virus
        // scanner reading the symbol files).
        static readonly int[] SlowNames = (Environment.GetEnvironmentVariable("THREADINSIGHT_SLOW_NAMES") ?? "").Split(',')
            .Select(s => int.TryParse(s, out int n) ? n : 0).ToArray();
        int _slowed;

        FunctionSymbol Lookup(ulong address)
        {
            using var timed = Perf.Time("symbols: lookup");
            if (SlowNames.Length == 2 && _slowed < SlowNames[1])
            {
                _slowed++;
                System.Threading.Thread.Sleep(SlowNames[0]);
            }
            string module = ModuleAt(address);

            Marshal.WriteInt32(_symbol, 0, SymbolInfoSize);
            Marshal.WriteInt32(_symbol, 80, MaxName);
            if (!SymFromAddrW(_process, address, out _, _symbol))
                return new FunctionSymbol(address, module, $"0x{address:X}", null, null, false);
            if (module == "?")
            {
                // DbgHelp knows a module our list has not yet (read while a plugin was swapped: the old
                // build unloaded, the new one not loaded yet): the list again, else its functions were
                // of module "?" (another band, named apart from the old build's as "[?]").
                LoadModules();
                foreach (var m in _modules)
                    if (address >= m.Base && address < m.End)
                        module = m.Name;
            }
            string name = NameOf(_symbol);
            uint typeIndex = (uint)Marshal.ReadInt32(_symbol, 4);
            uint index = (uint)Marshal.ReadInt32(_symbol, 24);
            ulong modBase = (ulong)Marshal.ReadInt64(_symbol, 32);

            string? file = null;
            int sourceLine = 0;
            Marshal.WriteInt32(_line, 0, LineInfoSize);
            if (LineAt(address, (ulong)Marshal.ReadInt64(_symbol, 56) + (uint)Marshal.ReadInt32(_symbol, 28)))
            {
                file = Marshal.PtrToStringUni(Marshal.ReadIntPtr(_line, 24));
                sourceLine = Marshal.ReadInt32(_line, 16);
            }
            // A lambda compiled as C++17 or older: its closure "<lambda_<hash>>" names no function it is
            // in ("<lambda_584eb…>::operator()"; C++20 names it: "`connection::do_read'::`2'::<lambda_1>").
            // Named like C++20 after the function it is in, found by its line: the nearest code at or
            // before it in its file that is not a lambda. Also makes a library's lambda library code
            // (spdlog's thread pool worker).
            // A block of one ("`<lambda_584eb…>::operator()'::`1'::catch$0"): the same, by the lambda's line, not the block's. That is
            // the first of its lines: its entry can be on its last one (a lambda whose } is on a line with code).
            string compilerName = name;
            if (file != null && HashedLambda.Match(name) is var hashed && hashed.Success)
            {
                int line = Marshal.ReadInt32(_line, 16);
                string block = hashed.Groups[1].Value; // "`" or ""
                string? lambda = block.Length > 0 && name.IndexOf('\'') is int end && end > 0 ? name.Substring(1, end - 1) :
                    name.EndsWith("::operator()", StringComparison.Ordinal) ? name : null;
                if (OwnerOf(modBase, file, ref line, lambda, address) is string owner)
                    name = $"{block}`{owner}'::<lambda_line_{line}>" + name.Substring(hashed.Length - 2);
                // Its hash is another one in each .cpp that includes the header it is in: which one of its line there instead.
                if (lambda != null && NumberOnLine(modBase, file, line, lambda, address) is int number)
                    compilerName = $"{block}<lambda_line_{line}.{number}>" + compilerName.Substring(hashed.Length - 2);
            }
            string? cls = ClassOf(modBase, index, typeIndex);
            // A constructor, destructor or assignment the compiler wrote has no line in the PDB, and was taken for runtime
            // code (7-Zip's CEncoderInfo::~CEncoderInfo: hidden, its frees shown as its caller's). Its class's
            // source instead (another member's file), when that is the program's own: whose class it is, and where it is.
            if (file == null && cls != null && FunctionInfo.IsSpecialMember(name) && ClassSource(modBase, cls) is string classFile)
                file = classFile;
            // Only function types of non-static member functions have an object (this) pointer type.
            const int TI_GET_OBJECTPOINTERTYPE = 34;
            bool instance = cls != null && SymGetTypeInfo(_process, modBase, typeIndex, TI_GET_OBJECTPOINTERTYPE, out uint _);
            return new FunctionSymbol(address, module, name, cls, file, true, instance, address - modBase)
            {
                CompilerName = compilerName, ClassFileOf = c => ClassFile(modBase, c), UnitOf = file == null ? null : () => UnitAt(modBase, file, address), ModuleBase = modBase, TypeIndex = typeIndex, ModuleStamp = StampOf(modBase), SourceLine = sourceLine,
                ModuleBuiltHere = file == null || SourceHere(file) || BuiltHere(modBase) || !AnyBuiltHere(),
            };
        }

        // Whether a source file is on this PC: asked once per file, not for each of its functions (a path on a network drive or
        // checked by a virus scanner takes milliseconds, and a large program's first updates look up thousands of names).
        readonly Dictionary<string, bool> _sourceHere = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool SourceHere(string path) =>
            _sourceHere.TryGetValue(path, out bool here) ? here : _sourceHere[path] = File.Exists(path);

        // The module's build stamp, from its PE header in the program's memory (the file on disk may be
        // a newer build already): e_lfanew at 0x3C, the link time 8 bytes into the PE header.
        readonly Dictionary<ulong, uint> _stamps = new Dictionary<ulong, uint>();
        internal uint StampOf(ulong modBase)
        {
            if (_stamps.TryGetValue(modBase, out uint known))
                return known;
            uint stamp = ReadStamp(modBase);
            if (stamp != 0)
                _stamps[modBase] = stamp; // not "nothing there": the next module loaded there has its own
            return stamp;
        }

        // (Read again at every update, for each module: the buffers are kept.)
        [ThreadStatic] static byte[]? t_header, t_debug, t_debugId;
        uint ReadStamp(ulong modBase)
        {
            var header = t_header ??= new byte[0x400];
            if (!Read(0, header, header.Length))
                return 0;
            uint pe = BitConverter.ToUInt32(header, 0x3C);
            // "MZ", "PE\0\0": a module, not other memory where one was.
            if (BitConverter.ToUInt16(header, 0) != 0x5A4D || pe > header.Length - 8 - 4 || BitConverter.ToUInt32(header, (int)pe) != 0x4550)
                return 0;
            uint stamp = BitConverter.ToUInt32(header, (int)pe + 8);
            // With the id of its debug information, new with every build: the time is in seconds, and two builds of a DLL made
            // in the same second were one (a plugin swapped for the other kept its functions' names). In the
            // debug directory (x64: the 7th data directory), the entry of type CodeView: "RSDS", the id (16 bytes), its age.
            int debug = (int)pe + 24 + 112 + 6 * 8;
            if (debug > header.Length - 8 || BitConverter.ToUInt16(header, (int)pe + 24) != 0x20B)
                return stamp;
            var entries = t_debug ??= new byte[28 * 16];
            int used = (int)Math.Min(BitConverter.ToUInt32(header, debug + 4), (uint)entries.Length);
            if (used == 0 || !Read(BitConverter.ToUInt32(header, debug), entries, used))
                return stamp;
            var id = t_debugId ??= new byte[24];
            for (int at = 0; at + 28 <= used; at += 28)
            {
                if (BitConverter.ToUInt32(entries, at + 12) != 2 || BitConverter.ToUInt32(entries, at + 16) < id.Length ||
                    !Read(BitConverter.ToUInt32(entries, at + 20), id, id.Length) || BitConverter.ToUInt32(id, 0) != 0x53445352)
                    continue;
                for (int n = 4; n < id.Length; n += 4)
                    stamp = unchecked(stamp * 16777619 ^ BitConverter.ToUInt32(id, n));
                return stamp != 0 ? stamp : 1;
            }
            return stamp;

            bool Read(uint offset, byte[] into, int size) =>
                ReadProcessMemory(_process, new IntPtr((long)(modBase + offset)), into, size, out _);
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, int size, out IntPtr read);

        // A class's source file, if that is a file of the program's own (not system, VS or library code; on this PC); null if
        // not (a library's class, a class built elsewhere). From the .pdb's record of the class; without these records: the
        // first of its member functions with a line in such a file.
        readonly Dictionary<(ulong, string), string?> _classSource = new Dictionary<(ulong, string), string?>();
        string? ClassSource(ulong modBase, string cls)
        {
            if (_classSource.TryGetValue((modBase, cls), out string? known))
                return known;
            using var timed = Perf.Time("symbols: class source");
            string? found = null;
            // A module with none of its own sources on this PC (a library's DLL with a full PDB) has no class's either:
            // not worth reading them.
            if (!BuiltHere(modBase))
                return _classSource[(modBase, cls)] = null;
            if (ClassFiles(modBase) is Dictionary<string, (string File, bool Several)> files)
                return _classSource[(modBase, cls)] = files.TryGetValue(cls, out var its) && !FunctionInfo.IsLibraryPath(its.File) && SourceHere(its.File) ? its.File : null;
            if (!ClassMembers(modBase).TryGetValue(cls, out var addresses))
                return _classSource[(modBase, cls)] = null;
            foreach (ulong address in addresses)
            {
                Marshal.WriteInt32(_line, 0, LineInfoSize);
                if (!SymGetLineFromAddrW64(_process, address, out _, _line))
                    continue;
                string? path = Marshal.PtrToStringUni(Marshal.ReadIntPtr(_line, 24));
                if (path != null && !FunctionInfo.IsLibraryPath(path) && SourceHere(path))
                {
                    found = path;
                    break;
                }
            }
            return _classSource[(modBase, cls)] = found;
        }

        // Per module: the file of each class, from its .pdb (null: it has no such records).
        string? ClassFile(ulong modBase, string cls) =>
            (!_released || _classFiles.ContainsKey(modBase)) && ClassFiles(modBase) is { } files && files.TryGetValue(cls, out var its) && !its.Several ? its.File : null;
        readonly Dictionary<ulong, Dictionary<string, (string File, bool Several)>?> _classFiles = new Dictionary<ulong, Dictionary<string, (string File, bool Several)>?>();
        Dictionary<string, (string File, bool Several)>? ClassFiles(ulong modBase)
        {
            if (_classFiles.TryGetValue(modBase, out var files))
                return files;
            using var timed = Perf.Time("symbols: class files (a module's .pdb)");
            return _classFiles[modBase] = PdbPath(modBase) is string pdb ? PdbClasses.Read(pdb) : null;
        }

        // The .pdb DbgHelp loaded for a module (it has checked that it is the module's).
        string? PdbPath(ulong modBase)
        {
            const int Size = 3264, LoadedPdbName = 1124, Chars = 256; // IMAGEHLP_MODULEW64
            IntPtr info = Marshal.AllocHGlobal(Size);
            try
            {
                Marshal.Copy(new byte[Size], 0, info, Size);
                Marshal.WriteInt32(info, 0, Size);
                if (!SymGetModuleInfoW64(_process, modBase, info))
                    return null;
                string path = Marshal.PtrToStringUni(IntPtr.Add(info, LoadedPdbName), Chars);
                int end = path.IndexOf('\0');
                return end > 0 ? path.Substring(0, end) : null; // (no end: a path too long for it)
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }

        // For a .pdb without these records (/DEBUG:FASTLINK).
        // Per module: its member functions by class (their addresses in the PDB's order), read in one pass over its
        // symbols the first time a class's source is asked for. A pass per class (SymEnumSymbols with the mask
        // "Class::*" reads the whole table each time) took 250 ms a class: 70 s of MariaDB's first update for 280
        // classes, 30 s of Godot's. The pass: 1.5 s (MariaDB), 8-11 s (Godot, 354,000 symbols: DbgHelp's
        // own cost, an empty callback takes as long). Faster ways that did not work: a class's members from its type
        // (TI_FINDCHILDREN) have no address; looking each up by name (SymFromName) reads the table again, 5 s a class.
        readonly Dictionary<ulong, Dictionary<string, List<ulong>>> _classMembers = new Dictionary<ulong, Dictionary<string, List<ulong>>>();
        Dictionary<string, List<ulong>> ClassMembers(ulong modBase)
        {
            if (_classMembers.TryGetValue(modBase, out var members))
                return members;
            using var timed = Perf.Time("symbols: class members (a module's pass)");
            members = new Dictionary<string, List<ulong>>(StringComparer.Ordinal);
            SymEnumSymbolsW(_process, modBase, "*", (info, _, _) =>
            {
                const int SymTagFunction = 5;
                if (Marshal.ReadInt32(info, 72) == SymTagFunction) // SYMBOL_INFOW.Tag; Address at 56, name at 84 (length at 76)
                {
                    string name = NameOf(info);
                    FunctionInfo.SplitClass(name, out string? owner, out _);
                    if (owner != null)
                    {
                        if (!members.TryGetValue(owner, out var list))
                            members[owner] = list = new List<ulong>();
                        list.Add((ulong)Marshal.ReadInt64(info, 56));
                    }
                }
                return true;
            }, IntPtr.Zero);
            return _classMembers[modBase] = members;
        }

        // Per module: whether one of its own source files (not system, VS or library code) is on
        // this PC. The same Visual Studio's headers would be on both PCs: they do not count.
        readonly Dictionary<ulong, bool> _builtHere = new Dictionary<ulong, bool>();
        bool BuiltHere(ulong modBase)
        {
            if (_builtHere.TryGetValue(modBase, out bool known))
                return known;
            bool found = false;
            SymEnumSourceFilesW(_process, modBase, null, (sourceFile, _) =>
            {
                string? path = Marshal.PtrToStringUni(Marshal.ReadIntPtr(sourceFile, 8)); // SOURCEFILEW: ModBase, FileName
                found = path != null && !FunctionInfo.IsLibraryPath(path) && SourceHere(path);
                return !found;
            }, IntPtr.Zero);
            return _builtHere[modBase] = found;
        }

        // Whether the program was built here at all: one of the modules in the exe's folder was.
        bool? _anyBuiltHere;
        bool AnyBuiltHere()
        {
            if (_anyBuiltHere is bool known)
                return known;
            string? folder = Path.GetDirectoryName(_modules.FirstOrDefault(m => m.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Path ?? "");
            // Not ThreadInsight's runtime next to it (built here, but not the program).
            bool any = _modules.Where(m => !string.IsNullOrEmpty(m.Path) && string.Equals(Path.GetDirectoryName(m.Path), folder, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(m.Name, "ThreadInsightRuntime", StringComparison.OrdinalIgnoreCase))
                .Any(m => BuiltHere(m.Base));
            if (_modules.Count > 0)
                _anyBuiltHere = any;
            return any;
        }

        static readonly Regex HashedLambda = new Regex(@"^(`?)<lambda_[0-9a-f]{32}>::", RegexOptions.Compiled);
        readonly Dictionary<(ulong, string), List<(int Line, ulong Address, string Unit)>> _fileLines = new Dictionary<(ulong, string), List<(int, ulong, string)>>();
        readonly Dictionary<ulong, (string? Name, ulong Start)> _codeNames = new Dictionary<ulong, (string?, ulong)>(); // of the function an address is in

        // The function a lambda at `line` of `file` is in (null: not found, or in none). lambda: `line` is one inside of it; it is
        // the first line of the lambda's code afterwards.
        // The lines of a file with code, by line, then address, and the object file each is from.
        List<(int Line, ulong Address, string Unit)> LinesOf(ulong modBase, string file)
        {
            if (_fileLines.TryGetValue((modBase, file), out var lines))
                return lines;
            lines = new List<(int, ulong, string)>();
            var found = lines;
            var units = new Dictionary<string, string>(StringComparer.Ordinal); // one text each: a file has thousands of lines
            SymEnumSourceLinesW(_process, modBase, null, file, 0, 0, (info, _) =>
            {
                string unit = Marshal.PtrToStringUni(info + 24) ?? "";
                if (!units.TryGetValue(unit, out string? one))
                    units[unit] = one = unit;
                found.Add((Marshal.ReadInt32(info, 1068), (ulong)Marshal.ReadInt64(info, 1072), one));
                return true;
            }, IntPtr.Zero);
            lines.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Address.CompareTo(b.Address));
            return _fileLines[(modBase, file)] = lines;
        }

        string? UnitAt(ulong modBase, string file, ulong address)
        {
            if (_released)
                return null;
            string? unit = null;
            ulong nearest = 0;
            foreach (var l in LinesOf(modBase, file))
                if (l.Address <= address && l.Address >= nearest)
                    (nearest, unit) = (l.Address, l.Unit);
            return unit;
        }

        // Which one of the C++17 lambdas on its line a lambda is, by their addresses, in its object file.
        int? NumberOnLine(ulong modBase, string file, int line, string lambda, ulong address)
        {
            string? unit = UnitAt(modBase, file, address);
            var there = new List<string>();
            foreach (var l in LinesOf(modBase, file))
                if (l.Line == line && l.Unit == unit && CodeNameAt(l.Address) is string name && HashedLambda.Match(name) is { Success: true } hashed &&
                    hashed.Groups[1].Length == 0 && name.EndsWith("::operator()", StringComparison.Ordinal) && !there.Contains(name))
                    there.Add(name);
            int at = there.IndexOf(lambda);
            return at >= 0 ? at : (int?)null;
        }

        string? CodeNameAt(ulong address) => CodeAt(address).Name;

        (string? Name, ulong Start) CodeAt(ulong address)
        {
            if (!_codeNames.TryGetValue(address, out var owner))
            {
                Marshal.WriteInt32(_symbol, 0, SymbolInfoSize);
                Marshal.WriteInt32(_symbol, 80, MaxName);
                if (SymFromAddrW(_process, address, out _, _symbol))
                    owner = (NameOf(_symbol), (ulong)Marshal.ReadInt64(_symbol, 56));
                _codeNames[address] = owner;
            }
            return owner;
        }

        string? OwnerOf(ulong modBase, string file, ref int line, string? lambda, ulong address)
        {
            // In its object file first: a file included several times, or a header's static functions, have other code on the
            // same lines in others.
            var all = LinesOf(modBase, file);
            string? unit = UnitAt(modBase, file, address);
            return OwnerOf(unit == null ? all : all.Where(l => l.Unit == unit).ToList(), ref line, lambda) ?? OwnerOf(all, ref line, lambda);
        }

        string? OwnerOf(List<(int Line, ulong Address, string Unit)> lines, ref int line, string? lambda)
        {
            int from = line;
            int at = lines.FindLastIndex(l => l.Line <= from);
            // Whether that function goes on after the lambda (its end is on a later line, or the same): the one above a lambda
            // outside of any function does not. Not told within so many lines: taken for the one. (The compiler's own code: on no line.)
            // (The same function, not one of its name: a lambda between two overloads was the first one's.)
            bool GoesOn(ulong start)
            {
                for (int i = at + 1, tries = 0; i < lines.Count && lines[i].Line < HiddenLine; i++, tries++)
                    if (tries >= 2000 || CodeAt(lines[i].Address).Start == start)
                        return true;
                return false;
            }
            for (int i = at, tries = 0; i >= 0 && tries < 2000; i--, tries++)
            {
                var (owner, start) = CodeAt(lines[i].Address);
                if (lambda != null && owner == lambda)
                    line = lines[i].Line; // (they go down)
                if (owner != null && !IsLambdaOrBlock(owner))
                    return lines[i].Line == from || GoesOn(start) ? owner : null;
            }
            return null;
        }

        // Names in quotes are lambdas and blocks, but for a global object's initializer (the function a lambda in it is in) and a
        // function in an anonymous namespace: "`anonymous namespace'::Worker::run" (its lambdas were just "lambda").
        internal static bool IsLambdaOrBlock(string name)
        {
            const string Anonymous = "`anonymous namespace'::", Initializer = "`dynamic initializer for"; // (one in the other, too)
            int at = 0;
            while (string.CompareOrdinal(name, at, Anonymous, 0, Anonymous.Length) == 0)
                at += Anonymous.Length;
            return string.CompareOrdinal(name, at, "<lambda", 0, 7) == 0 ||
                at < name.Length && name[at] == '`' && string.CompareOrdinal(name, at, Initializer, 0, Initializer.Length) != 0;
        }

        /// <summary>
        /// The class of a function given by name, e.g. the function a lambda or funclet belongs
        /// to; null for free functions or when the name is not found.
        /// </summary>
        public string? ClassOfFunction(string module, string name)
        {
            // Its scope, if that is a class of the module. The function itself is not looked up: a name that is not there (an
            // inlined function, "dynamic initializer for") made DbgHelp read all the module's symbols, over a second with a
            // .pdb of 300 MB; a type takes 2 ms, there or not.
            FunctionInfo.SplitClass(name, out string? scope, out _);
            if (scope == null)
                return null;
            string key = module + "!" + scope;
            bool kept = _ownerClasses.TryGetValue(key, out var cls);
            if (!kept && _released)
                Perf.Count("symbols: not known at the end", 1);
            if (kept || _released)
                return cls;
            using var timed = Perf.Time("symbols: a class by its name");
            const int SymTagUDT = 11;
            foreach (var m in _modules)
            {
                if (!string.Equals(m.Name, module, StringComparison.OrdinalIgnoreCase))
                    continue;
                Marshal.WriteInt32(_symbol, 0, SymbolInfoSize);
                Marshal.WriteInt32(_symbol, 80, MaxName);
                if (SymGetTypeFromNameW(_process, m.Base, scope, _symbol) && Marshal.ReadInt32(_symbol, 72) == SymTagUDT)
                    cls = scope;
                break;
            }
            _ownerClasses[key] = cls;
            return cls;
        }

        /// <summary>
        /// What tells a function apart from another function shown by the same name (overloads,
        /// template instances, static functions of two files: "Read" twice): its template arguments
        /// ("&lt;Inputs&gt;") if theirs differ, else its parameter types ("(Inputs)"), else its file.
        /// </summary>
        public string Distinction(FunctionSymbol symbol, FunctionSymbol other)
        {
            if (!string.Equals(symbol.Module, other.Module, StringComparison.OrdinalIgnoreCase))
                return " [" + symbol.Module + "]"; // two DLLs with a function of the same name
            string arguments = ArgumentsApart(symbol, other);
            if (arguments.Length > 0)
                return arguments;
            // Parameters from the PDB's types: only of builds loaded now (an unloaded build's type
            // indices read another build's types: Plugin_Start(bool&) for a function without any).
            bool loaded = !_released && !Unloaded(symbol) && !Unloaded(other);
            string? parameters = loaded && symbol.ModuleBase != 0 ? ParametersOf(symbol.ModuleBase, symbol.TypeIndex) : null;
            string? otherParameters = loaded && other.ModuleBase != 0 ? ParametersOf(other.ModuleBase, other.TypeIndex) : null;
            if (parameters != null && parameters != otherParameters)
                return "(" + parameters + ")";
            return symbol.SourceFile != null ? " [" + Path.GetFileName(symbol.SourceFile) + "]" : $" [+0x{symbol.Offset:X}]";
        }

        /// <summary>Its template arguments, if the other one has others; else "".</summary>
        internal static string ArgumentsApart(FunctionSymbol symbol, FunctionSymbol other)
        {
            string arguments = Short(TemplateArguments(symbol.Name));
            return arguments != Short(TemplateArguments(other.Name)) ? arguments : "";
        }

        // A symbol of a build that is no longer loaded at its base (another build or nothing there now).
        bool Unloaded(FunctionSymbol symbol) =>
            symbol.ModuleBase != 0 && symbol.ModuleStamp != 0 && StampOf(symbol.ModuleBase) != symbol.ModuleStamp;

        // "ns::Reader<app::Inputs>::read<int>" -> "<app::Inputs><int>"
        static string TemplateArguments(string name)
        {
            var sb = new System.Text.StringBuilder();
            int depth = 0;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                int after = FunctionInfo.AfterOperator(name, i);
                if (after > i)
                {
                    if (depth > 0)
                        sb.Append(name, i, after - i);
                    i = after - 1;
                    // Of a conversion ("operator<T> ns::Vec<T>") only its type's: that is the name shown.
                    if (after < name.Length && name[after] == '<' && depth == 0 && i > 0 && name[i] == 'r')
                    {
                        int open = 0;
                        for (i = after; i < name.Length; i++)
                            if (name[i] == '<')
                                open++;
                            else if (name[i] == '>' && --open == 0)
                                break;
                    }
                    continue;
                }
                if (c == '<')
                    depth++;
                if (depth > 0)
                    sb.Append(c);
                if (c == '>' && depth > 0)
                    depth--;
            }
            return sb.ToString();
        }

        // Without namespaces and classes: "app::Clerk::Text" -> "Text".
        static string Short(string types) => System.Text.RegularExpressions.Regex.Replace(types, @"[A-Za-z_][A-Za-z0-9_]*::", "");

        // "Text, int, char*": the parameter types of a function type.
        string? ParametersOf(ulong modBase, uint functionType)
        {
            const int TI_GET_CHILDRENCOUNT = 13, TI_FINDCHILDREN = 7, TI_GET_TYPEID = 4;
            if (!SymGetTypeInfo(_process, modBase, functionType, TI_GET_CHILDRENCOUNT, out uint count))
                return null;
            if (count == 0)
                return "";
            IntPtr children = Marshal.AllocHGlobal(8 + 4 * (int)count);
            try
            {
                Marshal.WriteInt32(children, 0, (int)count);
                Marshal.WriteInt32(children, 4, 0);
                if (!SymGetTypeInfoChildren(_process, modBase, functionType, TI_FINDCHILDREN, children))
                    return null;
                var types = new List<string>();
                for (int i = 0; i < count; i++)
                {
                    uint argument = (uint)Marshal.ReadInt32(children, 8 + 4 * i);
                    types.Add(SymGetTypeInfo(_process, modBase, argument, TI_GET_TYPEID, out uint type) ? TypeName(modBase, type, 0) : "?");
                }
                return string.Join(", ", types);
            }
            finally
            {
                Marshal.FreeHGlobal(children);
            }
        }

        string TypeName(ulong modBase, uint type, int depth)
        {
            const int TI_GET_SYMTAG = 0, TI_GET_SYMNAME = 1, TI_GET_LENGTH = 2, TI_GET_TYPEID = 4, TI_GET_BASETYPE = 5, TI_GET_IS_REFERENCE = 31;
            const int UDT = 11, Enum = 12, Pointer = 14, Array = 15, Base = 16, Typedef = 17;
            if (depth > 8 || !SymGetTypeInfo(_process, modBase, type, TI_GET_SYMTAG, out uint tag))
                return "?";
            switch ((int)tag)
            {
                case UDT:
                case Enum:
                case Typedef:
                    if (!SymGetTypeInfo(_process, modBase, type, TI_GET_SYMNAME, out IntPtr namePtr) || namePtr == IntPtr.Zero)
                        return "?";
                    string name = Marshal.PtrToStringUni(namePtr);
                    LocalFree(namePtr);
                    return Short(name);
                case Pointer:
                case Array:
                    string inner = SymGetTypeInfo(_process, modBase, type, TI_GET_TYPEID, out uint to) ? TypeName(modBase, to, depth + 1) : "?";
                    if (tag == Array)
                        return inner + "[]";
                    return inner + (SymGetTypeInfo(_process, modBase, type, TI_GET_IS_REFERENCE, out uint reference) && reference != 0 ? "&" : "*");
                case Base:
                    SymGetTypeInfo(_process, modBase, type, TI_GET_BASETYPE, out uint baseType);
                    SymGetTypeInfoLength(_process, modBase, type, TI_GET_LENGTH, out ulong length);
                    return baseType switch
                    {
                        1 => "void",
                        2 => "char",
                        3 => "wchar_t",
                        6 => length switch { 1 => "int8", 2 => "short", 8 => "int64", _ => "int" },
                        7 => length switch { 1 => "uint8", 2 => "unsigned short", 8 => "uint64", _ => "unsigned" },
                        8 => length == 4 ? "float" : "double",
                        10 => "bool",
                        13 => "long",
                        14 => "unsigned long",
                        _ => "?",
                    };
                default:
                    return "?";
            }
        }

        /// <summary>The class a member function belongs to, from the PDB; null for free functions.</summary>
        string? ClassOf(ulong modBase, uint index, uint typeIndex)
        {
            const int TI_GET_SYMNAME = 1, TI_GET_CLASSPARENTID = 18;
            if (!SymGetTypeInfo(_process, modBase, index, TI_GET_CLASSPARENTID, out uint classId) &&
                !SymGetTypeInfo(_process, modBase, typeIndex, TI_GET_CLASSPARENTID, out classId))
                return null;
            if (!SymGetTypeInfo(_process, modBase, classId, TI_GET_SYMNAME, out IntPtr namePtr) || namePtr == IntPtr.Zero)
                return null;
            string name = Marshal.PtrToStringUni(namePtr);
            LocalFree(namePtr);
            return name;
        }

        public void Dispose()
        {
            ReleaseFiles();
            CloseHandle(_process);
            Marshal.FreeHGlobal(_symbol);
            Marshal.FreeHGlobal(_line);
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("dbghelp.dll")] static extern uint SymSetOptions(uint options);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SymInitializeW(IntPtr process, string? searchPath, bool invadeProcess);
        // The name in a SYMBOL_INFOW. NameLen is the whole name's length also when it was cut to fit MaxNameLen: a
        // long template name was read past its end, the text went on with what came after it in memory (characters of
        // other scripts, "Visual Studio started: ..." in the status bar; a large program).
        static string NameOf(IntPtr symbol) => Marshal.PtrToStringUni(symbol + 84, Math.Max(0, Math.Min(Marshal.ReadInt32(symbol, 76), Marshal.ReadInt32(symbol, 80) - 1))); // NameLen, MaxNameLen

        [DllImport("dbghelp.dll", SetLastError = true)] static extern bool SymFromAddrW(IntPtr process, ulong address, out ulong displacement, IntPtr symbol);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SymGetTypeFromNameW(IntPtr process, ulong modBase, string name, IntPtr symbol);
        // The line at an address (_line), or the next one in the function (it ends at end): the compiler's own code is on the line
        // 0xF00F00 of the PDB, a coroutine's start and, with "Just My Code" (/JMC, the default of Visual Studio's Debug
        // configuration), the 12 bytes after each function's call of _penter. Byte by byte, 0.1 ms: SymGetLineNextW64 takes 10 to
        // 40 ms (minutes until Notepad++'s first page) and finds another hidden line there.
        const int HiddenLine = 0xF00F00;
        bool LineAt(ulong address, ulong end)
        {
            const int Farthest = 4096;
            if (!SymGetLineFromAddrW64(_process, address, out _, _line))
                return false;
            for (ulong at = address + 1; Marshal.ReadInt32(_line, 16) >= HiddenLine && at < end && at <= address + Farthest; at++)
                if (!SymGetLineFromAddrW64(_process, at, out _, _line))
                    return SymGetLineFromAddrW64(_process, address, out _, _line) && NoLine();
            return Marshal.ReadInt32(_line, 16) < HiddenLine || NoLine();

            bool NoLine() // its file only
            {
                Marshal.WriteInt32(_line, 16, 0);
                return true;
            }
        }

        [DllImport("dbghelp.dll", SetLastError = true)] static extern bool SymGetLineFromAddrW64(IntPtr process, ulong address, out uint displacement, IntPtr line);
        [DllImport("dbghelp.dll", SetLastError = true)] static extern bool SymRefreshModuleList(IntPtr process);
        [DllImport("dbghelp.dll", SetLastError = true)] static extern bool SymGetModuleInfoW64(IntPtr process, ulong address, IntPtr info);
        delegate bool EnumLinesCallback(IntPtr lineInfo, IntPtr context); // SRCCODEINFOW: LineNumber at 1068, Address at 1072
        delegate bool EnumSourceFilesCallback(IntPtr sourceFile, IntPtr context);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SymEnumSourceFilesW(IntPtr process, ulong modBase, string? mask, EnumSourceFilesCallback callback, IntPtr context);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SymEnumSourceLinesW(IntPtr process, ulong modBase, string? obj, string file, uint line, uint flags, EnumLinesCallback callback, IntPtr context);
        [DllImport("dbghelp.dll", SetLastError = true)] static extern bool SymUnloadModule64(IntPtr process, ulong baseOfDll);
        delegate bool EnumSymbolsCallback(IntPtr symbolInfo, uint symbolSize, IntPtr context);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SymEnumSymbolsW(IntPtr process, ulong baseOfDll, string mask, EnumSymbolsCallback callback, IntPtr context);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern ulong SymLoadModuleExW(IntPtr process, IntPtr file, string imageName, string? moduleName, ulong baseOfDll, uint dllSize, IntPtr data, uint flags);
        [DllImport("dbghelp.dll", SetLastError = true)] static extern bool SymGetTypeInfo(IntPtr process, ulong modBase, uint typeId, int getType, out uint info);
        [DllImport("dbghelp.dll", SetLastError = true)] static extern bool SymGetTypeInfo(IntPtr process, ulong modBase, uint typeId, int getType, out IntPtr info);
        [DllImport("dbghelp.dll", EntryPoint = "SymGetTypeInfo", SetLastError = true)] static extern bool SymGetTypeInfoChildren(IntPtr process, ulong modBase, uint typeId, int getType, IntPtr children);
        [DllImport("dbghelp.dll", EntryPoint = "SymGetTypeInfo", SetLastError = true)] static extern bool SymGetTypeInfoLength(IntPtr process, ulong modBase, uint typeId, int getType, out ulong length);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("dbghelp.dll")] static extern bool SymCleanup(IntPtr process);
    }
}

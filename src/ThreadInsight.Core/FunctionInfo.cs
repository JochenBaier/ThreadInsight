// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ThreadInsight.Core
{
    public enum CallKind
    {
        Normal,
        Catch,  // a catch block (funclet) entered from the throwing function
        Unwind, // a destructor or __finally block running while an exception unwinds, an __except's filter
    }

    /// <summary>A hooked function as the diagram sees it: which lifeline it belongs to.</summary>
    public sealed partial class FunctionInfo
    {
        public const string ThreadStart = "[thread start]";
        public const string Library = "[library]";

        FunctionInfo(string lifeline, string method, CallKind kind, bool isLibrary, bool isLambda, bool isInstanceMethod = false)
        {
            IsInstanceMethod = isInstanceMethod;
            Lifeline = lifeline;
            Method = method;
            Kind = kind;
            IsLibrary = isLibrary;
            IsLambda = isLambda;
        }

        public string Lifeline { get; }  // class name, "[namespace]" or "[module]" for free functions
        public string Method { get; }    // e.g. "step", "~Guard"
        public CallKind Kind { get; }
        public bool IsLibrary { get; }   // std::, CRT and other code that is not the user's own
        public bool IsLambda { get; }    // calls into it are usually callbacks
        public bool IsInstanceMethod { get; } // the recorded object (rcx) is `this`
        public OsKind Os { get; private set; }  // a hooked OS function (its object is a handle), else None
        public string? SourceFile { get; private set; } // from the PDB's line information (null: none)
        public int SourceLine { get; private set; }     // ... the line it starts at (0: not known)
        public string Namespace { get; private set; } = ""; // "mail", "a::b"; "" for the global namespace
        public string Module { get; private set; } = "";    // the exe or dll it is in ("dbclient"), "" for OS calls
        /// <summary>
        /// Library code: which library ("std", "boost::asio", "spdlog": its outermost namespace; a
        /// library of one source file by that file, "sqlite3"; code without a namespace by its
        /// module, "ucrtbased"); "" for the program's own code and OS calls.
        /// </summary>
        public string LibraryName { get; private set; } = "";
        /// <summary>A meta-object member that moc wrote for a class of the program (library code).</summary>
        public bool IsQtMoc { get; private set; }

        public const string OsLifeline = "[OS]";

        /// <summary>A hooked OS function, e.g. WriteFile: library code, shown by its name.</summary>
        public static FunctionInfo ForOs(string name, OsKind kind) =>
            new FunctionInfo(OsLifeline, name, CallKind.Normal, true, false) { Os = kind };

        /// <summary>"Class::method", or just "method" for free functions grouped as "[...]"; no template arguments.</summary>
        public string Display => _display ??= Readable(Lifeline.StartsWith("[", StringComparison.Ordinal) ? Method : $"{Lifeline}::{Method}") + Distinction;
        string? _display;

        /// <summary>What tells it apart from another function of its module shown by the same name
        /// ("(Inputs)", "&lt;int&gt;"), set when that one shows up; "" when there is none.</summary>
        public string Distinction { get; private set; } = "";

        /// <summary>
        /// The same for every copy of one function in the source, which has an address each: a template's instances, an inline
        /// function compiled into several DLLs. Its place in the source and its name: another function of its name, or an
        /// overload, is elsewhere. Library code and OS calls: the name shown (nothing tells their copies apart on the page).
        /// "": its place is not known, the address alone tells.
        /// </summary>
        public string SourceIdentity => _sourceIdentity ??=
            Os != OsKind.None ? "os|" + Method
            : _unnamed || ReferenceEquals(this, Root) ? ""
            : IsLibrary ? "library|" + Display
            : SourceFile != null && SourceLine > 0 ? $"{SourceFile.ToUpperInvariant()}|{SourceLine}|{WithoutTemplateArguments(Method)}"
            : "";
        string? _sourceIdentity;
        /// <summary>
        /// The class it is a method of, with its namespaces and without template arguments ("shop::Queue"): one for all instances
        /// of a class template, in all DLLs. Also of what is in a method: its lambdas, its catch blocks. "": of none (a free
        /// function, a Windows call), or not known (its symbols are not loaded).
        /// One only its file knows (in an anonymous namespace, in a function, without a name) has its file with it, after a tab:
        /// another file's class of the same name is another class ("Worker" of two files was hidden as one). The file it is
        /// declared in: its methods can be in two (a header and the .cpp).
        /// </summary>
        public string Class => _class ??= _unnamed || Lifeline.StartsWith("[", StringComparison.Ordinal) ? ""
            : Readable(UnnamedType.Replace(Lifeline, "$1")) + (_classFile != null ? FileMark + _classFile : "");
        string? _class;
        string? _classFile; // of one only its file knows
        const char FileMark = '\t'; // (in no name and no path)
        // One file in one spelling: two DLLs can have its path in upper and lower case.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_classFiles =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // "<unnamed-type-g_total>", the type of a variable g_total: it would be a template argument, and left out.
        static readonly Regex UnnamedType = new Regex(@"<(unnamed-[^<>]*)>", RegexOptions.Compiled);
        // (Not by its template arguments: a Queue of a file's own type is the whole program's Queue.)
        static bool IsOfItsFile(string cls) =>
            WithoutTemplateArguments(UnnamedType.Replace(cls, "$1")) is string name &&
            (name.Contains("unnamed-") || name.Contains(AnonymousNamespace) || name.Contains(AnonymousNamespaceInPdb) || NestedAnonymous.IsMatch(name));

        /// <summary>A class (Class) for the reader: "shop::Queue", "shop::Worker [cart.cpp]".</summary>
        public static string ClassName(string cls) =>
            cls.IndexOf(FileMark) is int at && at >= 0 ? $"{cls.Substring(0, at)} [{Path.GetFileName(cls.Substring(at + 1))}]" : cls;
        /// <summary>The same with the file's path.</summary>
        public static string ClassAndPath(string cls) => cls.Replace(FileMark.ToString(), ", in ");
        /// <summary>Its DLL was unloaded, or replaced by another build of it.</summary>
        public bool Unloaded { get; internal set; }
        bool _unnamed; // its symbols are not loaded (yet)

        internal void Distinguish(string distinction)
        {
            Distinction = distinction;
            _display = null;
        }

        // Without template arguments, unless that leaves a part of the name empty ("::", "a::::b"):
        // then each argument list shows as "<…>".
        static string Readable(string name)
        {
            string s = WithoutTemplateArguments(name);
            return s.Length == 0 || s.StartsWith("::", StringComparison.Ordinal) || s.EndsWith("::", StringComparison.Ordinal) || s.Contains("::::")
                ? WithoutTemplateArguments(name, "<…>") : s;
        }

        public static readonly FunctionInfo Root = new FunctionInfo(ThreadStart, "", CallKind.Normal, false, false);

        // Symbol names write "`anonymous namespace'::", class names from the PDB "`anonymous-namespace'::".
        const string AnonymousNamespace = "`anonymous namespace'::", AnonymousNamespaceInPdb = "`anonymous-namespace'::";

        // One in another: "A0x2e4bbfef::Twice::go".
        static readonly Regex NestedAnonymous = new Regex(@"\bA0x[0-9a-f]{8}::", RegexOptions.Compiled);

        static string WithoutAnonymous(string name)
        {
            name = name.Replace(AnonymousNamespace, "").Replace(AnonymousNamespaceInPdb, "");
            return name.IndexOf("A0x", StringComparison.Ordinal) >= 0 ? NestedAnonymous.Replace(name, "") : name;
        }

        // The compiler's function for a global object, its name in quotes in the quotes of its own: "`dynamic initializer for 'g_config''".
        static readonly Regex StaticObject = new Regex(@"`(?<what>dynamic (?:initializer|atexit destructor) for '.+?')'", RegexOptions.Compiled);
        const string StaticObjectMark = "\u0002";

        // What a coroutine's code is in after its first part: "Session::serve$_ResumeCoro$1", of a lambda
        // "`run'::`2'::<lambda_1>$_ResumeCoro$1::operator()".
        static readonly Regex Coroutine = new Regex(@"\$_(?<what>Resume|Destroy|Init)Coro\$\d+", RegexOptions.Compiled);
        // A block of a function that runs as a function of its own when an exception comes by: "`Physics::step'::`1'::catch$0",
        // of an extern "C" function "main$dtor$0", "fin_mid$fin$0".
        static readonly Regex Block = new Regex(@"^(?:`(?<function>.+?)(?:'::`\d+)+'::|(?<function>.+)\$)(?<block>catch|dtor|fin|filt)\$\d+$", RegexOptions.Compiled);
        // An OpenMP parallel region's body, outlined by MSVC: "HeatStep$omp$1"; of a function template
        // before its arguments: "Eigen::internal::parallelize_gemm$omp$1<1,...>".
        static readonly Regex OmpRegion = new Regex(@"^(.*?)\$omp\$(\d+)(<.*>)?$", RegexOptions.Compiled);
        static readonly Regex LambdaNumber = new Regex(@"<lambda_(\d+)>", RegexOptions.Compiled);
        static readonly Regex InFunction = new Regex(@"\G'::(?:`\d+'::)*", RegexOptions.Compiled); // after a function's name: what is in it follows
        static readonly Regex LambdaLine = new Regex(@"<lambda_line_(\d+)>", RegexOptions.Compiled); // a C++17 lambda, by its line (SymbolResolver)

        // The end of an operator's name that starts at i, else i: its < are no brackets. "operator<<<int>" is operator<< with
        // <int>, "operator<<int>" operator< with it ("operator<<" was shown as "operator<").
        internal static int AfterOperator(string name, int i)
        {
            static bool Word(char c) => char.IsLetterOrDigit(c) || c == '_';
            if (name[i] != 'o' || string.CompareOrdinal(name, i, "operator", 0, 8) != 0 || i > 0 && Word(name[i - 1]))
                return i;
            int end = i + 8;
            char At(int at) => at < name.Length ? name[at] : '\0';
            if (Word(At(end)))
                return i; // "operators"
            if (At(end) == '-' && At(end + 1) == '>')
                return end + 2;
            int run = 0;
            while (At(end + run) == '<')
                run++;
            // A conversion's own arguments: "operator<int> int" (operator< has none without a second <).
            if (run == 1 && (Word(At(end + 1)) || At(end + 1) == ':' || At(end + 1) == '`'))
                return end;
            if (run == 1)
                return end + (At(end + 1) != '=' ? 1 : At(end + 2) == '>' ? 3 : 2); // <, <=>, <=
            if (run == 2 && At(end + 2) == '=')
                return end + 3;
            if (run == 2 && (Word(At(end + 2)) || At(end + 2) == ':' || At(end + 2) == '&' || At(end + 2) == '-' || At(end + 2) == '`'))
                return end + 1; // operator< with arguments
            // operator< with a type that has no name first: "operator<<<lambda_1a2b> >" (operator<< has one < more).
            if (run == 3 && (string.CompareOrdinal(name, end + 3, "lambda_", 0, 7) == 0 || string.CompareOrdinal(name, end + 3, "unnamed-", 0, 8) == 0))
                return end + 1;
            return end + Math.Min(run, 2);
        }

        /// <summary>"wait_until&lt;std::chrono::steady_clock,...&gt;" -> "wait_until" (or "wait_until" + marker).</summary>
        public static string WithoutTemplateArguments(string name, string? marker = null)
        {
            var sb = new System.Text.StringBuilder();
            int depth = 0;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                int after = AfterOperator(name, i);
                if (after > i)
                {
                    if (depth == 0)
                        sb.Append(name, i, after - i);
                    i = after - 1;
                }
                else if (c == '<')
                {
                    if (depth++ == 0 && marker != null)
                        sb.Append(marker);
                }
                else if (c == '>' && depth > 0)
                    depth--;
                else if (depth == 0)
                    sb.Append(c);
            }
            return sb.ToString();
        }

        // A function's name without its anonymous namespaces, taken from the symbol's name, with them as the PDB's types have them:
        // only so its class is found ("Host::go" of "``anonymous namespace'::Host::go'::`2'::Step::run").
        static string InPdb(string symbol, string function)
        {
            const char Anonymous = '\u0001';
            string marked = symbol.Replace(AnonymousNamespace, Anonymous.ToString()).TrimStart('`');
            var sb = new System.Text.StringBuilder();
            int taken = 0, depth = 0; // in template arguments the types have it as the symbols
            for (int i = 0; i < marked.Length && taken < function.Length; i++)
                if (marked[i] == Anonymous)
                    sb.Append(depth > 0 ? AnonymousNamespace : AnonymousNamespaceInPdb);
                else if (marked[i] == function[taken])
                {
                    depth += marked[i] == '<' ? 1 : marked[i] == '>' && depth > 0 ? -1 : 0;
                    sb.Append(marked[i]);
                    taken++;
                }
                else
                    return function; // named otherwise (a lambda in it)
            return taken == function.Length ? sb.ToString() : function;
        }

        // The end of the function's name a lambda is in, its opening ` left out: "main'::`2'::<lambda_1>::operator()", and past a
        // lambda in its template arguments: "run<`main'::`2'::<lambda_1> >'::`2'::<lambda_1>::operator()". -1: none.
        static int EndOfOwner(string name)
        {
            int open = 0;
            for (int i = 0; i < name.Length; i++)
                if (name[i] == '`')
                    open++;
                else if (name[i] == '\'' && open-- == 0)
                    return i;
            return -1;
        }

        static string BlockSuffix(string block, out CallKind kind)
        {
            kind = block == "catch" ? CallKind.Catch : CallKind.Unwind;
            return block switch { "catch" => " (catch)", "fin" => " (finally)", "filt" => " (filter)", _ => " (cleanup)" };
        }

        /// <param name="classOfFunction">Looks up the class of a function by module and name (null: free function or unknown).</param>
        public static FunctionInfo From(FunctionSymbol symbol, Func<string, string, string?> classOfFunction)
        {
            if (!symbol.Resolved)
                return new FunctionInfo($"[{symbol.Module}]", symbol.Name, CallKind.Normal, true, false) { Module = symbol.Module, _unnamed = true };

            // "`anonymous namespace'::" is part of a class's scope, not a funclet marker.
            string name = WithoutAnonymous(symbol.Name);
            var kind = CallKind.Normal;
            string suffix = "", blockSuffix = "";
            bool owned = false, lambda = false; // name was replaced by the function it belongs to
            bool plumbing = false; // a closure's constructor, copy or destructor: compiler code, not the lambda's body

            // Funclets: "`Physics::step'::`1'::catch$0", "`cu_mid'::`1'::dtor$0", "fin_mid$fin$0". Named after their function,
            // whatever it is (a lambda, a template), and what they are ("Physics::step (catch)"): by its bare name the catch
            // block of a thread's own function was taken for the function entered again, and the thread was gone from the page.
            // DbgHelp cannot undecorate all of that of a conversion to a class (" ?? ::HA::XZ::XZ::`Reader::operator ns::Text'::`1'::catch$0").
            if (name.TrimStart().StartsWith("?? ::", StringComparison.Ordinal) && name.IndexOf('`') is int at && at > 0)
                name = name.Substring(at);
            if (Block.Match(name) is { Success: true } block)
            {
                name = block.Groups["function"].Value;
                blockSuffix = BlockSuffix(block.Groups["block"].Value, out kind);
            }
            string? staticObject = null;
            name = StaticObject.Replace(name, m =>
            {
                staticObject = m.Groups["what"].Value;
                owned = true; // no class's, whatever it makes
                return StaticObjectMark;
            });
            if (Coroutine.Match(name) is { Success: true } coroutine)
            {
                name = name.Remove(coroutine.Index, coroutine.Length);
                blockSuffix = (coroutine.Groups["what"].Value == "Destroy" ? " (coroutine, destroyed)" : " (coroutine)") + blockSuffix;
                owned = true; // its class by its function's name
            }
            // Lambdas: "`main'::`2'::<lambda_1>::operator()", nested ones start with "``". They belong to the named function.
            // Classes in a function: "`main'::`2'::Worker::run" is "main::Worker::run" (a thread that ran it was taken for the
            // main thread, all its methods for main).
            string? local = null; // in a class in a function: that function
            bool member = false;  // a method of one, not a lambda in it
            if (name.StartsWith("`", StringComparison.Ordinal))
            {
                var inner = new List<string>(); // what is in the function, outermost first: "<lambda_1>::operator()", "Worker::run"
                while (name.StartsWith("`", StringComparison.Ordinal) && EndOfOwner(name.Substring(1)) is int end && end > 0 && InFunction.Match(name, end + 1) is { Success: true } quoted)
                {
                    inner.Insert(0, name.Substring(quoted.Index + quoted.Length));
                    name = name.Substring(1, end);
                }
                owned = true;
                if (name.StartsWith("`", StringComparison.Ordinal))
                {
                    name = name.TrimStart('`');
                    if (EndOfOwner(name) is int end && end > 0)
                        name = name.Substring(0, end);
                }
                var numbers = new List<string>();
                foreach (string part in inner)
                {
                    member = !part.StartsWith("<lambda", StringComparison.Ordinal);
                    if (member)
                    {
                        local ??= name;
                        name += suffix + "::" + part;
                        suffix = "";
                        numbers.Clear();
                        lambda = plumbing = false;
                        continue;
                    }
                    // One in another: "(lambda 2.1)", lambda 1 in lambda 2 (both were "(lambda 2)").
                    if (LambdaNumber.Match(part) is { Success: true, Index: 0 } number)
                        numbers.Add(number.Groups[1].Value);
                    var atLine = LambdaLine.Match(part);
                    suffix = numbers.Count > 0 ? $" (lambda {string.Join(".", numbers)})" : atLine.Success ? $" (lambda, line {atLine.Groups[1].Value})" : " (lambda)";
                    lambda = true;
                    // Only operator() is the lambda's code; libraries (asio, std::function) also copy,
                    // move and destroy the closure, which must not look like the program running.
                    plumbing = !part.Contains("operator()");
                }
            }
            else if (OmpRegion.Match(name) is { Success: true } omp) // named after its function: "HeatStep (parallel region 1)"
            {
                name = omp.Groups[1].Value + omp.Groups[3].Value;
                suffix = $" (parallel region {omp.Groups[2].Value})";
                owned = true;
            }

            SplitClass(name, out string? scope, out string method);
            // A lambda outside a function (at namespace scope, as a default argument): its class is
            // the closure "<lambda_1>" (or a hash), which removing template arguments would erase
            // ("plant::util::::operator()", and just "::" for a C callback's <lambda_invoker_cdecl>).
            // It is named "lambda #1" in its namespace; all but its body (operator()) is compiler code.
            bool freeLambda = false;
            if (!owned)
            {
                SplitClass(symbol.ClassName != null ? WithoutAnonymous(symbol.ClassName) : scope ?? "", out string? outer, out string closure);
                if (closure.StartsWith("<lambda", StringComparison.Ordinal))
                {
                    var number = LambdaNumber.Match(closure);
                    plumbing = method != "operator()";
                    lambda = true;
                    method = number.Success ? $"lambda #{number.Groups[1].Value}" : "lambda";
                    scope = outer;
                    freeLambda = true; // grouped like a free function of its namespace
                }
            }
            if (kind != CallKind.Normal)
            {
                owned = !freeLambda; // its class: by its function's name
                lambda = false;      // a part of one, never a thread's lambda
            }
            suffix += blockSuffix;
            if (staticObject != null)
            {
                method = method.Replace(StaticObjectMark, staticObject);
                scope = scope?.Replace(StaticObjectMark, staticObject);
                local = local?.Replace(StaticObjectMark, staticObject);
                name = name.Replace(StaticObjectMark, staticObject);
            }
            string lifeline;
            bool ofItsFile = false;
            string? inPdb = null; // its name there
            if (freeLambda)
                lifeline = $"[{scope ?? symbol.Module}]";
            else if (local != null && scope != null)
                (lifeline, ofItsFile) = (scope, true); // (the PDB calls it "main::__l2::Worker")
            else if (!owned && symbol.ClassName != null)
                (lifeline, ofItsFile, inPdb) = (WithoutAnonymous(symbol.ClassName), IsOfItsFile(symbol.ClassName), symbol.ClassName); // member function (from the PDB)
            // (By its name with the anonymous namespace: without it, a global class of the name was found.)
            else if (owned && classOfFunction(symbol.Module, symbol.Name.Contains(AnonymousNamespace) ? InPdb(symbol.Name, name) : name) is string ownerClass)
                (lifeline, ofItsFile, inPdb) = (WithoutAnonymous(ownerClass), IsOfItsFile(ownerClass), ownerClass); // funclet or lambda of a member function
            else if (owned && scope != null && (symbol.Name.Contains(AnonymousNamespace) || symbol.Name.Contains(AnonymousNamespaceInPdb)))
            {
                (lifeline, ofItsFile) = (scope, true); // owner in an anonymous namespace: not found by name, most likely a class
                SplitClass(InPdb(symbol.Name, name), out inPdb, out _);
            }
            else
                lifeline = $"[{scope ?? symbol.Module}]"; // free function (or its lambda): its namespace, or the module
            string ns = "";
            if (local != null) // its function's
            {
                SplitClass(WithoutTemplateArguments(local), out string? outer, out _);
                if (classOfFunction(symbol.Module, InPdb(symbol.Name, local)) is string ownerClass)
                    SplitClass(WithoutTemplateArguments(WithoutAnonymous(ownerClass)), out outer, out _);
                ns = outer ?? "";
            }
            else if (!lifeline.StartsWith("[", StringComparison.Ordinal))
            {
                SplitClass(WithoutTemplateArguments(lifeline), out string? outer, out _); // the class's namespace
                ns = outer ?? "";
            }
            else if (scope != null)
                ns = WithoutTemplateArguments(scope);
            // Qt's meta-object members, generated by moc into the program's build: Qt's plumbing, not the program's work
            // (Qt calls FortuneThread::metaObject at the thread's start, and the thread was named after it).
            // Signals, also in moc's file, stay the program's.
            bool moc = !owned && symbol.ClassName != null && Array.IndexOf(MocMembers, method) >= 0 && IsMocFile(symbol.SourceFile);
            bool library = plumbing || moc || IsLibraryCode(symbol, name);
            string? classFile = !ofItsFile ? null : (library || inPdb == null ? null : symbol.ClassFileOf?.Invoke(inPdb)) ?? symbol.SourceFile;
            if (classFile != null)
                classFile = s_classFiles.GetOrAdd(classFile, classFile);
            return new FunctionInfo(lifeline, method + suffix, kind, library, lambda, (!owned || member) && !freeLambda && kind == CallKind.Normal && symbol.IsInstanceMethod)
            {
                IsQtMoc = moc,
                _classFile = classFile,
                LibraryName = !library ? "" : moc ? QtLibrary : plumbing && !IsLibraryCode(symbol, name) ? RuntimeLibrary : LibraryOf(symbol, name),
                SourceFile = symbol.SourceFile,
                SourceLine = symbol.SourceLine,
                Namespace = ns,
                Module = symbol.Module,
            };
        }

        /// <summary>Splits "ns::Class&lt;T&gt;::method" at the last "::" outside template brackets.</summary>
        public static void SplitClass(string name, out string? cls, out string method)
        {
            int depth = 0, split = -1;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                int after = AfterOperator(name, i);
                if (after > i && depth == 0)
                    break; // "operator<", "operator()" etc.: the class part is before it
                if (after > i)
                    i = after - 1; // an operator as a template argument
                else if (c == '<' || c == '(')
                    depth++;
                else if ((c == '>' || c == ')') && depth > 0)
                    depth--;
                else if (depth == 0 && c == ':' && i + 1 < name.Length && name[i + 1] == ':')
                {
                    split = i;
                    i++;
                }
            }
            if (split < 0)
            {
                cls = null;
                method = name;
            }
            else
            {
                cls = name.Substring(0, split);
                method = name.Substring(split + 2);
            }
        }

        // Third-party libraries, by namespace and by where their headers usually are. Their source is
        // on disk (header-only libraries), but it is not the program's own code.
        static readonly string[] LibraryNamespaces =
        {
            "std::", "Concurrency::", "boost::", "asio::", "fmt::", "spdlog::", "nlohmann::", "google::", "absl::", "tbb::",
            "Poco::", "cv::", "Eigen::", "grpc::", "folly::", "ranges::", "gsl::", "Catch::", "testing::", "rapidjson::", "pugi::",
            "httplib::", "crow::", "drogon::", "websocketpp::", "zmq::", "mqtt::",
            "tf::", // Taskflow (its executor and queues were the program's own rows)
        };

        static readonly string[] LibraryFolders =
        {
            @"\boost\", @"\vcpkg\", @"\vcpkg_installed\", @"\_deps\", @"\third_party\", @"\thirdparty\", @"\third-party\", @"\3rdparty\",
            @"\external\", @"\extern\", @"\packages\", @"\.conan\", @"\.conan2\",
        };

        // Qt's headers: <Qt>\6.12.0\msvc2022_64\include\QtCore\qstring.h, a module's folder (Qt…) in an include folder.
        // Its 140 modules are not listed: each has a file of its own name (QtCore\QtCore) or QtZlib\QtZlibDepends.
        // Not any folder named Qt: a program in one (a Qt example) was all library, its threads "library thread
        // (Consumer::run)"; nor "\include\Qt" alone: a program's include\QtHelpers, also with Qt's folders beside it.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_qtFolder =
            new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        static bool IsQtHeader(string file)
        {
            int at = file.IndexOf(@"\include\Qt", StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                return false;
            string include = file.Substring(0, at + @"\include".Length);
            int end = file.IndexOf('\\', include.Length + 1);
            if (end < 0)
                return false; // include\QtUtils.h: Qt has all of its headers in folders
            string folder = file.Substring(0, end);
            // Not on this PC (a program built elsewhere, its Qt not here): taken for Qt's (its headers were the
            // program's code then). A program's own include folder is on this PC.
            // (vcpkg has a folder per version of Qt in between: include\Qt6\QtCore.)
            return s_qtFolder.GetOrAdd(folder, dir =>
            {
                string name = Path.GetFileName(dir);
                return !Directory.Exists(include) || File.Exists(Path.Combine(dir, name)) || File.Exists(Path.Combine(dir, name + "Depends")) ||
                    (name.Equals("Qt6", StringComparison.OrdinalIgnoreCase) || name.Equals("Qt5", StringComparison.OrdinalIgnoreCase)) && Directory.Exists(Path.Combine(dir, "QtCore"));
            });
        }

        // Libraries shipped as one source file that projects copy into their own folders (SQLite's
        // amalgamation): their functions are C names without a namespace, in a file that exists here.
        static readonly string[] LibraryFiles =
        {
            "sqlite3.c", "miniz.c", "cJSON.c", "mongoose.c", "civetweb.c", "duktape.c", "onelua.c", "lodepng.cpp", "tinyxml2.cpp",
        };

        // Which library a library function is of (see LibraryName).
        static readonly string[] BoostLibraries = { "asio", "beast", "log", "filesystem", "json", "thread", "interprocess", "spirit" };
        public const string RuntimeLibrary = "runtime (compiler, CRT)";
        // Qt's classes have no namespace of their own: each was a library ("QChar", "QArrayData", "q20"; its free functions the
        // runtime's). By its headers instead, with what moc writes for the program's classes.
        public const string QtLibrary = "Qt";
        static readonly string[] MocMembers = { "metaObject", "qt_metacast", "qt_metacall", "qt_static_metacall" };
        // moc's output: moc_<header>.cpp (CMake's AUTOMOC includes them into mocs_compilation.cpp, qmake builds them).
        static bool IsMocFile(string? file) =>
            file != null && Path.GetFileName(file).StartsWith("moc_", StringComparison.OrdinalIgnoreCase);

        static string LibraryOf(FunctionSymbol symbol, string name)
        {
            string? file = symbol.SourceFile;
            bool known = LibraryNamespaces.Any(ns => name.StartsWith(ns, StringComparison.Ordinal));
            if (!known && file != null && IsQtHeader(file))
                return QtLibrary;
            // In a module built here, without a source line or with a name of the C runtime: code the
            // compiler or the runtime put there (not a library named after the program's own module
            // or namespace).
            if (!known && symbol.ModuleBuiltHere && (file == null || name.StartsWith("_", StringComparison.Ordinal)))
                return RuntimeLibrary;
            int at = name.IndexOf("::", StringComparison.Ordinal), template = name.IndexOf('<');
            if (at > 0 && (template < 0 || template > at) && !name.StartsWith("_", StringComparison.Ordinal) &&
                name.Take(at).All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                // Boost's large libraries are their own (boost::asio); its small ones and helpers are "boost".
                string first = name.Substring(0, at);
                // Asio's helper namespaces outside its own (asio_prefer_fn, boost_asio_query_fn); the runtime's type_info.
                if (first.StartsWith("asio_", StringComparison.Ordinal) || first.StartsWith("boost_asio_", StringComparison.Ordinal))
                    return "boost::asio";
                if (first == "type_info")
                    return RuntimeLibrary;
                int next = name.IndexOf("::", at + 2, StringComparison.Ordinal);
                if (first == "boost" && next > 0 && BoostLibraries.Contains(name.Substring(at + 2, next - at - 2)))
                    return name.Substring(0, next);
                return first;
            }
            if (file != null && LibraryFiles.Any(f => string.Equals(Path.GetFileName(file), f, StringComparison.OrdinalIgnoreCase)))
                return Path.GetFileNameWithoutExtension(file);
            return symbol.ModuleBuiltHere ? RuntimeLibrary : symbol.Module.Length > 0 ? symbol.Module : "other";
        }

        static bool IsLibraryCode(FunctionSymbol symbol, string name)
        {
            if (name.StartsWith("_", StringComparison.Ordinal) ||
                LibraryNamespaces.Any(ns => name.StartsWith(ns, StringComparison.Ordinal)))
                return true;
            string? file = symbol.SourceFile;
            if (file == null)
            {
                // No line information: CRT and other prebuilt code. Not the compiler's own functions for a
                // global object's constructor and destructor ("`dynamic initializer for 'x''"): they have no
                // line either, and they are the program's static variables (MariaDB: 4,998 of them before main
                // were taken for library code and left out of the before/after main list).
                return !(name.StartsWith("dynamic initializer for '", StringComparison.Ordinal) ||
                    name.StartsWith("dynamic atexit destructor for '", StringComparison.Ordinal));
            }
            if (IsLibraryPath(file))
                return true; // inline functions from system, VS and third-party headers
            // Its source is not on this PC: code built elsewhere. A module built elsewhere in a
            // program built here (a vendor's DLL with hooks) is a library; a program built elsewhere
            // as a whole (a CI build run here) is the user's own code all the same (it was all library:
            // no frames, no names).
            return !File.Exists(file) && !symbol.ModuleBuiltHere;
        }

        /// <summary>A constructor, destructor, assignment or deleting destructor by its name ("Foo&lt;int&gt;::~Foo&lt;int&gt;"): what
        /// the compiler writes for a class, without a line in the PDB (SymbolResolver gives it its class's source).</summary>
        internal static bool IsSpecialMember(string name)
        {
            SplitClass(name, out string? cls, out string method);
            if (cls == null)
                return false;
            SplitClass(WithoutTemplateArguments(cls), out _, out string last);
            if (last.Length == 0 || last == "type_info" || last.StartsWith("_", StringComparison.Ordinal))
                return false;
            method = WithoutTemplateArguments(method); // "Foo<int>::~Foo<int>"
            return method == last || method == "~" + last || method == "operator=" ||
                method == "`scalar deleting destructor'" || method == "`vector deleting destructor'";
        }

        /// <summary>A source path of system, Visual Studio or third-party code (by folder or file name).</summary>
        internal static bool IsLibraryPath(string file) =>
            file.IndexOf(@"\Microsoft Visual Studio\", StringComparison.OrdinalIgnoreCase) >= 0 ||
            file.IndexOf(@"\Windows Kits\", StringComparison.OrdinalIgnoreCase) >= 0 ||
            LibraryFolders.Any(f => file.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0) ||
            IsQtHeader(file) ||
            LibraryFiles.Any(f => string.Equals(Path.GetFileName(file), f, StringComparison.OrdinalIgnoreCase));
    }
}

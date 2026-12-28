// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Which functions are one in the source (FunctionInfo.SourceIdentity: "Hide function everywhere" hides all copies of one).
using ThreadInsight.Core;

static class Copies
{
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    static string Of(string name, int line, string module = "shop", string? type = null, string file = "tally.h") =>
        FunctionInfo.From(new FunctionSymbol(1, module, name, type, file, true) { SourceLine = line, ModuleBuiltHere = true }, (_, _) => null).SourceIdentity;

    public static void OneFunction()
    {
        // The file must be the program's own (one that is there), else it is library code.
        string own = Environment.ProcessPath!, other = typeof(Copies).Assembly.Location;
        string add = Of("Tally<int>::add", 10, type: "Tally<int>", file: own);
        Require(add.Length > 0, "no identity");
        Require(add == Of("Tally<double>::add", 10, type: "Tally<double>", file: own), "another instance of the template");
        Require(add == Of("Tally<int>::add", 10, "bank", "Tally<int>", own.ToLowerInvariant()), "the copy in another DLL");
        Require(add != Of("Tally<int>::add", 14, type: "Tally<int>", file: own), "an overload, on another line");
        Require(add != Of("Tally::add", 10, type: "Tally", file: other), "a function of its name in another file");
        Require(add != Of("Tally<int>::sub", 10, type: "Tally<int>", file: own), "another function on its line (a macro's)");
        Require(Of("Tally<int>::add", 0, type: "Tally<int>", file: own) == "", "no line known: its address alone tells");
        Require(Of("std::vector<int>::push_back", 5, type: "std::vector<int>") == Of("std::vector<long>::push_back", 9, "bank", "std::vector<long>"), "library code: by the name shown");
        Require(FunctionInfo.ForOs("CreateFileW", OsKind.Open).SourceIdentity != FunctionInfo.ForOs("ReadFile", OsKind.Read).SourceIdentity, "OS calls: by their names");
    }

    // As the PDB has them: the class of a method ("type"), of what is in a method by that method's name (its lambdas).
    static string ClassOf(string name, string? type = null, string? ownerType = null, string? file = null, Func<string, string?>? declared = null) =>
        FunctionInfo.From(new FunctionSymbol(1, "shop", name, type, file ?? Environment.ProcessPath!, true) { SourceLine = 5, ModuleBuiltHere = true, ClassFileOf = declared }, (_, _) => ownerType).Class;

    public static void OneClass()
    {
        void Is(string expected, string actual, string what) => Require(actual == expected, $"{what}: '{actual}', not '{expected}'");
        Is("shop::Queue", ClassOf("shop::Queue<int>::push", "shop::Queue<int>"), "a class template");
        Is("shop::Queue", ClassOf("shop::Queue<std::pair<int,shop::Item<2> > >::push", "shop::Queue<std::pair<int,shop::Item<2> > >"), "an instance with templates in its arguments");
        Is("shop::Queue", ClassOf("shop::Queue<int>::add<double>", "shop::Queue<int>"), "a method template of it");
        Is("shop::Queue", ClassOf("shop::Queue<int>::~Queue<int>", "shop::Queue<int>"), "its destructor");
        Is("shop::Queue", ClassOf("shop::Queue<int>::operator<<<char>", "shop::Queue<int>"), "an operator of it");
        Is("shop::Queue::Node", ClassOf("shop::Queue<int>::Node::next", "shop::Queue<int>::Node"), "a class in it: another class");
        Is("shop::Queue", ClassOf("`shop::Queue<int>::push'::`2'::<lambda_1>::operator()", null, "shop::Queue<int>"), "a lambda in its method");
        Is("Queue", ClassOf("Queue<int>::push", "Queue<int>"), "a class of its name without a namespace");
        Is("", ClassOf("shop::sort<int>"), "a function template");
        Is("", ClassOf("main"), "a free function");
        Is("", FunctionInfo.ForOs("ReadFile", OsKind.Read).Class, "a Windows call");
        Is("shop::Queue", ClassOf("shop::Queue<`anonymous namespace'::Item>::push", "shop::Queue<`anonymous-namespace'::Item>"), "a file's own class as its argument: not the file's own itself");
    }

    /// <summary>Classes only their file knows: another one of the same name in another file is another class.</summary>
    public static void ClassOfOneFile()
    {
        void Is(string expected, string actual, string what) => Require(actual == expected, $"{what}: '{actual}', not '{expected}'");
        string one = Environment.ProcessPath!, other = typeof(Copies).Assembly.Location;
        void Apart(string what, Func<string, string> of, string shown)
        {
            Require(of(one).Length > 0 && of(one) == of(one), $"{what}: not one class in its file");
            Require(of(one) != of(other), $"{what}: one class in two files ('{of(one)}')");
            string name = FunctionInfo.ClassName(of(one));
            Require(name == $"{shown} [{Path.GetFileName(one)}]", $"{what}: shown as '{name}'");
        }
        Apart("in an anonymous namespace", f => ClassOf("shop::`anonymous namespace'::Worker::run", "shop::`anonymous-namespace'::Worker", file: f), "shop::Worker");
        Apart("in two of them", f => ClassOf("A0x2e4bbfef::Worker::run", "`anonymous-namespace'::A0x2e4bbfef::Worker", file: f), "Worker");
        Apart("in a function", f => ClassOf("`helper'::`2'::Worker::run", "helper::__l2::Worker", file: f), "helper::Worker");
        Apart("without a name", f => ClassOf("<unnamed-type-g_total>::add", "<unnamed-type-g_total>", file: f), "unnamed-type-g_total");
        string run = ClassOf("`anonymous namespace'::Worker::run", "`anonymous-namespace'::Worker");
        Require(run == ClassOf("``anonymous namespace'::Worker::run'::`2'::<lambda_1>::operator()", null, "`anonymous-namespace'::Worker"), "a lambda in its method: another class");
        Require(ClassOf("<unnamed-type-g_total>::add", "<unnamed-type-g_total>") != ClassOf("<unnamed-type-g_count>::add", "<unnamed-type-g_count>"), "two without a name are one class");
        Require(FunctionInfo.ClassName("shop::Queue") == "shop::Queue", "a class of the whole program: with a file");
        // Its methods in two files (a header and the .cpp): one class, of the file it is declared in.
        string? Declared(string cls) => cls == "`anonymous-namespace'::Worker" ? @"C:\shop\worker.h" : null;
        string[] split =
        {
            ClassOf("`anonymous namespace'::Worker::inHeader", "`anonymous-namespace'::Worker", file: one, declared: Declared),
            ClassOf("`anonymous namespace'::Worker::inCpp", "`anonymous-namespace'::Worker", file: other, declared: Declared),
            ClassOf("``anonymous namespace'::Worker::inCpp'::`2'::<lambda_1>::operator()", file: other, declared: Declared), // (DbgHelp does not find the class by this name)
        };
        Require(split.Distinct().Count() == 1, $"methods in a header and in the .cpp: {string.Join(", ", split.Distinct().Select(FunctionInfo.ClassName))}");
        Require(FunctionInfo.ClassName(split[0]) == "Worker [worker.h]", $"declared in the header: shown as '{FunctionInfo.ClassName(split[0])}'");
        // A lambda's class, looked up by name: not the global class of the name, nor the file's own for a type in its arguments.
        string LambdaIn(string function, params string[] classes)
        {
            string? Find(string module, string name)
            {
                FunctionInfo.SplitClass(name, out string? scope, out _);
                return classes.Contains(scope) ? scope : null;
            }
            return FunctionInfo.From(new FunctionSymbol(1, "shop", $"`{function}'::`2'::<lambda_1>::operator()", null, Environment.ProcessPath!, true) { SourceLine = 5, ModuleBuiltHere = true }, Find).Class;
        }
        Is(run, LambdaIn("`anonymous namespace'::Worker::run", "Worker", "`anonymous-namespace'::Worker"), "a lambda in the file's own Worker, with a global Worker, too");
        Is("Worker", LambdaIn("Worker::run", "Worker", "`anonymous-namespace'::Worker"), "a lambda in the global Worker");
        Is("shop::Queue", LambdaIn("shop::Queue<`anonymous namespace'::Item>::push", "shop::Queue<`anonymous namespace'::Item>"), "a lambda in a Queue of the file's own type");
        Is("shop::Queue", ClassOf("shop::Queue<<unnamed-type-g_total> >::push", "shop::Queue<<unnamed-type-g_total> >"), "a struct without a name as its argument: not the file's own itself");
        Is("shop::Queue", ClassOf("shop::Queue<enum <unnamed-enum-Fast> >::push", "shop::Queue<enum <unnamed-enum-Fast> >"), "an enum without a name as its argument");
        Is(run, ClassOf("`anonymous namespace'::Worker::stop", "`anonymous-namespace'::Worker", file: Environment.ProcessPath!.ToUpperInvariant()), "its file in capitals");
    }
}

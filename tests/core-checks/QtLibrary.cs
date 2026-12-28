// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Qt's inline functions are compiled into the program (its DLLs are not watched): one entry in the Libraries pane. Its classes
// have no namespace of their own, and each was a library ("QChar", "QArrayData", "q20").
using ThreadInsight.Core;

static class QtLibrary
{
    static void Is(string expected, string name, string file, string? type = null)
    {
        string actual = FunctionInfo.From(new FunctionSymbol(1, "shop", name, type, file, true) { SourceLine = 5, ModuleBuiltHere = true }, (_, _) => null).LibraryName;
        if (actual != expected) throw new InvalidOperationException($"{name}: '{actual}', not '{expected}'");
    }

    public static void OneName()
    {
        const string include = @"C:\no such folder\Qt\6.12.0\msvc2022_64\include\"; // not on this PC: Qt's all the same
        Is("Qt", "QChar::unicode", include + @"QtCore\qchar.h", "QChar");
        Is("Qt", "QArrayDataPointer<char16_t>::~QArrayDataPointer<char16_t>", include + @"QtCore\qarraydatapointer.h", "QArrayDataPointer<char16_t>");
        Is("Qt", "q20::is_constant_evaluated", include + @"QtCore\q20type_traits.h");
        Is("Qt", "Qt::operator|", include + @"QtCore\qnamespace.h");
        Is("Qt", "QtPrivate::QSlotObjectBase::call", include + @"QtCore\qobjectdefs_impl.h", "QtPrivate::QSlotObjectBase");
        Is("Qt", "qMax<int>", include + @"QtCore\qminmax.h");
        Is("Qt", "operator==", include + @"QtCore\qstring.h");
        Is("Qt", "QPushButton::tr", include + @"QtWidgets\qpushbutton.h", "QPushButton");
        Is("std", "std::hash<QString>::operator()", include + @"QtCore\qhashfunctions.h", "std::hash<QString>");

        string root = Path.Combine(Path.GetTempPath(), $"ThreadInsight-check-{Environment.ProcessId}");
        try
        {
            // vcpkg's: a folder per version of Qt in between.
            Directory.CreateDirectory(Path.Combine(root, @"packages\include\Qt6\QtCore"));
            Is("Qt", "QChar::unicode", Path.Combine(root, @"packages\include\Qt6\QtCore\qchar.h"), "QChar");
            // The program's own folder of a similar name, and what moc wrote for its class.
            string own = Path.Combine(root, @"include\QtHelpers\cart.h"), moc = Path.Combine(root, "moc_cart.cpp");
            Directory.CreateDirectory(Path.GetDirectoryName(own)!);
            File.WriteAllText(own, "");
            File.WriteAllText(moc, "");
            Is("", "Cart::add", own, "Cart");
            Is("Qt", "Cart::metaObject", moc, "Cart");
            Is("", "Cart::changed", moc, "Cart"); // a signal
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>The program's headers and Qt's in one include folder: its own QtHelpers\cart.h was Qt's, and hidden.</summary>
    public static void OwnFolderBesideQt()
    {
        string root = Path.Combine(Path.GetTempPath(), $"ThreadInsight-check-{Environment.ProcessId}");
        string Header(string file)
        {
            string path = Path.Combine(root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            return path;
        }
        try
        {
            foreach (string qt in new[] { @"plain\include\", @"six\include\Qt6\", @"five\include\Qt5\" })
            {
                string include = qt.Substring(0, qt.IndexOf(@"include\", StringComparison.Ordinal)) + @"include\";
                Header(qt + @"QtCore\QtCore"); // each of Qt's modules has a file of its name, or of its name and "Depends"
                Header(qt + @"QtZlib\QtZlibDepends");
                Is("Qt", "QChar::unicode", Header(qt + @"QtCore\qchar.h"), "QChar");
                Is("Qt", "QtPrivate::sizedFree", Header(qt + @"QtCore\6.12.0\QtCore\private\qtools_p.h"));
                Is("Qt", "crc32", Header(qt + @"QtZlib\zlib.h"));
                Is("", "Cart::add", Header(include + @"QtHelpers\cart.h"), "Cart");
                Is("", "Cart::add", Header(include + "QtCart.h"), "Cart");
            }
        }
        finally { Directory.Delete(root, true); }
    }
}

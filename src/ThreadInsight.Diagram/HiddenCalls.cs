// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// Calls left out of the parallel stacks: name patterns (`*` for any text) in a text file in
    /// %LOCALAPPDATA%\ThreadInsight, one per line, `#` starts a comment. Written with the defaults (locks
    /// and their std:: wrappers, chrono, stop tokens) on first use and read again when it changes. A
    /// file that cannot be read or written is ignored (the defaults apply).
    /// </summary>
    public sealed class HiddenCalls
    {
        static readonly string[] Defaults =
        {
            "# Calls the parallel stacks leave out: one name pattern per line, * for any text.",
            "# Signals between threads (SetEvent, notify, PostMessage, ...) are never left out, nor a",
            "# call a thread waits in now for 0.5 s or more, or far longer than usual.",
            "EnterCriticalSection",
            "TryEnterCriticalSection",
            "AcquireSRWLock*",
            "TryAcquireSRWLock*",
            "std::mutex::*",
            "std::recursive_mutex::*",
            "std::timed_mutex::*",
            "std::shared_mutex::*",
            "std::_Mutex_base::*",
            "std::unique_lock::*",
            "std::lock_guard::*",
            "std::scoped_lock::*",
            "std::shared_lock::*",
            "std::chrono::*",
            "std::stop_token::*",
            "std::allocator::*",
        };

        readonly Dictionary<string, bool> _cache = new Dictionary<string, bool>(StringComparer.Ordinal);
        List<Regex> _patterns = new List<Regex>();
        DateTime _readAt = DateTime.MinValue;

        public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThreadInsight", "hidden-calls.txt");

        public HiddenCalls() => Reload(force: true);

        /// <summary>Reads the file again if it changed (it can be edited while the viewer runs).</summary>
        public void Reload(bool force = false)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    File.WriteAllLines(FilePath, Defaults);
                }
                var at = File.GetLastWriteTimeUtc(FilePath);
                if (!force && at == _readAt)
                    return;
                _readAt = at;
                Use(File.ReadAllLines(FilePath));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                if (force)
                    Use(Defaults);
            }
        }

        void Use(IEnumerable<string> lines)
        {
            _patterns = lines.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal))
                .Select(l => new Regex("^" + Regex.Escape(l).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant))
                .ToList();
            _cache.Clear();
        }

        /// <summary>Whether a function (its full name, template arguments left out too) is on the list.</summary>
        public bool Contains(string function)
        {
            if (!_cache.TryGetValue(function, out bool hidden))
            {
                string plain = Core.FunctionInfo.WithoutTemplateArguments(function);
                _cache[function] = hidden = _patterns.Any(p => p.IsMatch(function) || p.IsMatch(plain));
            }
            return hidden;
        }

        /// <summary>Adds a function by its name (right-click "Hide").</summary>
        public void Add(string function)
        {
            try
            {
                File.AppendAllLines(FilePath, new[] { Core.FunctionInfo.WithoutTemplateArguments(function) });
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _patterns.Add(new Regex("^" + Regex.Escape(Core.FunctionInfo.WithoutTemplateArguments(function)) + "$"));
                _cache.Clear();
                return;
            }
            Reload(force: true);
        }
    }
}

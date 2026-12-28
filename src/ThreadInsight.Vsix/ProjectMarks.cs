// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Windows;
using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Utilities;

namespace ThreadInsight.Vsix
{
    /// <summary>
    /// Solution Explorer: an enabled C++ project has a line "Thread::Insight enabled" under it, and the solution one that names
    /// these projects (seen also while they are folded). Not on the project itself: Visual Studio refuses another icon or name
    /// for a C++ project.
    /// </summary>
    [Export(typeof(IAttachedCollectionSourceProvider))]
    [Name("ThreadInsight.ProjectMarks")]
    [Order(Before = HierarchyItemsProviderNames.Contains)]
    sealed class ProjectMarks : IAttachedCollectionSourceProvider
    {
        // The solution's line and each project's, by its hierarchy (made when Solution Explorer first asks).
        static readonly Dictionary<IVsHierarchy, Mark> s_marks = new Dictionary<IVsHierarchy, Mark>();

        static readonly IAttachedRelationship s_contains = new Contains();
        sealed class Contains : IAttachedRelationship
        {
            public string Name => KnownRelationships.Contains;
            public string DisplayName => "Contains";
        }

        /// <summary>Whether a project is enabled; set by the package once it runs.</summary>
        public static Func<IVsHierarchy, bool>? IsOn;

        /// <summary>The names of the enabled projects; set by the package once it runs.</summary>
        public static Func<List<string>>? Enabled;

        /// <summary>Looks again at the lines shown.</summary>
        public static void Refresh()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var pair in s_marks)
                pair.Value.Show(LineOf(pair.Key));
        }

        // What a project's or the solution's line says; null: it has none.
        static Line? LineOf(IVsHierarchy hierarchy)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(hierarchy is IVsSolution))
                return IsOn?.Invoke(hierarchy) == true
                    ? new Line("Thread::Insight enabled", "The viewer shows the calls of this project. To change it: right-click the project.") : null;
            var names = Enabled?.Invoke();
            if (names == null || names.Count == 0)
                return null;
            return new Line("Thread::Insight: " + (names.Count <= 3 ? string.Join(", ", names) : $"{names.Count} projects"),
                "The viewer shows the calls of these projects: " + string.Join(", ", names) + ". To change it: right-click a project or the solution.");
        }

        public static void Clear() => s_marks.Clear();

        public IEnumerable<IAttachedRelationship> GetRelationships(object item)
        {
            if (ThreadHelper.CheckAccess() && item is IVsHierarchyItem node && IsProject(node))
                yield return s_contains;
        }

        public IAttachedCollectionSource? CreateCollectionSource(object item, string relationshipName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (relationshipName != KnownRelationships.Contains || !(item is IVsHierarchyItem node) || !IsProject(node))
                return null;
            var hierarchy = node.HierarchyIdentity.NestedHierarchy;
            if (!s_marks.TryGetValue(hierarchy, out var mark))
                s_marks[hierarchy] = mark = new Mark(item);
            mark.Show(LineOf(hierarchy));
            return mark;
        }

        // The line of a project or of the solution itself, not one below it.
        static bool IsProject(IVsHierarchyItem node)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return node.HierarchyIdentity.NestedItemID == (uint)Microsoft.VisualStudio.VSConstants.VSITEMID.Root && node.HierarchyIdentity.NestedHierarchy is var hierarchy && (hierarchy is IVsBuildPropertyStorage || hierarchy is IVsSolution);
        }

        sealed class Mark : IAttachedCollectionSource
        {
            readonly ObservableCollection<Line> _lines = new ObservableCollection<Line>();
            public Mark(object project) => SourceItem = project;
            public object SourceItem { get; }
            public bool HasItems => _lines.Count > 0;
            public IEnumerable Items => _lines;

            public void Show(Line? line)
            {
                if (_lines.Count > 0 && _lines[0].Text == line?.Text)
                    return;
                _lines.Clear();
                if (line != null)
                    _lines.Add(line);
            }
        }

        sealed class Line : ITreeDisplayItem, ITreeDisplayItemWithImages, IInteractionPatternProvider
        {
            public Line(string text, string tip) => (Text, ToolTipText) = (text, tip);
            public string Text { get; }
            public string ToolTipText { get; }
            public override string ToString() => Text; // for a screen reader
            // Solution Explorer asks here for what it draws: without it the line stays blank.
            public TPattern? GetPattern<TPattern>() where TPattern : class => this as TPattern;
            public object ToolTipContent => ToolTipText;
            public string StateToolTipText => "";
            public FontStyle FontStyle => FontStyles.Normal;
            public FontWeight FontWeight => FontWeights.Normal;
            public bool IsCut => false;
            public ImageMoniker IconMoniker => KnownMonikers.StatusOKOutline;
            public ImageMoniker ExpandedIconMoniker => IconMoniker;
            public ImageMoniker OverlayIconMoniker => default;
            public ImageMoniker StateIconMoniker => default;
        }
    }
}

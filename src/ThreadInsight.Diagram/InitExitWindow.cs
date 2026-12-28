// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// The calls before and after main (was a tree with a long introduction): a table per phase, in the
    /// order they ran, grouped by module. Columns: the function (indented, > and v to fold), its calls, its average time with
    /// a bar, what it does (File I/O, Network, Waits, …). Library details folded at first. Open in Visual Studio, copy,
    /// expand and collapse all, filter. The rows are a flat, virtualized list: the columns line up at every depth.
    /// </summary>
    public sealed class InitExitWindow : Window
    {
        // A line of the table: a module's header, or a call (an initializer, or a call below it).
        sealed class Row
        {
            public string? Module;          // a module's line, its initializers below it
            public int ModuleCount;
            public CallTreeNode? Node;
            public Row? Caller;             // whose call it is (for its source, when it has none itself)
            public InitExitCall? Top;       // the initializer it belongs to (set on the top line only)
            public int Depth;
            public string Path = "";        // its phase and its functions' ids from the initializer down: what it is, also when
                                            // the names change as symbols load
            public bool Open;               // from the window's _open (by Path): kept when the calls come anew
            public bool Shown;              // drawn open: Open, or the filter found a call below it (Fill)
            public List<Row>? Kids;         // made when first opened
            public bool HasKids => Module != null || Node != null && Node.Calls.Count > 0;
        }

        sealed class RowList : ListBox
        {
            public Func<Row, UIElement>? Make;
            protected override DependencyObject GetContainerForItemOverride() => new ListBoxItem();
            protected override bool IsItemItsOwnContainerOverride(object item) => item is ListBoxItem;
            protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
            {
                base.PrepareContainerForItemOverride(element, item);
                var container = (ListBoxItem)element;
                container.Style = DialogLook.ListItem; // selection as the workspace's rows
                container.Content = Make!((Row)item);
                container.Foreground = DialogLook.Text;
            }
        }

        const double CallsWidth = 74, TimeWidth = 84, BarWidth = 90, ActivityWidth = 170, Indent = 16;

        List<InitExitCall> _calls;
        readonly Button _sourceButton;
        bool _ended;                     // the program ended (after main: all of it there)
        long _shape;                     // a hash of the calls (their trees' nodes, counts, times): a change makes the rows anew
        readonly HashSet<string> _open = new HashSet<string>(StringComparer.Ordinal); // open rows, by phase and node path
        readonly HashSet<string> _folded = new HashSet<string>(StringComparer.Ordinal); // folded by hand while a filter opens what it finds
        readonly string? _module;
        readonly TextBlock _summary = new TextBlock { Margin = new Thickness(12, 0, 12, 8), Foreground = DialogLook.Muted, TextTrimming = TextTrimming.CharacterEllipsis };
        readonly TextBlock _empty = new TextBlock { Margin = new Thickness(24, 20, 24, 0), Foreground = DialogLook.Muted, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        readonly StackPanel _noMatches;
        readonly RowList _list = new RowList();
        readonly TextBlock _status = new TextBlock { Margin = new Thickness(10, 4, 10, 6), Foreground = DialogLook.Muted, TextTrimming = TextTrimming.CharacterEllipsis };
        readonly ToggleButton _before, _after;
        readonly TextBox _filter;
        List<Row> _tops = new List<Row>();
        bool _afterMain;
        double _maxMs;

        public InitExitWindow(List<InitExitCall> calls, string? module, bool ended = false)
        {
            _calls = calls;
            _ended = ended;
            _shape = Shape(calls);
            _module = module;
            Title = "Static initialization & shutdown" + (module != null ? " — " + module : "");
            Width = 900;
            Height = 600;
            MinWidth = 640; // the toolbar's toggles and buttons on one line, the filter below them
            MinHeight = 280;
            DialogLook.Frame(this);
            ShowInTaskbar = false;
            DialogLook.KeepOnScreen(this);

            int before = calls.Count(c => !c.AfterMain), after = calls.Count - before;
            // The header: what it is, the program's module on the right.
            var header = new DockPanel { Margin = new Thickness(12, 10, 12, 6) };
            var where = new TextBlock { Text = module ?? "", Foreground = DialogLook.Muted, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(where, Dock.Right);
            header.Children.Add(where);
            header.Children.Add(new TextBlock { Text = "Static initialization & shutdown", FontSize = 15, FontWeight = FontWeights.SemiBold });

            // Grey while no row with a known source is selected (as the workspace's and the I/O panel's).
            _sourceButton = DialogLook.Button("Source", "Source", "Go to source: the selected function in Visual Studio (F12, Enter, a double-click); a Windows call: the function that makes it", (s, e) => OpenSelected());
            _sourceButton.IsEnabled = false;
            // The commands: the phase; source, copy; expand, collapse; the filter last.
            _before = DialogLook.Toggle(null, $"Before main ({before})", "The global objects' constructors (also a DLL's while it loads), in the order they ran");
            _after = DialogLook.Toggle(null, $"After main ({after})", "Their destructors and what runs at exit, in the order they ran");
            _afterMain = before == 0 && after > 0;
            _before.IsChecked = !_afterMain;
            _after.IsChecked = _afterMain;
            _before.Click += (s, e) => SetPhase(false);
            _after.Click += (s, e) => SetPhase(true);
            var filter = DialogLook.Filter("Filter functions", double.NaN);
            _filter = filter.Box;
            _filter.TextChanged += (s, e) =>
            {
                _folded.Clear();
                Fill(toTop: true);
            };
            filter.Frame.Margin = new Thickness(8, 0, 0, 0);
            // One line, the filter at its end (the window's smallest width has room for all of it).
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var x in new UIElement[]
            {
                _before, _after,
                DialogLook.Separator(),
                _sourceButton,
                DialogLook.Button("Copy", "Copy", "Copy the rows shown as text (Ctrl+C: the selected row)", (s, e) => Copy(all: true)),
                DialogLook.Separator(),
                DialogLook.FoldButton(true, "Expand all: open the modules and the rows, six levels deep (deeper: Right on a row)", (s, e) => SetAll(true)),
                DialogLook.FoldButton(false, "Collapse all: fold all rows to the modules", (s, e) => SetAll(false)),
            })
                left.Children.Add(x);
            var bar = new Grid { Margin = new Thickness(10, 0, 10, 8) };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(filter.Frame, 1);
            filter.Frame.HorizontalAlignment = HorizontalAlignment.Right;
            filter.Frame.Width = 260;
            bar.Children.Add(left);
            bar.Children.Add(filter.Frame);

            // The column headers, as wide as the rows' columns.
            var activityHead = Head("Activity", false);
            activityHead.Margin = new Thickness(10, 0, 0, 0);
            var columns = Columns(new TextBlock { Text = "Function", Margin = new Thickness(20, 0, 0, 0) }, Head("Calls", true), Head("Avg time", true), Head("", false), activityHead);
            var columnBar = new Border
            {
                Child = columns, Background = DialogLook.Bar, BorderBrush = DialogLook.Line, BorderThickness = new Thickness(0, 1, 0, 1),
                Padding = new Thickness(10, 4, 10 + SystemParameters.VerticalScrollBarWidth, 4),
            };
            TextElement(columns);

            _list.Make = MakeLine;
            _list.BorderThickness = new Thickness(0);
            _list.Background = DialogLook.Panel;
            _list.Padding = new Thickness(0);
            _list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            _list.SetValue(VirtualizingPanel.IsVirtualizingProperty, true);
            _list.SetValue(VirtualizingPanel.VirtualizationModeProperty, VirtualizationMode.Recycling);
            _list.SetValue(KeyboardNavigation.DirectionalNavigationProperty, KeyboardNavigationMode.Cycle);
            _list.PreviewKeyDown += OnKey;
            _list.MouseDoubleClick += (s, e) =>
            {
                if (_list.SelectedItem is Row { Module: not null } module)
                    Toggle(module);
                else
                    OpenSelected();
            };
            _list.SelectionChanged += (s, e) =>
            {
                ShowSelected();
                _sourceButton.IsEnabled = SourceOf(_list.SelectedItem as Row) != null;
            };
            _list.ContextMenu = new ContextMenu();
            _list.ContextMenuOpening += (s, e) => _list.ContextMenu = Menu(); // what can be done now (grey: not)

            var panel = new DockPanel();
            foreach (var (x, dock) in new (UIElement, Dock)[] { (header, Dock.Top), (_summary, Dock.Top), (bar, Dock.Top), (columnBar, Dock.Top), (_status, Dock.Bottom) })
            {
                DockPanel.SetDock(x, dock);
                panel.Children.Add(x);
            }
            var listArea = new Grid();
            listArea.Children.Add(_list);
            listArea.Children.Add(_empty);
            _noMatches = DialogLook.NoMatches(() =>
            {
                _filter.Text = ""; // fills
            });
            listArea.Children.Add(_noMatches);
            panel.Children.Add(listArea);
            Content = panel;
            Build();
            Fill();
            Loaded += (s, e) => _list.Focus();
        }

        static TextBlock Head(string text, bool right) => new TextBlock { Text = text, TextAlignment = right ? TextAlignment.Right : TextAlignment.Left };

        static void TextElement(Grid columns)
        {
            foreach (TextBlock t in columns.Children.OfType<TextBlock>())
            {
                t.FontWeight = FontWeights.SemiBold;
                t.Foreground = DialogLook.Muted;
                t.FontSize = 12;
            }
        }

        // The table's columns: the function's (the rest of the width), then the fixed ones.
        static Grid Columns(UIElement name, UIElement calls, UIElement time, UIElement bar, UIElement activity)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CallsWidth) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TimeWidth) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(BarWidth + 12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ActivityWidth) });
            int i = 0;
            foreach (var x in new[] { name, calls, time, bar, activity })
            {
                Grid.SetColumn(x, i++);
                grid.Children.Add(x);
            }
            return grid;
        }

        // What the window shows of the calls: a change (another update with new calls, the program's end) makes the rows anew.
        // Also what they call, a few thousand nodes at most (an initializer still running gets new calls).
        static long Shape(List<InitExitCall> calls)
        {
            long h = 17;
            int budget = 0;
            void Mix(long x) => h = unchecked(h * 31 + x);
            void Walk(CallTreeNode n)
            {
                if (--budget < 0)
                    return;
                Mix(n.Id);
                Mix(StringComparer.Ordinal.GetHashCode(n.Function));
                Mix(n.Count);
                Mix(BitConverter.DoubleToInt64Bits(Math.Round(n.AverageMs, 4)));
                Mix(n.Calls.Count);
                foreach (var k in n.Calls)
                    Walk(k);
            }
            foreach (var c in calls)
            {
                Mix(c.AfterMain ? 1 : 2);
                Mix(c.TotalCalls);
                Mix(c.HereNow ? 1 : 0);
                Mix(c.Copies);
                Mix(c.OsCalls.Count);
                foreach (var e in c.Endpoints)
                    Mix(StringComparer.Ordinal.GetHashCode(e));
                foreach (var o in c.OsCalls)
                    Mix(StringComparer.Ordinal.GetHashCode(o));
                budget = 2000; // each initializer's tree, a few thousand nodes at most
                Walk(c.Node);
            }
            return h;
        }

        /// <summary>The calls anew (a page's update): the rows made again when they changed, the phase, filter, open rows and
        /// selection kept (after the program's end the window still said After main (0)).</summary>
        public void Update(List<InitExitCall> calls, bool ended)
        {
            long shape = Shape(calls);
            if (shape == _shape && ended == _ended)
                return;
            bool hadAfter = _calls.Any(c => c.AfterMain);
            _calls = calls;
            _shape = shape;
            _ended = ended;
            int before = calls.Count(c => !c.AfterMain), after = calls.Count - before;
            SetLabel(_before, $"Before main ({before})");
            SetLabel(_after, $"After main ({after})");
            Build();
            Fill();
            if (!hadAfter && after > 0 && _afterMain == false && before == 0)
                SetPhase(true);
        }

        static void SetLabel(ToggleButton b, string text)
        {
            if (b.Content is StackPanel row && row.Children.OfType<TextBlock>().LastOrDefault() is TextBlock t)
                t.Text = text;
        }

        void SetPhase(bool afterMain)
        {
            _afterMain = afterMain;
            _before.IsChecked = !afterMain;
            _after.IsChecked = afterMain;
            Build();
            Fill();
        }

        // The phase's initializers, per module (the one the window was opened for first), in the order they ran.
        void Build()
        {
            _tops = new List<Row>();
            var phase = _calls.Where(c => c.AfterMain == _afterMain).ToList();
            _maxMs = phase.Select(c => c.Ms).Where(ms => !double.IsNaN(ms)).DefaultIfEmpty(0).Max();
            var modules = phase.GroupBy(c => c.Module, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => string.Equals(InitExit.ModuleKey(g.Key), InitExit.ModuleKey(_module ?? ""), StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(g => g.Min(c => c.Node.Id));
            foreach (var g in modules)
            {
                string modulePath = (_afterMain ? "A|" : "B|") + "module|" + g.Key.ToUpperInvariant();
                _tops.Add(new Row { Module = g.Key.Length > 0 ? g.Key : "?", ModuleCount = g.Count(), Path = modulePath, Open = _open.Contains(modulePath) });
                foreach (var c in g)
                {
                    string path = (_afterMain ? "A|" : "B|") + IdOf(c.Node);
                    _tops.Add(new Row { Node = c.Node, Top = c, Depth = 1, Path = path, Open = _open.Contains(path) });
                }
            }
            // Nothing in this phase: why.
            _empty.Text = phase.Count > 0 ? ""
                : _afterMain
                    ? _ended ? "No destructors were recorded at the program's end (none in code with Thread::Insight, or it ended without running them)."
                             : "Shutdown has not happened yet: the global objects' destructors run when the program ends. This list fills then."
                    : "No initializers recorded: the code before main is built without Thread::Insight, or the viewer attached after it ran (Auto attach catches it).";
            _empty.Visibility = phase.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // The summary: how many, how many marked, the longest; with a filter how many functions it found, also in the other phase.
        void ShowSummary(int? foundBefore = null, int foundAfter = 0)
        {
            if (foundBefore is int inBefore)
            {
                _summary.Text = $"Found \"{Find}\":  {inBefore:N0} before main  ·  {foundAfter:N0} after main";
                _summary.Visibility = Visibility.Visible;
                return;
            }
            var phase = _calls.Where(c => c.AfterMain == _afterMain).ToList();
            var longest = phase.Where(c => !double.IsNaN(c.Ms)).OrderByDescending(c => c.Ms).FirstOrDefault();
            string what = _afterMain ? "destructor" : "initializer";
            _summary.Text = phase.Count == 0 ? ""
                : $"{phase.Count} {what}{(phase.Count == 1 ? "" : "s")}  ·  {phase.Count(c => c.Notable)} marked" +
                  (longest != null ? $"  ·  longest {Duration(longest.Ms)} ({ShortName(longest)})" : "");
            _summary.Visibility = phase.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        // A function by its id (the same when its name comes or changes), by its name when it has none.
        static string IdOf(CallTreeNode n) => n.FunctionId != 0 ? n.FunctionId.ToString("x", CultureInfo.InvariantCulture) : n.Function;

        static string ShortName(InitExitCall c) => InitExit.ObjectOf(c.Node.Function) is var (name, _) ? name : ViewText.Short(c.Node.Function);

        /// <summary>A time for the window: below a millisecond in microseconds.</summary>
        static string Duration(double ms) => double.IsNaN(ms) ? "—"
            : ms < 1 ? (ms * 1000).ToString(ms * 1000 >= 10 ? "0" : "0.#", CultureInfo.InvariantCulture) + " µs" : InitExit.Ms(ms);

        // The rows shown: an open row's calls below it; with a filter each function found, opened down to it (only its initializer
        // was shown, folded: what was found stayed hidden).
        void Fill(bool toTop = false)
        {
            var selected = _list.SelectedItem as Row;
            string filter = Find;
            var found = new HashSet<CallTreeNode>(); // the calls with a match in or below them
            if (filter.Length > 0)
                ShowSummary(_calls.Where(c => !c.AfterMain).Sum(c => Matches(c.Node, filter, 0, found)), _calls.Where(c => c.AfterMain).Sum(c => Matches(c.Node, filter, 0, found)));
            else
                ShowSummary();
            var shown = new List<Row>();
            Row? module = null;
            int inModule = 0;
            foreach (var r in _tops)
            {
                if (r.Module != null)
                {
                    if (module != null && inModule == 0)
                        shown.Remove(module);
                    module = r;
                    module.Shown = filter.Length > 0 ? !_folded.Contains(r.Path) : r.Open;
                    inModule = 0;
                    shown.Add(r);
                    continue;
                }
                if (filter.Length > 0 && !found.Contains(r.Node!))
                    continue;
                inModule++;
                if (module == null || module.Shown)
                    Add(shown, r, filter, found, inMatch: false);
            }
            if (module != null && inModule == 0)
                shown.Remove(module);
            var scroller = Scroller(_list);
            double offset = toTop ? 0 : scroller?.VerticalOffset ?? 0;
            _list.ItemsSource = shown;
            // The phase has calls, the filter left none.
            if (_noMatches != null)
                _noMatches.Visibility = shown.Count == 0 && _tops.Any(r => r.Node != null) ? Visibility.Visible : Visibility.Collapsed;
            // The row selected before, by what it is (the rows are made anew on an update).
            if (selected != null && shown.FirstOrDefault(r => r == selected || r.Node != null && selected.Node != null && r.Path == selected.Path
                    || r.Module != null && r.Module == selected.Module) is Row again)
                _list.SelectedItem = again;
            // Where it was (opening a row far down jumped to the top).
            if (scroller != null)
            {
                _list.UpdateLayout();
                scroller.ScrollToVerticalOffset(offset);
            }
        }

        static ScrollViewer? Scroller(DependencyObject d)
        {
            if (d is ScrollViewer s)
                return s;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
                if (Scroller(VisualTreeHelper.GetChild(d, i)) is ScrollViewer found)
                    return found;
            return null;
        }

        const int Deepest = 40; // a row's depth

        string Find => _filter.Text.Trim();

        // By its whole name or as it is shown (without template arguments: "vector::push_back").
        static bool IsMatch(CallTreeNode n, string filter) => n.Function.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
            n.Os == OsKind.None && ViewText.Short(n.Function).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

        // How many functions in and below n match; each call on the way to one goes into found.
        static int Matches(CallTreeNode n, string filter, int depth, HashSet<CallTreeNode> found)
        {
            int count = IsMatch(n, filter) ? 1 : 0;
            if (depth < Deepest - 1) // as deep as rows open
                foreach (var c in n.Calls)
                    count += Matches(c, filter, depth + 1, found);
            if (count > 0)
                found.Add(n);
            return count;
        }

        // inMatch: below a function found, whose calls are all shown when it is opened.
        void Add(List<Row> shown, Row r, string filter, HashSet<CallTreeNode> found, bool inMatch)
        {
            shown.Add(r);
            inMatch |= filter.Length == 0 || IsMatch(r.Node!, filter);
            bool toMatch = r.Node!.Calls.Any(found.Contains);
            r.Shown = r.Depth < Deepest && (inMatch && r.Open || toMatch && !_folded.Contains(r.Path));
            if (!r.Shown)
                return;
            foreach (var k in Kids(r))
                if (inMatch && r.Open || found.Contains(k.Node!))
                    Add(shown, k, filter, found, inMatch);
        }

        List<Row> Kids(Row r) =>
            r.Kids ??= r.Node!.Calls.Select(c =>
            {
                string path = r.Path + "/" + IdOf(c);
                return new Row { Node = c, Caller = r, Depth = r.Depth + 1, Path = path, Open = _open.Contains(path) };
            }).ToList();

        void SetOpen(Row r, bool open)
        {
            r.Open = open;
            if (open)
                _open.Add(r.Path);
            else
                _open.Remove(r.Path);
        }

        void SetAll(bool open)
        {
            void Set(Row r, int depth)
            {
                if (!r.HasKids)
                    return;
                SetOpen(r, open);
                if (open && depth < 6) // all of it can be thousands of rows: six levels, more with Right
                    foreach (var k in Kids(r))
                        Set(k, depth + 1);
                else if (!open && r.Kids != null)
                    foreach (var k in r.Kids)
                        Set(k, depth + 1);
            }
            _folded.Clear();
            if (!open) // also the folds kept of rows not made again since
            {
                _open.RemoveWhere(k => k.StartsWith(_afterMain ? "A|" : "B|", StringComparison.Ordinal));
                foreach (var r in _tops.Where(r => r.Module != null)) // with a filter: its rows too
                    _folded.Add(r.Path);
            }
            foreach (var r in _tops)
                if (r.Module != null)
                    SetOpen(r, open);
                else
                    Set(r, 0);
            Fill();
        }

        void Toggle(Row r, bool? open = null)
        {
            if (!r.HasKids)
                return;
            bool opens = open ?? !r.Shown;
            SetOpen(r, opens);
            if (opens)
                _folded.Remove(r.Path);
            else
                _folded.Add(r.Path);
            Fill();
            _list.SelectedItem = r;
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            if (_list.SelectedItem is not Row r)
                return;
            if (e.Key == Key.Right && r.HasKids && !r.Shown)
                Toggle(r, true);
            else if (e.Key == Key.Left && r.Shown)
                Toggle(r, false);
            else if (e.Key == Key.Left && r.Depth > 0 && _list.ItemsSource is List<Row> rows)
                _list.SelectedItem = rows.Take(rows.IndexOf(r)).LastOrDefault(x => x.Depth < r.Depth);
            else if (e.Key == Key.Enter || e.Key == Key.F12)
                OpenSelected();
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
                Copy(all: false);
            else
                return;
            e.Handled = true;
            if (_list.SelectedItem != null)
                _list.ScrollIntoView(_list.SelectedItem);
        }

        // A line's fold button (empty when there is nothing below it).
        Border Fold(Row r, bool open)
        {
            var fold = new Border { Width = 16, Height = 16, Background = Brushes.Transparent, Margin = new Thickness(0, 0, 4, 0), Cursor = r.HasKids ? Cursors.Hand : null };
            if (r.HasKids)
            {
                fold.Child = DialogLook.Chevron(open);
                fold.MouseLeftButtonDown += (s, e) =>
                {
                    Toggle(r);
                    e.Handled = true;
                };
            }
            return fold;
        }

        // A line of the table.
        UIElement MakeLine(Row r)
        {
            if (r.Module != null)
            {
                var head = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                head.Inlines.Add(new System.Windows.Documents.Run(r.Module));
                head.Inlines.Add(new System.Windows.Documents.Run($"   {r.ModuleCount}") { Foreground = DialogLook.Muted, FontWeight = FontWeights.Normal });
                var moduleLine = new StackPanel { Orientation = Orientation.Horizontal };
                moduleLine.Children.Add(Fold(r, r.Shown));
                moduleLine.Children.Add(head);
                return new Border { Child = moduleLine, Padding = new Thickness(10, 5, 10, 3), Background = Brushes.Transparent };
            }
            var n = r.Node!;
            bool os = n.Os != OsKind.None;
            var top = r.Top;
            // The name: indented, its chevron, own functions semi-bold, library code grey, OS calls green.
            var name = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(r.Depth * Indent, 0, 0, 0) };
            name.Children.Add(Fold(r, r.Shown));
            if (top != null && top.HereNow)
                name.Children.Add(new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = DialogLook.Accent, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "A thread is in it now" });
            var objectOf = top != null ? InitExit.ObjectOf(n.Function) : null;
            name.Children.Add(DialogLook.SelectableName(os ? n.Function : objectOf is var (objectName, _) ? objectName : ViewText.Short(n.Function),
                os ? DialogLook.Os : n.IsLibrary ? DialogLook.Muted : DialogLook.Text, !os && !n.IsLibrary ? FontWeights.SemiBold : FontWeights.Normal));
            // Marked: a flag after the name (the names stay in line), its reasons in its tooltip.
            if (top != null && top.Notable)
            {
                var reasons = new List<string>();
                if (!double.IsNaN(top.Ms) && top.Ms >= 1)
                    reasons.Add($"slow: {Duration(top.Ms)} (a millisecond or more)");
                if (top.OsCalls.Count > 0)
                    reasons.Add("OS calls: " + string.Join(", ", top.OsCalls));
                if (top.HereNow)
                    reasons.Add("a thread is in it now");
                var flag = DialogLook.Icon("Flag", DialogLook.Slow, 11);
                flag.Margin = new Thickness(6, 0, 0, 0);
                flag.ToolTip = "Marked: " + string.Join("; ", reasons);
                name.Children.Add(flag);
            }
            if (objectOf is (_, true))
                name.Children.Add(Chip("destructor"));
            if (top != null && top.Copies > 1)
                name.Children.Add(Chip($"{top.Copies} copies"));
            if (os)
                name.Children.Add(Chip("OS"));
            double ms = n.AverageMs;
            bool slow = !double.IsNaN(ms) && ms >= 1;
            var calls = new TextBlock
            {
                Text = top != null && top.Copies > 1 ? top.TotalCalls.ToString("N0", CultureInfo.CurrentCulture) : n.Count.ToString("N0", CultureInfo.CurrentCulture),
                TextAlignment = TextAlignment.Right, Foreground = DialogLook.Text, VerticalAlignment = VerticalAlignment.Center,
            };
            var time = new TextBlock
            {
                Text = Duration(ms), TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Foreground = slow ? DialogLook.Slow : DialogLook.Text, FontWeight = slow ? FontWeights.SemiBold : FontWeights.Normal,
            };
            // A bar: its time against the phase's slowest initializer (the lines below an initializer: against it too).
            var barArea = new Grid { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Height = 8 };
            if (!double.IsNaN(ms) && _maxMs > 0)
                barArea.Children.Add(new Border
                {
                    Width = Math.Max(1, Math.Min(BarWidth, BarWidth * ms / _maxMs)), HorizontalAlignment = HorizontalAlignment.Left,
                    Background = slow ? DialogLook.SlowBar : DialogLook.Bar1, CornerRadius = new CornerRadius(2),
                });
            var activity = new TextBlock
            {
                Text = top != null ? top.Activity : os ? Operation(n) : "", Foreground = DialogLook.Os,
                Margin = new Thickness(10, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            };
            var line = Columns(name, calls, time, barArea, activity);
            var frame = new Border { Child = line, Padding = new Thickness(10, 3, 10, 3), Background = Find.Length > 0 && IsMatch(n, Find) ? ParallelStacksView.SearchFill
                : top != null && top.HereNow ? DialogLook.Now : Brushes.Transparent };
            frame.ToolTip = Tip(r);
            return frame;
        }

        static Border Chip(string text) => new Border
        {
            Child = new TextBlock { Text = text, FontSize = 11, Foreground = DialogLook.Muted },
            BorderBrush = DialogLook.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        };

        // An OS call's kind and what it reached.
        static string Operation(CallTreeNode n)
        {
            string op = n.Os switch
            {
                OsKind.Read => "Read",
                OsKind.Write => "Write",
                OsKind.Open => "Open",
                OsKind.Accept => "Accept",
                OsKind.Connect => "Connect",
                OsKind.Wait or OsKind.Lock or OsKind.Poll or OsKind.Message => "Wait",
                OsKind.Sleep => "Sleep",
                OsKind.Signal => "Signal",
                OsKind.Start => "Start thread",
                OsKind.Flush => "Flush",
                _ => "",
            };
            return n.Endpoints.Count > 0 ? (op.Length > 0 ? op + " · " : "") + string.Join(", ", n.Endpoints) : op;
        }

        static string Tip(Row r)
        {
            var n = r.Node!;
            var text = new StringBuilder(n.Function);
            if (n.Os == OsKind.None && n.SourceFile != null)
                text.Append($"\n{n.SourceFile}({n.SourceLine})");
            if (r.Top is InitExitCall top)
            {
                if (top.Copies > 1)
                    text.Append($"\nMerged: the same initializer in {top.Copies} places (a header's static variable: one per .cpp that includes it). " +
                        $"Calls: all {top.Copies} copies together. Avg time and the calls below: the slowest copy ({top.Node.Count:N0} calls).");
                if (top.OsCalls.Count > 0)
                    text.Append("\nOS calls: " + string.Join(", ", top.OsCalls));
                if (top.Endpoints.Count > 0)
                    text.Append("\nReads or writes: " + string.Join(", ", top.Endpoints));
                if (top.HereNow)
                    text.Append("\nA thread is in it now.");
                if (top.Thread.Length > 0)
                    text.Append("\nThread: " + ViewText.Short(top.Thread));
            }
            return text.ToString();
        }

        void ShowSelected()
        {
            if (_list.SelectedItem is not Row r || r.Node == null)
            {
                _status.Text = "";
                return;
            }
            var n = r.Node;
            var parts = new List<string> { ViewText.Short(n.Function), $"{n.Count:N0} call{(n.Count == 1 ? "" : "s")}", double.IsNaN(n.AverageMs) ? "time unknown" : Duration(n.AverageMs) + " each" };
            if (r.Top is InitExitCall top && top.Copies > 1)
                parts.Add($"{top.Copies} copies merged, the slowest shown");
            _status.Text = string.Join("  ·  ", parts);
        }

        // The function whose source a row opens (as the workspace's rows); null: none known.
        static CallTreeNode? SourceOf(Row? r)
        {
            if (r?.Node == null)
                return null;
            IEnumerable<CallTreeNode> Callers()
            {
                for (var up = r.Caller; up?.Node != null; up = up.Caller)
                    yield return up.Node;
            }
            return SourceOpener.For(r.Node, Callers());
        }

        /// <summary>For tests: the rows shown, two spaces a level ("> exe (3)": folded, "v": open).</summary>
        public string ShownText() => string.Join("; ", ((List<Row>)_list.ItemsSource).Select(r => new string(' ', 2 * r.Depth) +
            (r.HasKids ? r.Shown ? "v " : "> " : "") + (r.Module != null ? $"{r.Module} ({r.ModuleCount})" : ViewText.Short(r.Node!.Function))));

        /// <summary>For tests: text typed into the filter; what the window says about it.</summary>
        public string TestFilter(string text)
        {
            _filter.Text = text;
            return _summary.Text;
        }

        /// <summary>For tests: a click on the fold button of the first row with this name.</summary>
        public void TestToggle(string name)
        {
            if (((List<Row>)_list.ItemsSource).FirstOrDefault(r => (r.Module ?? r.Node!.Function).Contains(name)) is Row row)
                Toggle(row);
        }

        /// <summary>For tests: all rows opened, the first Windows call selected; what F12 opens for each Windows call.</summary>
        public string TestSources()
        {
            SetAll(true);
            var calls = ((List<Row>)_list.ItemsSource).Where(r => r.Node != null && r.Node.Os != OsKind.None).ToList();
            _list.SelectedItem = calls.FirstOrDefault();
            if (_list.SelectedItem != null)
                _list.ScrollIntoView(_list.SelectedItem);
            return string.Join(Environment.NewLine, calls.Select(r => $"{r.Node!.Function} in {ViewText.Short(r.Caller?.Node?.Function ?? "")} -> " +
                (SourceOf(r) is CallTreeNode n ? $"{ViewText.Short(n.Function)} {System.IO.Path.GetFileName(n.SourceFile)}:{n.SourceLine}" : "none")));
        }

        // The selected function's source (a Windows call: the function that makes it).
        void OpenSelected()
        {
            if (_list.SelectedItem is not Row r || r.Node == null)
                return;
            if (SourceOf(r) is CallTreeNode open)
                SourceOpener.Open(open, done => _status.Text = done);
            else
                _status.Text = $"{ViewText.Short(r.Node.Function)}: its source is not known (library code, or no debug information).";
        }

        // The right-click menu: as the workspace's row menu.
        ContextMenu Menu()
        {
            var menu = new ContextMenu();
            var r = _list.SelectedItem as Row;
            bool row = r?.Node != null;
            menu.Items.Add(DialogLook.MenuLine("Go to source", "F12", "Source", SourceOf(r) != null, OpenSelected));
            menu.Items.Add(DialogLook.MenuLine("Copy", "Ctrl+C", "Copy", row, () => Copy(all: false)));
            menu.Items.Add(DialogLook.MenuLine("Copy all rows shown", null, "Copy", true, () => Copy(all: true)));
            menu.Items.Add(new Separator());
            menu.Items.Add(DialogLook.MenuLine("Expand", "→", "Expand", r != null && r.HasKids && !r.Shown, () => Toggle(r!, true)));
            menu.Items.Add(DialogLook.MenuLine("Collapse", "←", "Collapse", r != null && r.Shown, () => Toggle(r!, false)));
            menu.Items.Add(DialogLook.MenuLine("Expand all", null, "ExpandAll", true, () => SetAll(true)));
            menu.Items.Add(DialogLook.MenuLine("Collapse all", null, "CollapseAll", true, () => SetAll(false)));
            menu.Items.Add(new Separator());
            menu.Items.Add(DialogLook.MenuLine("Copy full function name", null, "Copy", row, () =>
            {
                try
                {
                    Clipboard.SetText(r!.Node!.Function);
                    _status.Text = "Copied: " + r.Node.Function;
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    _status.Text = "The clipboard is busy: not copied.";
                }
            }));
            return menu;
        }

        // The rows shown (or the selected one) as tab-separated text: function, calls, avg time, activity.
        void Copy(bool all)
        {
            var rows = all ? (_list.ItemsSource as List<Row> ?? new List<Row>()) : _list.SelectedItem is Row one ? new List<Row> { one } : new List<Row>();
            var text = new StringBuilder();
            if (all)
                text.AppendLine((_afterMain ? "After main" : "Before main") + "\tCalls\tAvg time\tActivity");
            foreach (var r in rows)
            {
                if (r.Module != null)
                {
                    text.AppendLine(r.Module);
                    continue;
                }
                var n = r.Node!;
                text.Append(new string(' ', 2 * r.Depth)).Append(n.Os != OsKind.None ? n.Function : ViewText.Short(n.Function))
                    .Append('\t').Append(r.Top is InitExitCall top && top.Copies > 1 ? top.TotalCalls : n.Count)
                    .Append('\t').Append(double.IsNaN(n.AverageMs) ? "" : Duration(n.AverageMs))
                    .Append('\t').AppendLine(r.Top?.Activity ?? (n.Os != OsKind.None ? Operation(n) : ""));
            }
            try
            {
                Clipboard.SetText(text.ToString());
                _status.Text = $"Copied {rows.Count(r => r.Node != null)} row{(rows.Count == 1 ? "" : "s")}.";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                _status.Text = "The clipboard is busy: not copied.";
            }
        }
    }
}

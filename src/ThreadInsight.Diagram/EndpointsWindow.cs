// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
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
    /// <summary>A function of a box that reads or writes an endpoint: where a click in the I/O panel goes.</summary>
    public sealed class EndpointUse
    {
        public string Function { get; internal set; } = "";  // the row's text ("push → WriteFile")
        public bool Reads { get; internal set; }             // reads from it (else writes to it)
        public OsKind Kind { get; internal set; }            // what the OS call does (Read, Write, Connect, Accept, Open, …)
        public long Count { get; internal set; }             // its calls to this file or connection
        public int Node { get; internal set; }                // the node jumped to (the function making the OS call)
        internal CallTreeNode? Source { get; set; }           // that function (its source)
        public string Callers { get; internal set; } = "";   // who calls it ("FileAccess::get_8 ← FileAccess::get_line"): the same function on other paths told apart
        /// <summary>The program's function that makes the call ("RotatingCsvSink::flush"): what the line is named by.</summary>
        public string Name => Parts().Name;
        /// <summary>The rest of the line: the OS call and who called the function ("WriteFile · from Writer::run").</summary>
        public string Detail => Parts().Detail;
        (string Name, string Detail) Parts()
        {
            const string Arrow = " → ";
            int own = Function.LastIndexOf(Arrow, StringComparison.Ordinal);
            string name = own > 0 ? Function.Substring(0, own) : Function, call = own > 0 ? Function.Substring(own + Arrow.Length) : "", from = Callers;
            if (own <= 0 && Callers.Length > 0) // the row is the OS call: its nearest caller makes it
            {
                int last = Callers.LastIndexOf(Arrow, StringComparison.Ordinal);
                (name, call, from) = (last > 0 ? Callers.Substring(last + Arrow.Length) : Callers, Function, last > 0 ? Callers.Substring(0, last) : "");
            }
            return (name, call + (from.Length > 0 ? (call.Length > 0 ? " · " : "") + "from " + from : ""));
        }
        internal string End { get; set; } = "";               // the file or connection (its key, see CallsOf)
        internal int Version { get; set; }                    // the call's files when this was made (CallEndsNow.Version)
        internal CallTreeNode? CountNode { get; set; }        // the OS call (its count follows the page's numbers)

        /// <summary>The operation, as the panel says it (a connect is not a write).</summary>
        public string Operation => Kind switch
        {
            OsKind.Read => "Read",
            OsKind.Write => "Write",
            OsKind.Connect => "Connect",
            OsKind.Accept => "Accept",
            OsKind.Open => "Open",
            OsKind.Poll => "Poll",
            OsKind.Flush => "Flush",
            OsKind.Control => "Control",
            _ => Reads ? "Read" : "Write",
        };

        const string Earlier = "earlier files", Unknown = "not known";
        /// <summary>What those two lines of the panel mean.</summary>
        internal static string? Note(string end) =>
            end == Earlier ? "Used before: a call keeps the last 4,000 files and connections it used."
            : end == Unknown ? "Calls whose file or connection is not known: it had no name, or the calls were too many to be recorded one by one." : null;

        /// <summary>An OS call's files and connections with its calls to each. All its calls are in it.</summary>
        internal static IEnumerable<(string Key, IoEndKind Kind, string Name, long Count)> CallsOf(CallTreeNode os)
        {
            var now = os.EndCalls;
            long rest = os.Count - now.EarlierCalls - now.Ends.Sum(x => x.Count);
            // Counted by the runtime only: all to the one it uses.
            bool one = rest > 0 && os.CountedOnly && now.Ends.Count == 1 && now.EarlierCalls == 0;
            foreach (var x in now.Ends)
                yield return ($"{x.Kind}:{x.Name}", x.Kind, x.Name, x.Count + (one ? rest : 0));
            if (now.EarlierCalls > 0)
                yield return (Earlier, IoEndKind.Other, Earlier, now.EarlierCalls);
            if (rest > 0 && !one)
                yield return (Unknown, IoEndKind.Other, Unknown, rest);
        }
    }

    /// <summary>
    /// A box's I/O: its files as folders, its connections below, and at each the functions that read and write it, with the
    /// number of their calls (a panel on the workspace's right, floating on request). Selecting a function shows its call in the
    /// box (its row opened, scrolled to, flashed). Kept up to date with the page: the counts change in place, the lines are made
    /// anew only when the files or their functions changed; selection, folds and scrolling stay.
    /// </summary>
    public sealed class EndpointsPanel : DockPanel
    {
        sealed class Row
        {
            public IoNode Node = null!;
            public int Level;
            public bool Open;
            public TextBlock? Reads, Writes; // the counts shown (updated in place)
            public EndpointUse? Use => Node.Use as EndpointUse;
        }

        // Two texts on one line, the first one cut off when both have no room.
        sealed class TwoParts : Panel
        {
            public TwoParts(UIElement first, UIElement last)
            {
                Children.Add(first);
                Children.Add(last);
            }
            protected override Size MeasureOverride(Size available)
            {
                Children[1].Measure(available);
                Children[0].Measure(new Size(Math.Max(0, available.Width - Children[1].DesiredSize.Width), available.Height));
                return new Size(Children[0].DesiredSize.Width + Children[1].DesiredSize.Width, Math.Max(Children[0].DesiredSize.Height, Children[1].DesiredSize.Height));
            }
            protected override Size ArrangeOverride(Size size)
            {
                double first = Children[0].DesiredSize.Width;
                Children[0].Arrange(new Rect(0, 0, first, size.Height));
                Children[1].Arrange(new Rect(first, 0, Children[1].DesiredSize.Width, size.Height));
                return size;
            }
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
                System.Windows.Automation.AutomationProperties.SetName(container, ((Row)item).Node.Name);
            }
        }

        const double CountWidth = 72, Indent = 18;
        static readonly Thickness ColumnInset = new Thickness(10, 0, 12, 0);

        readonly ParallelStacksView _view;
        string _boxKey = "";
        readonly RowList _list = new RowList();
        readonly TextBlock _title = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        readonly TextBlock _status = new TextBlock { Margin = new Thickness(10, 4, 10, 6), Foreground = DialogLook.Muted, TextWrapping = TextWrapping.Wrap };
        readonly TextBox _search;
        readonly Button _expandAll, _collapseAll;
        readonly Button _floatButton;
        Window? _floating;
        string? _shape;               // the tree's lines (not their counts): made anew when it changes
        List<IoNode> _tree = new List<IoNode>();
        readonly Dictionary<string, bool> _open = new Dictionary<string, bool>(StringComparer.Ordinal); // folded or opened by the user, by key
        readonly HashSet<string> _foldedInSearch = new HashSet<string>(StringComparer.Ordinal);         // a search shows all it finds, until folded
        int _clicks;                  // of the click now (a double click folds once)
        readonly StackPanel _noMatches;
        readonly TextBlock _empty = new TextBlock
        {
            Text = "No I/O recorded for this box.", Foreground = DialogLook.Muted,
            Margin = new Thickness(14, 18, 14, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        };
        readonly Border _headings = new Border
        {
            BorderBrush = DialogLook.Line, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(ColumnInset.Left, 2, ColumnInset.Right, 6),
            Child = Columns(Head("Name"), Head("Reads", "Calls that read (or accept a connection)"), Head("Writes", "Calls that write (or flush, or connect)")),
        };
        // Refreshed at most twice a second (each layout made the endpoints anew; the counts updated without a
        // layout lagged): a layout or new numbers mark it, the timer refreshes while it shows a box.
        readonly System.Windows.Threading.DispatcherTimer _refresh = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        bool _dirty, _laidOut;
        // Up and Down: the row's call shown when the keys rest (the window before showed it at once; showing lays the page out).
        readonly System.Windows.Threading.DispatcherTimer _keyReveal = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        bool _keyMoved;

        /// <summary>The box shown.</summary>
        public string BoxKey => _boxKey;
        public bool Floating => _floating != null;
        /// <summary>Asks the host to take the panel in (out of its floating window).</summary>
        public event Action? DockRequested;
        /// <summary>Asks the host to let it go (it floats now).</summary>
        public event Action? Undocking;
        /// <summary>Closed (the host hides its place).</summary>
        public event Action? ClosedByUser;

        internal EndpointsPanel(ParallelStacksView view)
        {
            _view = view;
            Background = DialogLook.Panel;
            System.Windows.Documents.TextElement.SetFontFamily(this, DialogLook.Ui);
            System.Windows.Documents.TextElement.SetFontSize(this, 13);
            System.Windows.Documents.TextElement.SetForeground(this, DialogLook.Text);
            UseLayoutRounding = true;
            MinWidth = 300;

            // The title bar, as a Visual Studio tool window's: its name, Float and × (the
            // selected line's commands are in its right-click menu and on keys, not as six icons here).
            _floatButton = DialogLook.Button("Float", null, "Float: in a window of its own (again: back on the right)", (s, e) => ToggleFloat());
            var close = DialogLook.Button("Close", null, "Close", (s, e) => Close());
            var titleBar = new DockPanel();
            foreach (var x in new UIElement[] { close, _floatButton })
            {
                DockPanel.SetDock(x, Dock.Right);
                titleBar.Children.Add(x);
            }
            var icon = DialogLook.Icon("Io");
            icon.Margin = new Thickness(0, 0, 7, 0);
            DockPanel.SetDock(icon, Dock.Left);
            titleBar.Children.Add(icon);
            titleBar.Children.Add(_title);
            var titleFrame = new Border { Child = titleBar, Background = DialogLook.Bar, BorderBrush = DialogLook.Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 3, 4, 3) };

            // Below it one line: the filter, and all opened or folded.
            _noMatches = DialogLook.NoMatches(() => _search!.Text = "");
            var search = DialogLook.Filter("Filter files and functions", double.NaN);
            _search = search.Box;
            _search.ToolTip = "Folders, files, connections, functions and their callers";
            _search.TextChanged += (s, e) =>
            {
                _foldedInSearch.Clear();
                Fill();
            };
            _expandAll = DialogLook.Button("ExpandAll", null, "Expand all", (s, e) => SetAll(true));
            _collapseAll = DialogLook.Button("CollapseAll", null, "Collapse all", (s, e) => SetAll(false));
            var filters = new DockPanel { Margin = new Thickness(4, 7, 6, 7) };
            foreach (var x in new[] { _collapseAll, _expandAll })
            {
                DockPanel.SetDock(x, Dock.Right);
                filters.Children.Add(x);
            }
            filters.Children.Add(search.Frame);

            // A message (shown, copied, why not) at the bottom only while there is one: no lasting hint.
            System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))
                .AddValueChanged(_status, (s, e) => _status.Visibility = string.IsNullOrEmpty(_status.Text) ? Visibility.Collapsed : Visibility.Visible);
            _status.Visibility = Visibility.Collapsed;

            _list.Make = MakeLine;
            _list.BorderThickness = new Thickness(0);
            _list.Background = DialogLook.Panel;
            _list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            _list.SetValue(VirtualizingPanel.IsVirtualizingProperty, true);
            _list.SetValue(VirtualizingPanel.VirtualizationModeProperty, VirtualizationMode.Recycling);
            _list.SetValue(VirtualizingPanel.ScrollUnitProperty, ScrollUnit.Pixel);
            // The column labels sit outside the scrolling content. Allow for its scrollbar.
            _list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((s, e) =>
            {
                if (e.OriginalSource is ScrollViewer scroll && e.ViewportWidthChange != 0)
                    _headings.Padding = new Thickness(ColumnInset.Left, 2, ColumnInset.Right + Math.Max(0, scroll.ActualWidth - scroll.ViewportWidth), 6);
            }));
            _list.PreviewKeyDown += OnKey;
            _list.PreviewMouseLeftButtonDown += (s, e) => _clicks = e.ClickCount;
            _list.MouseDoubleClick += (s, e) =>
            {
                if (Selected?.Use != null)
                    OpenSource(Selected);
            };
            _list.ContextMenu = new ContextMenu();
            _list.ContextMenuOpening += (s, e) => _list.ContextMenu = Menu(); // what can be done now (grey: not)

            foreach (var (x, dock) in new (UIElement, Dock)[] { (titleFrame, Dock.Top), (filters, Dock.Top), (_headings, Dock.Top), (_status, Dock.Bottom) })
            {
                DockPanel.SetDock(x, dock);
                Children.Add(x);
            }
            var listArea = new Grid();
            listArea.Children.Add(_list);
            listArea.Children.Add(_noMatches);
            listArea.Children.Add(_empty);
            Children.Add(listArea);
            _view.SelectionChanged += FollowSelection;
            _view.LaidOut += MarkLaidOut;
            _view.NumbersShown += MarkDirty;
            // A layout: the endpoints anew (rows may have come or gone); new numbers only: the counts, from the nodes kept
            // (each refresh scanned all rows).
            _refresh.Tick += (s, e) =>
            {
                _refresh.Stop();
                if (_dirty && _boxKey.Length > 0)
                {
                    bool full = _laidOut;
                    _dirty = _laidOut = false;
                    if (full)
                        Refresh();
                    else
                        UpdateCounts();
                }
            };
            _list.SelectionChanged += (s, e) =>
            {
                if (!_keyMoved)
                    return;
                _keyMoved = false;
                _keyReveal.Stop();
                _keyReveal.Start();
            };
            _keyReveal.Tick += (s, e) =>
            {
                _keyReveal.Stop();
                if (Selected is Row r)
                    Show(r);
            };
        }

        void MarkLaidOut()
        {
            _laidOut = true;
            MarkDirty();
        }

        void MarkDirty()
        {
            if (_boxKey.Length == 0)
                return;
            _dirty = true;
            if (!_refresh.IsEnabled)
                _refresh.Start();
        }

        // The counts from the page's numbers now: a lookup per call, no lines made. A call that used another file since: all anew.
        void UpdateCounts()
        {
            var uses = _tree.SelectMany(n => n.All()).Select(n => n.Use).OfType<EndpointUse>().ToList();
            var calls = new Dictionary<int, Dictionary<string, long>>();
            foreach (var u in uses)
            {
                if (!calls.TryGetValue(u.CountNode!.Id, out var counts))
                {
                    if (_view.CallNow(_boxKey, u.CountNode) is not CallTreeNode now)
                        return;
                    if (now.EndCalls.Version != u.Version)
                    {
                        Refresh();
                        return;
                    }
                    calls[u.CountNode.Id] = counts = EndpointUse.CallsOf(now).ToDictionary(x => x.Key, x => x.Count, StringComparer.Ordinal);
                }
                if (counts.TryGetValue(u.End, out long count))
                    u.Count = count;
            }
            foreach (var n in _tree.SelectMany(n => n.All()))
                if (n.Use is EndpointUse u)
                    (n.Reads, n.Writes) = u.Reads ? (u.Count, 0L) : (0L, u.Count);
            foreach (var n in _tree)
                n.Sum();
            ShowCounts();
        }

        void ShowCounts()
        {
            foreach (var r in _list.ItemsSource as List<Row> ?? new List<Row>())
            {
                if (r.Reads != null)
                    r.Reads.Text = CountText(r.Node.Reads);
                if (r.Writes != null)
                    r.Writes.Text = CountText(r.Node.Writes);
            }
            if (_described != null && Selected?.Node.Key == _described)
                Describe(Selected);
        }

        // The row selected in the workspace: its line here selected too, or none (the ribbon's commands mean the workspace's row).
        void FollowSelection()
        {
            if (_revealing || _boxKey.Length == 0)
                return;
            if (_view.SelectedBoxKey is string key && key != _boxKey)
                SetBox(key); // Follow the workspace without activating a floating I/O window.
            else
                CancelReveal();
            MatchSelection();
        }

        void MatchSelection()
        {
            var s = _view.Selection;
            var now = Selected;
            if (s != null && s.BoxKey == _boxKey && now?.Use is EndpointUse u && (u.CountNode?.Id == s.Node.Id || u.Node == s.Node.Id))
                return;
            var rows = _list.ItemsSource as List<Row>;
            var line = s == null || s.BoxKey != _boxKey || rows == null ? null
                : rows.FirstOrDefault(r => r.Use?.CountNode?.Id == s.Node.Id) ?? rows.FirstOrDefault(r => r.Use != null && r.Use.Node == s.Node.Id);
            if (line == now || line == null && now != null && now.Use == null)
                return;
            _list.SelectedItem = line;
            if (line != null)
                _list.ScrollIntoView(line);
        }
        bool _revealing; // the workspace is being brought to the line selected here

        /// <summary>No more updates from the page (the panel is dropped).</summary>
        internal void Detach()
        {
            _view.SelectionChanged -= FollowSelection;
            _view.LaidOut -= MarkLaidOut;
            _view.NumbersShown -= MarkDirty;
            _refresh.Stop();
            CancelReveal();
        }

        /// <summary>A line selected and scrolled to, what it is in opened (for tests: --test-endpoint).</summary>
        internal void Select(string key)
        {
            Refresh();
            bool OpenTo(IoNode n)
            {
                if (n.Key == key)
                    return true;
                if (!n.Children.Any(OpenTo))
                    return false;
                _open[n.Key] = true;
                return true;
            }
            _tree.Any(OpenTo);
            Fill();
            if ((_list.ItemsSource as List<Row>)?.FirstOrDefault(r => r.Node.Key == key) is Row row)
            {
                _list.SelectedItem = row;
                _list.ScrollIntoView(row);
            }
        }

        static TextBlock Head(string text, string? tip = null) => new TextBlock
        {
            Text = text, ToolTip = tip, TextAlignment = tip != null ? TextAlignment.Right : TextAlignment.Left, FontWeight = FontWeights.SemiBold, Foreground = DialogLook.Muted, FontSize = 12,
        };

        static Grid Columns(UIElement name, UIElement reads, UIElement writes)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CountWidth) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CountWidth) });
            Grid.SetColumn(reads, 1);
            Grid.SetColumn(writes, 2);
            grid.Children.Add(name);
            grid.Children.Add(reads);
            grid.Children.Add(writes);
            return grid;
        }

        // The one function a line stands for: a function's line, or a file with only one (several: none, it is not clear which one
        // is meant).
        static EndpointUse? OneUse(Row? r) => r?.Use ?? (r?.Node is { Kind: IoNodeKind.End, Children: { Count: 1 } only } ? only[0].Use as EndpointUse : null);

        static bool HasSource(EndpointUse? use) => use?.Source is CallTreeNode n && n.Os == OsKind.None && !string.IsNullOrEmpty(n.SourceFile);

        ContextMenu Menu()
        {
            var menu = new ContextMenu();
            var r = Selected;
            var use = OneUse(r);
            menu.Items.Add(DialogLook.MenuLine("Show call", "Enter", "ShowCall", use != null, () => Reveal(OneUse(Selected))));
            menu.Items.Add(DialogLook.MenuLine("Go to source", "F12", "Source", HasSource(use), () => OpenSource(Selected)));
            menu.Items.Add(DialogLook.MenuLine(r != null && r.Use == null && r.Node.Full.Contains("\\") ? "Copy path" : "Copy", "Ctrl+C", "Copy", r != null, () => CopyLine(Selected)));
            menu.Items.Add(new Separator());
            // The function itself (the OS call's full name), its caller apart (it copied the caller).
            menu.Items.Add(DialogLook.MenuLine("Copy full function name", null, "Copy", use != null, () =>
            {
                if (OneUse(Selected) is EndpointUse u)
                    Copy(u.CountNode?.Function ?? u.Function);
            }));
            if (use?.Source is CallTreeNode caller && !ReferenceEquals(caller, use.CountNode))
                menu.Items.Add(DialogLook.MenuLine($"Copy caller name ({ViewText.Short(caller.Function)})", null, "Copy", true, () => Copy(caller.Function)));
            menu.Items.Add(DialogLook.MenuLine("Expand all", null, "ExpandAll", _expandAll.IsEnabled, () => SetAll(true)));
            menu.Items.Add(DialogLook.MenuLine("Collapse all", null, "CollapseAll", _collapseAll.IsEnabled, () => SetAll(false)));
            return menu;
        }

        bool Searching => _search.Text.Trim().Length > 0;

        bool IsOpen(IoNode n) => Searching ? !_foldedInSearch.Contains(n.Key)
            : _open.TryGetValue(n.Key, out bool open) ? open : false; // all folded at first

        void Remember(IoNode n, bool open)
        {
            if (!Searching)
                _open[n.Key] = open;
            else if (open)
                _foldedInSearch.Remove(n.Key);
            else
                _foldedInSearch.Add(n.Key);
        }

        internal void SetAll(bool open)
        {
            foreach (var n in _tree.SelectMany(n => n.All()).Where(n => n.Children.Count > 0))
                Remember(n, open);
            Fill();
        }

        void Copy(string text)
        {
            try
            {
                Clipboard.SetText(text);
                Say("Copied: " + text);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Say("The clipboard is busy: not copied.");
            }
        }

        Row? Selected => _list.SelectedItem as Row;

        /// <summary>The box whose endpoints are shown (another box: its endpoints, the filters kept).</summary>
        public void Show(string boxKey)
        {
            SetBox(boxKey);
            if (_view.SelectedBoxKey == boxKey)
                MatchSelection();
            _floating?.Activate();
        }

        void SetBox(string boxKey)
        {
            if (boxKey != _boxKey)
            {
                CancelReveal();
                _boxKey = boxKey;
                _shape = null; // An empty box must replace the old rows too.
                _open.Clear();
                _foldedInSearch.Clear();
                Say("");
                _list.SelectedItem = null;
            }
            _refresh.Stop();
            _dirty = _laidOut = false;
            Refresh();
        }

        // The box's files and connections anew (after a page's layout): the counts in place when only they changed.
        void Refresh()
        {
            if (_boxKey.Length == 0)
                return;
            var (title, tree) = _view.IoTreeOf(_boxKey);
            _title.Text = "I/O  ·  " + title;
            _title.ToolTip = title;
            if (_floating != null)
                _floating.Title = _title.Text;
            if (tree.Count == 0)
            {
                _empty.Text = title == "(box closed)" ? "Select a box to see its I/O." : "No I/O recorded for this box.";
                Say("");
            }
            var all = tree.SelectMany(n => n.All()).ToList();
            string shape = string.Join("\n", all.Select(n => n.Use is EndpointUse u ? $"{n.Key}|{u.Node}|{u.Callers}|{u.Function}" : n.Key + "|" + n.Name));
            if (shape == _shape)
            {
                // The same lines: their numbers only (none made, the selection and scrolling as they are).
                _tree = tree;
                var byKey = all.ToDictionary(n => n.Key, StringComparer.Ordinal);
                foreach (var r in _list.ItemsSource as List<Row> ?? new List<Row>())
                    r.Node = byKey[r.Node.Key];
                ShowCounts();
                return;
            }
            bool first = _shape == null || _tree.Count == 0;
            _shape = shape;
            _tree = tree;
            Fill(resetScroll: first);
        }

        /// <summary>For tests: text typed into the filter.</summary>
        public void Search(string text) => _search.Text = text;

        /// <summary>For tests: "click data" on the line of that name, a key ("Left") on the selected one, or a text for the
        /// filter ("filter csv").</summary>
        public void TestStep(string step)
        {
            if (step.StartsWith("filter", StringComparison.Ordinal))
                Search(step.Substring(6).Trim());
            else if (!step.StartsWith("click ", StringComparison.Ordinal))
                OnKey(_list, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(_list), 0, (Key)Enum.Parse(typeof(Key), step)) { RoutedEvent = PreviewKeyDownEvent });
            else if ((_list.ItemsSource as List<Row>)?.FirstOrDefault(r => r.Node.Name == step.Substring(6)) is Row row)
            {
                _list.ScrollIntoView(row);
                _list.UpdateLayout();
                _list.SelectedItem = row;
                _clicks = 1;
                ((_list.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Content as UIElement)?.RaiseEvent(
                    new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = MouseLeftButtonUpEvent });
            }
        }

        /// <summary>For tests: the line selected and what the bottom says.</summary>
        public string SelectedText => $"{Selected?.Node.Name} | {_status.Text}";

        /// <summary>For tests: the lines shown, two spaces a level ("data [r 0 w 12]"), or the empty state.</summary>
        public string ShownText() => _noMatches.Visibility == Visibility.Visible ? "No matching results"
            : string.Join("; ", (_list.ItemsSource as List<Row> ?? new List<Row>())
                .Select(r => new string(' ', r.Level * 2) + r.Node.Name + (r.Use is { Detail: { Length: > 0 } detail } ? $" ({detail})" : "") + $" [r {r.Node.Reads} w {r.Node.Writes}]"));

        // The lines shown: by the filter and what is folded. Selection and scrolling kept.
        void Fill(bool resetScroll = false)
        {
            string? selected = Selected?.Node.Key;
            var scroller = FindScroller(_list);
            double offset = resetScroll ? 0 : scroller?.VerticalOffset ?? 0;
            string search = _search.Text.Trim();
            bool Has(string text) => text.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
            // A function by its callers too (a search for onHeartbeat finds its WriteFile).
            bool Matches(IoNode n) => Has(n.Name) || n.Use is EndpointUse u && (Has(u.Callers) || Has(u.Operation));
            bool Found(IoNode n) => Matches(n) || n.Children.Any(Found);
            var shown = new List<Row>();
            void Add(IoNode n, int level, bool all) // all: a folder or file found, with everything in it
            {
                if (!all && !Found(n))
                    return;
                var row = new Row { Node = n, Level = level, Open = n.Children.Count > 0 && IsOpen(n) };
                shown.Add(row);
                if (row.Open)
                    foreach (var c in n.Children)
                        Add(c, level + 1, all || Matches(n));
            }
            foreach (var n in _tree)
                Add(n, 0, search.Length == 0);
            _list.ItemsSource = shown;
            _empty.Visibility = _tree.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _headings.Visibility = shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            // Filtered to nothing: say so (with I/O there: not the "no I/O" text).
            _noMatches.Visibility = shown.Count == 0 && _tree.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var folds = _tree.SelectMany(n => n.All()).Where(n => n.Children.Count > 0).ToList();
            _expandAll.IsEnabled = shown.Count > 0 && folds.Any(n => !IsOpen(n));
            _collapseAll.IsEnabled = shown.Count > 0 && folds.Any(IsOpen);
            if (selected != null && shown.FirstOrDefault(r => r.Node.Key == selected) is Row again)
                _list.SelectedItem = again;
            if (scroller != null)
            {
                _list.UpdateLayout(); // the rows made first: else the offset is cut to the old, shorter list's
                scroller.ScrollToVerticalOffset(offset);
            }
        }

        static ScrollViewer? FindScroller(DependencyObject d)
        {
            if (d is ScrollViewer s)
                return s;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
                if (FindScroller(VisualTreeHelper.GetChild(d, i)) is ScrollViewer found)
                    return found;
            return null;
        }

        static string CountText(long calls) => calls == 0 ? "" : calls.ToString("N0");

        static string IconOf(IoNode n) => n.Kind == IoNodeKind.Folder ? "Folder"
            : n.End switch { IoEndKind.Network => "Network", IoEndKind.Pipe => "Pipe", IoEndKind.Console => "Console", _ => "File" };

        UIElement MakeLine(Row r)
        {
            var name = new DockPanel { Margin = new Thickness(r.Level * Indent, 0, 8, 0), LastChildFill = true };
            var fold = new Border { Width = 16, Height = 16, Margin = new Thickness(0, 0, 4, 0) };
            DockPanel.SetDock(fold, Dock.Left);
            name.Children.Add(fold);
            var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            TextBlock? last = null;
            var use = r.Use;
            if (use == null)
            {
                fold.Child = DialogLook.Chevron(r.Open);
                var glyph = DialogLook.Icon(IconOf(r.Node), DialogLook.Accent);
                glyph.Margin = new Thickness(0, 0, 6, 0);
                DockPanel.SetDock(glyph, Dock.Left);
                name.Children.Add(glyph);
                // A path too long for the line keeps its last folder.
                int cut = r.Node.Kind == IoNodeKind.Folder ? r.Node.Name.LastIndexOf('\\') : -1;
                text.Text = cut > 0 ? r.Node.Name.Substring(0, cut) : r.Node.Name;
                if (cut > 0)
                    last = new TextBlock { Text = r.Node.Name.Substring(cut), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = r.Node.Full };
                if (r.Node.Kind == IoNodeKind.End)
                    text.FontWeight = FontWeights.SemiBold;
                text.ToolTip = EndpointUse.Note(r.Node.Full) ?? r.Node.Full;
            }
            else
            {
                text.Inlines.Add(new System.Windows.Documents.Run(use.Name) { Foreground = DialogLook.Accent });
                if (use.Detail.Length > 0)
                    text.Inlines.Add(new System.Windows.Documents.Run("   " + use.Detail) { Foreground = DialogLook.Muted, FontSize = 12 });
                string sourceAt = use.Source is CallTreeNode at && !string.IsNullOrEmpty(at.SourceFile) ? $"\nsource: {ViewText.Short(at.Function)}, {Place(at)}" : "\nno source known";
                text.ToolTip = $"{use.Operation}: {use.Function}" + (use.Callers.Length > 0 ? $"\ncalled from {use.Callers}" : "") + sourceAt + "\nClick to show the call. F12 or double-click opens its source.";
            }
            name.Children.Add(last == null ? text : new TwoParts(text, last));
            TextBlock Count(long calls)
            {
                var count = new TextBlock { Text = CountText(calls), Foreground = DialogLook.Muted, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                System.Windows.Documents.Typography.SetNumeralAlignment(count, FontNumeralAlignment.Tabular);
                return count;
            }
            r.Reads = Count(r.Node.Reads);
            r.Writes = Count(r.Node.Writes);
            var grid = Columns(name, r.Reads, r.Writes);
            grid.Margin = new Thickness(ColumnInset.Left, 5, ColumnInset.Right, 5);
            var frame = new Border { Child = grid, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            frame.MouseLeftButtonUp += (s, e) =>
            {
                if (_clicks > 1)
                    return;
                if (r.Use != null)
                    Reveal(r.Use);
                else
                    SetOpen(r, !r.Open);
            };
            return frame;
        }

        static string Place(CallTreeNode at) => System.IO.Path.GetFileName(at.SourceFile) + (at.SourceLine > 0 ? ":" + at.SourceLine : "");

        void SetOpen(Row head, bool open)
        {
            string key = head.Node.Key;
            Remember(head.Node, open);
            _list.SelectedItem = head;
            Fill();
            Describe(Selected);
            // The keys go on from it (its line was made anew).
            if (Selected is Row now && now.Node.Key == key)
            {
                _list.ScrollIntoView(now);
                (_list.ItemContainerGenerator.ContainerFromItem(now) as ListBoxItem)?.Focus();
            }
        }

        // What a line is, at the bottom: a file's whole path and its numbers, a function's source.
        string? _described; // that line's key: its numbers are kept up to date
        void Describe(Row? r)
        {
            if (r == null)
                return;
            Say(r.Use is EndpointUse use
                ? use.Name + (HasSource(use) ? $" · {Place(use.Source!)} (double-click: go to source)" : "")
                : $"{r.Node.Full}: {Calls(r.Node.Reads, "read")}, {Calls(r.Node.Writes, "write")}");
            _described = r.Node.Key;
        }
        static string Calls(long n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";

        void Say(string text)
        {
            _described = null;
            _status.Text = text;
        }

        // A line come to with the keys: a function's call shown, else what it is.
        void Show(Row r)
        {
            if (r.Use != null)
                Reveal(r.Use);
            else
                Describe(r);
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            _keyMoved = e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.PageUp || e.Key == Key.PageDown || e.Key == Key.Home || e.Key == Key.End;
            var r = Selected;
            if (r == null)
                return;
            var rows = _list.ItemsSource as List<Row> ?? new List<Row>();
            void Go(Row? to)
            {
                if (to == null)
                    return;
                _keyMoved = true;
                _list.SelectedItem = to;
                _list.ScrollIntoView(to);
                _list.UpdateLayout();
                (_list.ItemContainerGenerator.ContainerFromItem(to) as ListBoxItem)?.Focus();
            }
            if (e.Key == Key.Enter && r.Use != null)
                Reveal(r.Use);
            else if (e.Key == Key.Enter || e.Key == Key.Space && r.Use == null)
                SetOpen(r, !r.Open);
            else if (e.Key == Key.F12)
                OpenSource(r);
            else if (e.Key == Key.Right && r.Use == null)
            {
                if (r.Open)
                    Go(rows.ElementAtOrDefault(rows.IndexOf(r) + 1));
                else
                    SetOpen(r, true);
            }
            else if (e.Key == Key.Left && r.Open)
                SetOpen(r, false);
            else if (e.Key == Key.Left) // to what it is in
                Go(rows.Take(Math.Max(0, rows.IndexOf(r))).LastOrDefault(x => x.Level < r.Level));
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
                CopyLine(r);
            else
                return;
            e.Handled = true;
        }

        // A function's call shown in the box, the wait cursor until it is (opening its rows lays the page out: seconds with
        // Godot). Docked, the panel takes the workspace's right: the call is scrolled to in what is left.
        void Reveal(EndpointUse? use)
        {
            if (use == null)
                return;
            CancelReveal();
            string box = _boxKey;
            _pendingReveal = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                _pendingReveal = null;
                if (_boxKey != box)
                    return;
                var cursor = Mouse.OverrideCursor;
                _revealing = true;
                try
                {
                    Mouse.OverrideCursor = Cursors.Wait;
                    if (_view.ShowEndpointUse(box, use.Node) is string why)
                        Say(why);
                    else if (Selected?.Use is EndpointUse now && now.CountNode?.Id == use.CountNode?.Id)
                        Describe(Selected);
                }
                finally
                {
                    Mouse.OverrideCursor = cursor;
                    _revealing = false;
                }
            }));
        }

        // A pending keyboard or mouse jump belongs to the old selection.
        System.Windows.Threading.DispatcherOperation? _pendingReveal;
        void CancelReveal()
        {
            _keyMoved = false;
            _keyReveal.Stop();
            _pendingReveal?.Abort();
            _pendingReveal = null;
        }

        void OpenSource(Row? r)
        {
            var use = OneUse(r);
            if (use == null)
            {
                if (r != null)
                    Say($"{r.Node.Name}: select a function to go to its source.");
                return;
            }
            if (use.Source is CallTreeNode n && n.Os == OsKind.None && !string.IsNullOrEmpty(n.SourceFile))
                SourceOpener.Open(n, Say);
            else
                Say($"{use.Function}: its source is not known (library code, or no debug information).");
        }

        // A folder's or file's whole path; a function's line with its numbers.
        void CopyLine(Row? r)
        {
            if (r?.Use is EndpointUse use)
                Copy($"{(_tree.SelectMany(n => n.All()).FirstOrDefault(n => n.Children.Contains(r.Node))?.Full)}\t{use.Operation}\t{use.Function}\t{use.Count:N0}");
            else if (r != null)
                Copy(r.Node.Full);
        }

        void ToggleFloat()
        {
            if (_floating != null)
            {
                var window = _floating;
                _floating = null;
                window.Content = null;
                window.Close();
                _floatButton.ToolTip = "Float: in a window of its own (again: back on the right)";
                DockRequested?.Invoke();
                return;
            }
            Float();
        }

        /// <summary>In a window of its own (also without a host to dock in).</summary>
        public void Float()
        {
            if (_floating != null)
                return;
            Undocking?.Invoke();
            if (Parent is Decorator d)
                d.Child = null;
            else if (Parent is Panel p)
                p.Children.Remove(this);
            var window = new Window
            {
                Content = this, Title = _title.Text, Width = 520, Height = 520, MinWidth = 380, ShowInTaskbar = false, Owner = Window.GetWindow(_view),
            };
            DialogLook.Frame(window);
            // At the owner's right edge, not over the box (the window covered the call it showed), kept on
            // the owner's monitor.
            DialogLook.KeepOnScreen(window, owner => new Point(owner.Right - window.Width - 24, owner.Top + 120));
            window.Closed += (s, e) =>
            {
                if (_floating == window) // closed with its ×: the panel goes, no more updates for it
                {
                    _floating = null;
                    window.Content = null;
                    StopFollowing();
                }
            };
            _floating = window;
            _floatButton.ToolTip = "Dock: back on the workspace's right";
            window.Show();
        }

        /// <summary>Closed: its window (floating), or its place on the right (the host hides it).</summary>
        public void Close()
        {
            if (_floating != null)
            {
                var window = _floating;
                _floating = null;
                window.Content = null;
                window.Close();
            }
            StopFollowing();
        }

        void StopFollowing()
        {
            CancelReveal();
            _boxKey = "";
            _shape = null;
            _refresh.Stop();
            ClosedByUser?.Invoke();
        }
    }
}

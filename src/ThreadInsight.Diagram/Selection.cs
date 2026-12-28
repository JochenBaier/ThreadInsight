// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    /// <summary>What can be done with the selected row (the toolbar, the right-click menu, the keys).</summary>
    public enum RowCommand
    {
        Source, OwnBox, Copy, CopyName, CopyCaller, CopyPath, Expand, Collapse, ExpandAll, CollapseAll, Hide, HideClass, RestoreHidden,
    }

    /// <summary>The selected row: its function and what can be done with it now.</summary>
    public sealed class SelectedRow
    {
        public CallTreeNode Node = null!;
        public CallTreeNode? Source;   // the function whose source opens (an OS call: the function that makes it)
        public string Kind = "";       // its thread kind
        public string BoxKey = "";
        public bool Shown;             // its row is on the page now (not folded away)
        public bool CanOwnBox;
        public string? Toggle;         // its fold key (null: it makes no calls shown below it)
        public bool Open;              // ... opened
    }

    // The selected row: a click selects a row (no menu under the mouse any more), a
    // double-click opens its own box, Enter or F12 its source, right-click its menu; the keys move it; Back / Forward go through the
    // rows selected before. Kept by its box and its call path, so it stays through the live updates and through folding.
    public sealed partial class ParallelStacksView
    {
        // A null node selects just the header. Box keys distinguish own boxes of the same kind.
        (string Box, string? Node)? _selected;
        public string? SelectedBoxKey => _selected?.Box;
        public string? SelectedKind => _selectedInfo?.Kind ?? SelectedHeader()?.Kind;

        Box? SelectedHeader() => _selected is (string key, null)
            ? _boxes.FirstOrDefault(b => !b.Hidden && b.Key == key) : null;

        SelectedRow? _selectedInfo; // the last found (kept while its row is folded away)
        (Box Box, int Row)? _selectedAt; // where it was last found (checked before it is used)
        readonly List<(string Box, string? Node)> _back = new List<(string, string?)>(), _forward = new List<(string, string?)>();
        const int HistoryMax = 100;

        // The selected row and the ones before it, by their new names (a rename).
        void FollowSelection(Func<string, string> box, Func<string, string> node)
        {
            (string, string?) Now((string Box, string? Node) at) => (box(at.Box), at.Node == null ? null : node(at.Node));
            if (_selected != null)
                _selected = Now(_selected.Value);
            for (int i = 0; i < _back.Count; i++)
                _back[i] = Now(_back[i]);
            for (int i = 0; i < _forward.Count; i++)
                _forward[i] = Now(_forward[i]);
        }

        /// <summary>The selected row changed (another row, or none), or what can be done with it.</summary>
        public event Action? SelectionChanged;

        // These fills sit over the call text and links. Keep them translucent in both themes.
        static Brush SelectionTint(byte opacity)
        {
            var color = Theme.Color("Accent");
            color.A = opacity;
            return Freeze(new SolidColorBrush(color));
        }

        static Brush SelectedFill => Theme.Cached("ParallelStacksView.SelectedFill", () =>
            Theme.Dark ? Freeze(new SolidColorBrush(Theme.C(0x40, 0x00, 0x78, 0xD4))) : SelectionTint(0x1C));
        static Brush SelectedIdleFill => Theme.Cached("ParallelStacksView.SelectedIdleFill", () =>
            Theme.Dark ? Freeze(new SolidColorBrush(Theme.C(0x30, 0x60, 0x78, 0x90))) : SelectionTint(0x12));
        static Brush SelectedBar => Theme.Brush("Accent");
        static Brush RowHoverFill => Theme.Cached("ParallelStacksView.RowHoverFill", () =>
            Theme.Dark ? Freeze(new SolidColorBrush(Theme.C(0x0E, 0x00, 0x00, 0x00))) : SelectionTint(0x0F));
        static Brush ChipDimFill => Theme.Cached("ParallelStacksView.ChipDimFill", () => Freeze(new SolidColorBrush(Theme.C(0x99, 0xFF, 0xFF, 0xFF))));
        static Pen ChipSelectedPen => Theme.Pen("Accent", 1.25);

        // ---- A row's function and what it can do (as the rows are drawn)

        static CallTreeNode? RowFunction(Box b, int row)
        {
            if (row < 0 || row >= b.Rows.Count)
                return null;
            var (index, leaf) = b.Rows[row];
            var node = leaf == null ? b.Frames[index] : leaf.More > 0 ? null : leaf.Chain.Count > 0 ? leaf.Chain[0] : leaf.Node;
            return node == null || node.NoFunction || node.Function.Length == 0 ? null : node;
        }

        // The function whose source the row opens: as the I/O panel's (SourceFor).
        CallTreeNode? RowSource(Box b, int row) => RowFunction(b, row) is CallTreeNode node ? SourceFor(b, node) : null;

        static string? RowToggle(Box b, int row) => row < b.Toggle.Length && b.Toggle[row] != 0 ? b.ToggleKey[row] : null;

        SelectedRow Describe(Box b, int row, CallTreeNode node)
        {
            string? toggle = RowToggle(b, row);
            return new SelectedRow
            {
                Node = node, Source = RowSource(b, row), Kind = b.Kind, BoxKey = b.Key, Shown = true, Toggle = toggle,
                Open = toggle != null && IsOpen(toggle),
                CanOwnBox = b.Rows[row].Leaf != null && b.Tree && node.Os == OsKind.None && node.Calls.Count > 0,
            };
        }

        // Where the selected row is on the page now (null: not shown: its box closed, or folded away).
        (Box Box, int Row)? FindSelected()
        {
            if (_selected is not (string boxKey, string nodeKey))
                return null;
            if (_selectedAt is (Box was, int at) && !was.Hidden && was.Key == boxKey && _boxes.Contains(was) && RowFunction(was, at)?.Key == nodeKey)
                return _selectedAt;
            _selectedAt = null;
            foreach (var b in _boxes)
                if (!b.Hidden && b.Key == boxKey)
                    for (int row = 0; row < b.Rows.Count; row++)
                        if (RowFunction(b, row)?.Key == nodeKey)
                            return _selectedAt = (b, row);
            return null;
        }

        /// <summary>The selected row (null: none).</summary>
        public SelectedRow? Selection
        {
            get
            {
                if (_selected?.Node == null)
                    return null;
                if (FindSelected() is (Box b, int row) && RowFunction(b, row) is CallTreeNode node)
                    return _selectedInfo = Describe(b, row, node);
                if (_selectedInfo != null)
                {
                    _selectedInfo.Shown = false;
                    _selectedInfo.Toggle = null;
                }
                return _selectedInfo;
            }
        }

        void Select(Box b, int row, bool history)
        {
            if (RowFunction(b, row) is not CallTreeNode node)
                return;
            SetSelection(b, row, node, history);
        }

        void SelectBox(Box b) => SetSelection(b, -1, null, history: true);

        void SetSelection(Box b, int row, CallTreeNode? node, bool history)
        {
            var to = (b.Key, node?.Key);
            if (history && _selected is { } from && from != to)
            {
                _back.Add(from);
                if (_back.Count > HistoryMax)
                    _back.RemoveAt(0);
                _forward.Clear();
            }
            _selected = to;
            _selectedAt = node == null ? null : (b, row);
            _selectedInfo = node == null ? null : Describe(b, row, node);
            DrawHover();
            SelectionChanged?.Invoke();
        }

        // A thread in the list always refers to its main box, even when an own box is visible.
        Box? MainBox(string kind) => _boxes.FirstOrDefault(b => !b.Hidden && b.Kind == kind && b.Root == b && b.OwnFrom == null)
            ?? _boxes.FirstOrDefault(b => !b.Hidden && b.Kind == kind)
            ?? _boxes.FirstOrDefault(b => !b.Hidden && ThreadCallTree.WholeKind(b.Kind) == kind); // the others ended: a thread's own box

        /// <summary>Whether the box a click on this kind's line goes to is the one selected.</summary>
        public bool IsKindSelected(string kind) => SelectedKind is string selected && MainBox(kind)?.Kind == selected;

        public bool SelectKind(string kind)
        {
            if (MainBox(kind) is Box b)
            {
                SelectBox(b);
                return true;
            }
            ClearSelection();
            return false;
        }

        /// <summary>Clear both row and header selection (Esc).</summary>
        public void ClearSelection()
        {
            if (_selected == null)
                return;
            _selected = null;
            _selectedAt = null;
            _selectedInfo = null;
            DrawHover();
            SelectionChanged?.Invoke();
        }

        // Resolve the destination after layout. A newer click takes precedence over a queued scroll.
        void ShowSelected()
        {
            var destination = _selected;
            if (destination == null)
                return;
            if (FindSelected() is (Box b, int row))
                ShowRowInBox(b, row);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (_selected != destination)
                    return;
                if (SelectedHeader() is Box header)
                    RevealBox(header);
                else if (FindSelected() is (Box box, int at))
                    BringIntoView(new Rect(box.Area.X - 20, RowTop(box, at) - 40, box.Area.Width + 40, RowHeight + 80));
                DrawHover();
            }));
            DrawHover();
        }

        // ---- Drawn in the hover layer (no page drawing for a click or a key)

        void DrawSelection(DrawingContext dc)
        {
            if (_hoverRow is Rect hover && !(FindSelected() is (Box hb, int hr) && Math.Abs(RowTop(hb, hr) - hover.Y) < 0.5 && hover.X == hb.Area.X + 1))
                dc.DrawRectangle(RowHoverFill, null, hover);
            if (FindSelected() is not (Box b, int row))
                return;
            double y = RowTop(b, row);
            if (b.Scrolls && (y + RowHeight <= FramesTop(b) || y >= RowsBottom(b)))
                return;
            if (b.Scrolls)
                dc.PushClip(new RectangleGeometry(RowsArea(b)));
            bool active = IsKeyboardFocusWithin;
            var area = new Rect(b.Area.X + 1.5, y + 0.5, b.Area.Width - 3, RowHeight - 1);
            dc.DrawRectangle(active ? SelectedFill : SelectedIdleFill, null, area);
            dc.DrawRectangle(SelectedBar, null, new Rect(area.X, area.Y, 4, area.Height));
            DrawSelectedName(dc, b, row, y);
            // Its links stronger, the other rows' links dimmed.
            foreach (var chip in _linkChips)
            {
                double mid = chip.Area.Y + chip.Area.Height / 2;
                bool mine = mid > area.Top && mid < area.Bottom && chip.Area.X >= b.Area.X && chip.Area.Right <= b.Area.Right + 1;
                if (mine)
                    dc.DrawRoundedRectangle(null, ChipSelectedPen, chip.Area, 4, 4);
                else
                    dc.DrawRoundedRectangle(ChipDimFill, null, chip.Area, 4, 4);
            }
            if (b.Scrolls)
                dc.Pop();
        }

        int _selectedHit;
        Drawing? _originalName, _highlightedName;
        Brush? _nameInk;

        // Recolour the exact glyphs, including the smaller ID prefix and any ellipsis. Reformatting
        // the name in bold at the measured width can truncate a name which originally fit.
        Drawing HighlightedName(Drawing original)
        {
            var ink = Theme.Brush("OnAccent");
            if (_originalName == original && _nameInk == ink && _highlightedName != null)
                return _highlightedName;
            void Recolor(Drawing drawing)
            {
                if (drawing is GlyphRunDrawing glyphs)
                    glyphs.ForegroundBrush = ink;
                else if (drawing is DrawingGroup group)
                    foreach (var child in group.Children)
                        Recolor(child);
            }
            var copy = original.CloneCurrentValue();
            Recolor(copy);
            _originalName = original;
            _nameInk = ink;
            return _highlightedName = Freeze(copy);
        }

        void DrawSelectedName(DrawingContext dc, Box box, int row, double y)
        {
            // Validate against the visible rows after scrolling or a rebuild. A hover usually hits the same entry.
            var node = RowFunction(box, row);
            bool Matches(int i) => _rowMenus[i].Box == box && _rowMenus[i].Node == node && _rowMenus[i].Row.Y == y;
            if (_selectedHit >= _rowMenus.Count || !Matches(_selectedHit))
            {
                _selectedHit = 0;
                while (_selectedHit < _rowMenus.Count && !Matches(_selectedHit))
                    _selectedHit++;
                if (_selectedHit == _rowMenus.Count)
                    return;
            }
            var hit = _rowMenus[_selectedHit];
            if (hit.NameWidth <= 0)
                return;
            // Keep the text readable even while focus is in I/O or on the ribbon. Leave the
            // disclosure arrow, counts and caller links outside the solid highlight.
            dc.PushClip(new RectangleGeometry(TreeArea(box)));
            dc.DrawRoundedRectangle(SelectedBar, null, new Rect(hit.NameX - 2, y + 0.5, hit.NameWidth + 3, RowHeight - 1), 2, 2);
            DrawRowText(dc, HighlightedName(hit.Label), hit.NameX, y);
            dc.Pop();
        }

        // ---- The keys

        protected override void OnGotFocus(RoutedEventArgs e)
        {
            e.Handled = true; // not the whole page scrolled into view (FrameworkElement does so)
            DrawHover();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            DrawHover(); // keep the selected function visible with the quieter row tint
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled)
                return;
            var mods = Keyboard.Modifiers;
            if (mods == ModifierKeys.Control && e.Key == Key.C)
            {
                e.Handled = Do(RowCommand.Copy);
                return;
            }
            if (mods == ModifierKeys.Shift && e.Key == Key.F10 || mods == ModifierKeys.None && e.Key == Key.Apps)
            {
                if (FindSelected() is (Box mb, int mr))
                {
                    var menu = RowContextMenu();
                    menu.PlacementTarget = this;
                    menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
                    menu.HorizontalOffset = mb.Area.X + 40;
                    menu.VerticalOffset = RowTop(mb, mr) + RowHeight;
                    menu.IsOpen = true;
                    e.Handled = true;
                }
                return;
            }
            if (mods != ModifierKeys.None)
                return;
            switch (e.Key)
            {
                case Key.Escape when _selected != null:
                    ClearSelection();
                    e.Handled = true;
                    return;
                case Key.F12:
                case Key.Enter:
                    e.Handled = Do(RowCommand.Source);
                    return;
                case Key.Up:
                case Key.Down:
                case Key.Home:
                case Key.End:
                case Key.PageUp:
                case Key.PageDown:
                    e.Handled = true;
                    MoveSelection(e.Key);
                    return;
                case Key.Left:
                case Key.Right:
                    e.Handled = true;
                    FoldOrMove(e.Key == Key.Right);
                    return;
            }
        }

        // ↑ ↓ Home End Page: to the row above or below in the box (as drawn); none selected: the first row of the top box.
        void MoveSelection(Key key)
        {
            if (FindSelected() is not (Box b, int row))
            {
                var first = SelectedHeader() ?? _boxes.Where(x => !x.Hidden && x.Rows.Count > 0).OrderBy(x => x.Area.Y).ThenBy(x => x.Area.X).FirstOrDefault();
                if (first == null)
                    return;
                var top = Enumerable.Range(0, first.Rows.Count).Where(r => RowFunction(first, r) != null).OrderBy(r => RowTop(first, r)).ToList();
                if (top.Count > 0)
                {
                    Select(first, top[0], history: false);
                    ShowSelected();
                }
                return;
            }
            // The rows in the order drawn (top down), those with a function.
            var rows = Enumerable.Range(0, b.Rows.Count).Where(r => RowFunction(b, r) != null).OrderBy(r => RowTop(b, r)).ToList();
            int at = rows.IndexOf(row);
            if (at < 0)
                return;
            int page = Math.Max(1, (int)((b.Scrolls ? b.RowsView : 300) / RowHeight) - 1);
            int to = key switch
            {
                Key.Up => at - 1,
                Key.Down => at + 1,
                Key.Home => 0,
                Key.End => rows.Count - 1,
                Key.PageUp => at - page,
                _ => at + page,
            };
            to = Math.Max(0, Math.Min(rows.Count - 1, to));
            if (to == at)
                return;
            Select(b, rows[to], history: false);
            ShowSelected();
        }

        // ← an open row folded, else to the row that calls it; → a folded row opened, else to its first call.
        void FoldOrMove(bool right)
        {
            if (FindSelected() is not (Box b, int row) || RowFunction(b, row) is not CallTreeNode node)
                return;
            string? toggle = RowToggle(b, row);
            if (toggle != null && IsOpen(toggle) != right)
            {
                Do(right ? RowCommand.Expand : RowCommand.Collapse);
                return;
            }
            var rows = Enumerable.Range(0, b.Rows.Count).Where(r => RowFunction(b, r) != null).OrderBy(r => RowTop(b, r)).ToList();
            int at = rows.IndexOf(row);
            int nest = row < b.Nest.Length ? b.Nest[row] : 0;
            if (right)
            {
                if (toggle != null && at + 1 < rows.Count && (rows[at + 1] < b.Nest.Length ? b.Nest[rows[at + 1]] : 0) > nest)
                {
                    Select(b, rows[at + 1], history: false);
                    ShowSelected();
                }
                return;
            }
            // Its caller: in a call tree its parent's row; else the nearest row above it a level less deep.
            int callerRow = -1;
            if (b.TreeParent != null && b.TreeParent.TryGetValue(node.Id, out int parentId))
                callerRow = rows.Where(r => RowFunction(b, r)!.Id == parentId && r != row).DefaultIfEmpty(-1).First();
            if (callerRow < 0)
                for (int i = at - 1; i >= 0; i--)
                    if ((rows[i] < b.Nest.Length ? b.Nest[rows[i]] : 0) < nest)
                    {
                        callerRow = rows[i];
                        break;
                    }
            if (callerRow >= 0)
            {
                Select(b, callerRow, history: true);
                ShowSelected();
            }
        }

        /// <summary>Whether a box reads or writes endpoints (its I/O panel has lines).</summary>
        public bool HasEndpoints(string boxKey) => _boxes.Any(b => b.Key == boxKey && !b.Hidden && b.Io.Count > 0);

        // ---- Back / Forward

        public bool CanGoBack => _back.Count > 0;
        public bool CanGoForward => _forward.Count > 0;

        public void GoBack() => GoThrough(_back, _forward);
        public void GoForward() => GoThrough(_forward, _back);

        void GoThrough(List<(string Box, string? Node)> from, List<(string Box, string? Node)> to)
        {
            var previous = _selected;
            while (from.Count > 0)
            {
                var entry = from[from.Count - 1];
                from.RemoveAt(from.Count - 1);
                if (previous is { } now)
                    to.Add(now);
                _selected = entry;
                _selectedAt = null;
                if (entry.Node != null && FindSelected() == null)
                {
                    // Folded away: the way to it opened (its box closed: on to the one before).
                    bool Wanted(Box b, int index, Leaf? leaf) => b.Key == entry.Box && RowNodes(b, index, leaf).Any(n => n.Key == entry.Node);
                    if (_boxes.Any(b => b.Key == entry.Box && (b.AllRows ?? b.Rows).Any(r => Wanted(b, r.Index, r.Leaf))))
                    {
                        Reveal(Wanted);
                        ExpandedChanged?.Invoke(this, EventArgs.Empty);
                        Layout();
                        InvalidateMeasure();
                        InvalidateVisual();
                        Replay();
                    }
                }
                if (entry.Node == null ? SelectedHeader() != null : FindSelected() != null)
                {
                    _selectedInfo = null;
                    ShowSelected();
                    SelectionChanged?.Invoke();
                    return;
                }
                // Not there (its box closed): skipped, as if it was never in the list.
                if (previous != null)
                    to.RemoveAt(to.Count - 1);
                _selected = previous;
                _selectedAt = null;
            }
            SelectionChanged?.Invoke();
        }

        // ---- The commands

        /// <summary>Whether a command can be done for the selected row now.</summary>
        public bool CanDo(RowCommand command)
        {
            if (command == RowCommand.RestoreHidden)
                return HiddenCount > 0;
            var s = Selection;
            if (s == null)
                return false;
            return command switch
            {
                RowCommand.Source => s.Source != null,
                RowCommand.OwnBox => s.CanOwnBox && s.Shown,
                RowCommand.Expand => s.Toggle != null && (!s.Open || FindSelected() is (Box b, _) && ShownBelow(b, s.Toggle, 1).Count > 0),
                RowCommand.Collapse => s.Toggle != null && s.Open,
                RowCommand.ExpandAll or RowCommand.CollapseAll => s.Toggle != null,
                RowCommand.Hide => s.Node.FunctionId != 0,
                RowCommand.HideClass => s.Node.FunctionId != 0 && s.Node.Class.Length > 0,
                RowCommand.CopyCaller => s.Source != null && !ReferenceEquals(s.Source, s.Node),
                _ => true,
            };
        }

        // Another program can hold the clipboard (a remote desktop, a clipboard manager): said, not a crash.
        void CopyToClipboard(string text, string done)
        {
            try
            {
                Clipboard.SetText(text);
                Status?.Invoke(done);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Status?.Invoke("The clipboard is busy: not copied.");
            }
        }

        /// <summary>A command for the selected row; false: nothing to do.</summary>
        public bool Do(RowCommand command)
        {
            if (!CanDo(command))
                return false;
            if (command == RowCommand.RestoreHidden)
            {
                _hiddenFunctions.Clear();
                _hiddenClasses.Clear();
                Rebuild();
                HiddenFunctionsChanged?.Invoke();
                Status?.Invoke("All hidden functions and classes shown again.");
                SelectionChanged?.Invoke();
                return true;
            }
            var s = Selection!;
            switch (command)
            {
                case RowCommand.Source:
                    SourceRequested?.Invoke(s.Source!);
                    return true;
                case RowCommand.Copy:
                    CopyToClipboard(CopyText(s), $"Copied: {ViewText.Short(s.Node.Function)}");
                    return true;
                case RowCommand.CopyName:
                    CopyToClipboard(s.Node.Function, $"Copied: {s.Node.Function}");
                    return true;
                case RowCommand.CopyCaller:
                    CopyToClipboard(s.Source!.Function, $"Copied: {s.Source.Function}");
                    return true;
                case RowCommand.CopyPath:
                    CopyToClipboard(CallPath(s), "Copied the call path.");
                    return true;
            }
            if (command == RowCommand.HideClass)
            {
                HideClass(s.Node.Class);
                ClearSelection();
                return true;
            }
            if (FindSelected() is not (Box b, int row))
                return false;
            int action = command switch
            {
                RowCommand.Expand => MenuOpen,
                RowCommand.Collapse => MenuFold,
                RowCommand.ExpandAll => MenuOpenAll,
                RowCommand.CollapseAll => MenuFoldAll,
                RowCommand.Hide => MenuHide,
                _ => MenuOwn,
            };
            if (command == RowCommand.CollapseAll)
            {
                // All below it folded and the row itself (⊟), also when not all of it was open.
                SetOpen(s.Toggle!, false);
                foreach (var key in KeysBelow(s.Toggle!, b))
                    SetOpen(key, false);
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                Replay();
            }
            else
                RowMenuAction(action, s.Node, s.Source, b, s.Toggle);
            if (command == RowCommand.OwnBox)
                return true; // MenuOwn selected and revealed the destination.
            if (command == RowCommand.Hide)
                ClearSelection();
            else
            {
                _selectedAt = null;
                ShowSelected();
                SelectionChanged?.Invoke();
            }
            return true;
        }

        // "Server::report  ×342  Ø 0.21 ms  server.cpp:123", its full name and where it is called from on the next lines.
        string CopyText(SelectedRow s)
        {
            var n = s.Node;
            var parts = new List<string> { ViewText.Short(n.Function) };
            if (n.Count > 0)
                parts.Add($"×{n.Count:N0}");
            if (!double.IsNaN(n.AverageMs))
                parts.Add("Ø " + ViewText.Elapsed(n.AverageMs).Trim());
            if (SourceText(s) is string where)
                parts.Add(where);
            return string.Join("  ", parts) + Environment.NewLine + n.Function + Environment.NewLine + "thread: " + s.Kind +
                Environment.NewLine + "called from: " + CallPath(s);
        }

        // The callers from the thread's start down to it: "main → Server::run → Server::report".
        string CallPath(SelectedRow s)
        {
            var names = new List<string>();
            if (FindSelected() is (Box b, int row) && b.TreeParent != null && b.TreeNodes != null)
            {
                for (var n = s.Node; n != null; n = b.TreeParent.TryGetValue(n.Id, out int up) && b.TreeNodes.TryGetValue(up, out var p) ? p : null)
                {
                    if (!n.NoFunction && n.Function.Length > 0)
                        names.Add(ViewText.Short(n.Function));
                    if (names.Count > 200)
                        break;
                }
                names.Reverse();
            }
            if (names.Count == 0)
                names.AddRange(s.Node.Key.Split('|').Where(k => k.Length > 0).Select(ViewText.Short));
            return string.Join(" → ", names);
        }

        /// <summary>"server.cpp:123", an OS call's "in Server::report, server.cpp:88" (null: no source known).</summary>
        public static string? SourceText(SelectedRow s)
        {
            var src = s.Source ?? s.Node;
            if (string.IsNullOrEmpty(src.SourceFile))
                return null;
            string where = System.IO.Path.GetFileName(src.SourceFile) + (src.SourceLine > 0 ? ":" + src.SourceLine : "");
            return ReferenceEquals(src, s.Node) ? where : $"in {ViewText.Short(src.Function)}, {where}";
        }

        /// <summary>The selected row's menu (right-click, Shift+F10, the toolbar's …).</summary>
        public ContextMenu RowContextMenu(bool more = false)
        {
            var menu = new ContextMenu();
            void Item(string header, RowCommand command, string icon, string? keys = null) =>
                menu.Items.Add(DialogLook.MenuLine(header, keys, icon, CanDo(command), () => Do(command)));
            if (!more)
            {
                Item("Go to source", RowCommand.Source, "Source", "F12");
                Item("Own box", RowCommand.OwnBox, "OwnBox");
                Item("Copy", RowCommand.Copy, "Copy", "Ctrl+C");
                menu.Items.Add(new Separator());
                Item("Expand", RowCommand.Expand, "Expand", "→");
                Item("Collapse", RowCommand.Collapse, "Collapse", "←");
            }
            Item("Expand branch", RowCommand.ExpandAll, "ExpandAll");
            Item("Collapse branch", RowCommand.CollapseAll, "CollapseAll");
            menu.Items.Add(new Separator());
            Item("Hide function everywhere", RowCommand.Hide, "HideMember");
            Item(Selection?.Node.Class is { Length: > 0 } cls ? $"Hide class {ViewText.Short(FunctionInfo.ClassName(cls))} everywhere" : "Hide class everywhere", RowCommand.HideClass, "HideMember");
            Item("Copy full function name", RowCommand.CopyName, "Copy");
            if (Selection is SelectedRow sel && sel.Source != null && !ReferenceEquals(sel.Source, sel.Node))
                Item($"Copy caller name ({ViewText.Short(sel.Source.Function)})", RowCommand.CopyCaller, "Copy");
            Item("Copy call path", RowCommand.CopyPath, "Copy");
            Item(HiddenCount > 0 ? $"Restore hidden functions ({HiddenCount})" : "Restore hidden functions", RowCommand.RestoreHidden, "Restore");
            return menu;
        }

        // A row under the mouse (as drawn last): its box and index.
        (Box Box, int Row)? RowAt(Point p)
        {
            var hit = _rowMenus.FirstOrDefault(r => r.Row.Contains(p));
            if (hit.Node == null)
                return null;
            var b = hit.Box;
            if (b.Scrolls && !RowsArea(b).Contains(p))
                return null;
            for (int row = 0; row < b.Rows.Count; row++)
                if (Math.Abs(RowTop(b, row) - hit.Row.Y) < 0.5 && ReferenceEquals(RowFunction(b, row), hit.Node))
                    return (b, row);
            return null;
        }

        /// <summary>For tests: the row of a function in a kind's box selected (as a click), then keys and commands
        /// ("Down", "Right", "Copy", "Source", ...); what is selected after each.</summary>
        public string TestSelect(string kind, string function, IEnumerable<string> steps) => WithAllDrawn(() =>
        {
            if (steps.FirstOrDefault() == "Sources") // what F12 opens for every row of a Windows call
                return "sources: " + string.Join("; ", _boxes.Where(b => !b.Hidden && b.Kind.Contains(kind))
                    .SelectMany(b => Enumerable.Range(0, b.Rows.Count).Select(i => (Box: b, Row: i, Node: RowFunction(b, i))))
                    .Where(r => r.Node != null && r.Node.Os != OsKind.None && r.Node.Function.Contains(function))
                    .Select(r => $"{r.Box.Key} {r.Node!.Function} -> " + (RowSource(r.Box, r.Row) is CallTreeNode src
                        ? $"{ViewText.Short(src.Function)} {System.IO.Path.GetFileName(src.SourceFile)}:{src.SourceLine}" : "none")).Distinct());
            var hit = _rowMenus.FirstOrDefault(r => r.Box.Kind.Contains(kind) && r.Box.OwnFrom == null && r.Node.Function.Contains(function));
            if (hit.Node == null)
                return $"select: no row of {function} in a box of {kind}";
            if (RowAt(new Point(hit.Row.X + 4, hit.Row.Y + hit.Row.Height / 2)) is not (Box b, int row))
                return $"select: row of {function} not found";
            Select(b, row, history: true);
            var log = new List<string> { "selected " + ViewText.Short(Selection!.Node.Function) };
            foreach (var step in steps)
            {
                if (Enum.TryParse<RowCommand>(step, out var command))
                    log.Add($"{step}: {(Do(command) ? "done" : "grey")}");
                else if (step == "Back" || step == "Forward")
                {
                    if (step == "Back")
                        GoBack();
                    else
                        GoForward();
                    log.Add(step);
                }
                else if (Enum.TryParse<Key>(step, out var key))
                {
                    if (key is Key.Left or Key.Right)
                        FoldOrMove(key == Key.Right);
                    else if (key == Key.Escape)
                        ClearSelection();
                    else
                        MoveSelection(key);
                    log.Add(step);
                }
                log[log.Count - 1] += " -> " + (Selection is SelectedRow s ? ViewText.Short(s.Node.Function) + (s.Shown ? "" : " (not shown)") : "none");
            }
            return "select: " + string.Join("; ", log);
        });
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// The thread tree in the left pane: one box per thread kind under the kind that started it (indented, as a file
    /// explorer shows folders): its name and its threads' number, below them what they do now and their calls per second. A click selects the thread and goes to its box,
    /// a click on the selected one closes it; the eye at the right shows
    /// the box in the workspace or hides it; the arrows fold a branch; kinds with a search match are marked, also the ones not in the
    /// workspace. Under main: an entry per module for what ran before and after main.
    /// (the other layouts tried, a grid, left to right, an org chart and columns, are gone.)
    /// </summary>
    public sealed class ThreadOverview : FrameworkElement
    {
        // A thread's row and its box (two lines: all of them, also with nothing on the second, or the list jumped when a thread
        // starts to wait), the static initialization's (one line), a level's indentation, the fold arrow's room.
        const double RowH = 42, LineH = 37, InitRowH = 26, InitLineH = 22, Indent = 22, GlyphW = 16, Left = 2;
        const double NameMiddle = 11.5, NowMiddle = 26; // the two lines' middles in a box

        static T Freeze<T>(T f) where T : Freezable
        {
            f.Freeze();
            return f;
        }

        // The palette's (Theme.Palette): neutral boxes; the accent only for the thread selected.
        static Brush HoverFill => Theme.Brush("Hover");
        static Brush TextBrush => Theme.Brush("Text");
        static Brush DimBrush => Theme.Brush("Muted");
        static Brush RunBrush => Theme.Brush("Accent");
        static Brush WaitBrush => Theme.Brush("Idle");
        static Brush StuckBrush => Theme.Brush("BadText");
        static Brush MatchBrush => Theme.Brush("WarnLine");
        static Pen StuckPen => Theme.Pen("BadLine", 1.25);
        static Pen MatchPen => Theme.Pen("WarnLine", 1.5);
        static Pen LinePen => Theme.Pen("FieldLine", 1);
        static Pen InitPen => Theme.Cached("ThreadOverview.InitPen", () => Freeze(new Pen(Theme.Brush("FieldLine"), 1) { DashStyle = DashStyles.Dash }));

        // The marker at a box's left, as in the workspace's boxes: pulsing while threads are there, red and still when they are gone.
        readonly SolidColorBrush _pulseFill = new SolidColorBrush(Theme.Color("Read"));
        readonly Pen _pulsePen = new Pen(new SolidColorBrush(Theme.Color("Read")), 1.2);
        static Brush DeadFill => Theme.Cached("ThreadOverview.DeadFill", () => Freeze(new SolidColorBrush(Theme.C(0xC0, 0x39, 0x2B))));
        static Pen DeadPen => Theme.Cached("ThreadOverview.DeadPen", () => Freeze(new Pen(Freeze(new SolidColorBrush(Theme.C(0x8E, 0x23, 0x18))), 1.2)));

        public ThreadOverview()
        {
            Focusable = true; // the keys: ↑ ↓ select, Space the eye, Enter to its box
            FocusVisualStyle = null; // the line's own ring shows where the keys are
        }

        /// <summary>The markers' pulsing: on only while the page follows a program that runs (ParallelStacksView.SetPulse).</summary>
        public void SetPulse(bool on)
        {
            if (on == _pulses)
                return;
            _pulses = on;
            var pulse = new System.Windows.Media.Animation.DoubleAnimation(1, 0.2, TimeSpan.FromSeconds(1))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(pulse, 10);
            _pulseFill.BeginAnimation(Brush.OpacityProperty, on ? pulse : null);
            _pulsePen.Brush.BeginAnimation(Brush.OpacityProperty, on ? pulse : null);
        }
        bool _pulses;

        /// <summary>A line clicked: selected; its box shown and gone to, or closed (the selected one).</summary>
        public event Action<string>? KindClicked;

        /// <summary>Another line selected with the keys.</summary>
        public event Action<string>? KindMoved;

        /// <summary>A line's eye clicked (or Space): its box shown or hidden.</summary>
        public event Action<string>? EyeClicked;

        /// <summary>Enter on a line: its box shown (added if not there) and scrolled to.</summary>
        public event Action<string>? KindOpened;

        string? _cursor; // the thread selected (its kind): the keys go on from it

        /// <summary>The thread selected (its kind, also for a thread's own box; null: none). It follows the row selected in the workspace.</summary>
        public string? Selected
        {
            get => _cursor;
            set
            {
                value = value == null ? null : ThreadCallTree.WholeKind(value);
                if (_cursor == value)
                    return;
                _cursor = value;
                InvalidateVisual();
            }
        }

        IReadOnlyList<ParallelStacksView.KindInfo> _kinds = Array.Empty<ParallelStacksView.KindInfo>();
        HashSet<string> _picked = new HashSet<string>();
        IReadOnlyDictionary<string, int> _matches = new Dictionary<string, int>();
        bool _showAll;
        readonly List<(Rect Area, ParallelStacksView.KindInfo Kind, string? Parent)> _places = new List<(Rect, ParallelStacksView.KindInfo, string?)>();
        string? _hover, _hoverEye;
        bool _hoverPicked; // its box was shown when the tooltip was made
        const double EyeRoom = 24;
        static Rect EyeOf(Rect area) => new Rect(area.Right - EyeRoom, area.Top, EyeRoom, 2 * NameMiddle);
        string? _linked; // the kind whose box is under the mouse in the workspace: its line lit

        /// <summary>The line under the mouse (its kind; null: none): its box in the workspace is outlined.</summary>
        public event Action<string?>? KindHovered;

        /// <summary>The box under the mouse in the workspace (its kind; null: none): its line outlined in the same accent.</summary>
        public void Highlight(string? kind)
        {
            kind = kind == null ? null : ThreadCallTree.WholeKind(kind);
            if (kind == _linked)
                return;
            _linked = kind;
            InvalidateVisual();
        }
        readonly List<(Point A, Point B)> _lines = new List<(Point, Point)>();          // the start lines
        readonly List<(Rect Area, string Kind, bool Folded)> _toggles = new List<(Rect, string, bool)>(); // the fold arrows
        readonly HashSet<string> _folded = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>A thread kind has another name now: selected and folded as before.</summary>
        public void Rename(string old, string now)
        {
            if (_cursor == old)
                _cursor = now;
            if (_folded.Remove(old))
                _folded.Add(now);
        }
        double _fit; // the pane's width

        /// <summary>Every kind that started others folded: only the top of the tree.</summary>
        public void CollapseAll()
        {
            _folded.Clear();
            foreach (var k in _kinds)
                if (k.Starter != null && k.Starter != k.Kind)
                    _folded.Add(k.Starter);
            Refold();
        }

        /// <summary>As just started: every branch open, no line selected.</summary>
        public void Reset()
        {
            _folded.Clear();
            Selected = null;
            Refold();
        }

        /// <summary>Every branch open.</summary>
        public void ExpandAll()
        {
            _folded.Clear();
            Refold();
        }

        void Refold()
        {
            InvalidateMeasure();
            InvalidateVisual();
            FoldsChanged?.Invoke();
        }

        /// <summary>A branch opened or folded: whether CollapseAll or ExpandAll would change anything may be new.</summary>
        public event Action? FoldsChanged;
        // (With a filter the tree is shown open, whatever is folded.)
        public bool CanCollapseAll => _filter.Length == 0 && _kinds.Any(k => k.Starter != null && k.Starter != k.Kind && !_folded.Contains(k.Starter) && _kinds.Any(s => s.Kind == k.Starter));
        public bool CanExpandAll => _filter.Length == 0 && _kinds.Any(k => k.Starter != null && k.Starter != k.Kind && _folded.Contains(k.Starter) && _kinds.Any(s => s.Kind == k.Starter));

        /// <summary>Only the kinds with this in their name (and the kinds that started them, so the tree stays a tree); "" all.</summary>
        public string Filter
        {
            get => _filter;
            set
            {
                _filter = value ?? "";
                InvalidateMeasure();
                InvalidateVisual();
            }
        }
        string _filter = "";

        /// <summary>How many kinds the filter leaves (all without one): "Threads (1 of 9)".</summary>
        public int FilterMatches => _filter.Length == 0 ? _kinds.Count
            : _kinds.Count(k => k.Title.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0 || k.Kind.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>The kinds, which are in the workspace, and the search's matches per kind. showAll: every box is shown.</summary>
        public void Set(IReadOnlyList<ParallelStacksView.KindInfo> kinds, IEnumerable<string> picked, IReadOnlyDictionary<string, int> matches, bool showAll)
        {
            _kinds = kinds;
            _picked = new HashSet<string>(picked);
            _matches = matches;
            _showAll = showAll;
            InvalidateMeasure();
            InvalidateVisual();
        }

        /// <summary>What ran before and after main, per module (its calls, the ones worth a look): an entry each under main.</summary>
        public void SetInitExit(IReadOnlyList<(string Module, int Count, int Marked)> modules)
        {
            _initModules = modules;
            InvalidateMeasure();
            InvalidateVisual();
        }
        IReadOnlyList<(string Module, int Count, int Marked)> _initModules = Array.Empty<(string, int, int)>();
        readonly List<(Rect Area, string Module, int Count, int Marked)> _initPlaces = new List<(Rect, string, int, int)>();
        string? _hoverInit;

        /// <summary>A module's before/after main entry was clicked: its window.</summary>
        public event Action<string>? InitExitClicked;


        double Dpi()
        {
            try
            {
                return VisualTreeHelper.GetDpi(this).PixelsPerDip;
            }
            catch (InvalidOperationException)
            {
                return 1;
            }
        }

        FormattedText Text(string text, double size, Brush brush, bool bold = false, double maxWidth = double.PositiveInfinity)
        {
            var t = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal), size, brush, Dpi());
            if (!double.IsInfinity(maxWidth))
            {
                t.MaxTextWidth = Math.Max(1, maxWidth);
                t.MaxLineCount = 1;
                t.Trimming = TextTrimming.CharacterEllipsis;
            }
            return t;
        }

        // Who started whom: each kind's starter (when it is shown and no cycle comes of it), its children in the order the kinds
        // were first seen, and the kinds of no known starter.
        (Dictionary<string, List<ParallelStacksView.KindInfo>> Children, List<ParallelStacksView.KindInfo> Roots, Dictionary<string, string> Parent) Tree()
        {
            var byKind = _kinds.ToDictionary(k => k.Kind);
            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var k in _kinds)
            {
                if (k.Starter == null || !byKind.ContainsKey(k.Starter) || k.Starter == k.Kind)
                    continue;
                bool cycle = false;
                for (string? at = k.Starter; at != null && !cycle; at = parent.TryGetValue(at, out var up) ? up : null)
                    cycle = at == k.Kind;
                if (!cycle)
                    parent[k.Kind] = k.Starter;
            }
            var children = new Dictionary<string, List<ParallelStacksView.KindInfo>>(StringComparer.Ordinal);
            foreach (var k in _kinds.OrderBy(k => k.Seq))
                if (parent.TryGetValue(k.Kind, out var p))
                {
                    if (!children.TryGetValue(p, out var list))
                        children[p] = list = new List<ParallelStacksView.KindInfo>();
                    list.Add(k);
                }
            var roots = _kinds.Where(k => !parent.ContainsKey(k.Kind)).OrderBy(k => k.Seq).ToList();
            return (children, roots, parent);
        }

        // A kind's started kinds under it, one level further right; a line down the left of them with a tick into each.
        // A kind that started others has a fold arrow.
        void Layout()
        {
            _places.Clear();
            _lines.Clear();
            _toggles.Clear();
            _initPlaces.Clear();
            double y = 4;
            var (children, roots, parentOf) = Tree();
            // A filter: the matching kinds and the kinds above them, all open (a folded starter would hide the match).
            HashSet<string>? shown = null;
            if (_filter.Length > 0)
            {
                shown = new HashSet<string>(StringComparer.Ordinal);
                foreach (var k in _kinds.Where(k => k.Title.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0 || k.Kind.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0))
                    for (string? at = k.Kind; at != null && shown.Add(at); at = parentOf.TryGetValue(at, out var up) ? up : null)
                    {
                    }
            }
            double right = _fit > 0 ? Math.Max(Left + GlyphW + 140, _fit - 4) : Left + GlyphW + 420;
            // Before/after main: a box of its own per module, first in the list. Not with a filter.
            if (shown == null)
                foreach (var (module, count, marked) in _initModules)
                {
                    double ix = Left + GlyphW;
                    _initPlaces.Add((new Rect(ix, y, Math.Max(120, right - ix), InitLineH), module, count, marked));
                    y += InitRowH;
                }
            if (_initPlaces.Count > 0)
                y += 4; // a little apart from the threads
            void Walk(ParallelStacksView.KindInfo k, int depth, string? parent)
            {
                if (shown != null && !shown.Contains(k.Kind))
                    return;
                double x = Left + GlyphW + depth * Indent;
                var area = new Rect(x, y, Math.Max(120, right - x), LineH);
                _places.Add((area, k, parent));
                y += RowH;
                if (!children.TryGetValue(k.Kind, out var kids) || depth > 12)
                    kids = new List<ParallelStacksView.KindInfo>();
                if (shown != null)
                    kids = kids.Where(c => shown.Contains(c.Kind)).ToList();
                if (kids.Count == 0)
                    return;
                bool folded = shown == null && _folded.Contains(k.Kind);
                _toggles.Add((new Rect(x - GlyphW, area.Top, GlyphW, LineH), k.Kind, folded));
                if (folded)
                    return;
                double lineX = x + 8, lastMid = area.Bottom;
                foreach (var c in kids)
                {
                    double mid = y + LineH / 2;
                    _lines.Add((new Point(lineX, mid), new Point(x + Indent, mid)));
                    lastMid = mid;
                    Walk(c, depth + 1, k.Kind);
                }
                _lines.Add((new Point(lineX, area.Bottom), new Point(lineX, lastMid)));
            }
            foreach (var r in roots)
                Walk(r, 0, null);
            _height = y + 4;
            _width = Math.Max(_places.Count == 0 ? 0 : _places.Max(p => p.Area.Right), _initPlaces.Count == 0 ? 0 : _initPlaces.Max(p => p.Area.Right)) + 4;
        }

        double _width, _height;

        protected override Size MeasureOverride(Size available)
        {
            // The width given now (the scroll viewer's, its horizontal bar off): its ViewportWidth is the last layout's, and
            // after the panel was made narrower the rows kept the old width, cut off at the right.
            _fit = available.Width;
            if (double.IsInfinity(_fit))
                _fit = (Parent as System.Windows.Controls.ScrollViewer)?.ViewportWidth ?? 0;
            if (double.IsInfinity(_fit) || double.IsNaN(_fit))
                _fit = 0;
            Layout();
            return new Size(_width, _height);
        }

        protected override void OnRender(DrawingContext dc)
        {
            // The pulsing marks are made once: in the theme now.
            var live = Theme.Color("Read");
            foreach (var pulsing in new[] { _pulseFill, (SolidColorBrush)_pulsePen.Brush })
                if (pulsing.Color != live)
                    pulsing.Color = live;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Math.Max(ActualWidth, _width), Math.Max(ActualHeight, _height)));
            foreach (var (a, b) in _lines)
                dc.DrawLine(LinePen, a, b);
            foreach (var (area, _, folded) in _toggles)
            {
                FoldGlyph.Draw(dc, area, !folded, DimBrush, 8, thickness: 1.4); // > folded, v open (as all fold controls)
            }
            foreach (var (area, module, count, marked) in _initPlaces)
            {
                // Not a thread: a dashed frame, no marker; a link to its window.
                bool hot = _hoverInit == module;
                dc.DrawRoundedRectangle(hot ? HoverFill : Theme.Brush("Panel"), hot ? Theme.Pen("HoverLine", 1) : InitPen, area, 4, 4);
                AppIcon.Draw(dc, "InitExit", new Point(area.Left + 6, area.Top + (area.Height - 12) / 2), 12, DimBrush);
                var t = Text($"Static initialization · {module} ({count}{(marked > 0 ? $", {marked} marked" : "")})", 11.5, TextBrush, maxWidth: area.Width - 32);
                var at = new Point(area.Left + 24, area.Top + (area.Height - t.Height) / 2);
                dc.DrawText(t, at);
            }
            foreach (var (area, kind, _) in _places)
                DrawBox(dc, area, kind);
        }

        void Marker(DrawingContext dc, ParallelStacksView.KindInfo kind, Rect at)
        {
            bool pulsing = !kind.Dead && !ViewClock.Ended;
            dc.DrawRoundedRectangle(kind.Dead ? DeadFill : pulsing ? _pulseFill : WaitBrush, kind.Dead ? DeadPen : pulsing ? _pulsePen : null, at, 3, 3);
        }

        // A box: the marker, the name, the matches, the threads' number; below what they do now and their calls per second.
        void DrawBox(DrawingContext dc, Rect area, ParallelStacksView.KindInfo kind)
        {
            bool shown = _showAll || _picked.Contains(kind.Kind), selected = _cursor == kind.Kind, hover = _hover == kind.Kind;
            _matches.TryGetValue(kind.Kind, out int matches);
            // Four things told apart: selected (a thick frame in the text's color: black, white in the dark theme), under the mouse
            // or its box under the mouse (a blue frame), shown in the workspace (light blue, the eye in blue, the name in full
            // strength), stuck (red).
            var pen = selected ? Theme.Pen("Text", 2) : matches > 0 && !shown ? MatchPen : kind.State == 2 ? StuckPen
                : hover || _linked == kind.Kind ? Theme.Pen("HoverLine", 1) : Theme.Pen("FieldLine", 1);
            dc.DrawRoundedRectangle(Theme.Brush(shown ? "ShownThread" : "Panel"), pen, selected ? Rect.Inflate(area, -0.5, -0.5) : area, 4, 4);
            var eye = EyeOf(area);
            bool eyeHot = _hoverEye == kind.Kind;
            if (eyeHot)
                dc.DrawRoundedRectangle(Theme.Brush("FieldLine"), null, Rect.Inflate(eye, -2, -3), 3, 3);
            AppIcon.Draw(dc, shown ? "Shown" : "Hidden", new Point(eye.X + (eye.Width - 14) / 2, eye.Y + (eye.Height - 14) / 2), 14,
                shown ? Theme.Brush("Accent") : eyeHot ? TextBrush : Theme.Brush("Idle"));
            void Draw(FormattedText t, double x, double middle) => dc.DrawText(t, new Point(x, area.Top + middle - t.Height / 2));
            Marker(dc, kind, new Rect(area.Left + 7, area.Top + NameMiddle - 5, 7, 10));
            string count = kind.Dead ? "ended" : kind.Threads > 0 ? $"{kind.Threads} thread{(kind.Threads == 1 ? "" : "s")}" : "";
            var right = Text(count, 10.5, DimBrush);
            double rx = eye.X - 4 - right.Width;
            Draw(right, rx, NameMiddle);
            if (matches > 0)
            {
                var badge = Text($"{matches} match{(matches == 1 ? "" : "es")}", 10, MatchBrush, bold: true);
                rx -= badge.Width + 8;
                Draw(badge, rx, NameMiddle);
            }
            var title = Text(kind.Title, 12, kind.State == 2 ? StuckBrush : kind.Dead || !shown ? DimBrush : TextBrush, bold: true, maxWidth: Math.Max(20, rx - area.Left - 28));
            Draw(title, area.Left + 20, NameMiddle);
            // The second line: what its threads do now, at the right their calls per second (in blue while they make some, as the
            // counts in the boxes). Its room is kept, or the text before it was cut elsewhere with each digit more or less.
            rx = area.Right - 7;
            if (!kind.Dead && kind.Threads > 0)
            {
                bool calls = kind.CallRate >= 0.5;
                var rate = Text(RateText(kind.CallRate), 10.5, calls ? RunBrush : DimBrush);
                Draw(rate, rx - rate.Width, NowMiddle);
                rx -= Math.Max(rate.Width, 74);
            }
            double nowX = area.Left + 20;
            string now = kind.State == 2 ? "stuck: " + kind.Now : kind.Now.Length == 0 && !kind.Dead && kind.Threads > 0 ? "between calls"
                : kind.Threads == 1 && kind.Now.StartsWith("1 in ", StringComparison.Ordinal) ? kind.Now.Substring(2) : kind.Now;
            if (_folded.Contains(kind.Kind))
            {
                int started = _kinds.Count(k => k.Starter == kind.Kind && k.Kind != kind.Kind);
                now = (now.Length > 0 ? now + " · " : "") + $"{started} started";
            }
            if (now.Length > 0 && rx - nowX > 40)
                Draw(Text(now, 10.5, kind.State == 2 ? StuckBrush : DimBrush, maxWidth: rx - nowX - 6), nowX, NowMiddle);
        }

        static string RateText(double rate) => rate >= 1e6 ? (rate / 1e6).ToString(rate >= 1e8 ? "N0" : "N1", CultureInfo.CurrentCulture) + "M calls/s"
            : rate >= 0.5 && rate < 1.5 ? "1 call/s" : rate.ToString("N0", CultureInfo.CurrentCulture) + " calls/s";

        (Rect Area, ParallelStacksView.KindInfo Kind, string? Parent)? At(Point p)
        {
            foreach (var place in _places)
                if (place.Area.Contains(p))
                    return place;
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var p = e.GetPosition(this);
            var at = At(p);
            string? initHover = _initPlaces.FirstOrDefault(i => i.Area.Contains(p)).Module;
            Cursor = at != null || initHover != null || _toggles.Any(t => t.Area.Contains(p)) ? Cursors.Hand : null;
            string? hover = at?.Kind.Kind, eye = at != null && EyeOf(at.Value.Area).Contains(p) ? hover : null;
            bool picked = at != null && (_showAll || _picked.Contains(at.Value.Kind.Kind));
            if (hover != _hover || eye != _hoverEye || initHover != _hoverInit || picked != _hoverPicked) // (picked: its eye was clicked)
            {
                if (hover != _hover)
                    KindHovered?.Invoke(hover);
                _hover = hover;
                _hoverEye = eye;
                _hoverInit = initHover;
                _hoverPicked = picked;
                InvalidateVisual(); // the box under the mouse is lit
                string action = (picked ? "\nClick: select it and go to its box" : "\nClick: select it and show its box") +
                    "\nKeys: ↑ ↓ select, Enter go to its box, Space show or hide its box";
                ToolTip = initHover != null ? $"Static initialization and shutdown of {initHover}: what ran before and after main (the global objects' constructors and destructors): a click opens the list"
                    : at == null ? null : eye != null ? (picked ? "Hide its box in the workspace (Space)" : "Show its box in the workspace (Space)") : $"{at.Value.Kind.Kind}\n{at.Value.Kind.Threads} thread{(at.Value.Kind.Threads == 1 ? "" : "s")}" +
                    (at.Value.Kind.Now.Length > 0 ? "\n" + at.Value.Kind.Now : "") + (at.Value.Kind.Dead ? "" : "\n" + RateText(at.Value.Kind.CallRate) + " now, library calls too (all threads together: the status bar)") + (at.Value.Kind.Module.Length > 0 ? "\n" + at.Value.Kind.Module : "") +
                    (at.Value.Parent != null ? "\nstarted by " + _kinds.FirstOrDefault(k => k.Kind == at.Value.Parent)?.Title : "") + action;
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _downArmed = false;
            if (_hoverInit != null || _hover != null)
            {
                if (_hover != null)
                    KindHovered?.Invoke(null);
                _hoverInit = null;
                _hover = _hoverEye = null;
                ToolTip = null;
                InvalidateVisual();
            }
        }

        // A click acts on the release, near where it was pressed (all clicks so).
        Point _downAt;
        bool _downArmed;
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            _downAt = e.GetPosition(this);
            _downArmed = true;
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!_downArmed)
                return;
            _downArmed = false;
            var up = e.GetPosition(this);
            if (Math.Abs(up.X - _downAt.X) <= 5 && Math.Abs(up.Y - _downAt.Y) <= 5)
                Click(_downAt, e);
        }

        void Click(Point p, MouseButtonEventArgs e)
        {
            var initHit = _initPlaces.FirstOrDefault(i => i.Area.Contains(p));
            if (initHit.Module != null)
            {
                InitExitClicked?.Invoke(initHit.Module);
                e.Handled = true;
                return;
            }
            foreach (var (area, kind, folded) in _toggles)
                if (area.Contains(p))
                {
                    if (folded)
                        _folded.Remove(kind);
                    else
                        _folded.Add(kind);
                    Refold();
                    e.Handled = true;
                    return;
                }
            if (At(p) is not { } hit)
                return;
            e.Handled = true;
            Focus();
            if (EyeOf(hit.Area).Contains(p))
            {
                EyeClicked?.Invoke(hit.Kind.Kind); // the selection stays as it is
                return;
            }
            Selected = hit.Kind.Kind;
            KindClicked?.Invoke(hit.Kind.Kind);
        }

        /// <summary>The keys into the list (↓ in the filter): at the line they were at, else the first.</summary>
        public void FocusList()
        {
            if (_places.Count == 0)
                return;
            if (_cursor == null || !_places.Any(p => p.Kind.Kind == _cursor))
                _cursor = _places[0].Kind.Kind;
            Focus();
            ShowCursor();
            KindMoved?.Invoke(_cursor);
        }

        // Not the whole list scrolled into view when it gets the focus (FrameworkElement does so): only the line, below.
        protected override void OnGotFocus(RoutedEventArgs e)
        {
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            InvalidateVisual();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_places.Count == 0 || Keyboard.Modifiers != ModifierKeys.None)
                return;
            int at = _cursor == null ? -1 : _places.FindIndex(p => p.Kind.Kind == _cursor);
            int page = Math.Max(1, (int)(((Parent as System.Windows.Controls.ScrollViewer)?.ViewportHeight ?? 200) / RowH) - 1);
            int to = at;
            switch (e.Key)
            {
                case Key.Down: to = at < 0 ? 0 : Math.Min(_places.Count - 1, at + 1); break;
                case Key.Up: to = at < 0 ? _places.Count - 1 : Math.Max(0, at - 1); break;
                case Key.PageDown: to = Math.Min(_places.Count - 1, Math.Max(0, at) + page); break;
                case Key.PageUp: to = Math.Max(0, at - page); break;
                case Key.Home: to = 0; break;
                case Key.End: to = _places.Count - 1; break;
                case Key.Left when at >= 0:
                {
                    // An open branch: folded; else up to the thread that started it.
                    string kind = _places[at].Kind.Kind;
                    if (_toggles.Any(t => t.Kind == kind && !t.Folded))
                    {
                        _folded.Add(kind);
                        Refold();
                        e.Handled = true;
                        return;
                    }
                    if (_places[at].Parent is { } parent)
                        to = _places.FindIndex(p => p.Kind.Kind == parent);
                    break;
                }
                case Key.Right when at >= 0:
                {
                    // A folded branch: opened; an open one: down to its first.
                    string kind = _places[at].Kind.Kind;
                    if (_toggles.Any(t => t.Kind == kind && t.Folded))
                    {
                        _folded.Remove(kind);
                        Refold();
                        e.Handled = true;
                        return;
                    }
                    if (at + 1 < _places.Count && _places[at + 1].Parent == kind)
                        to = at + 1;
                    break;
                }
                case Key.Space when at >= 0:
                    EyeClicked?.Invoke(_places[at].Kind.Kind);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                case Key.Enter when at >= 0:
                    KindOpened?.Invoke(_places[at].Kind.Kind);
                    e.Handled = true;
                    return;
                default:
                    return;
            }
            e.Handled = true;
            if (to < 0 || to == at)
                return;
            _cursor = _places[to].Kind.Kind;
            ShowCursor();
            KindMoved?.Invoke(_cursor);
        }

        // The keys' line: scrolled into view.
        void ShowCursor()
        {
            var place = _places.FirstOrDefault(p => p.Kind.Kind == _cursor);
            if (place.Kind == null)
                return;
            var area = place.Area;
            area.Inflate(0, 4);
            BringIntoView(area);
            InvalidateVisual();
        }
    }
}

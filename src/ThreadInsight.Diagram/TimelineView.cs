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
    /// A replay's threads side by side over time: one lane per thread, its calls as named boxes
    /// (closed: the calls below its entry, a strip under them where it waited; ▸ opens all its
    /// depths), arrows from the thread whose signal ended a wait to the thread that woke up. The red
    /// line is the moment the pages show. Click: that moment (on a lane: its thread's box); wheel:
    /// zoom; drag: move; double-click: all of it.
    /// </summary>
    public sealed class TimelineView : FrameworkElement
    {
        const double LabelWidth = 220, RowHeight = 18, LaneGap = 3, AxisHeight = 20, ToggleWidth = 16, MinNamed = 28, WaitStrip = 3;
        const int MaxArrows = 400;

        ThreadTimeline? _timeline;
        IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> _apis = new Dictionary<ulong, (OsKind, string)>();
        Func<ulong, string> _name = a => $"0x{a:X}";
        readonly Dictionary<ulong, string> _names = new Dictionary<ulong, string>();
        double _tscPerSecond = 1;
        ulong _start, _end, _from, _to, _cursor;
        readonly Dictionary<uint, string> _kinds = new Dictionary<uint, string>();
        readonly HashSet<int> _opened = new HashSet<int>();
        double[] _tops = Array.Empty<double>(); // per lane its top; one more: the bottom
        Point? _down;
        ulong _downFrom, _downTo;
        bool _dragged;
        Point? _mouse;

        // A box's colours: fill, border (also a run of boxes too narrow to see apart), text.
        sealed class Look
        {
            public Look(byte r0, byte g0, byte b0, byte r1, byte g1, byte b1, byte r2, byte g2, byte b2)
            {
                Fill = Frozen(Theme.C(r0, g0, b0));
                Edge = Frozen(Theme.C(r1, g1, b1));
                Border = new Pen(Edge, 0.75);
                Border.Freeze();
                Text = Frozen(Theme.C(r2, g2, b2));
                Current = new Pen(Text, 2);
                Current.Freeze();
            }

            public Brush Fill { get; }
            public Brush Edge { get; }
            public Pen Border { get; }
            public Brush Text { get; }
            public Pen Current { get; } // a call running at the moment shown
        }

        static Look OwnLook => Theme.Cached("TimelineView.OwnLook", () => new Look(0xE1, 0xF5, 0xEE, 0x1D, 0x9E, 0x75, 0x08, 0x50, 0x41));
        static Look WaitLook => Theme.Cached("TimelineView.WaitLook", () => new Look(0xFA, 0xEE, 0xDA, 0xBA, 0x75, 0x17, 0x63, 0x38, 0x06));   // for another thread: an event, a lock, a condition
        static Look IoLook => Theme.Cached("TimelineView.IoLook", () => new Look(0xE6, 0xF1, 0xFB, 0x37, 0x8A, 0xDD, 0x0C, 0x44, 0x7C));     // I/O: read, accept, poll, a completion port, write
        static Look SleepLook => Theme.Cached("TimelineView.SleepLook", () => new Look(0xF1, 0xEF, 0xE8, 0x88, 0x87, 0x80, 0x44, 0x44, 0x41));
        static Look SignalLook => Theme.Cached("TimelineView.SignalLook", () => new Look(0xEE, 0xED, 0xFE, 0x53, 0x4A, 0xB7, 0x3C, 0x34, 0x89)); // signals, messages, thread starts

        static readonly Typeface Font = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        static readonly Typeface BoldFont = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        static Brush AliveBrush => Theme.Cached("TimelineView.AliveBrush", () => Frozen(Theme.C(0xF2, 0xF8, 0xF4)));
        static Brush TextBrush => Theme.Cached("TimelineView.TextBrush", () => Frozen(Theme.C(0x24, 0x29, 0x2E)));
        static Brush GreyText => Theme.Cached("TimelineView.GreyText", () => Frozen(Theme.C(0x6A, 0x73, 0x7D)));
        static Brush LabelBack => Theme.Cached("TimelineView.LabelBack", () => Frozen(Theme.C(0xF6, 0xF7, 0xF9)));
        static Brush HoverBack => Theme.Cached("TimelineView.HoverBack", () => Frozen(Theme.C(0x50, 0xD8, 0xE2, 0xF0)));
        static Brush InfoBack => Theme.Cached("TimelineView.InfoBack", () => Frozen(Theme.C(0xF4, 0xFF, 0xFF, 0xFF)));
        static Pen LanePen => Theme.Cached("TimelineView.LanePen", () => FrozenPen(Theme.C(0xE4, 0xE7, 0xEB), 1));
        static Pen TickPen => Theme.Cached("TimelineView.TickPen", () => FrozenPen(Theme.C(0xD5, 0xDA, 0xE1), 1));
        static Pen CursorPen => Theme.Cached("TimelineView.CursorPen", () => FrozenPen(Theme.C(0xD3, 0x2F, 0x2F), 1.5));
        static Pen WakePen => Theme.Cached("TimelineView.WakePen", () => FrozenPen(Theme.C(0xD0, 0xA3, 0x2D, 0x2D), 1.2));
        static Brush WakeBrush => Theme.Cached("TimelineView.WakeBrush", () => Frozen(Theme.C(0xE8, 0xA3, 0x2D, 0x2D)));

        static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        static Pen FrozenPen(Color c, double width)
        {
            var p = new Pen(Frozen(c), width);
            p.Freeze();
            return p;
        }

        public TimelineView()
        {
            ClipToBounds = true;
            Focusable = true;
        }

        /// <summary>A moment clicked (tsc), on a thread's lane or not (null).</summary>
        public event Action<ulong, ThreadTimeline.Lane?>? MomentClicked;
        /// <summary>A thread's name clicked: its box.</summary>
        public event Action<ThreadTimeline.Lane>? LaneClicked;

        public void SetTimeline(ThreadTimeline? timeline, ulong start, ulong end, double tscPerSecond,
            IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> apis, Func<ulong, string>? name = null)
        {
            _timeline = timeline;
            _start = start;
            _end = Math.Max(end, start + 1);
            _tscPerSecond = tscPerSecond;
            _apis = apis;
            _name = name ?? (a => $"0x{a:X}");
            _names.Clear();
            _from = _start;
            _to = _end;
            _cursor = start;
            _kinds.Clear();
            _opened.Clear();
            Relayout();
        }

        /// <summary>The thread kinds as the pages name them (the latest story's), for the lanes' names.</summary>
        public void SetKinds(IEnumerable<ThreadCallTree> trees)
        {
            bool changed = false;
            foreach (var t in trees)
                if (t.ThreadId != 0 && (!_kinds.TryGetValue(t.ThreadId, out var k) || k != t.Thread))
                {
                    _kinds[t.ThreadId] = t.Thread;
                    changed = true;
                }
            if (changed)
                InvalidateVisual();
        }

        /// <summary>A lane's thread kind (null: not shown yet).</summary>
        public string? KindOf(ThreadTimeline.Lane lane) => _kinds.TryGetValue(lane.Thread, out var k) ? k : null;

        /// <summary>The moment the pages show: the red line (kept in view).</summary>
        public ulong Moment
        {
            get => _cursor;
            set
            {
                _cursor = value;
                if (value < _from || value > _to)
                {
                    ulong span = _to - _from;
                    ulong from = value - Math.Min(value - _start, span / 2);
                    from = Math.Min(from, _end - Math.Min(_end - _start, span));
                    _from = from;
                    _to = from + span;
                }
                InvalidateVisual();
            }
        }

        /// <summary>Shows from one moment to another (tsc).</summary>
        public void ZoomTo(ulong from, ulong to)
        {
            _from = Math.Max(_start, Math.Min(from, to));
            _to = Math.Min(_end, Math.Max(_from + 1, to));
            InvalidateVisual();
        }

        public void ZoomAll()
        {
            _from = _start;
            _to = _end;
            InvalidateVisual();
        }

        /// <summary>Opens or closes a thread's lane (all its depths, or the calls below its entry).</summary>
        public void Toggle(int lane)
        {
            if (!_opened.Remove(lane))
                _opened.Add(lane);
            Relayout();
        }

        /// <summary>For tests: opens the lanes of these threads.</summary>
        public void Open(IEnumerable<uint> threads)
        {
            if (_timeline == null)
                return;
            foreach (var l in _timeline.Lanes.Where(l => threads.Contains(l.Thread)))
                _opened.Add(l.Index);
            Relayout();
        }

        static bool CanOpen(ThreadTimeline.Lane lane) => lane.Rows.Count - lane.Base > 1;

        int RowsShown(ThreadTimeline.Lane lane) => _opened.Contains(lane.Index) ? Math.Max(1, lane.Rows.Count - lane.Base) : 1;

        void Relayout()
        {
            var lanes = _timeline?.Lanes ?? Array.Empty<ThreadTimeline.Lane>();
            _tops = new double[lanes.Count + 1];
            double y = AxisHeight;
            for (int i = 0; i < lanes.Count; i++)
            {
                _tops[i] = y;
                y += RowsShown(lanes[i]) * RowHeight + LaneGap;
            }
            _tops[lanes.Count] = y;
            InvalidateMeasure();
            InvalidateVisual();
        }

        int LaneAt(double y)
        {
            for (int i = 0; i + 1 < _tops.Length; i++)
                if (y >= _tops[i] && y < _tops[i + 1])
                    return i;
            return -1;
        }

        /// <summary>A thread as the pages name it (its kind, its own name), without its id.</summary>
        public string NameOf(ThreadTimeline.Lane lane)
        {
            string who = _kinds.TryGetValue(lane.Thread, out var kind) ? ViewText.Short(kind) : lane.Entry.Length > 0 ? ViewText.Short(lane.Entry) : $"thread {lane.Thread}";
            return lane.Name != null ? $"{who} \"{lane.Name}\"" : who;
        }

        /// <summary>A function's name as the pages shorten it.</summary>
        public static string ShortName(string name) => ViewText.Short(name);

        string LaneName(ThreadTimeline.Lane lane)
        {
            string who = _kinds.TryGetValue(lane.Thread, out var kind) ? ViewText.Short(kind) : lane.Entry.Length > 0 ? ViewText.Short(lane.Entry) : "thread";
            string name = lane.Name != null ? $" \"{lane.Name}\"" : "";
            return lane.Thread != 0 ? $"{who}{name} #{lane.Thread}" : $"{who}{name} (slot {lane.Slot})";
        }

        string Name(ulong function)
        {
            if (!_names.TryGetValue(function, out var n))
                _names[function] = n = _apis.TryGetValue(function, out var a) ? a.Name : ViewText.Short(_name(function));
            return n;
        }

        Look LookOf(ulong function)
        {
            if (!_apis.TryGetValue(function, out var a))
                return OwnLook;
            var k = a.Kind;
            return k == OsKind.Sleep ? SleepLook
                : k == OsKind.Wait || k == OsKind.Lock ? WaitLook
                : k == OsKind.Signal || k == OsKind.Message || k == OsKind.Start ? SignalLook
                : IoLook;
        }

        bool IsWait(ulong function) => _apis.TryGetValue(function, out var a) && OsKinds.IsWait(a.Kind) && a.Kind != OsKind.Connect;

        protected override Size MeasureOverride(Size available)
        {
            double width = double.IsInfinity(available.Width) ? 800 : available.Width;
            return new Size(width, (_tops.Length > 0 ? _tops[_tops.Length - 1] : AxisHeight) + 2);
        }

        double PlotLeft => LabelWidth;
        double PlotWidth => Math.Max(10, ActualWidth - LabelWidth - 6);

        double X(ulong tsc) => PlotLeft + ((double)tsc - _from) / Math.Max(1, (double)_to - _from) * PlotWidth;

        ulong T(double x)
        {
            double t = _from + (x - PlotLeft) / PlotWidth * ((double)_to - _from);
            return (ulong)Math.Max(_start, Math.Min(_end, t));
        }

        ulong StartOf(ulong start) => start == 0 ? _start : start;

        string Seconds(ulong tsc) => ((tsc - Math.Min(tsc, _start)) / _tscPerSecond).ToString("0.000000", CultureInfo.InvariantCulture) + " s";

        static string Duration(double seconds) =>
            seconds >= 1 ? seconds.ToString("0.000", CultureInfo.InvariantCulture) + " s"
            : seconds >= 1e-3 ? (seconds * 1e3).ToString("0.000", CultureInfo.InvariantCulture) + " ms"
            : (seconds * 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " µs";

        FormattedText Text(string s, Brush brush, double size = 11, bool bold = false) =>
            new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? BoldFont : Font, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, ActualWidth, ActualHeight));
            dc.DrawRectangle(LabelBack, null, new Rect(0, 0, LabelWidth - 4, ActualHeight));
            var t = _timeline;
            if (t == null || _tops.Length != t.Lanes.Count + 1)
                return;
            DrawAxis(dc);
            int hover = _mouse is Point m ? LaneAt(m.Y) : -1;
            double right = PlotLeft + PlotWidth;
            foreach (var lane in t.Lanes)
            {
                double top = _tops[lane.Index], bottom = _tops[lane.Index + 1];
                if (lane.Index == hover)
                    dc.DrawRectangle(HoverBack, null, new Rect(0, top, ActualWidth, bottom - top));
                string toggle = CanOpen(lane) ? (_opened.Contains(lane.Index) ? "▾ " : "▸ ") : "";
                var label = Text(LaneName(lane), lane.Ended && lane.Last < _cursor ? GreyText : TextBrush);
                label.MaxTextWidth = LabelWidth - 12 - ToggleWidth;
                label.MaxLineCount = 1;
                label.Trimming = TextTrimming.CharacterEllipsis;
                if (toggle.Length > 0)
                    dc.DrawText(Text(toggle, GreyText), new Point(4, top + (RowHeight - label.Height) / 2));
                dc.DrawText(label, new Point(4 + ToggleWidth, top + (RowHeight - label.Height) / 2));
                dc.DrawLine(LanePen, new Point(0, bottom - LaneGap / 2), new Point(right, bottom - LaneGap / 2));
            }
            dc.PushClip(new RectangleGeometry(new Rect(PlotLeft, AxisHeight, PlotWidth, Math.Max(0, ActualHeight - AxisHeight))));
            foreach (var lane in t.Lanes)
                DrawLane(dc, lane, _tops[lane.Index]);
            DrawWakes(dc, t);
            dc.Pop();
            // The moment shown.
            if (_cursor >= _from && _cursor <= _to)
            {
                double x = X(_cursor);
                dc.DrawLine(CursorPen, new Point(x, 2), new Point(x, ActualHeight));
            }
            DrawHoverInfo(dc, t);
        }

        void DrawAxis(DrawingContext dc)
        {
            double span = (_to - _from) / _tscPerSecond;
            // A step of 1, 2 or 5 × 10^n seconds, ticks at least 90 px apart.
            double step = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1e-9, span * 90 / PlotWidth))));
            foreach (double f in new[] { 1.0, 2.0, 5.0, 10.0 })
                if (span / (step * f) * 90 <= PlotWidth)
                {
                    step *= f;
                    break;
                }
            double from = (_from - _start) / _tscPerSecond, to = (_to - _start) / _tscPerSecond;
            int decimals = Math.Max(0, (int)Math.Ceiling(-Math.Log10(step) - 1e-9));
            for (double s = Math.Ceiling(from / step) * step; s <= to + 1e-12; s += step)
            {
                double x = PlotLeft + (s - from) / Math.Max(1e-12, to - from) * PlotWidth;
                dc.DrawLine(TickPen, new Point(x, AxisHeight - 5), new Point(x, ActualHeight));
                var label = Text(s.ToString("F" + Math.Min(9, decimals), CultureInfo.InvariantCulture) + " s", GreyText, 10);
                dc.DrawText(label, new Point(x + 2, 3));
            }
            // The colours.
            double lx = 6;
            foreach (var (look, name) in new[] { (OwnLook, "own"), (WaitLook, "waits"), (IoLook, "I/O"), (SleepLook, "sleep"), (SignalLook, "signal") })
            {
                dc.DrawRectangle(look.Fill, look.Border, new Rect(lx, 6, 9, 9));
                var text = Text(name, GreyText, 10);
                dc.DrawText(text, new Point(lx + 11, 3));
                lx += 11 + text.Width + 6;
            }
        }

        void DrawLane(DrawingContext dc, ThreadTimeline.Lane lane, double top)
        {
            // Its life: pale.
            ulong alive0 = lane.WaitStart.Length > 0 && lane.WaitStart[0] == 0 || lane.Rows.Any(r => r.Start.Length > 0 && r.Start[0] == 0) ? _start : lane.First;
            ulong alive1 = lane.Ended ? lane.Last : _timeline!.End;
            int rows = RowsShown(lane);
            if (alive1 > _from && alive0 < _to)
            {
                double x0 = Math.Max(PlotLeft, X(alive0)), x1 = Math.Min(PlotLeft + PlotWidth, X(alive1));
                dc.DrawRectangle(AliveBrush, null, new Rect(x0, top + 1, Math.Max(0, x1 - x0), rows * RowHeight - 2));
            }
            for (int r = 0; r < rows && lane.Base + r < lane.Rows.Count; r++)
            {
                var row = lane.Rows[lane.Base + r];
                DrawBoxes(dc, row.Start, row.End, row.Function, row.FirstEndingAfter(_from), top + r * RowHeight + 1, RowHeight - 2, true);
            }
            // Closed: where it waited deeper down, a strip under the boxes.
            if (!_opened.Contains(lane.Index) && lane.Base + 1 < lane.Rows.Count)
                DrawBoxes(dc, lane.WaitStart, lane.WaitEnd, lane.WaitFunction, lane.FirstEndingAfter(_from), top + RowHeight - 1 - WaitStrip, WaitStrip, false);
        }

        // Calls in order from index i: a box each (named when wide enough); ones too narrow to tell
        // apart: a run in the border colour (jumped over: as fast at all of a recording as zoomed in).
        void DrawBoxes(DrawingContext dc, ulong[] starts, ulong[] ends, ulong[] functions, int i, double y, double h, bool named)
        {
            double perPixel = ((double)_to - _from) / PlotWidth;
            while (i < ends.Length)
            {
                ulong s = StartOf(starts[i]);
                if (s >= _to)
                    break;
                double x0 = X(s), x1 = X(ends[i]);
                var look = LookOf(functions[i]);
                if (x1 - x0 < 2)
                {
                    // The calls beginning in the next 2 px: one run.
                    double rx0 = Math.Max(PlotLeft - 1, x0);
                    ulong next = (ulong)Math.Min(ulong.MaxValue, _from + Math.Max(0, rx0 + 2 - PlotLeft) * perPixel);
                    int j = Math.Max(i + 1, ThreadTimelineIndex(starts, next));
                    // Of those only the last can be wide (they do not overlap): that one is drawn itself.
                    if (j - 1 > i && X(ends[j - 1]) - X(StartOf(starts[j - 1])) >= 2)
                        j--;
                    double rx1 = Math.Max(rx0 + 1, Math.Min(X(ends[j - 1]), rx0 + 2));
                    dc.DrawRectangle(look.Edge, null, new Rect(rx0, y, rx1 - rx0, h));
                    i = j;
                    continue;
                }
                var box = new Rect(Math.Max(PlotLeft - 2, x0) + 0.5, y, Math.Min(x1, PlotLeft + PlotWidth + 2) - Math.Max(PlotLeft - 2, x0) - 1, h);
                if (box.Width > 0)
                {
                    // Running at the moment shown: a thick border, its name bold.
                    bool current = named && s <= _cursor && _cursor < ends[i];
                    dc.DrawRectangle(named ? look.Fill : look.Edge, named ? (current ? look.Current : look.Border) : null,
                        current ? new Rect(box.X + 1, box.Y + 1, Math.Max(0, box.Width - 2), Math.Max(0, box.Height - 2)) : box);
                    if (named && box.Width >= MinNamed)
                    {
                        var text = Text(Name(functions[i]), look.Text, 11, current);
                        text.MaxTextWidth = box.Width - 6;
                        text.MaxLineCount = 1;
                        text.Trimming = TextTrimming.CharacterEllipsis;
                        // Kept in view while the box starts left of it.
                        double tx = Math.Max(box.X + 3, PlotLeft + 2);
                        if (tx + 20 < box.Right)
                        {
                            text.MaxTextWidth = Math.Max(1, box.Right - tx - 3);
                            dc.DrawText(text, new Point(tx, y + (h - text.Height) / 2));
                        }
                    }
                }
                i++;
            }
        }

        static int ThreadTimelineIndex(ulong[] sorted, ulong value)
        {
            int lo = 0, hi = sorted.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (sorted[mid] < value)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        void DrawWakes(DrawingContext dc, ThreadTimeline t)
        {
            int first = t.FirstWakeFrom(_from);
            int count = 0;
            for (int i = first; i < t.Wakes.Count && t.Wakes[i].ToTsc <= _to; i++)
                count++;
            if (count > MaxArrows)
            {
                var note = Text($"{count} wake-ups here: zoom in (wheel) to see them", GreyText, 10);
                dc.DrawRectangle(InfoBack, null, new Rect(PlotLeft + PlotWidth - note.Width - 8, AxisHeight + 1, note.Width + 6, note.Height));
                dc.DrawText(note, new Point(PlotLeft + PlotWidth - note.Width - 5, AxisHeight + 1));
                return;
            }
            for (int i = first; i < first + count; i++)
            {
                var w = t.Wakes[i];
                bool down = w.To > w.From;
                var from = new Point(X(w.FromTsc), _tops[w.From] + RowHeight / 2);
                var to = new Point(X(w.ToTsc), _tops[w.To] + (down ? 2 : RowHeight - 2));
                dc.DrawEllipse(WakeBrush, null, from, 2, 2);
                dc.DrawLine(WakePen, from, to);
                // The head: pointing at the lane woken.
                var dir = to - from;
                if (dir.Length < 0.5)
                    dir = new Vector(0, down ? 1 : -1);
                dir.Normalize();
                var side = new Vector(-dir.Y, dir.X);
                var head = new StreamGeometry();
                using (var g = head.Open())
                {
                    g.BeginFigure(to, true, true);
                    g.LineTo(to - dir * 6 + side * 3, false, false);
                    g.LineTo(to - dir * 6 - side * 3, false, false);
                }
                head.Freeze();
                dc.DrawGeometry(WakeBrush, null, head);
            }
        }

        // The call under the mouse (lane, row shown, index), null: none.
        (ThreadTimeline.Lane Lane, ThreadTimeline.CallRow Row, int Index)? CallAt(Point p)
        {
            var t = _timeline;
            int index = LaneAt(p.Y);
            if (t == null || index < 0 || index >= t.Lanes.Count || p.X < PlotLeft)
                return null;
            var lane = t.Lanes[index];
            int r = lane.Base + (int)((p.Y - _tops[index]) / RowHeight);
            if (r >= lane.Rows.Count || r >= lane.Base + RowsShown(lane))
                return null;
            var row = lane.Rows[r];
            ulong at = T(p.X);
            int i = row.FirstEndingAfter(at);
            if (i < row.End.Length && StartOf(row.Start[i]) <= at)
                return (lane, row, i);
            // A box narrower than a pixel: the nearest within 3 px.
            ulong slack = T(p.X + 3) - Math.Min(T(p.X + 3), T(p.X - 3));
            i = row.FirstEndingAfter(at - Math.Min(at, slack / 2));
            if (i < row.End.Length && StartOf(row.Start[i]) <= at + slack / 2)
                return (lane, row, i);
            return null;
        }

        // Under the mouse: the call there, or what that thread did then.
        void DrawHoverInfo(DrawingContext dc, ThreadTimeline t)
        {
            if (!(_mouse is Point m) || m.X < PlotLeft || m.Y < AxisHeight)
                return;
            int index = LaneAt(m.Y);
            if (index < 0 || index >= t.Lanes.Count)
                return;
            var lane = t.Lanes[index];
            ulong at = T(m.X);
            string what;
            if (CallAt(m) is var (_, row, i))
            {
                ulong start = row.Start[i], end = row.End[i];
                what = Name(row.Function[i]) + (start == 0 ? $", since before the recording to {Seconds(end)}" : $", {Seconds(start)}, {Duration((end - start) / _tscPerSecond)}");
                if (IsWait(row.Function[i]))
                    what += Woken(t, lane, end);
            }
            else if (lane.WaitAt(at) is int w && w >= 0)
            {
                ulong start = lane.WaitStart[w];
                what = $"waits in {Name(lane.WaitFunction[w])}" + (start == 0 ? " since before the recording" : $" for {Duration((lane.WaitEnd[w] - start) / _tscPerSecond)}") + Woken(t, lane, lane.WaitEnd[w]);
            }
            else
                what = at < lane.First ? "not seen yet" : lane.Ended && at > lane.Last ? "ended" : "runs, not in a recorded call here";
            var text = Text($"{LaneName(lane)}:  {what}", TextBrush);
            double x = Math.Min(m.X + 12, ActualWidth - text.Width - 8);
            double y = m.Y + 16 + text.Height > ActualHeight ? m.Y - text.Height - 8 : m.Y + 16;
            dc.DrawRectangle(InfoBack, TickPen, new Rect(x - 4, y - 2, text.Width + 8, text.Height + 4));
            dc.DrawText(text, new Point(x, y));
        }

        string Woken(ThreadTimeline t, ThreadTimeline.Lane lane, ulong end)
        {
            for (int i = t.FirstWakeFrom(end); i < t.Wakes.Count && t.Wakes[i].ToTsc == end; i++)
                if (t.Wakes[i].To == lane.Index)
                    return $", woken by {LaneName(t.Lanes[t.Wakes[i].From])} ({Name(t.Wakes[i].Function)})";
            return end >= t.End && !lane.Ended ? " (still at the end)" : "";
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            if (_timeline == null)
                return;
            var p = e.GetPosition(this);
            ulong at = T(Math.Max(PlotLeft, p.X));
            double factor = e.Delta > 0 ? 0.7 : 1 / 0.7;
            double minSpan = _tscPerSecond * 20e-6; // 20 µs
            double span = Math.Max(minSpan, Math.Min(_end - _start, ((double)_to - _from) * factor));
            double share = Math.Max(0, Math.Min(1, (p.X - PlotLeft) / PlotWidth));
            double from = at - span * share;
            from = Math.Max(_start, Math.Min(_end - span, from));
            _from = (ulong)from;
            _to = (ulong)(from + span);
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            if (e.ClickCount == 2 && e.GetPosition(this).X >= PlotLeft)
            {
                ZoomAll();
                e.Handled = true;
                return;
            }
            _down = e.GetPosition(this);
            _downFrom = _from;
            _downTo = _to;
            _dragged = false;
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            _mouse = p;
            Cursor = p.X < PlotLeft && p.Y >= AxisHeight ? Cursors.Hand : null;
            if (_down is Point d && e.LeftButton == MouseButtonState.Pressed && d.X >= PlotLeft)
            {
                if (Math.Abs(p.X - d.X) > 3)
                    _dragged = true;
                if (_dragged)
                {
                    double perPixel = ((double)_downTo - _downFrom) / PlotWidth;
                    double shift = (d.X - p.X) * perPixel;
                    double span = _downTo - _downFrom;
                    double from = Math.Max(_start, Math.Min(_end - span, _downFrom + shift));
                    _from = (ulong)from;
                    _to = (ulong)(from + span);
                }
            }
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            _mouse = null;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            var down = _down;
            _down = null;
            ReleaseMouseCapture();
            if (!(down is Point) || _dragged || _timeline == null)
                return;
            var p = e.GetPosition(this);
            int index = p.Y >= AxisHeight ? LaneAt(p.Y) : -1;
            var lane = index >= 0 && index < _timeline.Lanes.Count ? _timeline.Lanes[index] : null;
            if (p.X < PlotLeft)
            {
                if (lane != null && p.X < 4 + ToggleWidth && CanOpen(lane))
                    Toggle(lane.Index);
                else if (lane != null)
                    LaneClicked?.Invoke(lane);
                return;
            }
            MomentClicked?.Invoke(Snap(T(p.X), lane, p), lane);
            e.Handled = true;
        }

        // A click near a moment the lane changed (a call began or ended, a wait, a wake-up's signal): that moment.
        ulong Snap(ulong at, ThreadTimeline.Lane? lane, Point p)
        {
            if (lane == null)
                return at;
            ulong best = at;
            double bestDistance = 5;
            void Try(ulong tsc)
            {
                double distance = Math.Abs(X(tsc) - p.X);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = tsc;
                }
            }
            if (CallAt(p) is var (_, row, i))
            {
                if (row.Start[i] != 0)
                    Try(row.Start[i]);
                Try(row.End[i]);
            }
            ulong slack = T(p.X + 6) - Math.Min(T(p.X + 6), T(p.X - 6));
            for (int w = lane.FirstEndingAfter(at - Math.Min(at, slack)); w < lane.WaitEnd.Length && StartOf(lane.WaitStart[w]) <= at + slack; w++)
            {
                if (lane.WaitStart[w] != 0)
                    Try(lane.WaitStart[w]);
                Try(lane.WaitEnd[w]);
            }
            var t = _timeline!;
            for (int k = t.FirstWakeFrom(at - Math.Min(at, slack)); k < t.Wakes.Count && t.Wakes[k].ToTsc <= at + slack; k++)
                if (t.Wakes[k].From == lane.Index)
                    Try(t.Wakes[k].FromTsc);
            return best;
        }
    }
}

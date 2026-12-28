// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ThreadInsight.Core;

namespace ThreadInsight.App
{
    // Recording a session to a file, and playing a recording again: the same pages, at a moment
    // chosen on a time slider, played in slow motion or stepped from call to call.
    public partial class MainWindow
    {
        Replay? _replay;
        bool _settingSlider;
        DispatcherTimer? _playTimer;
        ulong? _seekTo; // the slider's latest position, shown when the window has time
        static readonly string RecordingsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ThreadInsight", "recordings");

        void OnRecord(object sender, RoutedEventArgs e)
        {
            if (_session == null)
            {
                RecordButton.IsChecked = false;
                return;
            }
            if (RecordButton.IsChecked == true)
            {
                string path = NewRecordingPath(_session.ProcessName);
                _session.Record(path);
                StatusText.Text = "Recording to " + path;
            }
            else
            {
                var was = _session.Recording;
                _session.Record(null);
                StatusText.Text = was is var (path, _, events, bytes) ? $"Recorded to {path}: {events:N0} events, {bytes / 1e6:N1} MB" : "Recording stopped.";
            }
        }

        // A new file in the recordings folder: <program>-<date>-<time>.lvrec.
        static string NewRecordingPath(string? processName)
        {
            string name = string.Concat((processName ?? "process").Split(Path.GetInvalidFileNameChars()));
            Directory.CreateDirectory(RecordingsFolder);
            return Path.Combine(RecordingsFolder, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.lvrec");
        }

        void OnOpenRecording(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(RecordingsFolder);
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "ThreadInsight recording|*.lvrec", InitialDirectory = RecordingsFolder };
            if (dialog.ShowDialog(this) == true)
                OpenReplay(dialog.FileName);
        }

        void OpenReplay(string path, double atSeconds = double.NaN)
        {
            Detach();
            if (WaitBox.IsChecked == true)
            {
                WaitBox.IsChecked = false;
                StopWaiting();
            }
            CloseReplay();
            ClearPages();
            // Read and its lanes built on a thread of their own (seconds for a long recording: the window took no input).
            int ticket = ++_openTicket;
            _opening = true;
            StatusText.Text = $"Opening {Path.GetFileName(path)}...";
            Task.Run(() =>
            {
                LiveSession.WaitForEnding(10_000); // the recording made until now may be the one opened: complete first
                var loaded = Replay.Load(path);
                _ = loaded.Timeline;
                return loaded;
            }).ContinueWith(t =>
            {
                if (ticket != _openTicket)
                {
                    if (t.Status == TaskStatus.RanToCompletion)
                        t.Result.Dispose(); // another one opened (or closed) meanwhile
                    return;
                }
                _opening = false;
                if (t.Exception?.InnerException is Exception ex)
                {
                    if (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
                    {
                        StatusText.Text = "Can't open the recording: " + ex.Message;
                        if (_options.SnapshotFile == null)
                            MessageBox.Show(this, ex.Message, "ThreadInsight", MessageBoxButton.OK, MessageBoxImage.Warning);
                        RunWhenIdle();
                        return;
                    }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                }
                Opened(t.Result, atSeconds);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        int _openTicket;
        bool _opening;

        void Opened(Replay replay, double atSeconds)
        {
            _replay = replay;
            replay.UseThreadNames();
            _attachedName = replay.Header.ProcessName;
            ClearPages();
            ReplayBar.Visibility = Visibility.Visible;
            ShowState(); // no welcome panel over a replay
            _settingSlider = true;
            ReplaySlider.Minimum = 0;
            ReplaySlider.Maximum = Math.Max(0.001, Seconds(replay.End));
            ReplaySlider.SmallChange = 0.001;
            ReplaySlider.LargeChange = ReplaySlider.Maximum / 20;
            ReplaySlider.Value = 0;
            _settingSlider = false;
            Lanes.SetTimeline(replay.Timeline, replay.Start, replay.End, replay.Header.TscPerSecond, replay.Apis, a => replay.Resolve(a).Name);
            LanesPanel.Visibility = ReplayLanes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            Title = $"ThreadInsight - replay of {replay.Header.ProcessName} (pid {replay.Header.Pid}, recorded {replay.Header.RecordedAt:yyyy-MM-dd HH:mm})";
            // As live showed it first (before that: a thread's first calls, its start code), or as asked.
            _trail = new Trail(replay.Timeline, replay.Start) { Detail = Math.Max(0, ReplayStepKind.SelectedIndex), BeforeMain = ReplayBeforeMain.IsChecked == true };
            Stacks.TrailMenu = true;
            ShowReplayAt(double.IsNaN(atSeconds) ? replay.FirstShown : TscOf(atSeconds));
            RunWhenIdle();
        }

        void ClearPages()
        {
            _startJumpDone = false;
            Stacks.Clear();
            Stacks.ProgramEnded = false; // a replay: its end comes with its exit event
            ExitBanner.Visibility = Visibility.Collapsed;
            Diagram.ViewClock.EndedAt = null;
        }

        double Seconds(ulong tsc) => _replay == null || tsc <= _replay.Start ? 0 : (tsc - _replay.Start) / _replay.Header.TscPerSecond;

        ulong TscOf(double seconds) => _replay == null ? 0 : _replay.Start + (ulong)Math.Max(0, seconds * _replay.Header.TscPerSecond);

        // The model at a moment: the updates on the way to it go to the parallel stacks too (noted, no page), as live: its
        // places and their counts build on what it was given.
        ModelSnapshot Advance(ulong tsc) => _replay!.ShowAt(tsc, (passed, at) =>
        {
            Diagram.ViewClock.EndedAt = _replay.TimeAt(at);
            Stacks.Note(passed.Story);
        });

        // The pages at a moment of the recording. onTrail: a step of the trail (else the trail starts anew there).
        void ShowReplayAt(ulong tsc, bool onTrail = false)
        {
            if (_replay == null)
                return;
            tsc = Math.Max(_replay.Start, Math.Min(_replay.End, tsc));
            if (!onTrail)
                ResetTrail(tsc);
            if (_seek != null)
            {
                // Another moment while one is gone to (the slider dragged on, a lane clicked): there once the seek stops at its
                // next update; what was to follow the old one (a step's marks) is not wanted any more.
                _afterSeek = tsc;
                _seek.Stop = true;
                _whenIdle.Clear();
                return;
            }
            if (_replay.UpdatesOnTheWay(tsc) > SyncUpdates)
            {
                StartSeek(tsc);
                return;
            }
            if (tsc < _replay.At)
                ClearPages(); // back: the boxes seen later are not there yet
            ShowSnapshot(tsc, Advance(tsc));
        }

        // ---- A long jump: the model goes there on a thread of its own (as live, where updates are made on the poll thread),
        // the updates on the way go to the parallel stacks here in pieces below input, and a new moment or Esc stops it at
        // the next update. On the window's thread, a jump to 600 s of a 10-minute recording took 38.7 s without input (5,777
        // updates).
        sealed class Seek
        {
            public Seek(Replay replay, ulong to, int total)
            {
                Replay = replay;
                To = to;
                Total = total;
            }
            public readonly Replay Replay;
            public readonly ulong To;
            public readonly int Total;          // updates on the way
            public int Passed;                  // ... given to the parallel stacks (window's thread)
            public volatile bool Stop;          // at the next update
            public volatile bool Abandoned;     // the replay closed: nothing more for the pages
            public readonly BlockingCollection<(ModelSnapshot Snapshot, ulong At)> Passing =
                new BlockingCollection<(ModelSnapshot, ulong)>(4); // a few ahead: each holds a whole model's snapshot
            public ModelSnapshot? Result;
            public Exception? Error;
            public int PumpQueued;
        }
        Seek? _seek;
        ulong? _afterSeek;                     // the moment asked for while a seek ran
        // What waits for the seek: a step's marks (first), the test options' moves (in order).
        readonly LinkedList<Action> _whenIdle = new LinkedList<Action>();
        const int SyncUpdates = 16;            // a jump over more updates is a seek (a step usually crosses none or a few)
        const int PumpSliceMs = 20;

        bool Busy => _seek != null || _opening;

        void WhenIdle(Action action, bool first = false)
        {
            if (!Busy && _whenIdle.Count == 0)
                action();
            else if (first)
                _whenIdle.AddFirst(action);
            else
                _whenIdle.AddLast(action);
        }

        void RunWhenIdle()
        {
            while (!Busy && _whenIdle.Count > 0)
            {
                var next = _whenIdle.First!.Value;
                _whenIdle.RemoveFirst();
                next();
            }
        }

        void StartSeek(ulong tsc)
        {
            var replay = _replay!;
            if (tsc < replay.At)
                ClearPages();
            var seek = new Seek(replay, tsc, replay.UpdatesOnTheWay(tsc));
            _seek = seek;
            ShowSeekProgress(seek);
            var thread = new Thread(() =>
            {
                try
                {
                    seek.Result = replay.ShowAt(tsc, (passed, at) =>
                    {
                        while (!seek.Abandoned && !seek.Passing.TryAdd((passed, at), 50))
                        {
                        }
                        QueuePump(seek);
                    }, () => seek.Stop || seek.Abandoned);
                }
                catch (Exception ex)
                {
                    seek.Error = ex;
                }
                finally
                {
                    seek.Passing.CompleteAdding();
                    QueuePump(seek);
                }
            })
            { IsBackground = true, Name = "ThreadInsight: replay seek" };
            thread.Start();
        }

        void QueuePump(Seek seek)
        {
            if (Interlocked.Exchange(ref seek.PumpQueued, 1) == 0)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Pump(seek)));
        }

        // The updates passed to the parallel stacks, about PumpSliceMs at a time (input comes first: Background is below it).
        void Pump(Seek seek)
        {
            Volatile.Write(ref seek.PumpQueued, 0);
            if (seek.Abandoned || seek != _seek)
                return;
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < PumpSliceMs && seek.Passing.TryTake(out var item))
            {
                Diagram.ViewClock.EndedAt = seek.Replay.TimeAt(item.At);
                Stacks.Note(item.Snapshot.Story);
                seek.Passed++;
            }
            if (seek.Passing.IsCompleted)
            {
                FinishSeek(seek);
                return;
            }
            ShowSeekProgress(seek);
            if (seek.Passing.Count > 0)
                QueuePump(seek);
        }

        void ShowSeekProgress(Seek seek)
        {
            int percent = seek.Total > 0 ? Math.Min(99, seek.Passed * 100 / seek.Total) : 0;
            ReplayTime.Text = $"to {Seconds(seek.To).ToString("0.000", CultureInfo.InvariantCulture)} s: {percent} %   (Esc: stop there)";
        }

        void FinishSeek(Seek seek)
        {
            _seek = null;
            var replay = seek.Replay;
            if (seek.Error != null)
            {
                StatusText.Text = "The replay stopped: " + seek.Error.Message;
                _afterSeek = null;
                _whenIdle.Clear();
                if (_options.SnapshotFile != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(seek.Error).Throw(); // the checks see it
                return;
            }
            if (_afterSeek is ulong to)
            {
                // Stopped for another moment: the update it got to was passed too (live showed it); then on to that one.
                _afterSeek = null;
                if (seek.Result != null)
                {
                    Diagram.ViewClock.EndedAt = replay.TimeAt(replay.At);
                    Stacks.Note(seek.Result.Story);
                }
                ShowReplayAt(to, true); // the trail was reset when it was asked for
            }
            else if (replay.Stopped)
            {
                // Esc: the pages where it got to.
                ulong at = Math.Max(replay.At, replay.Start);
                ResetTrail(at);
                if (seek.Result != null)
                    ShowSnapshot(at, seek.Result);
                else
                    ShowReplayAt(at, true);
            }
            else
                ShowSnapshot(seek.To, seek.Result!);
            RunWhenIdle();
        }

        // The pages of the snapshot at a moment.
        void ShowSnapshot(ulong tsc, ModelSnapshot snapshot)
        {
            if (_replay == null)
                return;
            _last = snapshot;
            // "Now" on the pages is the moment shown: waits and "ago" count to it, nothing pulses.
            Diagram.ViewClock.EndedAt = _replay.Exit?.Time ?? _replay.TimeAt(tsc);
            if (snapshot.ProcessExited && _replay.Exit != null)
                ShowExit(_replay.Header.Pid, _replay.Exit);
            UpdateTree(true, snapshot.Story);
            Lanes.SetKinds(snapshot.Story.CallTrees);
            Lanes.Moment = tsc;
            Stacks.NotSeenThreads = snapshot.OverflowThreads;
            Stacks.NotCountedCalls = snapshot.Dropped;
            Stacks.QuietThreads = snapshot.QuietThreads;
            double seconds = Seconds(tsc);
            _settingSlider = true;
            ReplaySlider.Value = seconds;
            _settingSlider = false;
            ReplayTime.Text = $"{seconds.ToString("0.000000", CultureInfo.InvariantCulture)} s / {ReplaySlider.Maximum.ToString("0.000", CultureInfo.InvariantCulture)} s   {_replay!.TimeAt(tsc):HH:mm:ss.ffffff}";
            StatusText.Text = string.Format(CultureInfo.CurrentCulture, "replay of {0}: {1:N0} events   threads {2} active, {3} slots used{4}",
                Path.GetFileName(_replay.Path), _replay.EventCount, snapshot.ActiveThreads, snapshot.SlotsUsed, snapshot.ProcessExited ? "   (process exited)" : "");
        }

        void OnReplaySlider(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_settingSlider || _replay == null)
                return;
            // Dragged: the latest position, shown when the window has time (a step back rebuilds from the start).
            bool schedule = _seekTo == null;
            _seekTo = TscOf(e.NewValue);
            if (schedule)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_seekTo is ulong to)
                    {
                        _seekTo = null;
                        ShowReplayAt(to);
                    }
                }));
        }

        // ---- The trail: one thread followed step by step, on in the thread it woke when it waits.
        Trail? _trail;
        readonly System.Collections.Generic.Dictionary<int, Diagram.ParallelStacksView.TrailMark> _marks = new System.Collections.Generic.Dictionary<int, Diagram.ParallelStacksView.TrailMark>();
        const int MarksShown = 5;

        void ResetTrail(ulong at)
        {
            _trail?.Reset(at);
            _marks.Clear();
            Stacks.ClearTrail();
            ReplayCaption.Text = "▶| steps along one thread's calls; when it waits, on in the thread it woke (else in the thread that does something next). Right-click a function in a box to start at its next call.";
        }

        void OnReplayStep(object sender, RoutedEventArgs e)
        {
            StopPlaying();
            Step(true);
        }

        void OnReplayStepBack(object sender, RoutedEventArgs e)
        {
            StopPlaying();
            Step(false);
        }

        void OnReplayDetail(object sender, SelectionChangedEventArgs e)
        {
            if (_trail != null)
                _trail.Detail = Math.Max(0, ReplayStepKind.SelectedIndex);
        }

        void OnReplayInto(object sender, RoutedEventArgs e) => Manual(t => t.Into(), "The end of the recording.");

        void OnReplayOver(object sender, RoutedEventArgs e) => Manual(t => t.Over(), "The end of the recording.");

        void OnReplayOut(object sender, RoutedEventArgs e) => Manual(t => t.Out(), "Nothing to step out to: the thread is in its loop (or the recording ends).");

        void OnReplayHandOver(object sender, RoutedEventArgs e) => Manual(t => t.ToHandOver(), "The end of the recording.");

        void OnReplayBeforeMain(object sender, RoutedEventArgs e)
        {
            if (_trail != null)
                _trail.BeforeMain = ReplayBeforeMain.IsChecked == true;
        }

        // A step by hand, as a debugger's: into, over, out, to the next hand-over.
        void Manual(Func<Trail, Trail.Step?> move, string none)
        {
            StopPlaying();
            if (_replay != null && _trail != null && !SeekRuns())
                Move(move(_trail), true, none);
        }

        // A step while a seek runs: not taken (the trail would step from where the seek is not yet).
        bool SeekRuns()
        {
            if (!Busy)
                return false;
            StatusText.Text = "Still going to the moment chosen (Esc stops there).";
            return true;
        }

        // The keys of Visual Studio's debugger, in a replay: F11 into, F10 over, Shift+F11 out.
        bool ReplayKey(Key key, bool shift)
        {
            if (key == Key.Escape && _seek != null)
            {
                _seek.Stop = true; // the pages where it gets to (FinishSeek)
                _afterSeek = null;
                _whenIdle.Clear();
                return true;
            }
            if (_replay == null || _trail == null || key != Key.F10 && key != Key.F11)
                return false;
            if (key == Key.F10)
                Manual(t => t.Over(), "The end of the recording.");
            else if (shift)
                Manual(t => t.Out(), "Nothing to step out to: the thread is in its loop (or the recording ends).");
            else
                Manual(t => t.Into(), "The end of the recording.");
            return true;
        }

        // A row's function picked on the parallel stacks: the trail starts at its next call by a
        // thread of that kind (none after the moment shown: at its first in the recording).
        void StartTrailAt(string kind, string function)
        {
            if (_replay == null || _trail == null)
                return;
            StopPlaying();
            if (SeekRuns())
                return;
            var timeline = _replay.Timeline;
            string wanted = Diagram.TimelineView.ShortName(function);
            var same = new System.Collections.Generic.Dictionary<ulong, bool>();
            bool Is(ulong f)
            {
                if (!same.TryGetValue(f, out bool yes))
                {
                    string name = Diagram.TimelineView.ShortName(_replay.NameOf(f));
                    same[f] = yes = name == wanted || wanted.StartsWith(name + " ", StringComparison.Ordinal);
                }
                return yes;
            }
            (int Lane, ulong Start, ulong End, ulong Function)? next = null, first = null;
            foreach (var lane in timeline.Lanes.Where(l => Lanes.KindOf(l) == kind))
                foreach (var row in lane.Rows)
                {
                    for (int i = row.FirstStartingFrom(_replay.At + 1); i < row.Start.Length; i++)
                        if (Is(row.Function[i]))
                        {
                            if (next == null || row.Start[i] < next.Value.Start)
                                next = (lane.Index, row.Start[i], row.End[i], row.Function[i]);
                            break;
                        }
                    for (int i = 0; i < row.Start.Length && (first == null || row.Start[i] < first.Value.Start); i++)
                        if (row.Start[i] != 0 && Is(row.Function[i]))
                        {
                            first = (lane.Index, row.Start[i], row.End[i], row.Function[i]);
                            break;
                        }
                }
            if ((next ?? first) is not var (at, start, end, address))
            {
                StatusText.Text = $"No call of {wanted} by {Diagram.TimelineView.ShortName(kind)} in the recording.";
                return;
            }
            // A call before main: those are steps from now on.
            if (timeline.MainStart != 0 && start < timeline.MainStart && ReplayBeforeMain.IsChecked != true)
            {
                ReplayBeforeMain.IsChecked = true;
                _trail.BeforeMain = true;
            }
            _marks.Clear();
            Move(_trail.StartAt(at, start, end, address), true, "");
            if (next == null)
                StatusText.Text = $"No later call of {wanted}: its first one in the recording.";
        }

        // A step along the trail (back: to the one before); false: there is none.
        bool Step(bool forward) =>
            _replay != null && _trail != null && !SeekRuns() && Move(forward ? _trail.Next() : _trail.Back(), forward, forward ? "The end of the recording." : "The start of the trail.");

        // The pages at a step of the trail, its row marked, what it was in words; false: there is none.
        bool Move(Trail.Step? step, bool forward, string none)
        {
            if (_replay == null || _trail == null)
                return false;
            if (step == null)
            {
                StatusText.Text = none;
                return false;
            }
            ModelSnapshot? before = null;
            if (forward)
            {
                // Where the thread is at the step: a wait that ends there, just before it (after it the wait is left).
                bool leaves = step.Kind == Trail.StepKind.WaitEnd || step.Kind == Trail.StepKind.WokenUp && step.WokenAt == step.Tsc;
                if (leaves && step.Tsc - 1 > _replay.At)
                {
                    if (_replay.UpdatesOnTheWay(step.Tsc - 1) > SyncUpdates)
                    {
                        // Far (a long wait): a seek there first, then the step from there.
                        ShowReplayAt(step.Tsc - 1, true);
                        WhenIdle(() => Move(step, forward, none), first: true);
                        return true;
                    }
                    before = Advance(step.Tsc - 1);
                }
                else if (leaves)
                    before = _last;
            }
            bool far = _replay.UpdatesOnTheWay(step.Tsc) > SyncUpdates; // ShowReplayAt seeks: the marks need its pages
            ShowReplayAt(step.Tsc, true);
            if (far)
                WhenIdle(() => MarkStep(step, forward, before), first: true); // its marks once its pages are there
            else
                MarkStep(step, forward, before);
            return true;
        }

        // A step's row marked on the parallel stacks, the trail's last marks, and what it was in words.
        void MarkStep(Trail.Step step, bool forward, ModelSnapshot? before)
        {
            if (_replay == null || _trail == null)
                return;
            if (forward && (before ?? _last) is ModelSnapshot at && Diagram.ParallelStacksView.TrailMark.Of(at.Story, step.Lane.Thread, step.Number) is { } mark)
                _marks[step.Number] = mark;
            foreach (int old in _marks.Keys.Where(n => n > step.Number).ToList())
                _marks.Remove(old);
            var shown = _trail.History.Skip(Math.Max(0, _trail.History.Count - MarksShown)).Where(s => _marks.ContainsKey(s.Number)).Select(s => _marks[s.Number]).ToList();
            // The step's own mark last (missing: its thread has no stack there, no row is marked).
            bool has = _marks.ContainsKey(step.Number);
            Stacks.SetTrail(has ? shown : new System.Collections.Generic.List<Diagram.ParallelStacksView.TrailMark>(), forward && has && step.FromOtherThread);
            ReplayCaption.Text = Caption(step);
        }

        static string Span(double seconds) =>
            seconds >= 1 ? seconds.ToString("0.00", CultureInfo.InvariantCulture) + " s"
            : seconds >= 1e-3 ? (seconds * 1e3).ToString("0.0", CultureInfo.InvariantCulture) + " ms"
            : (seconds * 1e6).ToString("0", CultureInfo.InvariantCulture) + " µs";

        // What a step was, in words.
        string Caption(Trail.Step step)
        {
            var replay = _replay!;
            double tps = replay.Header.TscPerSecond;
            string Who(ThreadTimeline.Lane lane) => Lanes.NameOf(lane);
            string Fn(ulong function) => function == 0 ? "a wait" : Diagram.TimelineView.ShortName(replay.NameOf(function));
            string took = step.End > step.Tsc ? $" ({Span((step.End - step.Tsc) / tps)})" : "";
            string who = Who(step.Lane);
            string text;
            switch (step.Kind)
            {
                case Trail.StepKind.Signal:
                    text = $"{who}: {Fn(step.Function)} wakes {Who(step.Other!)}";
                    break;
                case Trail.StepKind.WaitBegin:
                    bool sleeps = replay.Apis.TryGetValue(step.Function, out var api) && api.Kind == OsKind.Sleep;
                    bool toEnd = step.End >= replay.Timeline.End;
                    text = (sleeps ? $"{who} sleeps ({Fn(step.Function)}" : $"{who} waits ({Fn(step.Function)}") + (toEnd ? ", to the end of the recording)" : $", {Span((step.End - step.Tsc) / tps)})") +
                        (step.GoesToWoken ? ". The trail goes on in the thread it woke" : ". The trail goes on in the thread that does something next");
                    break;
                case Trail.StepKind.WaitEnd:
                    text = $"{who} wakes up from {Fn(step.Function)}" + (step.Other != null ? $" (woken by {Who(step.Other)}: {Fn(step.OtherFunction)})" : "");
                    break;
                case Trail.StepKind.WokenUp:
                    text = step.WokenAt == step.Tsc
                        ? $"{who} wakes up in {Fn(step.Function)} (woken by {Who(step.Other!)}: {Fn(step.OtherFunction)})"
                        : $"{who}, woken by {Who(step.Other!)} ({Fn(step.OtherFunction)}) {Span((step.Tsc - step.WokenAt) / tps)} before, runs on";
                    break;
                default:
                    text = $"{who} calls {Fn(step.Function)}{took}";
                    break;
            }
            double since = step.Before != 0 && step.Tsc > step.Before ? (step.Tsc - step.Before) / tps : 0;
            // Another thread, not by a signal: what happened next, after a time nothing did.
            if (step.FromOtherThread && step.Kind != Trail.StepKind.WokenUp && since >= 1e-3)
                text = $"{Span(since)} later: {text}";
            return $"Step {step.Number}  ·  {text}" + (since > 0 ? $"     +{Span(since)}" : "");
        }

        void OnReplayToStart(object sender, RoutedEventArgs e)
        {
            StopPlaying();
            if (_replay != null)
                ShowReplayAt(_replay.Start);
        }

        void OnReplayPlay(object sender, RoutedEventArgs e)
        {
            if (_replay == null)
                return;
            if (_playTimer != null)
            {
                StopPlaying();
                return;
            }
            if (_replay.At >= _replay.End)
                ShowReplayAt(_replay.Start);
            ReplayPlayButton.Text = "⏸ Pause";
            // Steps at an even pace (not the recording's clock: its calls take microseconds, its waits ages).
            double PerSecond() => ReplaySpeed.SelectedItem is ComboBoxItem item && double.TryParse(item.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ? x : 2;
            _playTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1 / PerSecond()) };
            _playTimer.Tick += (s, a) =>
            {
                if (_playTimer != null)
                    _playTimer.Interval = TimeSpan.FromSeconds(1 / PerSecond());
                if (Busy)
                    return; // a step's seek still runs: the next step after it
                if (!Step(true))
                    StopPlaying();
            };
            if (!Step(true))
                StopPlaying();
            else
                _playTimer?.Start();
        }

        void StopPlaying()
        {
            _playTimer?.Stop();
            _playTimer = null;
            ReplayPlayButton.Text = "▶ Play";
        }

        void OnCloseReplay(object sender, RoutedEventArgs e)
        {
            CloseReplay();
            ClearPages();
            StatusText.Text = "Not attached.";
            Title = "ThreadInsight";
        }

        void CloseReplay()
        {
            StopPlaying();
            _openTicket++; // one being opened is not wanted any more
            _opening = false;
            if (_seek != null)
            {
                _seek.Abandoned = true; // its thread stops at its next update; nothing more reaches the pages
                _seek = null;
            }
            _afterSeek = null;
            _whenIdle.Clear(); // a step's marks or move for this replay: not for the next one
            _replay?.Dispose();
            _replay = null;
            ReplayBar.Visibility = Visibility.Collapsed;
            LanesPanel.Visibility = Visibility.Collapsed;
            Stacks.TrailMenu = false;
            _trail = null;
            _marks.Clear();
            Stacks.ClearTrail();
            Lanes.SetTimeline(null, 0, 0, 1, new System.Collections.Generic.Dictionary<ulong, (OsKind, string)>());
        }

        // The threads over time: a moment clicked is shown (on a thread's lane: its box too).
        void InitLanes()
        {
            Lanes.MomentClicked += (tsc, lane) =>
            {
                if (_replay == null)
                    return;
                StopPlaying();
                ShowReplayAt(tsc);
                if (lane != null)
                {
                    _trail?.Reset(tsc, lane.Index); // the trail goes on in the thread clicked
                    JumpToLane(lane);
                }
            };
            Stacks.TrailStartRequested += StartTrailAt;
            Lanes.LaneClicked += lane =>
            {
                JumpToLane(lane);
                if (_trail != null)
                {
                    StopPlaying();
                    _trail.Follow(lane.Index);
                    ReplayCaption.Text = $"The trail follows {Lanes.NameOf(lane)} from here: ▶| for its next step.";
                }
            };
        }

        void JumpToLane(ThreadTimeline.Lane lane)
        {
            if (lane.Thread == 0)
                return;
            if (Stacks.JumpToKind(Lanes.KindOf(lane) ?? "", lane.Thread) is string text)
                StatusText.Text = text;
        }

        void OnReplayLanes(object sender, RoutedEventArgs e) =>
            LanesPanel.Visibility = _replay != null && ReplayLanes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
}

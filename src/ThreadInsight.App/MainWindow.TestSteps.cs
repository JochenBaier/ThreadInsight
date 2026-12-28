// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace ThreadInsight.App
{
    // For tests (--test-steps "log|name step|name step ..."): what the user does, a step at a time from the first page on, and
    // what the window shows after each (a line of the log): tests/kinds/check/Check-Workspace.ps1.
    public partial class MainWindow
    {
        void RunTestSteps(string option)
        {
            var parts = option.Split('|');
            string log = parts[0];
            var steps = new Queue<string>(parts.Skip(1));
            string? done = null; // the step made, shown at the next tick
            DateTime since = DateTime.UtcNow;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            bool started = false;
            timer.Tick += (s, e) =>
            {
                if (!started)
                {
                    // A test that starts its program from the window: no page yet.
                    bool own = steps.Count > 0 && steps.Peek().StartsWith("start", StringComparison.Ordinal);
                    if (!own && _last == null || (DateTime.UtcNow - since).TotalSeconds < (own ? 1 : 6))
                        return;
                    started = true;
                    done = "start";
                }
                else if ((DateTime.UtcNow - since).TotalMilliseconds < 1500) // the pages after the step
                    return;
                if (done != null)
                    File.AppendAllText(log, done + " => " + DescribeWindow() + Environment.NewLine);
                since = DateTime.UtcNow;
                if (steps.Count == 0)
                {
                    timer.Stop();
                    Close();
                    return;
                }
                done = steps.Dequeue();
                if (TestStep(done) is string answer)
                    done += " (" + answer + ")";
            };
            timer.Start();
        }

        string? TestStep(string step)
        {
            int space = step.IndexOf(' ');
            string name = space < 0 ? step : step.Substring(0, space), of = space < 0 ? "" : step.Substring(space + 1);
            var two = of.Split(';');
            switch (name)
            {
                case "search":
                    StacksSearch.Text = of;
                    SearchOrStep(1);
                    return Found();
                case "next":
                    SearchOrStep(1);
                    return Found();
                case "library": // its check box
                    var library = LibraryList.Children.OfType<System.Windows.Controls.CheckBox>().FirstOrDefault(b => b.Tag as string == of);
                    if (library == null)
                        return "no such library";
                    library.IsChecked = library.IsChecked != true;
                    OnLibraryClick(library, new RoutedEventArgs());
                    return library.IsChecked == true ? "shown" : "hidden";
                case "pick":
                    string? kind = Stacks.Kinds.Select(k => k.Kind).FirstOrDefault(k => k.Contains(of));
                    if (kind == null)
                        return "no such thread";
                    OnKindClicked(kind);
                    return null;
                case "open":
                    Stacks.ExpandAllIn();
                    return null;
                case "close": return Stacks.TestCloseBox(of);
                case "move": return Stacks.TestMoveBox(Stacks.Kinds.Select(k => k.Kind).FirstOrDefault(k => k.Contains(two[0])) ?? two[0], two[1]);
                case "moves": return Stacks.TestMoves(int.Parse(of));
                case "select": return Stacks.TestSelect(two[0], two[1], Array.Empty<string>());
                case "rows": return Stacks.TestRows;
                case "here": return Stacks.TestHere;
                case "places": return Stacks.TestPlaces;
                case "double": return Stacks.TestDoubleClick(two[0], two[1]);
                case "hide": return Stacks.TestSelect(two[0], two[1], new[] { "Hide" });
                case "restore": return Stacks.Do(Diagram.RowCommand.RestoreHidden) ? "restored" : "nothing hidden";
                case "hideclass": return Stacks.TestSelect(two[0], two[1], new[] { "HideClass" });
                case "showclass": // its check box in the Libraries pane
                    var hiddenClass = LibraryList.Children.OfType<System.Windows.Controls.CheckBox>().FirstOrDefault(b => b.Content is System.Windows.Controls.TextBlock t && t.Text == of);
                    hiddenClass?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    return hiddenClass == null ? "not in the list" : LibrariesHeader.Text;
                case "count": return $"{of}: {Stacks.TestCount(of)}";
                case "filter":
                    ThreadsFilter.Text = of;
                    return null;
                case "auto":
                    WaitBox.IsChecked = of == "on";
                    OnWaitChanged(this, new RoutedEventArgs());
                    return null;
                case "reset":
                    OnReset(this, new RoutedEventArgs());
                    return null;
                case "attach":
                    OnAttach(this, new RoutedEventArgs());
                    return null;
                case "refresh": // File > Refresh the process list
                    OnRefresh(this, new RoutedEventArgs());
                    return null;
                case "reattach": // what the page has before the new session's first update
                    OnDetach(this, new RoutedEventArgs());
                    OnAttach(this, new RoutedEventArgs());
                    return $"at once: [{Stacks.TestBoxes}]";
                case "jump": // a click on the first link button
                    return Stacks.JumpFirstLink();
                case "detach":
                    OnDetach(this, new RoutedEventArgs());
                    return null;
                case "title": return Title;
                case "init":
                    if (_initExit == null)
                        ShowInitExit(null);
                    else
                        _initExit.TestToggle(of);
                    return _initExit!.ShownText();
                case "initfilter":
                    return $"{_initExit!.TestFilter(of)} | {_initExit.ShownText()}";
                case "picture":
                    SaveSnapshot(of);
                    return null;
                case "photo": // the window's picture alone (guide\Make-GuidePictures.ps1)
                    Save((FrameworkElement)Content, of);
                    return null;
                case "theme":
                    SetTheme(!Dark);
                    return null;
                case "guide": // the Workspace guide's picture
                    var guide = new GuideDialog(this);
                    guide.Show();
                    guide.UpdateLayout();
                    Save((FrameworkElement)guide.Content, of);
                    guide.Close();
                    return null;
                case "threads": // an item of a box's Threads menu: "Player::run;left player>Own box"
                    return Stacks.TestThreadsMenu(two[0], two[1]);
                case "tree": // the thread tree's lines and the one selected
                    return string.Join(", ", Stacks.Kinds.OrderBy(k => k.Title, StringComparer.Ordinal).Select(k => $"{k.Title} x{k.Threads}")) + $"; selected: {Overview.Selected ?? "-"}";
                case "start": // File > Start program: "file;arguments"
                    StartProgram(new ProgramStart(two[0], two.Length > 1 ? two[1] : ""));
                    return null;
                case "remember": // as after a start from its window: "file;arguments"
                    new ProgramStart(two[0], two[1]).Remember(ViewerSettings.Programs);
                    return null;
                case "startdialog": // its picture
                    var start = new StartProgramDialog(ViewerSettings.Programs) { Owner = this };
                    start.Show();
                    start.UpdateLayout();
                    Save((FrameworkElement)start.Content, of);
                    start.Close();
                    return null;
                case "wait": return null;
                default: return "unknown step";
            }
        }

        string Found() => $"{Stacks.SearchStatus}; at {Stacks.TestMatch}; {Stacks.SearchHint}";

        string DescribeWindow() =>
            $"state: {StateText.Text}; auto: {(WaitBox.IsChecked == true ? "on" : "off")}{(_wait != null ? ", waiting" : "")}; " +
            $"process: {ProcessBox.SelectedItem?.ToString() ?? "none"}; reset: {(ResetButton.IsEnabled ? "on" : "off")}; " +
            $"search: '{StacksSearch.Text}'; filter: '{ThreadsFilter.Text}'; threads: {Stacks.Kinds.Count}; hidden: {Stacks.HiddenCount}; " +
            $"boxes: [{Stacks.TestBoxes}]; start: {(StartButton.IsEnabled && StartMenu.IsEnabled ? "on" : StartButton.IsEnabled || StartMenu.IsEnabled ? "one of two" : "off")}; status: {StatusText.Text} | {StacksSummary.Text}";
    }
}

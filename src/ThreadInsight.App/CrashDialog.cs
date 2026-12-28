// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ThreadInsight.App
{
    /// <summary>
    /// An error ThreadInsight did not handle: what happened and where, as text to select or copy (for a bug
    /// report), and whether to go on. Before, the viewer ended without a word (the stack only in crash.txt).
    /// </summary>
    sealed class CrashDialog : Window
    {
        /// <summary>True: go on (the error was in the window's thread and can be left behind); false: close ThreadInsight.</summary>
        public bool GoOn { get; private set; }

        public CrashDialog(string report, bool canGoOn)
        {
            Title = "Thread::Insight: an error";
            Width = 820;
            Height = 520;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            Topmost = true;
            try
            {
                Diagram.DialogLook.Frame(this);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The error may be in the look itself: this window comes up in any case.
            }
            var text = new TextBox
            {
                Text = report, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, AcceptsReturn = true,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Background = Background, Foreground = Foreground, Padding = new Thickness(6),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(10, 4, 10, 6),
            };
            var intro = new TextBlock
            {
                Text = canGoOn
                    ? "Thread::Insight ran into an error it did not handle. The text below says where (it is also in crash.txt); Copy puts it on the clipboard. Continue goes on; the page may be incomplete."
                    : "Thread::Insight ran into an error and has to close. The text below says where (it is also in crash.txt); Copy puts it on the clipboard.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 10, 10, 4),
            };
            var copy = new Button { Content = "Copy", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(8, 3, 8, 3) };
            copy.Click += (s, e) =>
            {
                try
                {
                    Clipboard.SetText(report);
                    copy.Content = "Copied";
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    text.SelectAll(); // the clipboard is busy: selected, for Ctrl+C
                    text.Focus();
                }
            };
            var goOn = new Button { Content = "Continue", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(8, 3, 8, 3), IsDefault = canGoOn };
            goOn.Click += (s, e) =>
            {
                GoOn = true;
                Close();
            };
            var quit = new Button { Content = "Close Thread::Insight", MinWidth = 110, Padding = new Thickness(8, 3, 8, 3), IsCancel = true };
            quit.Click += (s, e) =>
            {
                GoOn = false;
                Close();
            };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(10, 0, 10, 10) };
            buttons.Children.Add(copy);
            if (canGoOn)
                buttons.Children.Add(goOn);
            buttons.Children.Add(quit);
            var panel = new DockPanel();
            DockPanel.SetDock(intro, Dock.Top);
            DockPanel.SetDock(buttons, Dock.Bottom);
            panel.Children.Add(intro);
            panel.Children.Add(buttons);
            panel.Children.Add(text);
            Content = panel;
        }

        /// <summary>The report: when, which build, the exception with its stack (inner ones too).</summary>
        public static string Report(Exception? e, string where) =>
            $"Thread::Insight error ({where}), {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
            $"Thread::Insight build: {Core.BuildInfo.Version}{Environment.NewLine}{Environment.NewLine}" +
            (e?.ToString() ?? "(no exception object)");
    }
}

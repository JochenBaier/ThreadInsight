// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ThreadInsight.Diagram;

namespace ThreadInsight.App
{
    /// <summary>File > Start program…: which program, with which arguments and in which folder. The last one is filled in.</summary>
    sealed class StartProgramDialog : Window
    {
        readonly TextBox _file = Field("Program"), _arguments = Field("Arguments"), _folder = Field("Working folder");
        readonly Button _start = new Button { Content = "Start", MinWidth = 84, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };

        public ProgramStart Program => new ProgramStart(Path.GetFullPath(Clean(_file.Text)), _arguments.Text.Trim(), Clean(_folder.Text));

        public StartProgramDialog(IReadOnlyList<ProgramStart> last)
        {
            Title = "Start program";
            Width = 620;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            DialogLook.Frame(this);
            Content = Make(last);
            if (last.Count > 0)
                Fill(last[0]);
            _file.TextChanged += (s, e) => ShowReady();
            _folder.TextChanged += (s, e) => ShowReady();
            ShowReady();
            Loaded += (s, e) =>
            {
                _file.Focus();
                _file.CaretIndex = _file.Text.Length;
            };
        }

        static TextBox Field(string name)
        {
            var box = new TextBox
            {
                MinHeight = 26, Padding = new Thickness(5, 2, 5, 2), VerticalContentAlignment = VerticalAlignment.Center,
                Background = DialogLook.Field, Foreground = DialogLook.Text, CaretBrush = DialogLook.Text, BorderBrush = DialogLook.FieldLine,
            };
            System.Windows.Automation.AutomationProperties.SetName(box, name);
            return box;
        }

        // "Copy as path" in the Explorer puts quotes around it.
        static string Clean(string path) => path.Trim().Trim('"').Trim();

        void Fill(ProgramStart program)
        {
            _file.Text = program.File;
            _arguments.Text = program.Arguments;
            _folder.Text = program.Folder;
        }

        // Start only for a file (and a folder) that is there.
        void ShowReady()
        {
            string file = Clean(_file.Text), folder = Clean(_folder.Text);
            _start.IsEnabled = Path.IsPathFullyQualified(file) && File.Exists(file) && (folder.Length == 0 || Directory.Exists(folder));
        }

        UIElement Make(IReadOnlyList<ProgramStart> last)
        {
            var body = new Grid { Margin = new Thickness(20, 16, 20, 18) };
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            body.ColumnDefinitions.Add(new ColumnDefinition());
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            void Row(string? name, FrameworkElement field, Button? browse = null)
            {
                int row = body.RowDefinitions.Count;
                body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                if (name != null)
                {
                    var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
                    Grid.SetRow(label, row);
                    body.Children.Add(label);
                }
                field.Margin = new Thickness(0, 4, 0, 4);
                Grid.SetRow(field, row);
                Grid.SetColumn(field, 1);
                Grid.SetColumnSpan(field, browse == null ? 2 : 1);
                body.Children.Add(field);
                if (browse == null)
                    return;
                browse.Margin = new Thickness(8, 4, 0, 4);
                Grid.SetRow(browse, row);
                Grid.SetColumn(browse, 2);
                body.Children.Add(browse);
            }

            if (last.Count > 1)
            {
                var recent = new ComboBox();
                foreach (var program in last)
                    recent.Items.Add(new ComboBoxItem { Content = Path.GetFileName(program.File) + "   " + program.Arguments, ToolTip = program.File, Tag = program });
                recent.SelectedIndex = 0;
                recent.SelectionChanged += (s, e) =>
                {
                    if ((recent.SelectedItem as ComboBoxItem)?.Tag is ProgramStart program)
                        Fill(program);
                };
                System.Windows.Automation.AutomationProperties.SetName(recent, "Last programs");
                Row("Last programs", recent);
            }
            var browseFile = new Button { Content = "Browse…" };
            browseFile.Click += (s, e) =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Program to start", Filter = "Programs (*.exe)|*.exe" };
                if (Path.GetDirectoryName(Clean(_file.Text)) is string folder && Directory.Exists(folder))
                    dialog.InitialDirectory = folder;
                if (dialog.ShowDialog(this) == true)
                    _file.Text = dialog.FileName;
            };
            Row("Program", _file, browseFile);
            Row("Arguments", _arguments);
            var browseFolder = new Button { Content = "Browse…" };
            browseFolder.Click += (s, e) =>
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Working folder" };
                if (Directory.Exists(Clean(_folder.Text)))
                    dialog.InitialDirectory = Clean(_folder.Text);
                if (dialog.ShowDialog(this) == true)
                    _folder.Text = dialog.FolderName;
            };
            _folder.ToolTip = "Empty: the program's own folder";
            Row("Working folder", _folder, browseFolder);
            Row(null, new TextBlock
            {
                Text = "The viewer attaches from the first call. It shows code built with Thread::Insight: the program itself or any DLL it loads.",
                TextWrapping = TextWrapping.Wrap, Foreground = DialogLook.Muted,
            });

            _start.Click += (s, e) => DialogResult = true;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(_start);
            buttons.Children.Add(new Button { Content = "Cancel", MinWidth = 84, IsCancel = true });
            var bar = new Border
            {
                Child = buttons, Background = DialogLook.Bar, BorderBrush = DialogLook.Line, BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(20, 10, 20, 10),
            };
            var panel = new DockPanel();
            DockPanel.SetDock(bar, Dock.Bottom);
            panel.Children.Add(bar);
            panel.Children.Add(body);
            return panel;
        }
    }
}

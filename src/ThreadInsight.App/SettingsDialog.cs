// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ThreadInsight.Diagram;

namespace ThreadInsight.App
{
    /// <summary>
    /// The appearance previews immediately. Apply changes to the call display and library filters
    /// only on OK, because rebuilding a live tree can discard the user's selection.
    /// </summary>
    sealed class SettingsDialog : Window
    {
        public static readonly int[] Sizes = { 100, 110, 125, 150, 175, 200 };

        public sealed class Choices
        {
            public int Theme; // 0 light, 1 dark, 2 as Windows
            public double TextScale = 1;
            public bool ShowAliases, AnimateAll;
            public bool HasLibraries;
            public bool? AllLibraries; // null keeps the individual choices in the Libraries list
            public Choices Copy() => (Choices)MemberwiseClone();
        }

        readonly Choices _now;
        readonly Action<Choices> _apply;
        public Choices Result => _now.Copy();

        public SettingsDialog(Choices before, Action<Choices> apply)
        {
            _now = before.Copy();
            _apply = c =>
            {
                var dark = Theme.Dark;
                apply(c.Copy());
                if (dark != Theme.Dark)
                    DialogLook.Frame(this);
            };
            Title = "Settings";
            Width = 490;
            MaxHeight = Math.Max(280, SystemParameters.WorkArea.Height - 48);
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            DialogLook.Frame(this);
            Content = Make();
        }

        UIElement Make()
        {
            var body = new StackPanel { Margin = new Thickness(20, 14, 20, 18) };

            void Section(string text) => body.Children.Add(new TextBlock
            {
                Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, body.Children.Count == 0 ? 0 : 18, 0, 6),
            });
            void Choice(string name, string[] choices, int at, Action<int> chosen, bool preview = true)
            {
                var box = new ComboBox { Width = 186, HorizontalAlignment = HorizontalAlignment.Right };
                foreach (string c in choices)
                    box.Items.Add(c);
                box.SelectedIndex = at;
                box.SelectionChanged += (s, e) =>
                {
                    if (box.SelectedIndex < 0)
                        return;
                    chosen(box.SelectedIndex);
                    if (preview)
                        _apply(_now);
                };
                System.Windows.Automation.AutomationProperties.SetName(box, name);
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                DockPanel.SetDock(box, Dock.Right);
                row.Children.Add(box);
                row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
                body.Children.Add(row);
            }
            CheckBox Check(string text, bool on, Action<bool> chosen)
            {
                var box = new CheckBox { Content = text, IsChecked = on, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 3, 0, 3) };
                box.Click += (s, e) => chosen(box.IsChecked == true);
                return box;
            }

            Section("Appearance");
            Choice("Theme", new[] { "Light", "Dark", "As Windows" }, _now.Theme, i => _now.Theme = i);
            int percent = (int)Math.Round(_now.TextScale * 100);
            int nearest = Sizes.OrderBy(s => Math.Abs(s - percent)).First();
            Choice("Text size", Sizes.Select(s => $"{s} %").ToArray(), Array.IndexOf(Sizes, nearest), i => _now.TextScale = Sizes[i] / 100.0);

            Section("Function display");
            body.Children.Add(Check("Show function and box IDs (F17, L3, B2)", _now.ShowAliases, on => _now.ShowAliases = on));
            body.Children.Add(Check("Animate calls in every box", _now.AnimateAll, on => _now.AnimateAll = on));
            if (_now.HasLibraries)
                Choice("Libraries in this session", new[] { "Keep current selection", "Show all", "Hide all" }, 0,
                    i => _now.AllLibraries = i == 0 ? null : i == 1, false);

            var ok = new Button { Content = "OK", MinWidth = 84, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            ok.Click += (s, e) => DialogResult = true;
            var cancel = new Button { Content = "Cancel", MinWidth = 84, IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            var bar = new Border { Child = buttons, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 10, 20, 10) };
            bar.SetResourceReference(Border.BackgroundProperty, "Lv.Bar");
            bar.SetResourceReference(Border.BorderBrushProperty, "Lv.Line");
            var panel = new DockPanel();
            DockPanel.SetDock(bar, Dock.Bottom);
            panel.Children.Add(bar);
            panel.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            return panel;
        }
    }
}

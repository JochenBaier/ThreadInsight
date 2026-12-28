// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using ThreadInsight.Diagram;

namespace ThreadInsight.App
{
    /// <summary>A message, help or About in the viewer's look (Windows' message box has no dark theme).</summary>
    sealed class InfoDialog : Window
    {
        InfoDialog(string title, string text, bool warning, string? details, string? link)
        {
            Title = title;
            Width = 560;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            DialogLook.Frame(this);
            var body = new DockPanel { Margin = new Thickness(20, 16, 20, 18) };
            if (warning)
            {
                var icon = DialogLook.Icon("Warning", Theme.Brush("WarnLine"), 24);
                icon.VerticalAlignment = VerticalAlignment.Top;
                icon.Margin = new Thickness(0, 0, 14, 0);
                DockPanel.SetDock(icon, Dock.Left);
                body.Children.Add(icon);
            }
            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 19 });
            if (link != null)
            {
                var page = new Hyperlink(new Run(link)) { NavigateUri = new Uri(link), Foreground = DialogLook.Accent };
                page.RequestNavigate += (s, e) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); // the browser
                    }
                    catch (System.ComponentModel.Win32Exception) // no browser: the address can be read
                    {
                    }
                    e.Handled = true;
                };
                texts.Children.Add(new TextBlock(page) { Margin = new Thickness(0, 10, 0, 0) });
            }
            if (details != null)
            {
                texts.Children.Add(new TextBlock { Text = "Open source parts", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 6) });
                texts.Children.Add(new TextBox
                {
                    Text = details, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 200, FontSize = 12, Padding = new Thickness(6),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = DialogLook.Field, Foreground = DialogLook.Text, BorderBrush = DialogLook.FieldLine,
                });
            }
            body.Children.Add(texts);
            var ok = new Button { Content = "OK", MinWidth = 84, IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
            ok.Click += (s, e) => Close();
            var bar = new Border { Child = ok, Background = DialogLook.Bar, BorderBrush = DialogLook.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 10, 20, 10) };
            var panel = new DockPanel();
            DockPanel.SetDock(bar, Dock.Bottom);
            panel.Children.Add(bar);
            panel.Children.Add(body);
            Content = panel;
        }

        public static void Show(Window owner, string title, string text, bool warning = false, string? details = null, string? link = null) =>
            new InfoDialog(title, text, warning, details, link) { Owner = owner }.ShowDialog();
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// The look of the viewer's dialogs and panels (a Visual Studio like style in both themes): their
    /// colors through Theme (the dark one derived), small vector icons, flat buttons, a filter box, and a window kept inside
    /// the monitor it opens on.
    /// </summary>
    public static class DialogLook
    {
        // The palette's (Theme.Palette): the same as the window's.
        public static Brush Text => Theme.Brush("Text");
        public static Brush Muted => Theme.Brush("Muted");
        public static Brush Line => Theme.Brush("Line");
        public static Brush FieldLine => Theme.Brush("FieldLine");
        public static Brush Panel => Theme.Brush("Panel");
        public static Brush Bar => Theme.Brush("Bar");
        public static Brush Hover => Theme.Brush("Hover");
        public static Brush Selected => Theme.Brush("Selected");
        public static Brush SelectedIdle => Theme.Brush("SelectedIdle"); // selected, the list without the keys
        public static Brush Accent => Theme.Brush("Accent");
        public static Brush Os => Theme.Brush("Os");
        public static Brush Slow => Theme.Brush("Slow");
        public static Brush Bar1 => Theme.Brush("TimeBar");
        public static Brush SlowBar => Theme.Brush("SlowBar");
        public static Brush Now => Theme.Brush("Selected");
        public static Brush Read => Theme.Brush("Read");   // data comes in
        public static Brush Write => Theme.Brush("Write"); // data goes out
        public static Brush Connect => Theme.Brush("Connect");
        public static Brush Field => Theme.Brush("Field");

        public static readonly FontFamily Ui = new FontFamily("Segoe UI");

        /// <summary>One of the viewer's icons (AppIcon: "Source", "Copy", ...), 16 px unless said, in the text color around it unless said.</summary>
        public static AppIcon Icon(string kind, Brush? brush = null, double size = 16)
        {
            var icon = new AppIcon { Kind = kind, Size = size, VerticalAlignment = VerticalAlignment.Center };
            if (brush != null)
                icon.Foreground = brush;
            return icon;
        }

        /// <summary>A chevron as the page's rows have: > folded, v open.</summary>
        public static Path Chevron(bool open) => new Path
        {
            Data = Geometry.Parse(open ? "M0.75,0.75 L4.5,4.5 L8.25,0.75" : "M0.75,0.75 L4.5,4.5 L0.75,8.25"),
            Stroke = Muted, StrokeThickness = 1.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        };

        // A flat button: transparent, a background under the mouse, 28 px high at least (a large enough target).
        static ControlTemplate FlatTemplate(Type type)
        {
            var template = new ControlTemplate(type);
            var frame = new FrameworkElementFactory(typeof(Border), "Frame");
            frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            frame.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            frame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            frame.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            frame.SetValue(FrameworkElement.MinHeightProperty, 26.0);
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            frame.AppendChild(content);
            template.VisualTree = frame;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Hover, "Frame"));
            template.Triggers.Add(hover);
            var on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            on.Setters.Add(new Setter(Border.BackgroundProperty, Selected, "Frame"));
            on.Setters.Add(new Setter(Border.BorderBrushProperty, Accent, "Frame"));
            if (typeof(ToggleButton).IsAssignableFrom(type))
                template.Triggers.Add(on);
            var off = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            off.Setters.Add(new Setter(UIElement.OpacityProperty, 0.4));
            template.Triggers.Add(off);
            return template;
        }

        static T Flat<T>(T b, string? glyph, string? text, string tip) where T : ButtonBase
        {
            b.Template = FlatTemplate(typeof(T));
            b.Background = Brushes.Transparent;
            b.BorderBrush = Brushes.Transparent;
            b.Foreground = Text;
            b.Padding = new Thickness(text == null ? 6 : 8, 3, 8, 3);
            b.Margin = new Thickness(1, 0, 1, 0);
            b.ToolTip = tip;
            b.Focusable = true;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (glyph != null)
                row.Children.Add(Icon(glyph));
            if (text != null)
                row.Children.Add(new TextBlock { Text = text, Margin = new Thickness(glyph != null ? 6 : 0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            b.Content = row;
            AutomationName(b, text ?? tip);
            return b;
        }

        static void AutomationName(DependencyObject d, string name) => System.Windows.Automation.AutomationProperties.SetName(d, name);

        /// <summary>
        /// A list's line as the workspace's rows (one look for selection in all views): the
        /// mouse on it a light grey, selected light blue with an accent bar on its left, selected while the list has not the
        /// keys blue-grey. Its name (SelectableName): white on the accent color.
        /// </summary>
        public static Style ListItem => Theme.Cached("DialogLook.ListItem", MakeListItem); // made again for the other theme

        static Style MakeListItem()
        {
            var template = new ControlTemplate(typeof(ListBoxItem));
            var frame = new FrameworkElementFactory(typeof(Border), "Frame");
            frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var grid = new FrameworkElementFactory(typeof(Grid));
            var bar = new FrameworkElementFactory(typeof(Border), "Bar");
            bar.SetValue(FrameworkElement.WidthProperty, 4.0);
            bar.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            bar.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            grid.AppendChild(content);
            grid.AppendChild(bar);
            frame.AppendChild(grid);
            template.VisualTree = frame;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Hover, "Frame"));
            template.Triggers.Add(hover);
            var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Border.BackgroundProperty, Selected, "Frame"));
            selected.Setters.Add(new Setter(Border.BackgroundProperty, Accent, "Bar"));
            template.Triggers.Add(selected);
            var idle = new MultiTrigger();
            idle.Conditions.Add(new Condition(ListBoxItem.IsSelectedProperty, true));
            idle.Conditions.Add(new Condition(Selector.IsSelectionActiveProperty, false));
            idle.Setters.Add(new Setter(Border.BackgroundProperty, SelectedIdle, "Frame"));
            template.Triggers.Add(idle);
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Seal();
            return style;
        }

        /// <summary>A function's name in a list's line: white on the accent color while the line is selected, as in the boxes.</summary>
        public static Border SelectableName(string text, Brush brush, FontWeight weight)
        {
            static DataTrigger Selected(DependencyProperty property, Brush to)
            {
                var on = new DataTrigger
                {
                    Binding = new System.Windows.Data.Binding(nameof(ListBoxItem.IsSelected)) { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(ListBoxItem), 1) },
                    Value = true,
                };
                on.Setters.Add(new Setter(property, to));
                return on;
            }
            var name = new Style(typeof(TextBlock));
            name.Setters.Add(new Setter(TextBlock.ForegroundProperty, brush));
            name.Triggers.Add(Selected(TextBlock.ForegroundProperty, Theme.Brush("OnAccent")));
            var frame = new Style(typeof(Border));
            frame.Triggers.Add(Selected(Border.BackgroundProperty, Accent));
            return new Border
            {
                Style = frame, CornerRadius = new CornerRadius(2), Padding = new Thickness(2, 0, 2, 0), Margin = new Thickness(-2, 0, -2, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = text, Style = name, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis },
            };
        }

        /// <summary>A menu line: its icon, its text, its keys on the right; grey when it cannot be done now.</summary>
        public static MenuItem MenuLine(string text, string? keys, string? glyph, bool enabled, Action click)
        {
            // "_": a letter of a name, not the mark of a shortcut (it was left out: "my_class" read "myclass").
            var item = new MenuItem { Header = text.Replace("_", "__"), InputGestureText = keys ?? "", IsEnabled = enabled };
            if (glyph != null)
                item.Icon = Icon(glyph);
            item.Click += (s, e) => click();
            return item;
        }

        public static Button Button(string? glyph, string? text, string tip, RoutedEventHandler click)
        {
            var b = Flat(new Button(), glyph, text, tip);
            b.Click += click;
            return b;
        }

        public static ToggleButton Toggle(string? glyph, string text, string tip) => Flat(new ToggleButton(), glyph, text, tip);

        /// <summary>Expand all (two v) or collapse all (two &gt;) as an icon button, as the page's box headers.</summary>
        public static Button FoldButton(bool open, string tip, RoutedEventHandler click)
        {
            var b = Button(null, null, tip, click);
            var glyph = new Path
            {
                Data = Geometry.Parse(open ? "M1,1 L5,4.5 L9,1 M1,5.5 L5,9 L9,5.5" : "M1,1 L4.5,5 L1,9 M5.5,1 L9,5 L5.5,9"),
                Stroke = Text, StrokeThickness = 1.3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round, Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0),
            };
            b.Content = glyph;
            return b;
        }

        /// <summary>Choices side by side in one frame, one picked (a segmented control): text only, the picked one filled.</summary>
        public static (Border Frame, ToggleButton[] Buttons) Segmented((string Text, string Tip)[] choices, Action<int> picked)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var buttons = new ToggleButton[choices.Length];
            for (int i = 0; i < choices.Length; i++)
            {
                int which = i;
                var b = new ToggleButton
                {
                    Content = new TextBlock { Text = choices[i].Text, VerticalAlignment = VerticalAlignment.Center }, ToolTip = choices[i].Tip,
                    Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Foreground = Text, Padding = new Thickness(10, 2, 10, 2),
                    Template = SegmentTemplate(), IsChecked = i == 0,
                };
                AutomationName(b, choices[i].Text);
                b.Click += (s, e) =>
                {
                    for (int j = 0; j < buttons.Length; j++)
                        buttons[j].IsChecked = j == which;
                    picked(which);
                };
                buttons[i] = b;
                if (i > 0)
                    row.Children.Add(new Rectangle { Width = 1, Fill = Line });
                row.Children.Add(b);
            }
            var frame = new Border
            {
                Child = row, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Background = Field,
                VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true,
            };
            return (frame, buttons);
        }

        static ControlTemplate SegmentTemplate()
        {
            var template = new ControlTemplate(typeof(ToggleButton));
            var frame = new FrameworkElementFactory(typeof(Border), "Frame");
            frame.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            frame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            frame.SetValue(FrameworkElement.MinHeightProperty, 24.0);
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            frame.AppendChild(content);
            template.VisualTree = frame;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Hover, "Frame"));
            template.Triggers.Add(hover);
            var on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            on.Setters.Add(new Setter(Border.BackgroundProperty, Selected, "Frame"));
            on.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
            template.Triggers.Add(on);
            return template;
        }

        /// <summary>Over an empty list: "No matching results" and a button that clears the filters.</summary>
        public static StackPanel NoMatches(Action clear)
        {
            var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 0), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
            panel.Children.Add(new TextBlock { Text = "No matching results", Foreground = Muted, Margin = new Thickness(0, 0, 0, 8) });
            var button = Button("Close", "Clear filters", "Show all again: the search and the filters cleared", (s, e) => clear());
            button.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(button);
            return panel;
        }

        /// <summary>A filter box: a magnifier, a grey hint while empty.</summary>
        public static (Border Frame, TextBox Box) Filter(string hint, double width)
        {
            var box = new TextBox
            {
                BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Text, CaretBrush = Text,
                VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 3, 0, 3),
            };
            AutomationName(box, hint);
            var hintText = new TextBlock { Text = hint, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0), IsHitTestVisible = false };
            box.TextChanged += (s, e) => hintText.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var grid = new Grid();
            grid.Children.Add(hintText);
            grid.Children.Add(box);
            var row = new DockPanel();
            var glass = Icon("Search", Muted, 14);
            glass.Margin = new Thickness(7, 0, 3, 0);
            DockPanel.SetDock(glass, Dock.Left);
            row.Children.Add(glass);
            row.Children.Add(grid);
            var frame = new Border
            {
                Child = row, Width = width, Background = Field, BorderBrush = FieldLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0),
            };
            box.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape && box.Text.Length > 0)
                {
                    box.Text = "";
                    e.Handled = true;
                }
            };
            return (frame, box);
        }

        /// <summary>A thin vertical line between groups of buttons.</summary>
        public static Rectangle Separator() => new Rectangle { Width = 1, Height = 18, Fill = Line, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };

        /// <summary>A window in the viewer's look: its colors and font, its title bar dark in the dark theme.</summary>
        public static void Frame(Window window)
        {
            window.Background = Panel;
            window.Foreground = Text;
            window.FontFamily = Ui;
            window.FontSize = 13;
            window.UseLayoutRounding = true;
            void TitleBar()
            {
                int dark = Theme.Dark ? 1 : 0;
                var handle = new WindowInteropHelper(window).Handle;
                if (handle != IntPtr.Zero)
                    DwmSetWindowAttribute(handle, 20 /* immersive dark mode; not on old Windows 10: ignored */, ref dark, 4);
            }
            window.SourceInitialized += (s, e) => TitleBar();
            TitleBar();
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>The window as its owner's dialogs: centered on the owner, inside the work area of the monitor the owner is on
        /// (the before/after main window opened partly off the screen).</summary>
        /// <param name="at">Where it goes instead of centered (its top left, from the owner's rectangle); kept inside too.</param>
        public static void KeepOnScreen(Window window, Func<Rect, Point>? at = null)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.SourceInitialized += (s, e) => Fit(window, at);
        }

        static void Fit(Window window, Func<Rect, Point>? at)
        {
            var anchor = window.Owner ?? window;
            var handle = new WindowInteropHelper(anchor).Handle;
            if (handle == IntPtr.Zero)
                handle = new WindowInteropHelper(window).Handle;
            var monitor = MonitorFromWindow(handle, 2 /* nearest */);
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
                return;
            var source = PresentationSource.FromVisual(window);
            var fromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var topLeft = fromDevice.Transform(new Point(info.Work.Left, info.Work.Top));
            var bottomRight = fromDevice.Transform(new Point(info.Work.Right, info.Work.Bottom));
            var work = new Rect(topLeft, bottomRight);
            const double margin = 16;
            window.Width = Math.Min(window.Width, work.Width - 2 * margin);
            window.Height = Math.Min(window.Height, work.Height - 2 * margin);
            double left, top;
            if (window.Owner is Window owner && owner.WindowState != WindowState.Minimized)
            {
                var ownerRect = owner.WindowState == WindowState.Maximized ? work : new Rect(owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
                var place = at?.Invoke(ownerRect) ?? new Point(ownerRect.Left + (ownerRect.Width - window.Width) / 2, ownerRect.Top + (ownerRect.Height - window.Height) / 2);
                left = place.X;
                top = place.Y;
            }
            else
            {
                left = work.Left + (work.Width - window.Width) / 2;
                top = work.Top + (work.Height - window.Height) / 2;
            }
            window.Left = Math.Max(work.Left + margin, Math.Min(left, work.Right - margin - window.Width));
            window.Top = Math.Max(work.Top + margin, Math.Min(top, work.Bottom - margin - window.Height));
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Win32Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct MonitorInfo
        {
            public int Size;
            public Win32Rect Monitor;
            public Win32Rect Work;
            public uint Flags;
        }

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    }
}

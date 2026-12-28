// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ThreadInsight.Diagram;

namespace ThreadInsight.App
{
    /// <summary>
    /// Help > Workspace guide: a picture of the viewer with its regions numbered, a short line for each beside it. The pictures
    /// (one a theme): guide\Make-GuidePictures.ps1; when they are made anew, check the places below against them, then run
    /// guide\Make-NumberedPicture.ps1 (docs\images\guide.png, the same picture for GUIDE.md).
    /// </summary>
    sealed class GuideDialog : Window
    {
        const double PictureWidth = 2534, PictureHeight = 1460; // pixels: the places are in them, each with the middle of its number (where it covers no text)

        static readonly (Rect Place, Point Number, string Title, string Text)[] s_regions =
        {
            (new Rect(162, 54, 778, 182), new Point(162, 190), "Process", "Start a program, or choose one and attach. Auto attach takes the next one that starts."),
            (new Rect(958, 54, 966, 182), new Point(954, 190), "Function", "What you can do with the selected row. A double-click gives it its own box."),
            (new Rect(1940, 54, 530, 182), new Point(1936, 190), "Workspace", "Open or fold all, show files and sockets (I/O), or what ran before and after main."),
            (new Rect(6, 260, 630, 878), new Point(330, 262), "Threads", "What each does now, and its calls per second. Click one to go to its box. The eye shows or hides the box (light blue: shown)."),
            (new Rect(6, 1160, 630, 244), new Point(330, 1160), "Libraries", "Hidden at first. Check one to see its functions."),
            (new Rect(1812, 326, 690, 60), new Point(1808, 356), "Search", "Finds functions in all threads."),
            (new Rect(682, 414, 1520, 46), new Point(666, 437), "Box", "All threads that start in the same function. Drag it to move it."),
            (new Rect(690, 500, 600, 522), new Point(688, 800), "Calls", "In the order your program makes them. A purple arrow is a loop."),
            (new Rect(1690, 462, 280, 560), new Point(1690, 760), "Counts", "Calls below a row, and of the row itself. Blue: being called now."),
            (new Rect(1978, 538, 186, 42), new Point(2072, 582), "Time", "A thread is here now, for this long. Amber: longer than usual. Red: stuck."),
            (new Rect(1064, 1204, 362, 40), new Point(1449, 1224), "Link", "The thread that ended this wait, or is woken here. Click to go there."),
        };

        static Brush Mark => Theme.Brush("WarnLine"); // not the viewer's blue, which the picture has for what is selected

        internal GuideDialog(Window owner)
        {
            Owner = owner;
            Title = "Workspace guide";
            Width = Math.Min(1420, SystemParameters.WorkArea.Width * 0.96);
            Height = Math.Min(730, SystemParameters.WorkArea.Height * 0.94);
            MinWidth = 760;
            MinHeight = 420;
            ShowInTaskbar = false;
            DialogLook.Frame(this);
            DialogLook.KeepOnScreen(this);

            var picture = new Canvas { Width = PictureWidth, Height = PictureHeight };
            var image = new Image
            {
                Width = PictureWidth, Height = PictureHeight, Stretch = Stretch.Fill,
                Source = new BitmapImage(new Uri($"pack://application:,,,/ThreadInsight;component/guide/workspace-{(Theme.Dark ? "dark" : "light")}.png")),
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            picture.Children.Add(image);
            var texts = new StackPanel { Margin = new Thickness(18, 0, 4, 0) };
            for (int i = 0; i < s_regions.Length; i++)
            {
                var (place, at, title, text) = s_regions[i];
                var frame = new Rectangle { Width = place.Width, Height = place.Height, Stroke = Mark, StrokeThickness = 4, RadiusX = 8, RadiusY = 8 };
                Canvas.SetLeft(frame, place.X);
                Canvas.SetTop(frame, place.Y);
                picture.Children.Add(frame);
                var number = Number(i + 1, 46);
                Canvas.SetLeft(number, at.X - 23);
                Canvas.SetTop(number, at.Y - 23);
                Panel.SetZIndex(number, 1);
                picture.Children.Add(number);

                var line = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
                var badge = Number(i + 1, 20);
                badge.VerticalAlignment = VerticalAlignment.Top;
                badge.Margin = new Thickness(0, 0, 9, 0);
                DockPanel.SetDock(badge, Dock.Left);
                line.Children.Add(badge);
                var words = new StackPanel();
                words.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
                words.Children.Add(new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = DialogLook.Muted });
                line.Children.Add(words);
                texts.Children.Add(line);
            }

            var body = new Grid { Margin = new Thickness(18, 16, 12, 14) };
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
            body.Children.Add(new Viewbox { VerticalAlignment = VerticalAlignment.Top, Child = new Border { Child = picture, BorderBrush = DialogLook.FieldLine, BorderThickness = new Thickness(2) } });
            var scroll = new ScrollViewer { Content = texts, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetColumn(scroll, 1);
            body.Children.Add(scroll);

            var ok = new Button { Content = "OK", MinWidth = 84, IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
            ok.Click += (s, e) => Close();
            var bar = new Border { Child = ok, Background = DialogLook.Bar, BorderBrush = DialogLook.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 10, 20, 10) };
            var panel = new DockPanel();
            DockPanel.SetDock(bar, Dock.Bottom);
            panel.Children.Add(bar);
            panel.Children.Add(body);
            Content = panel;
        }

        static Grid Number(int n, double size)
        {
            var g = new Grid { Width = size, Height = size };
            g.Children.Add(new Ellipse { Fill = Mark });
            g.Children.Add(new TextBlock
            {
                Text = n.ToString(), FontSize = size * 0.6, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
            return g;
        }

        public static void Show(Window owner) => new GuideDialog(owner).ShowDialog();
    }
}

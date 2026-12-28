// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Windows;

namespace ThreadInsight.App
{
    // Light or dark, as Visual Studio's (the extension passes --theme dark when VS is dark; Settings).
    public partial class MainWindow
    {
        public bool Dark { get; private set; }

        /// <summary>Windows' setting for applications (Settings > Personalization > Colors).</summary>
        static bool WindowsIsDark() =>
            Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int light && light == 0;

        // "As Windows": changed there, here too.
        void FollowWindowsTheme()
        {
            Microsoft.Win32.UserPreferenceChangedEventHandler changed = (s, e) =>
            {
                if (e.Category == Microsoft.Win32.UserPreferenceCategory.General)
                    Dispatcher.BeginInvoke(new System.Action(() =>
                    {
                        if (ViewerSettings.ThemeOfWindows && _options.Theme == null && WindowsIsDark() != Dark)
                            SetTheme(!Dark);
                    }));
            };
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += changed;
            Closed += (s, e) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= changed; // static: it would keep the window
        }

        // The ribbon's own brushes that are the viewer's colors: a flat, quiet bar; blue only for what is on.
        static readonly (string Part, string Color)[] RibbonColors =
        {
            ("RibbonWindow.Background", "Bg"), ("RibbonWindow.TitleBackground", "Bg"), ("RibbonWindow.TitleForeground", "Text"),
            ("Ribbon.Background", "Bg"), ("RibbonTabControl.Background", "Bg"), ("RibbonTabControl.TabsGrid.Background", "Bg"),
            ("RibbonTabControl.TabsGrid.Foreground", "Text"), ("RibbonTabControl.Foreground", "Text"),
            ("RibbonTabControl.Content.Background", "Bar"), ("RibbonTabControl.Content.Border", "RibbonEdge"), ("RibbonTabControl.Content.Foreground", "Text"),
            ("RibbonTabItem.Foreground", "Muted"), ("RibbonTabItem.Selected.Foreground", "Text"), ("RibbonTabItem.MouseOver.Foreground", "Text"),
            ("RibbonTabItem.Selected.MouseOver.Foreground", "Text"), ("RibbonGroupBox.Header.Foreground", "Muted"), ("GroupSeparator.Background", "Line"),
            ("Separator.Background", "Line"), ("Separator.Border", "Line"), ("LabelText", "Text"),
            ("Button.MouseOver.Background", "Hover"), ("Button.MouseOver.Border", "Hover"), ("Button.Pressed.Background", "SelectedIdle"), ("Button.Pressed.Border", "SelectedIdle"),
            ("ToggleButton.Checked.Background", "ToggleOn"), ("ToggleButton.Checked.Border", "Accent"),
            ("ToggleButton.CheckedMouseOver.Background", "ToggleOnHover"), ("ToggleButton.CheckedMouseOver.Border", "Accent"),
            ("DropDown.Background", "Panel"), ("DropDown.Border", "FieldLine"), ("MenuItem.Background", "Panel"), ("GalleryItem.MouseOver", "Hover"), ("GalleryItem.Selected", "Selected"),
            ("GalleryItem.Pressed", "Selected"), ("TextBox.Background", "Field"), ("TextBox.Border", "FieldLine"), ("TextBox.MouseOver.Background", "Field"),
            ("TextBox.MouseOver.Border", "HoverLine"), ("TextBox.Focus.Background", "Field"), ("TextBox.Focus.Border", "Accent"), ("Control.Border", "FieldLine"), ("ExtremeHighlight", "Field"),
            ("ScreenTip.Background", "Panel"), ("ScreenTip.Border", "FieldLine"),
            ("WindowCommands.CaptionButton.Foreground", "Text"), ("WindowCommands.CaptionButton.MouseOver.Background", "Hover"),
            ("WindowCommands.CaptionButton.Pressed.Background", "SelectedIdle"), ("Images.RibbonDisplayOptions", "Text"),
        };

        void SetTheme(bool dark)
        {
            Dark = dark;
            ThemeButton.ToolTip = dark ? "Switch to the light theme" : "Switch to the dark theme";
            // The ribbon's own colors (its light or dark theme), and the viewer's where they are to be the same.
            ControlzEx.Theming.ThemeManager.Current.ChangeTheme(Application.Current, dark ? "Dark.Blue" : "Light.Blue");
            Diagram.Theme.Dark = dark; // the pages' own drawing
            foreach (string name in Diagram.Theme.Palette.Keys)
                Application.Current.Resources["Lv." + name] = Diagram.Theme.Brush(name); // the application's: the dialogs and menus too
            foreach (var (part, color) in RibbonColors)
                Application.Current.Resources["Fluent.Ribbon.Brushes." + part] = Diagram.Theme.Brush(color);
            Stacks.InvalidateVisual();
            Overview.InvalidateVisual();
            Lanes.InvalidateVisual();
            if (_last != null)
                ShowStory(_last.Story);
            RestyleDialogs();
        }
    }
}

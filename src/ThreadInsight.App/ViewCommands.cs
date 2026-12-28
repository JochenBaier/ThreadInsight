// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Windows.Input;

namespace ThreadInsight.App
{
    /// <summary>
    /// The window's commands: the main toolbar, the keys and the menus run the same code, and are
    /// grey together when it cannot be done (CanExecute: the selected row, the history).
    /// </summary>
    public static class ViewCommands
    {
        public static readonly RoutedUICommand Back = new RoutedUICommand("Back", nameof(Back), typeof(ViewCommands));
        public static readonly RoutedUICommand Forward = new RoutedUICommand("Forward", nameof(Forward), typeof(ViewCommands));
        public static readonly RoutedUICommand GoToSource = new RoutedUICommand("Go to source", nameof(GoToSource), typeof(ViewCommands),
            new InputGestureCollection { new KeyGesture(Key.F12) });
        public static readonly RoutedUICommand OwnBox = new RoutedUICommand("Own box", nameof(OwnBox), typeof(ViewCommands));
        public static readonly RoutedUICommand Copy = new RoutedUICommand("Copy", nameof(Copy), typeof(ViewCommands));
        public static readonly RoutedUICommand HideFunction = new RoutedUICommand("Hide function everywhere", nameof(HideFunction), typeof(ViewCommands));
        public static readonly RoutedUICommand RestoreHidden = new RoutedUICommand("Restore hidden functions", nameof(RestoreHidden), typeof(ViewCommands));
        // The selected row's tree.
        public static readonly RoutedUICommand Expand = new RoutedUICommand("Expand", nameof(Expand), typeof(ViewCommands));
        public static readonly RoutedUICommand Collapse = new RoutedUICommand("Collapse", nameof(Collapse), typeof(ViewCommands));
        public static readonly RoutedUICommand ExpandAll = new RoutedUICommand("Expand all below", nameof(ExpandAll), typeof(ViewCommands));
        public static readonly RoutedUICommand CollapseAll = new RoutedUICommand("Collapse all below", nameof(CollapseAll), typeof(ViewCommands));
    }
}

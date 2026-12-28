// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// The pages' colors in the light or the dark theme. Each color is written once, as it looks in
    /// the light theme; in the dark one it is derived by a rule: light backgrounds become dark ones,
    /// dark text and greys become light, colored marks (waits, links, the trail) keep their hue and
    /// get lighter where they were dark, so they stay readable on a dark background.
    /// </summary>
    public static class Theme
    {
        static bool _dark;
        static readonly Dictionary<string, object>[] Cache = { new Dictionary<string, object>(), new Dictionary<string, object>() };

        /// <summary>The dark theme (as Visual Studio's dark one).</summary>
        public static bool Dark
        {
            get => _dark;
            set
            {
                if (_dark == value)
                    return;
                _dark = value;
                Changed?.Invoke();
            }
        }

        public static event Action? Changed;

        /// <summary>A brush or pen made once per theme.</summary>
        public static T Cached<T>(string key, Func<T> make) where T : class
        {
            var cache = Cache[_dark ? 1 : 0];
            if (!cache.TryGetValue(key, out var value))
                cache[key] = value = make();
            return (T)value;
        }

        /// <summary>
        /// The colors of the viewer's surfaces, texts and states, light and dark: one list for the window, its dialogs and menus
        /// (the application's resources Lv.*) and for what is drawn here (Theme.Brush). Light surfaces share a white base. Keep separate keys
        /// so that dark windows retain their different surface levels.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, (string Light, string Dark)> Palette = new Dictionary<string, (string, string)>
        {
            ["Bg"] = ("#FFFFFF", "#1C1D20"),
            ["Bar"] = ("#FFFFFF", "#26272B"),          // the panels' title bars, the status bar
            ["Panel"] = ("#FFFFFF", "#212226"),
            ["Page"] = ("#FFFFFF", "#1B1C1F"),         // the workspace (white)
            ["Field"] = ("#FFFFFF", "#2B2C31"),
            ["Line"] = ("#E5EAF0", "#383A40"),         // between surfaces
            ["RibbonEdge"] = ("#FFFFFF", "#383A40"),   // only the dark ribbon has an outer frame
            ["ToggleOn"] = ("#CDE6FF", "#164E7D"),
            ["ToggleOnHover"] = ("#B6D9FC", "#205F96"),
            ["EndpointHeader"] = ("#105984B5", "#197EA5D8"),
            ["FieldLine"] = ("#C4C9D2", "#4A4D55"),    // around fields, buttons, boxes
            ["ScrollThumb"] = ("#C3C8D0", "#54575F"),
            ["Text"] = ("#202124", "#EDEEF0"),
            ["Muted"] = ("#565C66", "#B1B5BD"),
            ["Hover"] = ("#F0F7FF", "#33353B"),
            ["Selected"] = ("#E3F0FF", "#173E63"),
            ["SelectedIdle"] = ("#EDF4FB", "#373B43"), // selected, the keys elsewhere
            ["ShownThread"] = ("#F0F7FF", "#1D3B56"),  // in the thread list: its box is in the workspace (light: as HeaderHover)
            ["Accent"] = ("#0078D4", "#5CB0FF"),
            ["Stop"] = ("#C42B1C", "#FF7B6F"),          // Detach: a red square
            ["Play"] = ("#11910D", "#73D86F"),          // Attach and Auto attach: a green triangle
            ["OnAccent"] = ("#FFFFFF", "#0B1A2A"),
            ["Header"] = ("#FFFFFF", "#2A2C31"),       // a box's header
            ["HeaderHover"] = ("#F0F7FF", "#34373D"),
            ["HoverLine"] = ("#78AEE0", "#7D8492"),    // around what the mouse is on, here and in the other view
            // The states.
            ["Live"] = ("#107C10", "#6CCB5F"),
            ["Waiting"] = ("#005FB8", "#5CB0FF"),
            ["Frozen"] = ("#6B4FBB", "#B4A0FF"),
            ["Idle"] = ("#6E747E", "#9BA0A9"),
            ["Ended"] = ("#A4262C", "#FF99A4"),
            ["BadBg"] = ("#FDEDED", "#3A2224"),
            ["BadLine"] = ("#C62828", "#C62828"),
            ["BadText"] = ("#A61B1B", "#FFB4B4"),
            ["WarnBg"] = ("#FFF6E5", "#3A3020"),
            ["WarnLine"] = ("#C77700", "#C77700"),
            ["WarnText"] = ("#5A3A00", "#F3D49B"),
            // I/O, subdued: data in, data out, a connection.
            ["Read"] = ("#3A6E9E", "#8DB9E2"),
            ["Write"] = ("#96622F", "#DDAE7C"),
            ["Connect"] = ("#6A5E9B", "#B8ABE6"),
            // Before and after main: long, a wait or file access.
            ["Slow"] = ("#A85400", "#F0A95C"),
            ["SlowBar"] = ("#DFA052", "#B87A33"),
            ["TimeBar"] = ("#9DB9D8", "#4C6C8F"),
            ["Os"] = ("#1E7B4B", "#7CCBA0"),
            // Replay (hidden).
            ["Record"] = ("#D13438", "#F1707B"),
            ["ReplayBg"] = ("#F3F0FB", "#2B2838"),
            ["ReplayLine"] = ("#8E7CC3", "#6F5FA8"),
            ["ReplayText"] = ("#2B2350", "#D9D2F5"),
        };

        /// <summary>A color of the palette in the theme now.</summary>
        public static Color Color(string name)
        {
            var (light, dark) = Palette[name];
            return (Color)ColorConverter.ConvertFromString(_dark ? dark : light);
        }

        public static Brush Brush(string name) => Cached("Palette." + name, () =>
        {
            var b = new SolidColorBrush(Color(name));
            b.Freeze();
            return (Brush)b;
        });

        public static Pen Pen(string name, double thickness) => Cached("Palette." + name + "|" + thickness, () =>
        {
            var p = new Pen(Brush(name), thickness);
            p.Freeze();
            return p;
        });

        /// <summary>A color as written for the light theme, in the theme now.</summary>
        public static Color C(byte r, byte g, byte b) => Adapt(System.Windows.Media.Color.FromRgb(r, g, b));

        public static Color C(byte a, byte r, byte g, byte b) => Adapt(System.Windows.Media.Color.FromArgb(a, r, g, b));

        /// <summary>White in the light theme (a box, a popup): the panel color in the dark one.</summary>
        public static Brush White => Brush("Panel");

        public static Color Adapt(Color c)
        {
            if (!_dark)
                return c;
            ToHsl(c, out double h, out double s, out double l);
            if (l > 0.85)
            {
                // A background or a light fill: dark, its hue kept a little.
                l = 0.11 + (1 - l) * 0.9;
                s *= 0.5;
            }
            else if (s < 0.3)
                // A grey: a light line stays a line (dark), secondary text (mid greys) stays readable, dark text gets light.
                l = l > 0.78 ? Math.Max(0.25, 1 - l) : l >= 0.4 ? 0.6 + (l - 0.4) * 0.25 : Math.Min(0.9, 1 - l);
            else if (l < 0.6)
                l = Math.Max(0.6, Math.Min(0.78, 1 - l * 0.6)); // a dark colored mark (text, a pen): lighter, its hue kept
            return FromHsl(c.A, h, s, l);
        }

        static void ToHsl(Color c, out double h, out double s, out double l)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            l = (max + min) / 2;
            if (max == min)
            {
                h = s = 0;
                return;
            }
            double d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
            h /= 6;
        }

        static Color FromHsl(byte a, double h, double s, double l)
        {
            double Hue(double p, double q, double t)
            {
                if (t < 0) t += 1;
                if (t > 1) t -= 1;
                return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < 1 / 2.0 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
            }
            double r, g, b;
            if (s == 0)
                r = g = b = l;
            else
            {
                double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
                r = Hue(p, q, h + 1 / 3.0);
                g = Hue(p, q, h);
                b = Hue(p, q, h - 1 / 3.0);
            }
            return System.Windows.Media.Color.FromArgb(a, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
        }
    }
}

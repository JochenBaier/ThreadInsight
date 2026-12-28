// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// The one look of every fold control: "&gt;" for folded and for folding, "v" for open and for
    /// opening. A row or a branch shows its state (&gt; folded, v open); a button shows what it does (v opens, &gt; folds),
    /// doubled for all levels at once. Drawn as lines (a font's "v" and "&gt;" differ in size and weight).
    /// </summary>
    public static class FoldGlyph
    {
        // A tree view's items with > (folded) and v (open) instead of WPF's triangles. Selection as the system draws it.
        const string ItemTemplate = @"
<ControlTemplate TargetType='TreeViewItem' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Grid>
    <Grid.ColumnDefinitions><ColumnDefinition Width='16' /><ColumnDefinition Width='*' /></Grid.ColumnDefinitions>
    <Grid.RowDefinitions><RowDefinition Height='Auto' /><RowDefinition /></Grid.RowDefinitions>
    <ToggleButton x:Name='Expander' Focusable='False' ClickMode='Press' VerticalAlignment='Top' Margin='0,2,0,0'
                  IsChecked='{Binding IsExpanded, RelativeSource={RelativeSource TemplatedParent}}'>
      <ToggleButton.Template>
        <ControlTemplate TargetType='ToggleButton'>
          <Border Background='Transparent' Width='16' Height='16'>
            <Path x:Name='Arrow' Data='M6,4 L9.5,7.5 L6,11' Stroke='{Binding Foreground, RelativeSource={RelativeSource AncestorType=TreeViewItem}}' Opacity='0.65'
                  StrokeThickness='1.4' StrokeStartLineCap='Round' StrokeEndLineCap='Round' StrokeLineJoin='Round' />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsChecked' Value='True'><Setter TargetName='Arrow' Property='Data' Value='M4.5,6 L8,9.5 L11.5,6' /></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </ToggleButton.Template>
    </ToggleButton>
    <Border x:Name='Bd' Grid.Column='1' Background='{TemplateBinding Background}' Padding='{TemplateBinding Padding}'>
      <ContentPresenter x:Name='PART_Header' ContentSource='Header' />
    </Border>
    <ItemsPresenter x:Name='ItemsHost' Grid.Row='1' Grid.Column='1' />
  </Grid>
  <ControlTemplate.Triggers>
    <Trigger Property='IsExpanded' Value='False'><Setter TargetName='ItemsHost' Property='Visibility' Value='Collapsed' /></Trigger>
    <Trigger Property='HasItems' Value='False'><Setter TargetName='Expander' Property='Visibility' Value='Hidden' /></Trigger>
    <Trigger Property='IsSelected' Value='True'>
      <Setter TargetName='Bd' Property='Background' Value='{DynamicResource {x:Static SystemColors.HighlightBrushKey}}' />
      <Setter Property='Foreground' Value='{DynamicResource {x:Static SystemColors.HighlightTextBrushKey}}' />
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";

        static ControlTemplate? _itemTemplate;

        /// <summary>The tree's items (also those added later) fold with &gt; and v, as the page's rows.</summary>
        public static void UseChevrons(TreeView tree)
        {
            _itemTemplate ??= (ControlTemplate)XamlReader.Parse(ItemTemplate);
            var style = new Style(typeof(TreeViewItem));
            style.Setters.Add(new Setter(Control.TemplateProperty, _itemTemplate));
            tree.Resources[typeof(TreeViewItem)] = style;
        }

        /// <summary>Its width for a glyph of the given size (doubled: two of them).</summary>
        public static double Width(double size, bool doubled = false) => doubled ? size * 1.55 : size;

        /// <summary>A chevron in the middle of the area: open (v) or folded (&gt;), one or two of them.</summary>
        /// <param name="even">v as high as &gt; (a steeper v, as wide as the size; the box headers, the v
        /// looked lower than the &gt; next to it).</param>
        public static void Draw(DrawingContext dc, Rect area, bool open, Brush brush, double size = 9, bool doubled = false, double thickness = 1.5, bool even = false)
        {
            var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            pen.Freeze();
            double cx = area.X + area.Width / 2, cy = area.Y + area.Height / 2, h = size / 2;
            double step = doubled ? size * 0.55 : 0;
            for (int i = 0; i < (doubled ? 2 : 1); i++)
            {
                double shift = doubled ? (i == 0 ? -step / 2 : step / 2) : 0;
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    if (even && !doubled)
                    {
                        // The same height for both, 0.75 of the size: v as wide as the size, > 0.375 of it.
                        double e = h * 0.75;
                        if (open)
                        {
                            c.BeginFigure(new Point(cx - h * 1.05, cy - e), false, false);
                            c.LineTo(new Point(cx, cy + e), true, true);
                            c.LineTo(new Point(cx + h * 1.05, cy - e), true, true);
                        }
                        else
                        {
                            double x = cx - e / 2;
                            c.BeginFigure(new Point(x, cy - e), false, false);
                            c.LineTo(new Point(x + e, cy), true, true);
                            c.LineTo(new Point(x, cy + e), true, true);
                        }
                    }
                    else if (open)
                    {
                        // v: two of them one under the other.
                        double y = cy + shift - h / 2;
                        c.BeginFigure(new Point(cx - h, y), false, false);
                        c.LineTo(new Point(cx, y + h), true, true);
                        c.LineTo(new Point(cx + h, y), true, true);
                    }
                    else
                    {
                        // >: two of them side by side.
                        double x = cx + shift - h / 2;
                        c.BeginFigure(new Point(x, cy - h), false, false);
                        c.LineTo(new Point(x + h, cy), true, true);
                        c.LineTo(new Point(x, cy + h), true, true);
                    }
                }
                g.Freeze();
                dc.DrawGeometry(null, pen, g);
            }
        }
    }
}

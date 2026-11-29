using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace SmartCut.App;

/// <summary>Small helpers for building the pages in code.</summary>
internal static class Ui
{
    public static readonly FontFamily Font = new("Microsoft YaHei UI, Segoe UI");

    public static readonly FontFamily Mono = new("Consolas, Microsoft YaHei UI");

    /// <summary>A labelled row: the label in a fixed column on the left, the content filling the rest.</summary>
    public static Control Row(string label, Control content, double labelWidth = 92)
    {
        var name = new TextBlock
        {
            Text = label,
            Width = labelWidth,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new DockPanel { Margin = new Thickness(0, 4) };
        DockPanel.SetDock(name, Dock.Left);
        row.Children.Add(name);
        row.Children.Add(content);
        return row;
    }

    public static StackPanel Horizontal(params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (Control child in children)
        {
            panel.Children.Add(child);
        }
        return panel;
    }

    /// <summary>Grey explanatory text under a field.</summary>
    public static TextBlock Hint(string text) => new()
    {
        Text = text,
        Opacity = 0.65,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
    };

    public static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontSize = 15,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(0, 10, 0, 2),
    };
}

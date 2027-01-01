using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using D = System.Drawing;
namespace Nexus;

public record TrayRepo(string Name, string Status, string Color, Action Open, Action Terminal, Action Pull);

public static class TrayIcon
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    public static D.Icon Make(bool attention)
    {
        using var bmp = new D.Bitmap(32, 32);
        using (var g = D.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = D.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(new D.SolidBrush(D.Color.FromArgb(145, 168, 255)), 1, 1, 30, 30);
            using var pen = new D.Pen(D.Color.FromArgb(11, 13, 18), 4);
            g.DrawLines(pen, new[] { new D.Point(11, 23), new D.Point(11, 9), new D.Point(21, 23), new D.Point(21, 9) });
            if (attention) g.FillEllipse(new D.SolidBrush(D.Color.FromArgb(224, 126, 120)), 19, 19, 13, 13);
        }
        var h = bmp.GetHicon();
        var icon = (D.Icon)D.Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }
}

public class TrayFlyout : Window
{
    bool closing;
    public TrayFlyout(IReadOnlyList<TrayRepo> repos, Action openApp, Action fetchAll, Action clone, Action exit)
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ShowInTaskbar = false; Topmost = true; Width = 340; SizeToContent = SizeToContent.Height;
        var root = new StackPanel();
        root.Children.Add(Text("NEXUS", 20, "#91A8FF"));
        root.Children.Add(Text(repos.Count == 0
            ? Localization.T("Усе чисто й синхронізовано")
            : Localization.T("Потребують уваги: {0}", repos.Count), 12, "#7F8998"));
        var list = new StackPanel { Margin = new Thickness(0, 10, 0, 10) };
        foreach (var r in repos)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(buttons, Dock.Right);
            buttons.Children.Add(Btn("Отримати", r.Pull));
            buttons.Children.Add(Btn("Термінал", r.Terminal));
            row.Children.Add(buttons);
            var name = new StackPanel { Cursor = System.Windows.Input.Cursors.Hand };
            name.Children.Add(Text(r.Name, 13, "#F2EFF9"));
            name.Children.Add(Text(r.Status, 11, r.Color));
            name.MouseLeftButtonUp += (_, _) => Go(r.Open);
            row.Children.Add(name);
            list.Children.Add(row);
        }
        root.Children.Add(new ScrollViewer { MaxHeight = 300, Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var bottom = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        bottom.Children.Add(Btn("Відкрити NEXUS", openApp, true));
        bottom.Children.Add(Btn("Перевірити всі", fetchAll));
        bottom.Children.Add(Btn("Клонувати з GitHub", clone));
        bottom.Children.Add(Btn("Вийти", exit));
        root.Children.Add(bottom);
        Content = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(14), Background = B("#171C26"), BorderBrush = B("#293140"), BorderThickness = new Thickness(1), Child = root };
        Localization.Apply(this);
        Opacity = 0;
        Loaded += (_, _) =>
        {
            var a = SystemParameters.WorkArea;
            Left = a.Right - ActualWidth - 10;
            Top = a.Bottom - ActualHeight - 10;
            Activate();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.Ms(180)));
        };
        Deactivated += (_, _) => { if (!closing) Close(); };
        Closing += (_, _) => closing = true;
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); };
    }
    void Go(Action a) { if (!closing) Close(); a(); }
    Button Btn(string text, Action a, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(2), FontSize = 11, Padding = new Thickness(8, 7, 8, 7) };
        if (primary) b.Style = (Style)Application.Current.Resources["Primary"];
        b.Click += (_, _) => Go(a);
        return b;
    }
    static Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
    static TextBlock Text(string t, double size, string color) => new() { Text = t, FontSize = size, Foreground = B(color), TextTrimming = TextTrimming.CharacterEllipsis };
}

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
namespace Nexus;

public partial class MainWindow
{
    /// <summary>Short in-window message. Text must already be translated.</summary>
    void Toast(string text, bool ok)
    {
        var card = new Border
        {
            Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(3, 1, 1, 1),
            Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, ok ? "Accent" : "PanelBorder");
        if (!ok) card.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0x8F, 0x86));
        while (Toasts.Children.Count >= 3) Toasts.Children.RemoveAt(0);
        Toasts.Children.Add(card);
        Motion.Enter(card, 24, 0);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ok ? 3 : 6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var fade = new DoubleAnimation(0, Motion.Ms(180));
            fade.Completed += (_, _) => Toasts.Children.Remove(card);
            card.BeginAnimation(OpacityProperty, fade);
        };
        timer.Start();
    }
}

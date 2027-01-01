using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
namespace Nexus;

public class Universe : Border
{
    readonly Canvas canvas = new();
    readonly ScaleTransform zoom = new(1, 1);
    readonly TranslateTransform pan = new();
    Point? drag;
    string layout = "";
    double outer = 190;
    public bool AnimationsEnabled { get; set; } = true;
    public event Action<double>? Zoomed;
    void Fit()
    {
        if (ActualWidth == 0 || ActualHeight == 0) return;
        zoom.ScaleX = zoom.ScaleY = Math.Clamp(Math.Min(ActualWidth, ActualHeight) / (2 * (outer + 75)), .35, 1.2);
        pan.X = ActualWidth / 2; pan.Y = ActualHeight / 2;
        Zoomed?.Invoke(zoom.ScaleX);
    }
    public event Action<Repo>? Picked;

    public Universe()
    {
        Background = Brushes.Transparent; ClipToBounds = true;
        canvas.RenderTransform = new TransformGroup { Children = { zoom, pan } };
        Child = canvas;
        SizeChanged += (_, _) => Fit();
        MouseWheel += (_, e) =>
        {
            var to = Math.Clamp(zoom.ScaleX * (e.Delta > 0 ? 1.15 : 1 / 1.15), .3, 2.2);
            var at = e.GetPosition(this); var k = to / zoom.ScaleX;
            pan.X = at.X - (at.X - pan.X) * k; pan.Y = at.Y - (at.Y - pan.Y) * k;
            zoom.ScaleX = zoom.ScaleY = to;
            Zoomed?.Invoke(to);
        };
        MouseLeftButtonDown += (_, e) => { drag = e.GetPosition(this); CaptureMouse(); };
        MouseMove += (_, e) => { if (drag is { } d) { var p = e.GetPosition(this); pan.X += p.X - d.X; pan.Y += p.Y - d.Y; drag = p; } };
        MouseLeftButtonUp += (_, _) => { drag = null; ReleaseMouseCapture(); };
    }

    static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    static SolidColorBrush Paint(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
    void Circle(Point c, double r, Brush? fill, Brush? stroke = null, double width = 1, UIElementCollection? into = null)
    {
        var e = new Ellipse { Width = r * 2, Height = r * 2, Fill = fill, Stroke = stroke, StrokeThickness = width, IsHitTestVisible = false };
        Canvas.SetLeft(e, c.X - r); Canvas.SetTop(e, c.Y - r);
        (into ?? canvas.Children).Add(e);
    }
    static void Text(Canvas into, string text, double x, double y, string color, double size = 13)
    {
        var t = new TextBlock { Text = text, Width = 150, FontSize = size, TextAlignment = TextAlignment.Center, Foreground = Paint(color), TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false };
        Canvas.SetLeft(t, x - 75); Canvas.SetTop(t, y);
        into.Children.Add(t);
    }

    public void Draw(List<Repo> repos, Dictionary<long, (string Color, string Badge)> states, long? selected)
    {
        canvas.Children.Clear();
        var key = string.Join(",", repos.Select(r => r.Id));
        var fresh = key != layout;
        var animate = fresh && AnimationsEnabled && SystemParameters.ClientAreaAnimation;
        layout = key;
        outer = repos.Count <= 6 ? 270 : repos.Count <= 16 ? 310 : 430 + Math.Max(0, (repos.Count - 30) / 18) * 120;
        if (fresh) Fit();
        var o = new Point(0, 0);
        foreach (var r in new[] { 190.0, 310, 430 }) Circle(o, r, null, Paint("#232A33"));

        var ticks = new Canvas();
        for (var a = 0; a < 360; a += 3)
        {
            double c = Math.Cos(a * Math.PI / 180), s = Math.Sin(a * Math.PI / 180), end = a % 30 == 0 ? 278 : 271;
            ticks.Children.Add(new Line { X1 = 264 * c, Y1 = 264 * s, X2 = end * c, Y2 = end * s, Stroke = Paint(a % 30 == 0 ? "#80AEB8C6" : "#30AEB8C6") });
        }
        var turn = new RotateTransform();
        ticks.RenderTransform = turn;
        if (AnimationsEnabled && SystemParameters.ClientAreaAnimation)
        {
            var from = DateTime.Now.TimeOfDay.TotalSeconds % 240 * 1.5;
            if (Motion.Level >= 1 && Motion.Enabled) turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(from, from + 360, TimeSpan.FromSeconds(240)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        canvas.Children.Add(ticks);

        var index = 0;
        for (int ring = 0; index < repos.Count; ring++)
        {
            int count = Math.Min(6 + ring * 4, repos.Count - index);
            for (var i = 0; i < count; i++, index++)
            {
                var repo = repos[index];
                var angle = -Math.PI * .8 + i * 2 * Math.PI / count + ring * .4;
                double radius = 190 + ring * 120;
                var p = new Point(Math.Cos(angle) * radius, Math.Sin(angle) * radius);
                var state = states.TryGetValue(repo.Id, out var v) ? v : ("#8D949C", "");
                if (repo.Id == selected) canvas.Children.Add(new Line { X2 = p.X, Y2 = p.Y, Stroke = Res("Metal"), StrokeThickness = 1.5 });

                var node = new Canvas();
                Canvas.SetLeft(node, p.X); Canvas.SetTop(node, p.Y);
                if (repo.Id == selected) Circle(o, 46, null, Res("Metal"), 1.5, node.Children);
                Circle(o, 30, Res("Metal"), null, 1, node.Children);
                Circle(o, 26, Res("Face"), null, 1, node.Children);
                Circle(o, 17, null, Paint(state.Item1), 2.5, node.Children);
                var hit = new Ellipse { Width = 60, Height = 60, Fill = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = repo.Path };
                Canvas.SetLeft(hit, -30); Canvas.SetTop(hit, -30);
                hit.MouseLeftButtonDown += (_, e) => { e.Handled = true; Picked?.Invoke(repo); };
                node.Children.Add(hit);
                var grow = new ScaleTransform(1, 1);
                node.RenderTransform = grow;
                void Grow(double to)
                {
                    var a = new DoubleAnimation(to, Motion.Ms(160));
                    grow.BeginAnimation(ScaleTransform.ScaleXProperty, a); grow.BeginAnimation(ScaleTransform.ScaleYProperty, a);
                }
                hit.MouseEnter += (_, _) => Grow(1.15); hit.MouseLeave += (_, _) => Grow(1);
                Text(node, repo.Name, 0, 46, repo.Id == selected ? "#F2F3F4" : "#9AA3AD");
                Text(node, state.Item2, 44, -44, state.Item1, 11);
                canvas.Children.Add(node);

                if (!animate) continue;
                var delay = TimeSpan.FromMilliseconds(index * 45);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                node.Opacity = 0;
                node.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Motion.Ms(600)) { BeginTime = delay });
                node.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(p.Y + 30, p.Y, Motion.Ms(800)) { BeginTime = delay, EasingFunction = ease });
            }
        }

        Circle(o, 74, Res("Metal"));
        Circle(o, 68, Res("Face"));
        for (var r = 20; r < 66; r += 5) Circle(o, r, null, Paint("#10FFFFFF"));
        Text(canvas, "NEXUS", 0, -10, "#F2F3F4", 15);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Nexus;

public record BranchRef(string Name, bool IsRemote);

/// <summary>
/// A glowing tree: the main branch runs down the left side and the others grow out to the right.
/// Click a node for its summary, click a pill to select a branch, double-click the pill to switch to it. The diff itself stays on the Changes tab.
/// </summary>
public sealed class BranchGraph : StackPanel
{
    const double RowHeight = 38, ColumnWidth = 66, TrunkX = 170, Pad = 26, DetailColumn = 280, DetailHeight = 250;

    static SolidColorBrush Hex(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

    // The stage is always dark, like a star map, so its colours do not follow the theme.
    static readonly SolidColorBrush Stage = Hex("#070A16"), CardBg = Hex("#0F1324"), CardEdge = Hex("#1D2340"),
        Ink = Hex("#EEF0FA"), Dim = Hex("#8B90B8"), Plus = Hex("#3CF2A0"), Minus = Hex("#FF6B81"), PickedBg = Hex("#1E1B45");
    static readonly SolidColorBrush[] Lanes = { Hex("#3CF2A0"), Hex("#2EA8FF"), Hex("#A66BFF"), Hex("#FFB454"), Hex("#FF6FB5"), Hex("#3BE0E6") };

    public BranchRef? Selected { get; private set; }
    public event EventHandler? Activated;
    public event Action<string>? CreateFrom;

    record Item(GraphRow Row, Point At, Ellipse Halo);

    readonly List<Item> items = new();
    readonly List<(BranchRef Ref, Border Pill, Brush Color)> pills = new();
    List<GraphRow> history = new();
    List<BranchRef> all = new();
    string repo = "", current = "";
    string? picked;
    bool wide = true;
    Canvas side = new(), tree = new();
    // The map view: how far it is zoomed and dragged. Kept while the same repository is redrawn.
    readonly ScaleTransform zoom = new(.8, .8);
    readonly TranslateTransform pan = new();
    Border viewport = new();
    TextBlock percent = new();
    bool placed;
    Border? detail;

    public BranchGraph()
    {
        SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged || e.NewSize.Width >= 860 == wide) return;
            wide = e.NewSize.Width >= 860;
            Draw();
        };
    }

    public void Show(string path, IReadOnlyList<GraphRow> rows, IReadOnlyList<string> locals, IReadOnlyList<string> remotes, string head)
    {
        if (repo != path) { Selected = null; picked = null; placed = false; }
        repo = path;
        current = head;
        history = rows.ToList();
        all = locals.Select(n => new BranchRef(n, false)).Concat(remotes.Select(n => new BranchRef(n, true))).ToList();
        if (Selected != null && !all.Contains(Selected)) Selected = null;
        if (!history.Any(r => r.Hash == picked))
            picked = (history.FirstOrDefault(r => r.Refs.Select(Short).Any(b => b is { IsRemote: false } && b.Name == current)) ?? history.FirstOrDefault())?.Hash;
        Draw();
        Replay();
    }

    /// <summary>Selects a branch by name and scrolls to its commit.</summary>
    public void Select(string name)
    {
        var found = pills.FirstOrDefault(p => p.Ref.Name == name);
        if (found.Pill == null) return;
        Selected = found.Ref;
        var target = items.FirstOrDefault(i => i.Row.Refs.Any(x => Short(x) == Selected));
        if (target != null) Pick(target.Row.Hash);
        MarkPills();
        if (target != null)
        {
            pan.X = viewport.ActualWidth / 2 - target.At.X * zoom.ScaleX;
            pan.Y = viewport.ActualHeight / 2 - target.At.Y * zoom.ScaleY;
        }
        viewport.BringIntoView();
    }

    /// <summary>The tree grows from the trunk to the right.</summary>
    public void Replay()
    {
        if (!Motion.Enabled || tree.Width is not > 0 || tree.Height is not > 0) return;
        var clip = new RectangleGeometry(new Rect(-20, -20, tree.Width + 40, tree.Height + 40));
        tree.Clip = clip;
        clip.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(new Rect(-20, -20, TrunkX + 40, tree.Height + 40), clip.Rect, Motion.Ms(1100))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.Stop });
    }

    static BranchRef? Short(string full) =>
        full.StartsWith("refs/heads/") ? new(full[11..], false)
        : full.StartsWith("refs/remotes/") && !full.EndsWith("/HEAD") ? new(full[13..], true)
        : null;

    static SolidColorBrush Lane(int color) => Lanes[color % Lanes.Length];

    static TextBlock Text(string text, double size, Brush color, FontWeight? weight = null) => new()
    {
        Text = text, FontSize = size, Foreground = color, FontWeight = weight ?? FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    static void Place(Canvas canvas, FrameworkElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        canvas.Children.Add(element);
    }

    static System.Windows.Shapes.Path Stroke(string data, Brush color, double thickness, double opacity = 1) => new()
    {
        Data = Geometry.Parse(data), Stroke = color, StrokeThickness = thickness, Opacity = opacity,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
    };

    static FrameworkElement Avatar(string author, double size)
    {
        var initials = string.Concat(author.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0])));
        var tint = Lanes[(author.Aggregate(0, (n, c) => (n * 31 + c) & 0xFFFF)) % Lanes.Length];
        var label = Text(initials.Length > 0 ? initials : "?", size * .34, tint, FontWeights.Bold);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = CardEdge, BorderBrush = tint, BorderThickness = new Thickness(1), Child = label };
    }

    static string Ago(long unix)
    {
        var t = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(unix);
        var (key, n) = t.TotalMinutes < 1 ? ("щойно", 0)
            : t.TotalHours < 1 ? ("{0} хв тому", (int)t.TotalMinutes)
            : t.TotalDays < 1 ? ("{0} год тому", (int)t.TotalHours)
            : t.TotalDays < 7 ? ("{0} дн тому", (int)t.TotalDays)
            : t.TotalDays < 31 ? ("{0} тиж тому", (int)(t.TotalDays / 7))
            : t.TotalDays < 365 ? ("{0} міс тому", (int)(t.TotalDays / 30.4))
            : ("{0} р тому", (int)(t.TotalDays / 365));
        return Localization.T(key, n);
    }

    static double X(int column) => TrunkX + column * ColumnWidth;
    static double Y(int slot) => Pad + slot * RowHeight;

    void Draw()
    {
        items.Clear();
        pills.Clear();
        Children.Clear();
        detail = null;

        var nodes = GitGraph.Layout(history, current);
        var at = nodes.ToDictionary(n => n.Row.Hash, n => n);
        tree = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = X(nodes.Select(n => n.Column).DefaultIfEmpty(0).Max()) + 240,
            Height = Y(nodes.Select(n => n.Slot).DefaultIfEmpty(0).Max()) + Pad
        };
        SolidColorBrush Color(TreeNode n) => Lane(n.Chain);
        Point Where(TreeNode n) => new(X(n.Column), Y(n.Slot));

        // Faint vertical guides.
        for (var x = TrunkX; x < tree.Width; x += ColumnWidth * 3)
        {
            var guide = Stroke(FormattableString.Invariant($"M {x},0 L {x},{tree.Height}"), Dim, 1, .18);
            guide.StrokeDashArray = new DoubleCollection { 4, 5 };
            tree.Children.Add(guide);
        }

        void Edge(string data, SolidColorBrush color, bool flowing)
        {
            tree.Children.Add(Stroke(data, color, 12, .07));
            tree.Children.Add(Stroke(data, color, 7, .14));
            tree.Children.Add(Stroke(data, color, 3));
            if (!flowing || Motion.Level < 1) return;
            var spark = Stroke(data, Brushes.White, 2, .8);
            spark.StrokeDashArray = new DoubleCollection { 1, 12 };
            spark.StrokeDashCap = PenLineCap.Round;
            spark.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(13, 0, TimeSpan.FromSeconds(1.5)) { RepeatBehavior = RepeatBehavior.Forever });
            tree.Children.Add(spark);
        }

        var headChain = nodes.FirstOrDefault(n => n.Row.Refs.Any(x => x == "refs/heads/" + current))?.Chain;
        foreach (var node in nodes)
        {
            var to = Where(node);
            for (var i = 0; i < node.Row.Parents.Length; i++)
            {
                if (!at.TryGetValue(node.Row.Parents[i], out var parent))
                {
                    // Older history continues beyond the picture.
                    if (i == 0) tree.Children.Add(Stroke(FormattableString.Invariant($"M {to.X},{to.Y} l {(node.Chain == 0 ? 0 : -26)},{(node.Chain == 0 ? 26 : 0)}"), Color(node), 2, .35));
                    continue;
                }
                var from = Where(parent);
                double px = from.X, py = from.Y, cx = to.X, cy = to.Y, turn = Math.Min(64, ColumnWidth * .75);
                string data;
                if (px == cx || py == cy) data = FormattableString.Invariant($"M {px},{py} L {cx},{cy}");
                else if (i == 0) // a branch leaves its parent and levels out
                    data = FormattableString.Invariant($"M {px},{py} C {px},{cy} {px + turn * .4},{cy} {px + turn},{cy} L {cx},{cy}");
                else if (cx > px) // another branch runs along, then bends into the merge
                    data = FormattableString.Invariant($"M {px},{py} L {cx - turn},{py} C {cx - turn * .35},{py} {cx - turn * .65},{cy} {cx},{cy}");
                else // back into the main branch
                    data = FormattableString.Invariant($"M {px},{py} C {px + turn},{py} {px + turn},{cy} {px - turn * .3},{cy} L {cx},{cy}");
                var chain = i == 0 ? node.Chain : parent.Chain;
                Edge(data, Lane(chain), chain == headChain);
            }
        }

        foreach (var node in nodes)
        {
            var row = node.Row;
            var color = Color(node);
            var point = Where(node);
            var size = row.IsMerge ? 26.0 : 14.0;
            var branches = row.Refs.Select(Short).OfType<BranchRef>().Where(all.Contains).ToList();

            var halo = new Ellipse { Width = size + 14, Height = size + 14, Stroke = color, StrokeThickness = 2, Opacity = 0, IsHitTestVisible = false };
            Place(tree, halo, point.X - halo.Width / 2, point.Y - halo.Height / 2);

            var dot = new Grid { Width = size, Height = size, Background = Brushes.Transparent, Cursor = Cursors.Hand, RenderTransformOrigin = new Point(.5, .5) };
            dot.Children.Add(new Ellipse { Fill = row.IsMerge ? CardBg : color, Stroke = row.IsMerge ? Ink : color, StrokeThickness = 2,
                Effect = new DropShadowEffect { Color = color.Color, BlurRadius = 18, ShadowDepth = 0, Opacity = .95 } });
            if (row.IsMerge)
            {
                var glyph = Stroke("M 3,2 L 3,11 M 3,8 C 8,8 10,7 10,4", Ink, 1.6);
                glyph.HorizontalAlignment = HorizontalAlignment.Center;
                glyph.VerticalAlignment = VerticalAlignment.Center;
                dot.Children.Add(glyph);
            }
            dot.ToolTip = row.Subject + "\n" + row.Author + ", " + Ago(row.Time) + "  " + row.Hash[..Math.Min(7, row.Hash.Length)];
            var grow = new ScaleTransform(1, 1);
            dot.RenderTransform = grow;
            void Scale(double to)
            {
                var a = new DoubleAnimation(Motion.Enabled ? to : 1, Motion.Ms(140));
                grow.BeginAnimation(ScaleTransform.ScaleXProperty, a);
                grow.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            }
            dot.MouseEnter += (_, _) => Scale(1.35);
            dot.MouseLeave += (_, _) => Scale(1);
            dot.MouseLeftButtonDown += (_, e) => { e.Handled = true; Pick(row.Hash); };
            dot.MouseRightButtonUp += (_, e) => { e.Handled = true; Menu(row, dot); };
            Place(tree, dot, point.X - size / 2, point.Y - size / 2);

            if (branches.Any(b => !b.IsRemote && b.Name == current))
            {
                var ring = new Ellipse { Width = size + 14, Height = size + 14, Stroke = color, StrokeThickness = 2, Opacity = .6, IsHitTestVisible = false };
                Place(tree, ring, point.X - ring.Width / 2, point.Y - ring.Height / 2);
                if (Motion.Level >= 1)
                    ring.BeginAnimation(OpacityProperty, new DoubleAnimation(.1, .85, TimeSpan.FromSeconds(1.2)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            }

            // Names of the main line sit to its left, the others follow their commit.
            var offset = size / 2 + 14;
            foreach (var branch in branches)
            {
                var pill = Pill(branch, color);
                pill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var width = pill.DesiredSize.Width;
                if (node.Chain == 0)
                {
                    // Extra names on one commit stack upwards and downwards from the node.
                    var index = branches.IndexOf(branch);
                    var shift = branches.Count == 1 ? 0 : (index - (branches.Count - 1) / 2.0) * Math.Min(30, RowHeight / branches.Count * 1.6);
                    Place(tree, pill, Math.Max(0, point.X - size / 2 - 14 - width), point.Y - 14 + shift);
                }
                else
                {
                    Place(tree, pill, point.X + offset, point.Y - 14);
                    offset += width + 2;
                    tree.Width = Math.Max(tree.Width, point.X + offset + 20);
                }
            }
            items.Add(new Item(row, point, halo));
        }

        var graph = new StackPanel();
        if (history.Count > 0) graph.Children.Add(Map());
        if (history.Count == 0) graph.Children.Add(Text(Localization.T("Комітів ще немає"), 12, Dim));
        if (history.Count >= GitGraph.Limit) graph.Children.Add(Text(Localization.T("Показано останні {0} комітів", GitGraph.Limit), 11, Dim));

        // Branches whose latest commit is older than the drawn history still need to be reachable.
        var rest = all.Where(b => !pills.Any(p => p.Ref == b)).ToList();
        if (rest.Count > 0)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            foreach (var branch in rest) wrap.Children.Add(Pill(branch, Dim));
            graph.Children.Add(wrap);
        }

        side = new Canvas { MinHeight = history.Count > 0 ? DetailHeight : 0 };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = wide ? new GridLength(DetailColumn) : new GridLength(0) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // In a narrow window the summary goes above the tree.
        Grid.SetRow(graph, 1);
        Grid.SetColumn(side, 1);
        Grid.SetRow(side, 1);
        grid.Children.Add(graph);
        grid.Children.Add(side);
        Children.Add(new Border { Background = Stage, BorderBrush = CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16), Padding = new Thickness(10, 14, 10, 14), Child = grid });

        MarkPills();
        if (picked != null) Pick(picked);
    }

    /// <summary>The tree as a map: drag to move, turn the wheel to zoom towards the pointer.</summary>
    FrameworkElement Map()
    {
        // A canvas host does not cut off a child larger than itself, so the whole tree can be dragged into view.
        var host = new Canvas();
        if (tree.Parent is Canvas previous) previous.Children.Remove(tree);
        tree.RenderTransform = new TransformGroup { Children = { zoom, pan } };
        host.Children.Add(tree);
        viewport = new Border { Child = host, ClipToBounds = true, Background = Stage, Cursor = Cursors.SizeAll, CornerRadius = new CornerRadius(10),
            Height = Math.Clamp(tree.Height * .8 + 60, 280, 500) };
        var view = viewport;
        Point last = default;
        view.MouseLeftButtonDown += (_, e) => { last = e.GetPosition(view); view.CaptureMouse(); e.Handled = true; };
        view.MouseLeftButtonUp += (_, _) => view.ReleaseMouseCapture();
        view.MouseMove += (_, e) =>
        {
            if (!view.IsMouseCaptured) return;
            var now = e.GetPosition(view);
            pan.X += now.X - last.X;
            pan.Y += now.Y - last.Y;
            last = now;
        };
        view.MouseWheel += (_, e) => { e.Handled = true; ZoomAt(e.GetPosition(view), e.Delta > 0 ? 1.15 : 1 / 1.15); };
        view.SizeChanged += (_, _) =>
        {
            if (placed || view.ActualWidth <= 0) return;
            placed = true;
            // Start readable, at the newest commits.
            SetZoom(Math.Clamp((view.ActualWidth - 20) / tree.Width, .6, .8));
            pan.X = 8;
            pan.Y = 8;
        };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8) };
        void Tool(string label, string tip, Action act)
        {
            var button = new Button { Content = Text(label, 13, Ink), Background = CardBg, BorderBrush = CardEdge, Padding = new Thickness(10, 3, 10, 4), Margin = new Thickness(4, 0, 0, 0), ToolTip = Localization.T(tip) };
            button.Click += (_, _) => act();
            bar.Children.Add(button);
        }
        Point Middle() => new(view.ActualWidth / 2, view.ActualHeight / 2);
        percent = Text($"{zoom.ScaleX * 100:0}%", 11, Dim);
        bar.Children.Add(percent);
        Tool("−", "Зменшити", () => ZoomAt(Middle(), 1 / 1.25));
        Tool("+", "Збільшити", () => ZoomAt(Middle(), 1.25));
        Tool("⤢", "Показати все дерево", () =>
        {
            SetZoom(Math.Min(1, Math.Min((view.ActualWidth - 20) / tree.Width, (view.ActualHeight - 20) / tree.Height)));
            pan.X = (view.ActualWidth - tree.Width * zoom.ScaleX) / 2;
            pan.Y = (view.ActualHeight - tree.Height * zoom.ScaleY) / 2;
        });

        var map = new Grid();
        map.Children.Add(view);
        map.Children.Add(bar);
        return map;
    }

    void SetZoom(double value)
    {
        zoom.ScaleX = zoom.ScaleY = Math.Clamp(value, .08, 2.5);
        percent.Text = $"{zoom.ScaleX * 100:0}%";
    }

    /// <summary>Zooms so that the point under <paramref name="p"/> stays where it is.</summary>
    void ZoomAt(Point p, double factor)
    {
        var before = zoom.ScaleX;
        SetZoom(before * factor);
        var ratio = zoom.ScaleX / before;
        pan.X = p.X - (p.X - pan.X) * ratio;
        pan.Y = p.Y - (p.Y - pan.Y) * ratio;
    }

    Border Pill(BranchRef branch, Brush color)
    {
        var head = !branch.IsRemote && branch.Name == current;
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = Stroke("M 3,3 L 3,13 M 3,10 C 10,10 11,8 11,5 M 3,1 A 2,2 0 1 1 2.9,1 M 11,1 A 2,2 0 1 1 10.9,1", color, 1.6);
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Margin = new Thickness(0, 0, 9, 0);
        content.Children.Add(icon);
        var name = Text(branch.Name + (head ? "  ✓" : ""), 12, Ink, head ? FontWeights.SemiBold : FontWeights.Normal);
        name.MaxWidth = 112;
        content.Children.Add(name);
        var pill = new Border { Child = content, CornerRadius = new CornerRadius(15), Padding = new Thickness(11, 5, 12, 5), BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, ToolTip = branch.Name };
        pill.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            Selected = branch;
            MarkPills();
            if (e.ClickCount == 2) Activated?.Invoke(this, EventArgs.Empty);
        };
        pills.Add((branch, pill, color));
        return pill;
    }

    void MarkPills()
    {
        foreach (var (branch, pill, color) in pills)
        {
            var on = branch == Selected;
            var tint = ((SolidColorBrush)color).Color;
            pill.BorderBrush = color;
            pill.Background = new SolidColorBrush(Color.FromArgb((byte)(on ? 90 : 28), tint.R, tint.G, tint.B));
            pill.Effect = on ? new DropShadowEffect { Color = tint, BlurRadius = 16, ShadowDepth = 0, Opacity = .8 } : null;
        }
    }

    void Menu(GraphRow row, FrameworkElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor };
        var copy = new MenuItem { Header = Localization.T("Копіювати хеш") };
        copy.Click += (_, _) => { try { Clipboard.SetText(row.Hash); } catch (System.Runtime.InteropServices.ExternalException) { } };
        menu.Items.Add(copy);
        var fork = new MenuItem { Header = Localization.T("Створити гілку звідси") };
        fork.Click += (_, _) => CreateFrom?.Invoke(row.Hash);
        menu.Items.Add(fork);
        foreach (var branch in row.Refs.Select(Short).OfType<BranchRef>().Where(all.Contains))
        {
            var go = new MenuItem { Header = Localization.T("Перемкнутися на {0}", branch.Name.Replace("_", "__")) };
            go.Click += (_, _) => { Selected = branch; MarkPills(); Activated?.Invoke(this, EventArgs.Empty); };
            menu.Items.Add(go);
        }
        menu.IsOpen = true;
    }

    async void Pick(string hash)
    {
        var item = items.FirstOrDefault(i => i.Row.Hash == hash);
        if (item == null) return;
        picked = hash;
        foreach (var other in items) other.Halo.Opacity = other == item ? .9 : 0;

        var row = item.Row;
        var stats = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        var values = new[] { Text("…", 17, Plus, FontWeights.Bold), Text("…", 17, Minus, FontWeights.Bold), Text("…", 17, Ink, FontWeights.Bold) };
        var captions = new[] { "додано", "видалено", "файлів" };
        for (var i = 0; i < 3; i++)
        {
            stats.ColumnDefinitions.Add(new ColumnDefinition());
            var cell = new StackPanel();
            values[i].HorizontalAlignment = HorizontalAlignment.Center;
            var caption = Text(Localization.T(captions[i]), 11, Dim);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            cell.Children.Add(values[i]);
            cell.Children.Add(caption);
            Grid.SetColumn(cell, i);
            stats.Children.Add(cell);
        }

        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(Text(row.Author, 13.5, Ink, FontWeights.SemiBold));
        who.Children.Add(Text(Ago(row.Time) + "   " + row.Hash[..Math.Min(7, row.Hash.Length)], 11, Dim));
        var top = new DockPanel();
        var face = Avatar(row.Author, 46);
        face.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(face, Dock.Left);
        top.Children.Add(face);
        top.Children.Add(who);
        var subject = Text(row.Subject, 13.5, Ink);
        subject.TextWrapping = TextWrapping.Wrap;
        subject.MaxHeight = 56;
        subject.Margin = new Thickness(0, 12, 0, 12);
        var content = new StackPanel();
        content.Children.Add(top);
        content.Children.Add(subject);
        content.Children.Add(new Border { Height = 1, Background = CardEdge });
        content.Children.Add(stats);
        var panel = new Border { Child = content, Width = 260, CornerRadius = new CornerRadius(16), Padding = new Thickness(16), Background = CardBg,
            BorderBrush = CardEdge, BorderThickness = new Thickness(1), ToolTip = row.Hash };

        // Beside the tree when there is room, otherwise above it.
        if (detail?.Parent is Panel old) old.Children.Remove(detail);
        detail = panel;
        var actions = new Button { Content = Localization.T("Дії з комітом"), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
        actions.Click += (_, _) => Menu(row, actions);
        content.Children.Add(actions);
        if (wide)
        {
            Place(side, panel, 14, 0);
            side.MinHeight = DetailHeight + 40;
        }
        else if (side.Parent is Grid host)
        {
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Margin = new Thickness(0, 0, 0, 12);
            host.Children.Add(panel);
        }
        Motion.Stagger(panel, 0);

        var path = repo;
        var (ok, text) = await Git.Read(path, "show", "--numstat", "--format=", "--diff-merges=first-parent", hash, "--");
        if (detail != panel) return;
        var (added, removed, files) = GitGraph.Count(ok ? text : "");
        values[0].Text = ok ? "+" + added : "?";
        values[1].Text = ok ? "−" + removed : "?";
        values[2].Text = ok ? files.ToString() : "?";
    }
}

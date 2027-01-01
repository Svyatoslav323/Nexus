using System;
using System.Windows;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
namespace Nexus;

/// <summary>One place for animation timing. Level: 1 full, .6 subtle, 0 off.</summary>
public static class Motion
{
    public static double Level { get; private set; } = 1;
    public static bool Enabled => Level > 0;
    public static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(Enabled ? ms * Level : 0);

    public static void Set(string level) => Level = level == "off" ? 0 : level == "subtle" ? .6 : 1;

    static DoubleAnimation To(double? from, double to, double ms) =>
        new(to, Ms(ms)) { From = from, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };

    /// <summary>Fade and slide in. Replaces the element's RenderTransform.</summary>
    public static void Enter(FrameworkElement e, double x = 0, double y = 22)
    {
        if (!Enabled) return;
        var move = new TranslateTransform();
        e.RenderTransform = move;
        e.BeginAnimation(UIElement.OpacityProperty, To(0, 1, 280));
        move.BeginAnimation(TranslateTransform.XProperty, To(x * Level, 0, 320));
        move.BeginAnimation(TranslateTransform.YProperty, To(y * Level, 0, 320));
    }

    /// <summary>Set in a style: the element fades in when it appears. List rows play only once per item.</summary>
    public static readonly DependencyProperty AppearProperty = DependencyProperty.RegisterAttached(
        "Appear", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, a) =>
        {
            if (d is not FrameworkElement e) return;
            e.Loaded -= Appeared;
            if ((bool)a.NewValue) e.Loaded += Appeared;
        }));
    public static bool GetAppear(DependencyObject d) => (bool)d.GetValue(AppearProperty);
    public static void SetAppear(DependencyObject d, bool value) => d.SetValue(AppearProperty, value);

    static readonly ConditionalWeakTable<ItemsControl, HashSet<object>> seen = new();

    static void Appeared(object sender, RoutedEventArgs args)
    {
        var e = (FrameworkElement)sender;
        var index = 0;
        if (ItemsControl.ItemsControlFromItemContainer(e) is { } list)
        {
            var item = list.ItemContainerGenerator.ItemFromContainer(e);
            // Menus replay on every opening; rows of a refreshed list do not blink again.
            if (e is ListBoxItem and not ComboBoxItem && item != null && !seen.GetOrCreateValue(list).Add(item)) return;
            index = Math.Max(0, list.ItemContainerGenerator.IndexFromContainer(e));
        }
        Stagger(e, index);
    }

    /// <summary>Fade and rise after a short, index-based delay. Leaves the element's own values untouched afterwards.</summary>
    public static void Stagger(FrameworkElement e, int index)
    {
        if (!Enabled || !e.RenderTransform.Value.IsIdentity) return;
        var delay = Ms(Math.Min(index, 14) * 32);
        var end = delay + Ms(280);
        DoubleAnimationUsingKeyFrames Frames(double from, double to)
        {
            var a = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            a.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
            a.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, delay));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(to, end, new CubicEase { EasingMode = EasingMode.EaseOut }));
            return a;
        }
        var move = new TranslateTransform();
        e.RenderTransform = move;
        e.BeginAnimation(UIElement.OpacityProperty, Frames(0, e.Opacity));
        move.BeginAnimation(TranslateTransform.YProperty, Frames(12 * Level, 0));
    }

    /// <summary>Plays the children of the first panel inside <paramref name="root"/> one after another.</summary>
    public static void Cascade(FrameworkElement root)
    {
        if (!Enabled) return;
        root.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var queue = new Queue<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                if (node is Panel { IsItemsHost: false } panel && panel.Children.Count > 1)
                {
                    var i = 0;
                    foreach (UIElement child in panel.Children)
                        if (child is FrameworkElement { IsVisible: true } element) Stagger(element, i++);
                    return;
                }
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) queue.Enqueue(VisualTreeHelper.GetChild(node, i));
            }
        });
    }

    /// <summary>Call once: hover, press, check, focus and popup feedback for every control.</summary>
    public static void Register()
    {
        Handle<ContextMenu>(ContextMenu.OpenedEvent, m => Enter(m, 0, -8));
        Handle<ToolTip>(ToolTip.OpenedEvent, t => Enter(t, 0, 6));
        Handle<ButtonBase>(UIElement.MouseEnterEvent, b => { Hover(b, .07); if (b is RadioButton or CheckBox) Scale(b, 1.05); });
        Handle<ButtonBase>(UIElement.MouseLeaveEvent, b => { Hover(b, 0); Scale(b, 1); });
        Handle<ButtonBase>(UIElement.PreviewMouseLeftButtonDownEvent, b => Scale(b, .95));
        Handle<ButtonBase>(UIElement.PreviewMouseLeftButtonUpEvent, b => Scale(b, 1));
        Handle<ToggleButton>(ToggleButton.CheckedEvent, Pop);
        Handle<ToggleButton>(ToggleButton.UncheckedEvent, Pop);
        Handle<ListBoxItem>(UIElement.MouseEnterEvent, i => Nudge(i, "Root", 4));
        Handle<ListBoxItem>(UIElement.MouseLeaveEvent, i => Nudge(i, "Root", 0));
        Handle<MenuItem>(UIElement.MouseEnterEvent, i => Nudge(i, "Row", 4));
        Handle<MenuItem>(UIElement.MouseLeaveEvent, i => Nudge(i, "Row", 0));
        Handle<TextBox>(UIElement.GotKeyboardFocusEvent, Focus);
        Handle<ComboBox>(UIElement.GotKeyboardFocusEvent, Focus);
    }

    static void Handle<T>(RoutedEvent ev, Action<T> act) where T : FrameworkElement =>
        EventManager.RegisterClassHandler(typeof(T), ev, new RoutedEventHandler((s, _) => act((T)s)), true);

    static FrameworkElement? Part(Control c, string name) => c.Template?.FindName(name, c) as FrameworkElement;

    static void Hover(ButtonBase b, double opacity)
    {
        if (Part(b, "Hover") is Border glow)
            glow.BeginAnimation(UIElement.OpacityProperty, To(null, opacity, 140));
    }

    static ScaleTransform? ScaleOf(Control c)
    {
        if (Part(c, "Root") is not { } root) return null;
        if (root.RenderTransform is ScaleTransform { IsFrozen: false } scale) return scale;
        if (!root.RenderTransform.Value.IsIdentity) return null;
        root.RenderTransformOrigin = new Point(.5, .5);
        var created = new ScaleTransform(1, 1);
        root.RenderTransform = created;
        return created;
    }

    static void Scale(ButtonBase b, double size)
    {
        if (ScaleOf(b) is not { } scale) return;
        var a = To(null, Enabled ? size : 1, 110);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    static void Pop(ToggleButton b)
    {
        if (!Enabled || !b.IsLoaded || ScaleOf(b) is not { } scale) return;
        var a = new DoubleAnimation(.86, 1, Ms(320)) { EasingFunction = new BackEase { Amplitude = .6 * Level }, FillBehavior = FillBehavior.Stop };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    static void Nudge(Control c, string part, double x)
    {
        if (Part(c, part) is not { } row) return;
        if (row.RenderTransform is not TranslateTransform { IsFrozen: false } move)
        {
            if (!row.RenderTransform.Value.IsIdentity) return;
            row.RenderTransform = move = new TranslateTransform();
        }
        move.BeginAnimation(TranslateTransform.XProperty, To(null, x * Level, 140));
    }

    static void Focus(Control c)
    {
        if (!Enabled || Part(c, "Root") is not { } root) return;
        root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.55, 1, Ms(260)) { FillBehavior = FillBehavior.Stop });
    }
}

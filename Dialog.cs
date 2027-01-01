using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
namespace Nexus;

public static class Dialog
{

    /// <summary>Asks for the name and starting point of a new branch. Null when cancelled.</summary>
    public static (string Name, string From, bool Switch)? NewBranch(Window owner, IReadOnlyList<string> taken, IReadOnlyList<string> bases, string from)
    {
        var w = Shell(owner);
        var muted = (Brush)Application.Current.Resources["TextMuted"];
        TextBlock Caption(string text) => new() { Text = Localization.T(text), FontSize = 12, Foreground = muted, Margin = new Thickness(0, 16, 0, 6) };

        var name = new TextBox { Margin = default };
        var error = new TextBlock { FontSize = 11.5, Foreground = (Brush)Application.Current.Resources["Danger"], TextWrapping = TextWrapping.Wrap, MinHeight = 18, Margin = new Thickness(0, 4, 0, 0) };
        var current = Localization.T("Поточний стан (HEAD)");
        var choices = new List<string> { current };
        if (from.Length > 0 && !bases.Contains(from)) choices.Add(from);
        choices.AddRange(bases);
        var source = new ComboBox { ItemsSource = choices, SelectedItem = from.Length > 0 ? from : current, Margin = default };
        var go = new CheckBox { Content = Localization.T("Одразу перемкнутися на нову гілку"), IsChecked = true, Margin = new Thickness(0, 14, 0, 0) };
        var create = new Button { Content = Localization.T("Створити гілку"), Style = (Style)Application.Current.Resources["Primary"], IsDefault = true, IsEnabled = false, MinWidth = 140, Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = Localization.T("Скасувати"), IsCancel = true, Margin = default };
        create.Click += (_, _) => w.DialogResult = true;

        // Spaces are the usual slip, so they become dashes instead of an error.
        string Clean() => name.Text.Trim().Replace(' ', '-');
        name.TextChanged += (_, _) =>
        {
            var problem = GitGraph.BranchNameProblem(Clean(), taken);
            create.IsEnabled = problem == null;
            error.Text = problem == null || name.Text.Length == 0 ? "" : Localization.T(problem);
        };

        Present(w, new StackPanel
        {
            Width = 400,
            Margin = new Thickness(24),
            Children =
            {
                new TextBlock { Text = Localization.T("Нова гілка"), FontSize = 20, FontWeight = FontWeights.SemiBold },
                Caption("Назва"), name, error,
                Caption("Почати з"), source,
                go,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0), Children = { cancel, create } }
            }
        });
        w.ContentRendered += (_, _) => name.Focus();
        if (w.ShowDialog() != true) return null;
        var picked = source.SelectedItem as string;
        return (Clean(), picked == null || picked == current ? "" : picked, go.IsChecked == true);
    }

    public static bool Confirm(Window owner, string title, string text, string action)
    {
        title = Localization.T(title);
        text = Localization.T(text);
        action = Localization.T(action);
        var w = Shell(owner);
        var yes = new Button { Content = action, Style = (Style)Application.Current.Resources["Primary"], MinWidth = 120, Margin = new Thickness(8, 0, 0, 0) };
        var no = new Button { Content = "Скасувати", IsCancel = true, IsDefault = true, Margin = new Thickness(0) };
        yes.Click += (_, _) => w.DialogResult = true;

        var tag = new TextBlock
        {
            Text = "NEXUS / ПІДТВЕРДЖЕННЯ",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["Accent"],
            Margin = new Thickness(0, 0, 0, 10)
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0), Children = { no, yes } };
        var body = new StackPanel
        {
            Width = 380,
            Margin = new Thickness(24),
            Children =
            {
                tag,
                new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = (Brush)Application.Current.Resources["TextMuted"] },
                buttons
            }
        };
        Present(w, body);
        return w.ShowDialog() == true;
    }

    static Window Shell(Window owner) => new Window
        {
            Owner = owner,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Foreground = (Brush)Application.Current.Resources["TextPrimary"],
            FontFamily = owner.FontFamily,
            Opacity = 0
        };

    static void Present(Window w, UIElement body)
    {
        var topAccent = new Border { Height = 2, Background = (Brush)Application.Current.Resources["Accent"] };
        var root = new StackPanel { Children = { topAccent, body } };
        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["PanelBorder"],
            Background = (Brush)Application.Current.Resources["SurfaceRaised"],
            Child = root,
            RenderTransformOrigin = new Point(.5, .5),
            RenderTransform = new ScaleTransform(.96, .96)
        };
        w.Content = card;
        Localization.Apply(w);
        w.Loaded += (_, _) =>
        {
            w.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Motion.Ms(160)));
            if (card.RenderTransform is ScaleTransform scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.96, 1, Motion.Ms(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.96, 1, Motion.Ms(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
        };
    }
}

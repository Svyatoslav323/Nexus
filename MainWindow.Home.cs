using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
namespace Nexus;

public record PaletteItem(string Label, Func<Task> Run)
{
    public override string ToString() => Label;
}

/// <summary>Start page, global search and the title bar colour.</summary>
public partial class MainWindow
{
    void DrawHome()
    {
        var waiting = repos.Where(r => states.TryGetValue(r.Id, out var v) && v.Badge != "").ToList();
        HomeTitle.Text = Localization.T(repos.Count == 0 ? "Ваш простір для Git-проєктів" : "З чого почнемо?");
        HomeSubtitle.Text = repos.Count == 0 ? Localization.T("Додайте локальний репозиторій, щоб почати роботу.")
            : waiting.Count == 0 ? Localization.T("Усе чисто: незбережених і ненадісланих змін немає.")
            : Localization.T("Репозиторіїв, що чекають на вас: {0} із {1}", waiting.Count, repos.Count);

        Fill(HomeAttention, HomeAttentionTitle, waiting);
        Fill(HomeRepos, HomeReposTitle, repos.Except(waiting).ToList());

        void Fill(Panel panel, TextBlock title, List<Repo> list)
        {
            panel.Children.Clear();
            title.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var r in list) panel.Children.Add(RepoCard(r));
        }
    }

    Button RepoCard(Repo r)
    {
        var (color, badge) = states.TryGetValue(r.Id, out var v) ? v : ("#8D949C", "");
        var status = badge == "" ? Localization.T("чисто")
            : color == "#D8B47A" ? Localization.T("зміни ({0})", badge) : Localization.T(badge);
        var muted = (Brush)Application.Current.Resources["TextMuted"];
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 9, 0), Fill = (Brush)new BrushConverter().ConvertFromString(color)! };
        var name = new TextBlock { Text = r.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var head = new DockPanel { Children = { dot, name } };
        var card = new Button
        {
            Width = 238,
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 12, 12),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = r.Path,
            Content = new StackPanel
            {
                Width = 204,
                Children =
                {
                    head,
                    new TextBlock { Text = branches.GetValueOrDefault(r.Id, "—") + "  ·  " + status, FontSize = 12, Foreground = muted, Margin = new Thickness(17, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis }
                }
            }
        };
        card.Click += (_, _) => Select(r);
        return card;
    }

    // ----- global search -----

    CancellationTokenSource? searchCts;
    (long RepoId, bool IsCommit, string Value)? pendingJump;

    List<PaletteItem> PaletteCommands()
    {
        var list = new List<PaletteItem>();
        if (selected != null)
            foreach (var name in new[] { "Fetch", "Pull", "Push", "Log", "Diff" })
                list.Add(new(name, async () => { if (Actions.IsEnabled) await Execute(Args(name)); }));
        void Page(string label, Action run) => list.Add(new(Localization.T(label), () => { run(); return Task.CompletedTask; }));
        Page("Клонувати з GitHub", () => CloneFromGitHub(this, new RoutedEventArgs()));
        Page("Налаштування", () => _ = OpenSettingsPageAsync());
        Page("Мій день", () => OpenDay(this, new RoutedEventArgs()));
        Page("Головна", () => GoHome(this, new RoutedEventArgs()));
        Page("Панель виводу", () => TogglePanel(this, new RoutedEventArgs()));
        foreach (var r in repos) list.Add(new(r.Name + "  —  " + r.Path, () => { Select(r); return Task.CompletedTask; }));
        return list;
    }

    async void Find(object s, TextChangedEventArgs? e)
    {
        searchCts?.Cancel();
        var cts = searchCts = new CancellationTokenSource();
        var query = Query.Text;
        var items = PaletteCommands().Where(c => c.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        Results.ItemsSource = items;
        Results.SelectedIndex = 0;
        if (query.Trim().Length < 2) return;
        try
        {
            await Task.Delay(250, cts.Token); // wait until typing pauses
            var hits = await SearchService.Find(repos.ToList(), query, cts.Token);
            if (cts.IsCancellationRequested) return;
            var keep = Results.SelectedIndex;
            Results.ItemsSource = items.Concat(hits.Select(h => new PaletteItem(
                $"{Localization.T(h.IsCommit ? "Коміт" : "Гілка")}: {h.Title}  —  {h.Repo}",
                () => { Jump(h); return Task.CompletedTask; }))).ToList();
            Results.SelectedIndex = Math.Max(0, keep);
        }
        catch (OperationCanceledException) { /* the query changed */ }
    }

    async void Pick(object s, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not PaletteItem item) return;
        searchCts?.Cancel();
        HideOverlay(Palette, PaletteCard);
        await item.Run();
    }

    async void Jump(SearchHit hit)
    {
        if (repos.FirstOrDefault(r => r.Id == hit.RepoId) is not { } repo) return;
        pendingJump = (hit.RepoId, hit.IsCommit, hit.Value);
        var alreadyShown = selected?.Id == repo.Id;
        var tab = workspace.Open(Workspace.Repo, repo.Id);
        tab.View = hit.IsCommit ? "history" : "branches";
        Present();
        if (alreadyShown) await ApplyJump(repo);
    }

    /// <summary>Shows the found commit or marks the found branch once the repository is on screen.</summary>
    async Task ApplyJump(Repo r)
    {
        if (pendingJump is not { } jump || jump.RepoId != r.Id) return;
        pendingJump = null;
        if (!jump.IsCommit)
        {
            Branches.Select(jump.Value);
            return;
        }
        DesktopCommitsList.SelectedItem = null;
        DesktopDiffTitle.Text = Localization.T("Коміт") + " " + jump.Value[..7];
        var (ok, text) = await Git.Read(r.Path, "show", jump.Value, "--stat", "--patch", "--no-ext-diff");
        if (selected?.Id == r.Id) RenderDiff(ok ? text : Localization.T("Не вдалося завантажити коміт."));
    }

    // ----- title bar -----

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    /// <summary>Paints the Windows 11 title bar in the theme's colours; older Windows ignores the colour calls.</summary>
    void ColorTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        void Set(int attribute, int value) => DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        static int ColorRef(string key) => Application.Current.Resources[key] is SolidColorBrush b
            ? b.Color.R | b.Color.G << 8 | b.Color.B << 16 : 0x1F1812;
        Set(20, 1);                       // dark caption buttons
        Set(35, ColorRef("Surface"));     // caption
        Set(36, ColorRef("TextPrimary")); // caption text
        Set(34, ColorRef("PanelBorder")); // window border
    }
}

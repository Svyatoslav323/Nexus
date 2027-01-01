using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
namespace Nexus;

public record Row(string Left, string Right, string Color = "#F2F3F4");
public record ChangeItem(string StateTag, string Left, string Right, string Color, bool IsStaged, bool IsUntracked, bool IsConflict, string? OrigPath = null);
public record Ev(string Time, string Repo, string Text);
public record RepoRow(Repo Repo, string Name, string Path, string Color, string Badge, string StatusText, string Branch, string Account);
public record CommitRow(string FullHash, string Hash, string Subject, string Date);
public record DiffLine(string Text, string Fg, string Bg);
public record PulseBar(double Height, string Color, string Tip);
class DarkColors : Forms.ProfessionalColorTable
{
    static System.Drawing.Color Back => System.Drawing.Color.FromArgb(27, 32, 39);
    static System.Drawing.Color Hover => System.Drawing.Color.FromArgb(42, 50, 61);
    public override System.Drawing.Color ToolStripDropDownBackground => Back;
    public override System.Drawing.Color MenuItemSelected => Hover;
    public override System.Drawing.Color MenuItemBorder => Hover;
    public override System.Drawing.Color MenuBorder => Hover;
}

public partial class MainWindow : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly Db db = new();
    readonly List<Ev> history = new();
    readonly Forms.NotifyIcon tray = new() { Text = "NEXUS", Visible = true };
    readonly Dictionary<long, (string Color, string Badge)> states = new();
    readonly Dictionary<long, string> branches = new();
    Dictionary<long, RepoMeta> allMeta = new();
    List<Repo> repos = new();
    Repo? selected;
    int stagedCount;
    bool quitting;
    bool syncUi;
    readonly Storyboard ambientStoryboard = new();
    SettingsView? settingsView;
    DispatcherTimer? autoFetchTimer;

    public MainWindow()
    {
        InitializeComponent();
        Branches.CreateFrom += async hash => await CreateBranch(hash);
        Loaded += (_, _) => { Motion.Cascade(SideActions); Motion.Cascade((FrameworkElement)Tab_changes.Parent); };
        var savedSidebarWidth = db.GetSetting("sidebar_width", "280");
        if (double.TryParse(savedSidebarWidth, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var sidebarWidth))
            LeftCol.Width = new GridLength(Math.Clamp(sidebarWidth, 220, 420));
        Localization.SetLanguage(db.GetSetting("language", "uk"));
        Localization.Apply(this);
        Width = Math.Min(1440, SystemParameters.WorkArea.Width); Height = Math.Min(900, SystemParameters.WorkArea.Height);
        SourceInitialized += (_, _) => ColorTitleBar();
        tray.Icon = TrayIcon.Make(false);
        tray.MouseUp += (_, _) => ShowTray();
        Closed += (_, _) =>
        {
            ambientStoryboard.Stop(AmbientCanvas);
            StopAllRuns();
        };
        Application.Current.Exit += (_, _) => { StopAllRuns(); SaveWorkspace(); };
        Empty.IsVisibleChanged += (_, _) =>
        {
            if (Empty.IsVisible)
                AnimateEmptyLogo();
        };
        ApplySettings();
        RestoreFilter();
        RestoreWorkspace();
        StartPresence();
        Loaded += async (_, _) =>
        {
            StartAmbientMotion();
            StartPassiveMotion();
            if (db.GetSetting("first_run_done") != "1") ShowSetup();
            else
            {
                await Reload();
                _ = CheckForUpdatesAsync();
            }
        };
        AmbientCanvas.SizeChanged += (_, _) => { if (IsLoaded) StartAmbientMotion(); };
    }

    async Task CheckForUpdatesAsync()
    {
        var result = await UpdateService.Check(CancellationToken.None);
        if (!result.Ok || result.Update is not { } update) return;
        if (!Dialog.Confirm(this, "Доступне оновлення",
            $"NEXUS {update.Version} доступний. Завантажити й запустити інсталятор?", "Завантажити")) return;
        var download = await UpdateService.Download(update, CancellationToken.None);
        if (!download.Ok)
        {
            Dialog.Confirm(this, "Не вдалося завантажити оновлення", download.Error, "Закрити");
            return;
        }
        var install = UpdateService.InstallAndRestart(download.Path);
        if (!install.Ok)
        {
            Dialog.Confirm(this, "Не вдалося запустити оновлення", install.Error, "Закрити");
            return;
        }

        // The detached updater waits for this process to exit before replacing files.
        Application.Current.Shutdown();
    }

    void RestoreFilter()
    {
        filter = db.GetSetting("filter_state", "all");
        All.IsChecked = filter == "all";
        Dirty.IsChecked = filter == "#D8B47A";
        Sync.IsChecked = filter == "#B9C9E4";
        Bad.IsChecked = filter == "#D98F86";
        if (All.IsChecked != true && Dirty.IsChecked != true && Sync.IsChecked != true && Bad.IsChecked != true)
        {
            filter = "all";
            All.IsChecked = true;
        }
        FavOnly.IsChecked = db.GetSetting("filter_fav") == "1";
    }

    void NotifyWindows(string title, string text, Forms.ToolTipIcon icon, string settingKey)
    {
        if (db.GetSetting(settingKey, "1") != "1") return;
        try { tray.ShowBalloonTip(4000, title, text, icon); }
        catch { }
    }

    void SwitchView(object s, RoutedEventArgs e)
    {
        if (s is RadioButton rb && rb.Tag is string v)
            SetView(v);
    }
    bool trayAttention;
    void ShowTray()
    {
        var list = repos.Where(r => states.TryGetValue(r.Id, out var v) && v.Badge != "").Select(r =>
        {
            var v = states[r.Id];
            var label = v.Color == "#D8B47A"
                ? Localization.T("змінених файлів: ") + v.Badge
                : Localization.T(v.Badge);
            return new TrayRepo(r.Name, label, v.Color,
                () => { Reveal(); Select(r); },
                () => { Reveal(); Select(r); OpenInTerminal(this, new RoutedEventArgs()); },
                async () => { if (!Actions.IsEnabled) return; Select(r); await Execute("pull", "--ff-only"); });
        }).ToList();
        new TrayFlyout(list, Reveal,
            async () => await AutoFetchAllAsync(),
            () => { Reveal(); CloneFromGitHub(this, new RoutedEventArgs()); },
            () => { if (!CanDiscardEdits()) return; quitting = true; tray.Dispose(); Application.Current.Shutdown(); }).Show();
    }
    public void Reveal() { Show(); WindowState = WindowState.Normal; Activate(); }
    bool CanDiscardEdits()
    {
        if (!IsVisible && fileViews.Values.Any(f => f.Editor.HasUnsaved)) Reveal(); // a question on a hidden window would not be seen
        return fileViews.Values.All(f => f.Editor.CanClose());
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveWorkspace();
        // Leaving the first-run wizard closes the application instead of hiding an unconfigured one in the tray.
        if (!quitting && !SettingUp && db.GetSetting("close_behavior", "tray") != "exit")
        {
            e.Cancel = true;
            Hide();
        }
        else if (!CanDiscardEdits()) { e.Cancel = true; quitting = false; }
        else
        {
            quitting = true;
            tray.Dispose();
        }
        base.OnClosing(e);
    }

    void ApplySettings()
    {
        Motion.Set(db.GetSetting("motion_level", db.GetSetting("disable_animations") == "1" ? "off" : "full"));
        if (IsLoaded) StartPassiveMotion();
        ThemeManager.Apply(db.GetSetting("theme_id", "default"), db.GetSetting("accent_color", "#D8B76E"));
        ColorTitleBar();
        if (IsLoaded) StartAmbientMotion();

        if (double.TryParse(db.GetSetting("ui_scale", "1.0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale))
            RootGrid.LayoutTransform = Math.Abs(scale - 1.0) < 0.01 ? Transform.Identity : new ScaleTransform(scale, scale);

        ConfigureAutoFetch();
        ReloadPresence();
    }

    void ConfigureAutoFetch()
    {
        autoFetchTimer?.Stop();
        if (int.TryParse(db.GetSetting("auto_fetch_minutes", "0"), out var mins) && mins > 0)
        {
            autoFetchTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(mins) };
            autoFetchTimer.Tick += async (_, _) => await AutoFetchAllAsync();
            autoFetchTimer.Start();
        }
    }

    bool autoFetching;
    async Task AutoFetchAllAsync()
    {
        if (autoFetching) return;
        autoFetching = true;
        try
        {
            foreach (var r in repos.ToArray())
            {
                if (busyRepo == r.Id) continue;
                var login = AccountService.Effective(db, r.Id);
                if (AccountService.Check(db, login) == null)
                    await Git.Remote(r.Path, login, default, "fetch", "--prune");
                await Refresh(r);
            }
        }
        finally { autoFetching = false; }
    }

    bool loading;
    async Task Reload()
    {
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.Ms(160)));
        try
        {
            repos = db.All();
            allMeta = db.AllMeta();
            RefreshGroupFilter();
            Draw();
            foreach (var batch in repos.Chunk(6)) { await Task.WhenAll(batch.Select(r => Refresh(r, false))); Draw(); }
            workspace.Prune(repos.Select(r => r.Id).ToHashSet());
            foreach (var id in runViews.Keys.Concat(fileViews.Keys).Where(id => repos.All(r => r.Id != id)).Distinct().ToList()) DropViews(id);
            selected = null;
            KeepDraft();
            shownKey = null;
            Present();
            Draw();
        }
        finally
        {
            var fade = new DoubleAnimation(1, 0, Motion.Ms(180));
            fade.Completed += (_, _) => LoadingOverlay.Visibility = Visibility.Collapsed;
            LoadingOverlay.BeginAnimation(OpacityProperty, fade);
        }
    }

    void RefreshGroupFilter()
    {
        var savedGroup = db.GetSetting("filter_group", "Усі групи");
        var allGroupsLabel = Localization.T("Усі групи");
        var groups = allMeta.Values.Select(m => m.Group).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g).Prepend(allGroupsLabel).ToList();
        syncUi = true;
        GroupFilterCombo.ItemsSource = groups;
        GroupFilterCombo.SelectedItem = groups.Contains(savedGroup) ? savedGroup : allGroupsLabel;
        syncUi = false;
    }

    async Task Refresh(Repo r, bool redraw = true)
    {
        var status = await GitStatus.Read(r.Path);
        var (ok, text) = (status.Ok, status.Error);
        var files = status.Files;
        var head = status.Head;
        var branchName = ok ? head.Replace("## ", "").Split("...")[0] : "—";
        branches[r.Id] = branchName;
        var bracket = head.IndexOf('[');
        var sync = bracket >= 0 ? head[(bracket + 1)..].TrimEnd(']') : "";
        var hasConflict = files.Any(f => f.IsConflict);
        var state =
            !ok ? ("#D98F86", Localization.T("помилка")) :
            hasConflict ? ("#D98F86", "конфлікт") :
            files.Count > 0 ? ("#D8B47A", files.Count.ToString()) :
            sync.Length > 0 ? ("#B9C9E4", sync) : ("#8D949C", "");
        var changed = !states.TryGetValue(r.Id, out var old) || old != state;
        if (changed && hasConflict && old.Item2 != Localization.T("конфлікт"))
            NotifyWindows(Localization.T("Конфлікт у ") + r.Name, Localization.T("Виявлено конфлікти злиття. Відкрийте панель розв'язання."), Forms.ToolTipIcon.Warning, "notify_conflicts");
        states[r.Id] = state;
        if (selected?.Id == r.Id)
        {

            Info.Text = ok ? r.Path : text;
            var num = await Git.Read(r.Path, "diff", "HEAD", "--numstat", "-z");
            if (selected != r) return;
            var counts = num.Ok ? GitStatus.ParseNumstat(num.Text) : new Dictionary<string, string>();

            var items = new List<ChangeItem>();
            stagedCount = 0;
            foreach (var f in files)
            {
                if (f.IsStaged) stagedCount++;
                var color = f.IsConflict ? "#D98F86" : f.IsStaged ? "#7CA998" : "#D8B47A";
                var right = f.IsConflict ? Localization.T("конфлікт") : f.IsUntracked ? Localization.T("новий") : counts.GetValueOrDefault(f.Path, f.IsStaged ? "staged" : Localization.T("змінено"));
                items.Add(new ChangeItem(f.Xy, f.Path, right, color, f.IsStaged, f.IsUntracked, f.IsConflict, f.OrigPath));
            }
            ChangesList.ItemsSource = items;
            ConflictBar.Visibility = hasConflict ? Visibility.Visible : Visibility.Collapsed;
            CommitButton.Content = stagedCount > 0
                ? Localization.T("Закомітити staged ({0})", stagedCount)
                : Localization.T("Закомітити всі зміни ({0})", files.Count);
            Facts.ItemsSource = new[]
            {
                new Row(Localization.T("Гілка"), branchName),
                new Row(Localization.T("Віддалена"), sync.Length > 0 ? sync : Localization.T("без розбіжностей"), "#B9C9E4"),
                new Row(Localization.T("Акаунт"), AccountService.Effective(db, r.Id) ?? Localization.T("системний Git"))
            };
            Account.Text = Localization.T("Використовується: {0}", AccountService.Effective(db, r.Id) ?? Localization.T("системний Git"));
            UpdateChangeButtons();
        }
        if (redraw && changed) Draw();
        UpdateStatusBar();
        Localization.Apply(this);
    }
    string filter = "all";
    int Count(string color) => repos.Count(r => states.TryGetValue(r.Id, out var v) && v.Color == color);
    void Filter(object s, RoutedEventArgs e)
    {
        filter = (string)((RadioButton)s).Tag;
        db.SetSetting("filter_state", filter);
        Draw();
    }
    void FilterChanged(object s, RoutedEventArgs e)
    {
        db.SetSetting("filter_fav", FavOnly.IsChecked == true ? "1" : "0");
        Draw();
    }
    void GroupFilterChanged(object s, SelectionChangedEventArgs e)
    {
        if (syncUi || GroupFilterCombo.SelectedItem is not string g) return;
        db.SetSetting("filter_group", g);
        Draw();
    }
    void SearchFilterChanged(object s, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchFilterBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchFilterBox.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        Draw();
    }

    void ClearSearch(object s, RoutedEventArgs e)
    {
        SearchFilterBox.Text = "";
        SearchFilterBox.Focus();
    }


    void SearchKeys(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ClearSearch(s, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            var first = DesktopReposList.Items.OfType<RepoRow>().FirstOrDefault();
            if (first != null)
            {
                Select(first.Repo);
                e.Handled = true;
            }
        }
    }
    async void RefreshAllClick(object s, RoutedEventArgs e)
    {
        RefreshAllBtn.IsEnabled = false;
        await Reload();
        RefreshAllBtn.IsEnabled = true;
    }
    void Draw()
    {
        var favOnly = FavOnly.IsChecked == true;
        var grp = GroupFilterCombo.SelectedItem as string ?? "Усі групи";
        var q = SearchFilterBox.Text.Trim();
        var shown = repos.Where(r =>
        {
            if (filter != "all" && !(states.TryGetValue(r.Id, out var v) && v.Color == filter)) return false;
            var meta = allMeta.GetValueOrDefault(r.Id);
            if (favOnly && meta?.Favorite != true) return false;
            if (grp != Localization.T("Усі групи") && !string.Equals(meta?.Group, grp, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(q) &&
                !r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(meta?.Group.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(meta?.Tags.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                return false;
            return true;
        }).ToList();
        All.Content = Localization.T("Усі") + " " + repos.Count;
        Dirty.Content = Localization.T("Зі змінами") + " " + Count("#D8B47A");
        Sync.Content = Localization.T("Не синхронізовані") + " " + Count("#B9C9E4");
        Bad.Content = Localization.T("Конфлікти") + " " + Count("#D98F86");

        var rows = shown.Select(r =>
        {
            var st = states.TryGetValue(r.Id, out var v) ? v : ("#8D949C", "");
            var statusLabel = st.Item1 switch
            {
                "#D98F86" => Localization.T(st.Item2),
                "#D8B47A" => Localization.T("зміни ({0})", st.Item2),
                "#B9C9E4" => st.Item2,
                _ => Localization.T("чисто")
            };
            return new RepoRow(r, r.Name, r.Path, st.Item1, st.Item2, statusLabel, branches.GetValueOrDefault(r.Id, "—"), AccountService.Effective(db, r.Id) ?? "системний");
        }).ToList();

        var hasQuery = !string.IsNullOrWhiteSpace(q);

        syncUi = true;
        DesktopReposList.ItemsSource = rows;
        var selRow = rows.FirstOrDefault(x => x.Repo.Id == selected?.Id);
        DesktopReposList.SelectedItem = selRow;
        syncUi = false;

        if (workspace.Active?.Kind == Workspace.Day) DrawDay();
        if (workspace.Active == null) DrawHome();
        var attention = states.Values.Any(v => v.Badge != "");
        if (attention != trayAttention) { trayAttention = attention; tray.Icon = TrayIcon.Make(attention); }
        Localization.Apply(this);
    }

    void AnimateEmptyLogo()
    {
        if (EmptyLogo.RenderTransform is not ScaleTransform scale) return;
        EmptyLogo.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, Motion.Ms(420))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(.92, 1, Motion.Ms(520))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(.92, 1, Motion.Ms(520))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    void ExitApp(object s, RoutedEventArgs e)
    {
        if (!CanDiscardEdits()) return;
        quitting = true;
        tray.Dispose();
        Application.Current.Shutdown();
    }
    async Task LoadDetails(Repo r)
    {
        var (ok, text) = await Git.Run(r.Path, "branch", "--format=%(refname:short)");
        var log = await Git.Read(r.Path, "log", "-25", "--date=format:%d.%m %H:%M", "--format=%H%x09%h%x09%s%x09%cd");
        var diff = await Git.Read(r.Path, "diff", "HEAD", "--no-ext-diff");
        var accounts = await AccountService.Visible(db);
        if (selected != r) return;

        var commitRows = log.Ok
            ? log.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split('\t'))
                .Where(p => p.Length == 4)
                .Select(p => new CommitRow(p[0], p[1], p[2], p[3].Trim()))
                .ToArray()
            : Array.Empty<CommitRow>();

        DesktopCommitsList.ItemsSource = commitRows;
        DesktopDiffTitle.Text = "Робочий diff (HEAD)";
        RenderDiff(string.IsNullOrWhiteSpace(diff.Text) ? Localization.T("Немає незакомічених змін у робочому дереві.") : diff.Text);
        _ = LoadPulseAsync(r);

        var remote = await Git.Read(r.Path, "branch", "-r", "--format=%(refname:short)");
        var graphLog = await Git.Read(r.Path, GitGraph.LogArguments);
        if (selected != r) return;
        static string[] Lines(string t) => t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var localNames = ok ? Lines(text) : Array.Empty<string>();
        var remoteNames = remote.Ok ? Lines(remote.Text).Where(x => x.Contains('/') && !x.EndsWith("/HEAD")).ToArray() : Array.Empty<string>();
        Branches.Show(r.Path,
            graphLog.Ok ? GitGraph.Build(graphLog.Text) : new List<GraphRow>(),
            localNames, remoteNames,
            branches.GetValueOrDefault(r.Id, ""));
        loading = true;
        var def = db.GetSetting("default_account");
        var choices = new List<string>
        {
            Localization.T("Типовий акаунт ({0})", def.Length > 0 ? def : Localization.T("системний Git")),
            Localization.T("Системні налаштування Git")
        };
        choices.AddRange(accounts);
        var own = db.Login(r.Id);
        if (own is { Length: > 0 } && !choices.Contains(own)) choices.Add(own); // logged out or removed: keep it visible
        Accounts.ItemsSource = choices;
        Accounts.SelectedIndex = own == null ? 0 : own.Length == 0 ? 1 : choices.IndexOf(own);
        loading = false;
        RefreshPluginActions();
        Localization.Apply(this);
    }

    void RefreshPluginActions()
    {
        PluginButtons.Children.Clear();
        if (selected is not { } r) { PluginsSection.Visibility = Visibility.Collapsed; return; }
        var ctx = new PluginContext(r.Name, r.Path, branches.GetValueOrDefault(r.Id, ""));
        var plugins = PluginManager.LoadAll(db).Where(p => p.Enabled).ToList();
        foreach (var plugin in plugins)
        {
            foreach (var action in plugin.ActionsFactory(ctx))
            {
                var btn = new Button { Content = action.Title, ToolTip = plugin.Name };
                btn.Click += async (_, _) =>
                {
                    Output.Text = Localization.T("Виконується ({plugin.Name})…").Replace("{plugin.Name}", plugin.Name);
                    try { Output.Text = await action.Run(ctx); }
                    catch (Exception ex) { Output.Text = Localization.T("Помилка плагіна: {0}", ex.Message); }
                };
                PluginButtons.Children.Add(btn);
            }
        }
        PluginsSection.Visibility = PluginButtons.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void DesktopRepoPicked(object s, SelectionChangedEventArgs e)
    {
        if (!syncUi && DesktopReposList.SelectedItem is RepoRow row && row.Repo.Id != selected?.Id)
            Select(row.Repo);
    }

    async void DesktopCommitPicked(object s, SelectionChangedEventArgs e)
    {
        if (selected is not { } r || DesktopCommitsList.SelectedItem is not CommitRow c) return;
        DesktopDiffTitle.Text = Localization.T("Коміт {c.Hash} — {c.Subject}") // format handled below
            .Replace("{c.Hash}", c.Hash)
            .Replace("{c.Subject}", c.Subject);
        RenderDiff("Завантаження diff…");
        var (ok, text) = await Git.Read(r.Path, "show", c.FullHash, "--stat", "--patch", "--no-ext-diff");
        if (selected != r) return;
        RenderDiff(ok ? text : "Не вдалося завантажити коміт.");
    }

    async void ShowWorkingDiff(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        DesktopCommitsList.SelectedItem = null;
        DesktopDiffTitle.Text = Localization.T("Робочий diff (HEAD)");
        var (ok, text) = await Git.Read(r.Path, "diff", "HEAD", "--no-ext-diff");
        if (selected != r) return;
        RenderDiff(ok && !string.IsNullOrWhiteSpace(text) ? text : Localization.T("Немає незакомічених змін у робочому дереві."));
    }

    void RenderDiff(string raw)
    {
        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var list = new List<DiffLine>(lines.Length);
        foreach (var line in lines)
        {
            if (line.StartsWith("+++") || line.StartsWith("---"))
                list.Add(new DiffLine(line, "#BCC5D1", "#181C22"));
            else if (line.StartsWith('+'))
                list.Add(new DiffLine(line, "#7CA998", "#13221C"));
            else if (line.StartsWith('-'))
                list.Add(new DiffLine(line, "#D98F86", "#251517"));
            else if (line.StartsWith("@@"))
                list.Add(new DiffLine(line, "#91A6C7", "#161C24"));
            else if (line.StartsWith("diff "))
                list.Add(new DiffLine(line, "#E7E8E9", "#1D2229"));
            else
                list.Add(new DiffLine(line, "#9AA3AD", "Transparent"));
        }
        DesktopDiffList.ItemsSource = list;
    }

    async Task LoadPulseAsync(Repo r)
    {
        var (ok, text) = await Git.Run(r.Path, "log", "-n", "150", "--since=14 days ago", "--format=%cd", "--date=short");
        if (selected != r) return;
        var counts = new Dictionary<string, int>();
        if (ok)
        {
            foreach (var d in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var key = d.Trim();
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        var max = Math.Max(1, counts.Values.DefaultIfEmpty(0).Max());
        var bars = new List<PulseBar>(14);
        var today = DateTime.Today;
        for (var i = 13; i >= 0; i--)
        {
            var day = today.AddDays(-i);
            var key = day.ToString("yyyy-MM-dd");
            var c = counts.GetValueOrDefault(key);
            var h = c == 0 ? 3.0 : 4.0 + Math.Round(16.0 * c / max);
            var color = c == 0 ? "#242A32" : c >= max * 0.7 ? "#B9C9E4" : "#6F839F";
            bars.Add(new PulseBar(h, color, $"{day:dd.MM}: {c} коміт(ів)"));
        }
        PulseBars.ItemsSource = bars;
    }
    async void BindAccount(object s, SelectionChangedEventArgs e)
    {
        if (loading || selected is not { } r || Accounts.SelectedIndex < 0) return;
        db.Bind(r.Id, Accounts.SelectedIndex switch { 0 => null, 1 => "", _ => (string)Accounts.SelectedItem });
        EmailSuggestions.ItemsSource = null;
        Draw();
        await Refresh(r);
        await ShowIdentityState(r);
    }

    void LoadProfile(Repo r)
    {
        var p = db.Profile(r.Id);
        AuthorNameBox.Text = p.Name;
        AuthorEmailBox.Text = p.Email;
        AutoApplyBox.IsChecked = p.AutoApply;
        EmailSuggestions.ItemsSource = null;
        EmailSuggestions.Visibility = Visibility.Collapsed;
        IdentityStatus.Text = "";
    }

    async Task ShowIdentityState(Repo r)
    {
        var check = await IdentityService.Check(db, r.Id, r.Path, AccountService.Effective(db, r.Id));
        if (selected != r) return;
        var problems = check.Blocking.Concat(check.Warnings).ToArray();
        var now = await IdentityService.Effective(r.Path);
        if (selected != r) return;
        IdentityStatus.Text = problems.Length > 0 ? string.Join("\n", problems) : Localization.T("Коміти підписуватимуться: {0} <{1}>", now.Name, now.Email);
        if (check.CanSync) Output.Text = IdentityStatus.Text + "\n" + Localization.T("Щоб синхронізувати, відкрийте вкладку «Проєкт».");
    }

    bool SaveProfileFields(Repo r)
    {
        try
        {
            db.SetProfile(r.Id, AuthorNameBox.Text, AuthorEmailBox.Text, AutoApplyBox.IsChecked == true);
            return true;
        }
        catch (ArgumentException ex) { IdentityStatus.Text = ex.Message; return false; }
    }

    async void SaveProfile(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || !SaveProfileFields(r)) return;
        await IdentityService.AutoApply(db, r.Id, r.Path);
        await ShowIdentityState(r);
    }

    async void SyncIdentity(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || !SaveProfileFields(r)) return;
        var p = db.Profile(r.Id);
        var local = await IdentityService.Local(r.Path);
        var differs = (local.Name.Length > 0 && local.Name != p.Name) || (local.Email.Length > 0 && local.Email != p.Email);
        if (differs && !Dialog.Confirm(this, Localization.T("Замінити Git config репозиторію?"),
            Localization.T("Зараз: {0} <{1}>. Буде записано: {2} <{3}>.", local.Name, local.Email, p.Name, p.Email),
            Localization.T("Замінити"))) return;
        var (ok, text) = await IdentityService.Apply(db, r.Id, r.Path);
        if (ok) await ShowIdentityState(r); else IdentityStatus.Text = text;
    }

    async void LoadAccountEmails(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        var login = AccountService.Effective(db, r.Id);
        if (login == null) { IdentityStatus.Text = Localization.T("Спершу виберіть акаунт GitHub."); return; }
        IdentityStatus.Text = Localization.T("Завантаження…");
        var (ok, value, error) = await IdentityService.Fetch(db, login);
        if (selected != r) return;
        if (!ok || value == null) { IdentityStatus.Text = error; return; }
        if (AuthorNameBox.Text.Trim().Length == 0) AuthorNameBox.Text = value.Name;
        EmailSuggestions.ItemsSource = value.Emails;
        EmailSuggestions.Visibility = Visibility.Visible;
        IdentityStatus.Text = value.Complete
            ? Localization.T("Виберіть підтверджену адресу.")
            : Localization.T("GitHub не дав доступу до списку адрес (потрібен дозвіл user:email). Доступна приватна noreply-адреса.");
    }

    void EmailPicked(object s, SelectionChangedEventArgs e)
    {
        if (EmailSuggestions.SelectedItem is string email) AuthorEmailBox.Text = email;
    }

    /// <summary>Stops a commit without an author and asks before using a suspicious one.</summary>
    async Task<bool> ConfirmIdentity(Repo r)
    {
        await IdentityService.AutoApply(db, r.Id, r.Path);
        var check = await IdentityService.Check(db, r.Id, r.Path, AccountService.Effective(db, r.Id));
        if (check.Blocking.Count > 0)
        {
            Output.Text = string.Join("\n", check.Blocking) + "\n" + Localization.T("Налаштуйте профіль комітів на вкладці «Проєкт».");
            return false;
        }
        return check.Warnings.Count == 0 || Dialog.Confirm(this, Localization.T("Перевірте автора коміту"),
            string.Join("\n\n", check.Warnings), Localization.T("Усе одно закомітити"));
    }

    async void LoginAccount(object s, RoutedEventArgs e)
    {
        await OpenSettingsPageAsync();
        settingsView?.ShowSection(3);
    }

    long? busyRepo;
    CancellationTokenSource? operationCts;

    void CancelOperation(object s, RoutedEventArgs e) => operationCts?.Cancel();

    /// <summary>Token for a network step; shows the Cancel button. Pull is excluded: stopping a merge midway is not safe.</summary>
    CancellationToken Cancellable()
    {
        operationCts = new CancellationTokenSource();
        CancelOpBtn.Visibility = Visibility.Visible;
        return operationCts.Token;
    }

    void EndCancellable()
    {
        CancelOpBtn.Visibility = Visibility.Collapsed;
        operationCts?.Dispose();
        operationCts = null;
    }

    Task<bool> Execute(params string[] args) => selected is { } r ? Execute(r, args) : Task.FromResult(false);

    async Task<bool> Execute(Repo r, params string[] args)
    {
        if (!Actions.IsEnabled) return false;
        var remote = args[0] is "fetch" or "pull" or "push";
        var login = remote ? AccountService.Effective(db, r.Id) : null;
        if (AccountService.Check(db, login) is { } refused) { Output.Text = refused; return false; }
        Actions.IsEnabled = false;
        busyRepo = r.Id;
        BeginOperation($"git {args[0]}…");
        BeginPresenceOperation(args[0]);
        Output.Text = Localization.T("Виконується…");
        try
        {
            var fileCommand = args[0] is "add" or "reset" or "checkout" or "rm";
            var (ok, text) = remote
                ? await Git.Remote(r.Path, login, args[0] == "pull" ? default : Cancellable(), args)
                : fileCommand ? await Git.Files(r.Path, args) : await Git.Run(r.Path, args);
            Report(r, text.Length > 0 ? text : ok ? Localization.T("Готово") : Localization.T("Помилка Git"));
            history.Insert(0, new Ev(DateTime.Now.ToString("HH:mm"), r.Name,
                $"git {args[0]}: {Localization.T(ok ? "виконано" : "помилка")}"));

            if (!ok)
                NotifyWindows(Localization.T("Помилка git {args[0]}").Replace("{args[0]}", args[0]), $"{r.Name}: {text.Split('\n')[0]}", Forms.ToolTipIcon.Error, "notify_errors");
            else if (args[0] is "fetch" or "pull" or "push" or "merge")
                NotifyWindows(Localization.T("Завершено git {args[0]}").Replace("{args[0]}", args[0]), Localization.T("{r.Name}: операцію виконано.").Replace("{r.Name}", r.Name), Forms.ToolTipIcon.Info, "notify_long_ops");

            Toast($"{r.Name} · git {args[0]}: {Localization.T(ok ? "виконано" : "помилка")}", ok);

            await Refresh(r);
            await LoadDetails(r);
            return ok;
        }
        finally
        {
            EndCancellable();
            busyRepo = null;
            EndPresenceOperation();
            EndOperation();
            Actions.IsEnabled = true;
            Localization.Apply(this);
        }
    }
    /// <summary>Messages of Git operations name their repository: the user may be on another tab by then.</summary>
    void Report(Repo r, string text) => Output.Text = $"[{r.Name}] {text}";

    void ClearDraft(Repo r)
    {
        if (selected?.Id == r.Id) Message.Text = "";
        else if (workspace.Find(Workspace.Repo + ":" + r.Id) is { } tab) tab.Draft = "";
    }

    async void Op(object s, RoutedEventArgs e) => await Execute(Args((string)((Button)s).Tag));
    static string[] Args(string name) => name switch
    {
        "Fetch" => new[] { "fetch", "--prune" },
        "Pull" => new[] { "pull", "--ff-only" },
        "Push" => new[] { "push" },
        "Stash" => new[] { "stash", "push", "-u" },
        "Stash pop" => new[] { "stash", "pop" },
        "Log" => new[] { "log", "--oneline", "-30" },
        _ => new[] { "diff", "HEAD", "--no-ext-diff" }
    };
    async void Switch(object? s, EventArgs e)
    {
        if (selected is not { } r || Branches.Selected is not { } b) return;
        if (!b.IsRemote)
        {
            await Execute("switch", b.Name);
            return;
        }
        var local = b.Name.StartsWith("origin/", StringComparison.OrdinalIgnoreCase)
            ? b.Name.Substring("origin/".Length) : b.Name;
        var exists = await Git.Run(r.Path, "show-ref", "--verify", "--quiet", "refs/heads/" + local);
        await Execute(exists.Ok ? new[] { "switch", local } : new[] { "switch", "-c", local, "--track", b.Name });
    }
    async void Create(object s, RoutedEventArgs e) => await CreateBranch("");

    async Task CreateBranch(string from)
    {
        if (selected is not { } r) return;
        var locals = await Git.Read(r.Path, "branch", "--format=%(refname:short)");
        var remotes = await Git.Read(r.Path, "branch", "-r", "--format=%(refname:short)");
        if (selected != r) return;
        static string[] Lines(bool ok, string t) => ok ? t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
        var names = Lines(locals.Ok, locals.Text);
        var bases = names.Concat(Lines(remotes.Ok, remotes.Text).Where(x => x.Contains('/') && !x.EndsWith("/HEAD"))).ToArray();
        if (Dialog.NewBranch(this, names, bases, from) is not { } choice || selected != r) return;

        var args = choice.Switch ? new List<string> { "switch", "-c", choice.Name } : new List<string> { "branch", choice.Name };
        if (choice.From.Length > 0)
        {
            // A new name must not start tracking the remote branch it was cut from.
            args.Insert(1, "--no-track");
            args.Add(choice.From);
        }
        await Execute(args.ToArray());
    }

    void OpenPalette(object s, RoutedEventArgs e)
    {
        ShowOverlay(Palette, PaletteCard);
        Query.Text = ""; Find(s, null); Query.Focus();
    }

    void ContextMenuOpened(object s, RoutedEventArgs e)
    {
        if (s is not ContextMenu menu || AnimationsDisabled()) return;
        menu.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.Ms(140)));
        if (menu.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.96, 1, Motion.Ms(160)));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.96, 1, Motion.Ms(160)));
        }
    }
    void Keys(object s, KeyEventArgs e)
    {
        if (SettingUp) return;
        if (e.Key == Key.Escape && Palette.Visibility != Visibility.Visible && Sheet.Visibility != Visibility.Visible
            && SettingsOverlay.Visibility == Visibility.Visible) { CloseSettingsPage(); e.Handled = true; return; }
        if (e.Key == Key.Escape && Sheet.Visibility == Visibility.Visible) { HideOverlay(Sheet, SheetCard); e.Handled = true; return; }
        var shown = Palette.Visibility == Visibility.Visible;
        var paletteHotkey = db.GetSetting("hotkey_palette", "Ctrl+K");
        var isPaletteKey = (paletteHotkey == "Ctrl+P" && e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control)
            || (paletteHotkey != "Ctrl+P" && e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control);
        var refreshHotkey = db.GetSetting("hotkey_refresh", "F5");
        var isRefreshKey = (refreshHotkey == "Ctrl+R" && e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control)
            || (refreshHotkey != "Ctrl+R" && e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None);

        if (e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control) { if (workspace.Active is { } tab) CloseTab(tab.Key); }
        else if (e.Key == Key.Tab && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { workspace.Cycle(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); Present(); }
        else if (e.Key == Key.J && Keyboard.Modifiers == ModifierKeys.Control) TogglePanel(this, new RoutedEventArgs());
        else if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control) _ = OpenSettingsPageAsync();
        else if (e.Key == Key.D1 && Keyboard.Modifiers == ModifierKeys.Control) SetView("changes");
        else if (e.Key == Key.D2 && Keyboard.Modifiers == ModifierKeys.Control) SetView("history");
        else if (e.Key == Key.D3 && Keyboard.Modifiers == ModifierKeys.Control) SetView("files");
        else if (e.Key == Key.D4 && Keyboard.Modifiers == ModifierKeys.Control) SetView("branches");
        else if (isRefreshKey) _ = Reload();
        else if (isPaletteKey) OpenPalette(s, e);
        else if (shown && e.Key == Key.Escape) HideOverlay(Palette, PaletteCard);
        else if (shown && e.Key == Key.Enter) Pick(s, e);
        else if (shown && e.Key is Key.Down or Key.Up) Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Math.Max(0, Results.Items.Count - 1));
        else return;
        e.Handled = true;
    }
    async void SaveAndSend(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || !Actions.IsEnabled) return;
        var login = AccountService.Effective(db, r.Id);
        if (AccountService.Check(db, login) is { } refused) { Output.Text = refused; return; }
        var message = Message.Text; // read now: the tab may change while we work
        Actions.IsEnabled = false;
        busyRepo = r.Id;
        BeginOperation(Localization.T("Синхронізація…"));
        BeginPresenceOperation("sync");
        try
        {
            var status = await GitStatus.Read(r.Path);
            if (!status.Ok) { Report(r, status.Error); return; }
            var changes = status.Files;
            if (changes.Any(f => f.IsConflict)) { Output.Text = Localization.T("Спершу розв'яжіть конфлікти у списку змін."); return; }
            if (changes.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(message)) { Output.Text = Localization.T("Напишіть, що ви змінили, і натисніть ще раз."); Message.Focus(); return; }
                if (!await ConfirmIdentity(r)) return;
                var all = !changes.Any(f => f.IsStaged);
                if (!Dialog.Confirm(this, Localization.T("Зберегти й надіслати?"),
                    all ? Localization.T("У коміт потраплять усі зміни ({changes.Length}).").Replace("{changes.Length}", changes.Count.ToString())
                        : Localization.T("У коміт потраплять лише додані файли."),
                    Localization.T("Надіслати"))) return;
                if (all)
                {
                    var added = await Git.Run(r.Path, "add", "-A");
                    if (!added.Ok) { Report(r, added.Text); return; }
                }
                var commit = await Git.Run(r.Path, "commit", "-m", message);
                if (!commit.Ok) { Report(r, commit.Text); return; }
                ClearDraft(r);
            }
            Report(r, Localization.T("Синхронізація…"));
            if ((await Git.Run(r.Path, "rev-parse", "--abbrev-ref", "@{u}")).Ok)
            {
                var pull = await Git.Remote(r.Path, login, default, "pull", "--no-rebase", "--no-edit");
                if (!pull.Ok) { Toast(Localization.T("Не вдалося отримати зміни"), false); Report(r, Localization.T("Коміт збережено локально, але отримати зміни не вдалося. Якщо є конфлікт, розв'яжіть його у списку змін.\n") + pull.Text); return; }
            }
            var push = await Git.Remote(r.Path, login, Cancellable(), "push");
            Toast(Localization.T(push.Ok ? "Готово: все надіслано." : "Не вдалося надіслати зміни"), push.Ok);
            Report(r, push.Ok ? Localization.T("Готово: все надіслано.") : Localization.T("Коміт збережено локально, але не надіслано.\n") + push.Text);
        }
        finally
        {
            await Refresh(r);
            await LoadDetails(r);
            EndCancellable();
            busyRepo = null;
            EndPresenceOperation();
            EndOperation();
            Actions.IsEnabled = true;
            Localization.Apply(this);
        }
    }
    async void Commit(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || string.IsNullOrWhiteSpace(Message.Text)) return;
        var message = Message.Text;
        var stageAll = stagedCount == 0;
        if (!await ConfirmIdentity(r) || selected != r) return;
        if (stageAll && !await Execute(r, "add", "-A")) return;
        if (await Execute(r, "commit", "-m", message)) ClearDraft(r);
    }

    async void ChangeSelected(object s, SelectionChangedEventArgs e)
    {
        UpdateChangeButtons();
        if (selected is not { } r || ChangesList.SelectedItems.Count == 0) return;
        if (ChangesList.SelectedItems[^1] is not ChangeItem item) return;
        DesktopDiffTitle.Text = item.Left;
        var (ok, text) = await Git.Read(r.Path, "--literal-pathspecs", "diff", "HEAD", "--no-ext-diff", "--", item.Left);
        if (selected == r && ChangesList.SelectedItems.Contains(item))
            RenderDiff(!ok ? text : text.Length > 0 ? text : Localization.T("Новий файл: відмінності з'являться після «Додати»."));
    }

    void UpdateChangeButtons()
    {
        var items = ChangesList.SelectedItems.Cast<ChangeItem>().ToArray();
        StageBtn.IsEnabled = items.Length > 0 && items.Any(i => !i.IsStaged || i.IsConflict);
        UnstageBtn.IsEnabled = items.Length > 0 && items.Any(i => i.IsStaged);
        DiscardBtn.IsEnabled = items.Length > 0;
    }

    async void StageSelected(object s, RoutedEventArgs e)
    {
        var files = ChangesList.SelectedItems.Cast<ChangeItem>()
            .Where(i => !i.IsStaged || i.IsConflict)
            .Select(i => i.Left)
            .ToArray();
        if (files.Length > 0)
            await Execute(new[] { "add", "--" }.Concat(files).ToArray());
    }

    async void UnstageSelected(object s, RoutedEventArgs e)
    {
        var files = ChangesList.SelectedItems.Cast<ChangeItem>()
            .Where(i => i.IsStaged)
            .Select(i => i.Left)
            .ToArray();
        if (files.Length > 0)
            await Execute(new[] { "reset", "HEAD", "--" }.Concat(files).ToArray());
    }

    async void DiscardSelected(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        var items = ChangesList.SelectedItems.Cast<ChangeItem>().ToArray();
        if (items.Length == 0) return;
        var prompt = items.Length == 1
            ? Localization.T("Усі локальні зміни у файлі {0} буде безповоротно втрачено.", items[0].Left)
            : Localization.T("Усі локальні зміни у {0} вибраних файлах буде безповоротно втрачено.", items.Length);
        if (!Dialog.Confirm(this, Localization.T("Відкинути зміни?"), prompt, Localization.T("Відкинути")))
            return;
        Actions.IsEnabled = false;
        try
        {
            var backup = Path.Combine(db.BackupDir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"), r.Name);
            var entries = items.Select(i => new StatusEntry(i.StateTag, i.Left, i.OrigPath)).ToArray();
            var (ok, text) = await GitStatus.Discard(r.Path, entries, backup);
            Report(r, ok ? Localization.T("Зміни відкинуто. Копія: {0}", backup) : text);
        }
        finally { Actions.IsEnabled = true; }
        await Refresh(r);
        await LoadDetails(r);
    }

    async void ResolveOurs(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || ChangesList.SelectedItem is not ChangeItem item) return;
        if (await Execute(r, "checkout", "--ours", "--", item.Left))
            await Execute(r, "add", "--", item.Left);
    }

    async void ResolveTheirs(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || ChangesList.SelectedItem is not ChangeItem item) return;
        if (await Execute(r, "checkout", "--theirs", "--", item.Left))
            await Execute(r, "add", "--", item.Left);
    }

    async void ResolveMark(object s, RoutedEventArgs e)
    {
        if (ChangesList.SelectedItem is not ChangeItem item) return;
        await Execute("add", "--", item.Left);
    }

    void OpenConflictInEditor(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || ChangesList.SelectedItem is not ChangeItem item) return;
        LaunchEditor(Path.Combine(r.Path, item.Left));
    }

    async void MergeBranch(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || Branches.Selected is not { } node) return;
        var branch = node.Name;
        if (!Dialog.Confirm(this, Localization.T("Злити гілку?"),
            Localization.T("Виконати merge гілки «{branch}» у поточну гілку?").Replace("{branch}", branch),
            Localization.T("Злити")))
            return;
        await Execute("merge", branch);
    }

    async void DeleteBranch(object s, RoutedEventArgs e)
    {
        if (selected is not { } r || Branches.Selected is not { } node || node.IsRemote) return;
        var branch = node.Name;
        if (!Dialog.Confirm(this, Localization.T("Видалити гілку?"),
            Localization.T("Видалити локальну гілку «{branch}»?").Replace("{branch}", branch),
            Localization.T("Видалити")))
            return;
        var (ok, text) = await Git.Run(r.Path, "branch", "-d", branch);
        if (!ok && text.Contains("not fully merged", StringComparison.OrdinalIgnoreCase))
        {
            if (Dialog.Confirm(this, Localization.T("Гілка не злита"),
                Localization.T("Гілка «{branch}» має незлиті зміни. Видалити примусово (-D)?").Replace("{branch}", branch),
                Localization.T("Видалити примусово")))
                await Execute(r, "branch", "-D", branch);
        }
        else
        {
            Output.Text = text.Length > 0 ? text : ok ? Localization.T("Гілку видалено") : Localization.T("Помилка");
            await Refresh(r);
            await LoadDetails(r);
        }
    }

    void ToggleFavorite(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        var meta = allMeta.GetValueOrDefault(r.Id) ?? db.GetMeta(r.Id);
        var nextFav = !meta.Favorite;
        db.SetMeta(r.Id, meta.Group, meta.Tags, nextFav);
        allMeta[r.Id] = meta with { Favorite = nextFav };
        SetFavoriteIcon(nextFav);
        Draw();
    }

    void SaveRepoMeta(object s, RoutedEventArgs e)
    {
        if (syncUi || selected is not { } r) return;
        var meta = allMeta.GetValueOrDefault(r.Id) ?? db.GetMeta(r.Id);
        var grp = RepoGroupBox.Text.Trim();
        var tags = RepoTagsBox.Text.Trim();
        db.SetMeta(r.Id, grp, tags, meta.Favorite);
        allMeta[r.Id] = new RepoMeta(r.Id, grp, tags, meta.Favorite);
        RefreshGroupFilter();
        Draw();
    }

    void LaunchEditor(string targetPath)
    {
        var editor = db.GetSetting("default_editor", "code");
        var psi = new System.Diagnostics.ProcessStartInfo(editor) { UseShellExecute = true };
        psi.ArgumentList.Add(targetPath);
        try { System.Diagnostics.Process.Start(psi); }
        catch (Exception ex) { Output.Text = Localization.T("Не вдалося запустити редактор: ") + ex.Message; }
    }

    void OpenInEditor(object s, RoutedEventArgs e) { if (selected is { } r) LaunchEditor(r.Path); }

    void OpenInExplorer(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true };
        psi.ArgumentList.Add(r.Path);
        try { System.Diagnostics.Process.Start(psi); }
        catch (Exception ex) { Output.Text = ex.Message; }
    }

    void OpenInTerminal(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        try
        {
            var wt = new System.Diagnostics.ProcessStartInfo("wt.exe") { UseShellExecute = true };
            wt.ArgumentList.Add("-d");
            wt.ArgumentList.Add(r.Path);
            System.Diagnostics.Process.Start(wt);
        }
        catch
        {
            var ps = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = true, WorkingDirectory = r.Path };
            try { System.Diagnostics.Process.Start(ps); } catch (Exception ex) { Output.Text = ex.Message; }
        }
    }

    async void OpenOnGitHub(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        var (ok, url) = await Git.Run(r.Path, "remote", "get-url", "origin");
        if (!ok || string.IsNullOrWhiteSpace(url)) { Output.Text = Localization.T("Remote origin не налаштовано."); return; }
        url = url.Trim();
        if (url.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
            url = "https://github.com/" + url["git@github.com:".Length..];
        if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            url = url[..^4];
        if (url.StartsWith("ssh://git@github.com/", StringComparison.OrdinalIgnoreCase))
            url = "https://github.com/" + url["ssh://git@github.com/".Length..];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "github.com")
        {
            Output.Text = Localization.T("Remote origin не веде на github.com.");
            return;
        }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com" + uri.AbsolutePath) { UseShellExecute = true }); }
        catch (Exception ex) { Output.Text = ex.Message; }
    }

    async void ShowPullRequests(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        Output.Text = Localization.T("Завантаження Pull Requests…");
        var login = AccountService.Effective(db, r.Id);
        if (AccountService.Check(db, login) is { } refused) { Output.Text = refused; return; }
        var (ok, json) = await Git.Gh(login, r.Path, default, "pr", "list", "--state", "open", "--limit", "20", "--json", "number,title,headRefName,url");
        if (!ok) { Output.Text = json; return; }
        var urls = new List<string>();
        var rows = new List<string>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var num = el.GetProperty("number").GetInt32();
                var title = el.GetProperty("title").GetString() ?? "";
                var head = el.GetProperty("headRefName").GetString() ?? "";
                var url = el.GetProperty("url").GetString() ?? "";
                rows.Add($"#{num}  {title}  [{head}]");
                urls.Add(url);
            }
        }
        catch (Exception ex) { Output.Text = ex.Message; return; }
        Output.Text = "";
        if (rows.Count == 0) { ShowSheet($"Pull Requests — {r.Name}", new[] { Localization.T("Відкритих Pull Requests немає.") }, (Localization.T("Закрити"), () => { })); return; }
        ShowSheet($"Pull Requests — {r.Name}", rows, (Localization.T("Закрити"), () => { }), (Localization.T("Відкрити на GitHub"), () =>
        {
            if (SheetList.SelectedIndex >= 0 && SheetList.SelectedIndex < urls.Count)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(urls[SheetList.SelectedIndex]) { UseShellExecute = true });
        }));
    }

    async void ShowIssues(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        Output.Text = Localization.T("Завантаження Issues…");
        var login = AccountService.Effective(db, r.Id);
        if (AccountService.Check(db, login) is { } refused) { Output.Text = refused; return; }
        var (ok, json) = await Git.Gh(login, r.Path, default, "issue", "list", "--state", "open", "--limit", "20", "--json", "number,title,url");
        if (!ok) { Output.Text = json; return; }
        var urls = new List<string>();
        var rows = new List<string>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var num = el.GetProperty("number").GetInt32();
                var title = el.GetProperty("title").GetString() ?? "";
                var url = el.GetProperty("url").GetString() ?? "";
                rows.Add($"#{num}  {title}");
                urls.Add(url);
            }
        }
        catch (Exception ex) { Output.Text = ex.Message; return; }
        Output.Text = "";
        if (rows.Count == 0) { ShowSheet($"Issues — {r.Name}", new[] { Localization.T("Відкритих Issues немає.") }, (Localization.T("Закрити"), () => { })); return; }
        ShowSheet($"Issues — {r.Name}", rows, (Localization.T("Закрити"), () => { }), (Localization.T("Відкрити на GitHub"), () =>
        {
            if (SheetList.SelectedIndex >= 0 && SheetList.SelectedIndex < urls.Count)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(urls[SheetList.SelectedIndex]) { UseShellExecute = true });
        }));
    }

    async void ScanFolder(object s, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Localization.T("Виберіть папку для сканування репозиторіїв") };
        if (dialog.ShowDialog(this) != true) return;
        var found = await Task.Run(() => Git.ScanRepositories(dialog.FolderName));
        if (found.Count == 0)
        {
            ShowSheet(Localization.T("Git-репозиторіїв у вибраній папці не знайдено."), null, (Localization.T("Закрити"), () => { }));
            return;
        }
        ShowSheet(Localization.T("Знайдено репозиторіїв: {0}. Додати всі до NEXUS?", found.Count), found,
            (Localization.T("Скасувати"), () => { }), (Localization.T("Додати всі"), async () =>
        {
            foreach (var p in found) db.Add(new DirectoryInfo(p).Name, p);
            await Reload();
        }));
    }

    async void Add(object s, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog() != true) return;
        var (ok, text) = await Git.Run(dialog.FolderName, "rev-parse", "--show-toplevel");
        if (!ok) { Output.Text = text; return; }
        var root = Path.GetFullPath(text.Trim());
        db.Add(new DirectoryInfo(root).Name, root);
        await Reload();
    }
    void CreateRepository(object s, RoutedEventArgs e)
    {
        var w = new CreateRepositoryWindow(db);
        CreateRepositoryHost.Content = w;
        CreateRepositoryOverlay.Visibility = Visibility.Visible;
        w.CloseRequested += () => CreateRepositoryOverlay.Visibility = Visibility.Collapsed;
        w.Completed += async (path, name, login) =>
        {
            db.Add(name, path);
            db.Bind(db.All().First(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)).Id, login);
            await Reload();
        };
        w.CloseRequested += () => CreateRepositoryHost.Content = null;
    }
    void Remove(object s, RoutedEventArgs e)
    {
        if (selected is not { } r) return;
        ShowSheet(Localization.T("Прибрати {r.Name} зі списку? Файли залишаться на диску.").Replace("{r.Name}", r.Name),
            null, (Localization.T("Скасувати"), () => { }), (Localization.T("Прибрати зі списку"), async () =>
            {
                if (workspace.Find(Workspace.Repo + ":" + r.Id) is { } tab && !CloseTab(tab.Key)) return;
                db.Remove(r.Id);
                await Reload();
            }));
    }
    void ShowSheet(string title, IEnumerable<string>? items, params (string Text, Action Run)[] buttons)
    {
        SheetTitle.Text = Localization.T(title);
        SheetList.ItemsSource = items;
        SheetListBox.Visibility = items == null ? Visibility.Collapsed : Visibility.Visible;
        SheetButtons.Children.Clear();
        for (var i = 0; i < buttons.Length; i++)
        {
            var (text, run) = buttons[i];
            var b = new Button { Content = Localization.T(text) };
            if (buttons.Length > 1 && i == buttons.Length - 1)
                b.Style = (Style)Application.Current.Resources["Primary"];
            b.Click += (_, _) => { HideOverlay(Sheet, SheetCard); run(); };
            SheetButtons.Children.Add(b);
        }
        ShowOverlay(Sheet, SheetCard);
        Localization.Apply(this);
    }
    async void Nav(object s, RoutedEventArgs e)
    {
        var page = (string)((Button)s).Tag;
        (string, Action) close = (Localization.T("Закрити"), () => { });
        if (page == "Всесвіт") { GoHome(this, e); filter = "all"; All.IsChecked = true; Draw(); }
        else if (page == "Репозиторії") { ShowSheet(Localization.T(page), repos.Select(r => r.Name + "  —  " + r.Path), close, (Localization.T("Відкрити"), () => { if (SheetList.SelectedIndex >= 0) Select(repos[SheetList.SelectedIndex]); })); }
        else if (page == "Акаунти") { ShowSheet(Localization.T(page), await AccountService.Visible(db), close, (Localization.T("Увійти в акаунт"), () => LoginAccount(s, e))); }
        else if (page == "Історія") { ShowSheet(Localization.T("Історія цього запуску"), history.Select(h => $"{h.Time}  {h.Repo}  {h.Text}"), close); }
        else await OpenSettingsPageAsync();
    }

    void Adapt(object s, SizeChangedEventArgs e)
    {
        // The sidebar width is user-controlled; window resizing must not reset it.
        LeftCol.Width = new GridLength(Math.Clamp(LeftCol.Width.Value, 220, 420));
    }

    void SidebarResizeCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        var width = Math.Clamp(LeftCol.ActualWidth, 220, 420);
        LeftCol.Width = new GridLength(width);
        db.SetSetting("sidebar_width", width.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
    }

    void SetFavoriteIcon(bool favorite)
    {
        FavIcon.Fill = favorite
            ? (Brush)Application.Current.Resources["Accent"]
            : Brushes.Transparent;
        FavIcon.Stroke = (Brush)Application.Current.Resources["Accent"];
    }

    void StartPassiveMotion()
    {
        var brand = SidebarBrandMark?.Parent as Border;
        if (brand?.RenderTransform is not ScaleTransform scale) return;
        if (Motion.Level < 1 || !Motion.Enabled)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            brand.BeginAnimation(OpacityProperty, null);
            return;
        }

        var pulse = new DoubleAnimation(.96, 1.04, TimeSpan.FromSeconds(3.8))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);

        var glow = new DoubleAnimation(.72, 1, TimeSpan.FromSeconds(2.6))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        brand.BeginAnimation(OpacityProperty, glow);
    }

    void StartAmbientMotion()
    {
        if (AmbientCanvas.ActualWidth < 100 || AmbientCanvas.ActualHeight < 100) return;
        ambientStoryboard.Stop(AmbientCanvas);
        ambientStoryboard.Children.Clear();
        AmbientCanvas.Children.Clear();

        var centerX = AmbientCanvas.ActualWidth * .58;
        var centerY = AmbientCanvas.ActualHeight * .48;
        var accent = (Brush)Application.Current.Resources["Accent"];
        var muted = (Brush)Application.Current.Resources["TextMuted"];
        var motionEnabled = Motion.Level >= 1 && Motion.Enabled;

        for (var i = 0; i < 3; i++)
        {
            var radius = 145 + i * 94;
            var ring = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Stroke = accent,
                StrokeThickness = i == 0 ? 1.2 : .8,
                Opacity = .07 + i * .025,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, centerX - radius);
            Canvas.SetTop(ring, centerY - radius);
            AmbientCanvas.Children.Add(ring);

            if (motionEnabled)
            {
                var pulse = new DoubleAnimation(.045, .15, TimeSpan.FromSeconds(4.8 + i * 1.1))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };
                Storyboard.SetTarget(pulse, ring);
                Storyboard.SetTargetProperty(pulse, new PropertyPath(UIElement.OpacityProperty));
                ambientStoryboard.Children.Add(pulse);
            }
        }

        var orbitCount = 14;
        for (var i = 0; i < orbitCount; i++)
        {
            var radius = 150 + i % 3 * 92;
            var orbitSize = radius * 2;
            var orbit = new Canvas
            {
                Width = orbitSize,
                Height = orbitSize,
                RenderTransformOrigin = new Point(.5, .5),
                RenderTransform = new RotateTransform(i * 17),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(orbit, centerX - radius);
            Canvas.SetTop(orbit, centerY - radius);

            var size = i % 4 == 0 ? 5.5 : 3.5;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = i % 3 == 0 ? accent : muted,
                Opacity = i % 3 == 0 ? .52 : .24,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, orbitSize - size / 2);
            Canvas.SetTop(dot, radius - size / 2);
            orbit.Children.Add(dot);
            AmbientCanvas.Children.Add(orbit);

            if (motionEnabled)
            {
                var rotation = new DoubleAnimation(i * 17, i * 17 + 360,
                    TimeSpan.FromSeconds(22 + i * 1.7))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                Storyboard.SetTarget(rotation, orbit.RenderTransform);
                Storyboard.SetTargetProperty(rotation, new PropertyPath(RotateTransform.AngleProperty));
                ambientStoryboard.Children.Add(rotation);
            }
        }

        // Soft ambient light fields add depth without competing with the workspace.
        for (var i = 0; i < 3; i++)
        {
            var glow = new Ellipse
            {
                Width = 260 + i * 105,
                Height = 260 + i * 105,
                Fill = new RadialGradientBrush(Color.FromArgb(22, 126, 76, 255), Color.FromArgb(0, 70, 90, 255)),
                Opacity = .34 - i * .07,
                IsHitTestVisible = false,
                RenderTransform = new TranslateTransform()
            };
            Canvas.SetLeft(glow, centerX - glow.Width / 2 + (i - 1) * 145);
            Canvas.SetTop(glow, centerY - glow.Height / 2 + (1 - i) * 95);
            AmbientCanvas.Children.Add(glow);
            if (motionEnabled)
            {
                var drift = (TranslateTransform)glow.RenderTransform;
                var dx = new DoubleAnimation(-18 + i * 5, 22 - i * 4, TimeSpan.FromSeconds(13 + i * 3))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
                Storyboard.SetTarget(dx, drift);
                Storyboard.SetTargetProperty(dx, new PropertyPath(TranslateTransform.XProperty));
                ambientStoryboard.Children.Add(dx);
                var dy = new DoubleAnimation(14 - i * 4, -18 + i * 5, TimeSpan.FromSeconds(16 + i * 2))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
                Storyboard.SetTarget(dy, drift);
                Storyboard.SetTargetProperty(dy, new PropertyPath(TranslateTransform.YProperty));
                ambientStoryboard.Children.Add(dy);
            }
        }

        // Tiny, low-contrast particles move slowly through the background.
        for (var i = 0; i < 18; i++)
        {
            var size = i % 5 == 0 ? 3.2 : 1.8;
            var particle = new Ellipse
            {
                Width = size, Height = size,
                Fill = i % 4 == 0 ? accent : muted,
                Opacity = .10 + (i % 4) * .025,
                IsHitTestVisible = false,
                RenderTransform = new TranslateTransform()
            };
            var px = (i * 137.0 + 53) % Math.Max(1, AmbientCanvas.ActualWidth - 20);
            var py = (i * 83.0 + 31) % Math.Max(1, AmbientCanvas.ActualHeight - 20);
            Canvas.SetLeft(particle, px); Canvas.SetTop(particle, py);
            AmbientCanvas.Children.Add(particle);
            if (motionEnabled)
            {
            var drift = (TranslateTransform)particle.RenderTransform;
            var duration = TimeSpan.FromSeconds(11 + (i % 7) * 2.4);
            var xMotion = new DoubleAnimation(-12 + i % 6 * 4, 16 - i % 5 * 3, duration)
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            Storyboard.SetTarget(xMotion, drift);
            Storyboard.SetTargetProperty(xMotion, new PropertyPath(TranslateTransform.XProperty));
            ambientStoryboard.Children.Add(xMotion);
            var yMotion = new DoubleAnimation(18 - i % 5 * 4, -16 + i % 6 * 3, duration + TimeSpan.FromSeconds(3))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            Storyboard.SetTarget(yMotion, drift);
            Storyboard.SetTargetProperty(yMotion, new PropertyPath(TranslateTransform.YProperty));
            ambientStoryboard.Children.Add(yMotion);
            var twinkle = new DoubleAnimation(.07, .23, TimeSpan.FromSeconds(3.5 + i % 4))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            Storyboard.SetTarget(twinkle, particle);
            Storyboard.SetTargetProperty(twinkle, new PropertyPath(UIElement.OpacityProperty));
            ambientStoryboard.Children.Add(twinkle);
            }
        }

        ambientStoryboard.Begin(AmbientCanvas, HandoffBehavior.SnapshotAndReplace, true);
    }

    void BeginOperation(string label = "")
    {
        OperationLabel.Text = label;
        OperationProgress.Visibility = Visibility.Visible;
        OperationProgress.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.Ms(140)));
    }

    void EndOperation()
    {
        OperationLabel.Text = "";
        var fade = new DoubleAnimation(1, 0, Motion.Ms(180));
        fade.Completed += (_, _) => OperationProgress.Visibility = Visibility.Collapsed;
        OperationProgress.BeginAnimation(OpacityProperty, fade);
    }

    bool AnimationsDisabled() => !Motion.Enabled;

    void AnimatePanel(FrameworkElement panel)
    {
        Motion.Enter(panel, 40, 0);
        Motion.Cascade(panel);
        if (panel == BranchPanel) Branches.Replay();
    }

    void ShowOverlay(FrameworkElement overlay, FrameworkElement card)
    {
        overlay.Visibility = Visibility.Visible;
        if (AnimationsDisabled())
        {
            overlay.Opacity = 1;
            return;
        }
        overlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.Ms(160)));
        var scale = card.RenderTransform as ScaleTransform ?? new ScaleTransform();
        card.RenderTransform = scale;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.96, 1, Motion.Ms(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.96, 1, Motion.Ms(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    void HideOverlay(FrameworkElement overlay, FrameworkElement card)
    {
        if (AnimationsDisabled())
        {
            overlay.Visibility = Visibility.Collapsed;
            return;
        }
        var fade = new DoubleAnimation(1, 0, Motion.Ms(140));
        fade.Completed += (_, _) => overlay.Visibility = Visibility.Collapsed;
        overlay.BeginAnimation(OpacityProperty, fade);
        if (card.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, .97, Motion.Ms(140)));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, .97, Motion.Ms(140)));
        }
    }
    void ToggleAuto(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue("NEXUS", $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue("NEXUS", false);
    }
}


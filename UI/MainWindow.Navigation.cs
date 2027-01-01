using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
namespace Nexus;

public partial class MainWindow
{
    Workspace workspace = new();
    readonly Dictionary<long, FilesView> fileViews = new();
    readonly Dictionary<long, RunView> runViews = new();
    CloneView? cloneView;
    Window? cloneDialog;
    string? shownKey; // the tab whose content is currently on screen
    Point dragStart;

    void SaveWorkspace()
    {
        KeepDraft();
        db.SetSetting("workspace", workspace.Save());
    }

    void KeepDraft()
    {
        if (shownKey != null && workspace.Find(shownKey) is { Kind: Workspace.Repo } tab) tab.Draft = Message.Text;
    }

    void RestoreWorkspace()
    {
        workspace = Workspace.Load(db.GetSetting("workspace"));
        if (db.GetSetting("startup_view", "menu") == "menu") workspace.Home();
        BottomPanel.Height = workspace.PanelHeight;
        SetPanel(workspace.PanelOpen);
    }

    /// <summary>Call after any change of the workspace: redraws the tab strip and shows the active page.</summary>
    void Present()
    {
        KeepDraft();
        var tab = workspace.Active;
        var switched = tab?.Key != shownKey;
        shownKey = tab?.Key;
        var repo = tab?.Kind == Workspace.Repo ? repos.FirstOrDefault(r => r.Id == tab.RepoId) : null;

        static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = Vis(repo != null);
        Empty.Visibility = Vis(tab == null);
        DayPanel.Visibility = Vis(tab?.Kind == Workspace.Day);
        CloneHost.Visibility = Vis(tab?.Kind == Workspace.Clone);
        SettingsOverlay.Visibility = Vis(tab?.Kind == Workspace.Settings);

        // A settings tab can be restored from disk before its view has been created.
        if (tab?.Kind == Workspace.Settings && settingsView == null)
        {
            _ = OpenSettingsPageAsync();
            return;
        }

        DrawTabs();
        if (repo == null) SetWide(false);
        if (switched && repo == null)
        {
            FrameworkElement page = tab?.Kind == Workspace.Day ? DayPanel : tab?.Kind == Workspace.Clone ? CloneHost
                : tab?.Kind == Workspace.Settings ? SettingsOverlay : Empty;
            Motion.Enter(page);
            Motion.Cascade(page);
        }
        if (repo == null)
        {
            selected = null;
            DesktopReposList.SelectedItem = null;
            if (tab == null && switched) AnimateEmptyLogo();
            if (tab?.Kind == Workspace.Day) DrawDay();
            if (tab == null) DrawHome();
        }
        else if (switched || selected?.Id != repo.Id) ShowRepository(repo, tab!);
        else ShowRepositoryView(repo, tab!.View);
        UpdateStatusBar();
        SaveWorkspace();
        Dispatcher.BeginInvoke(OfferTour);
        UpdatePresence();
        Localization.Apply(this);
    }

    async void ShowRepository(Repo r, WorkTab tab)
    {
        selected = r;
        ChangesList.ItemsSource = null;
        Facts.ItemsSource = null;
        DesktopCommitsList.ItemsSource = null;
        DesktopDiffList.ItemsSource = null;
        DesktopDiffTitle.Text = "Diff";
        PulseBars.ItemsSource = null;
        Heading.Text = r.Name;
        Info.Text = r.Path;
        Message.Text = tab.Draft;
        var meta = allMeta.GetValueOrDefault(r.Id) ?? db.GetMeta(r.Id);
        SetFavoriteIcon(meta.Favorite);
        syncUi = true;
        RepoGroupBox.Text = meta.Group;
        RepoTagsBox.Text = meta.Tags;
        syncUi = false;
        CloseRepoBtn.IsEnabled = true;
        LoadProfile(r);
        ShowRepositoryView(r, tab.View);
        Draw();
        await IdentityService.AutoApply(db, r.Id, r.Path);
        if (selected != r) return;
        await Refresh(r);
        await LoadDetails(r);
        await ShowIdentityState(r);
        await ApplyJump(r);
        UpdateStatusBar();
        Localization.Apply(this);
    }

    readonly Dictionary<UIElement, Visibility> hiddenForEditor = new();
    GridLength sidebarBefore;
    Thickness marginBefore;
    bool wide;

    /// <summary>Gives the editor the sidebar's and the repository header's space.</summary>
    void SetWide(bool on)
    {
        if (on == wide) return;
        wide = on;
        if (on)
        {
            sidebarBefore = LeftCol.Width; marginBefore = Actions.Margin;
            LeftCol.MinWidth = 0; LeftCol.Width = new GridLength(0);
            Actions.Margin = new Thickness(8);
            foreach (UIElement c in Actions.Children)
                if (Grid.GetRow(c) < 2 && (Grid.GetColumn(c) == 1 || Grid.GetColumnSpan(c) > 1)) hiddenForEditor[c] = c.Visibility;
            foreach (var c in hiddenForEditor.Keys) c.Visibility = Visibility.Collapsed;
            SidebarHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            LeftCol.Width = sidebarBefore; LeftCol.MinWidth = 220; Actions.Margin = marginBefore;
            foreach (var (c, v) in hiddenForEditor) c.Visibility = v;
            hiddenForEditor.Clear();
            SidebarHost.Visibility = Visibility.Visible;
        }
    }

    void ShowRepositoryView(Repo r, string view)
    {
        static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        DesktopView.Visibility = Vis(view is "changes" or "history");
        ChangesPanel.Visibility = Vis(view == "changes");
        HistoryPanel.Visibility = Vis(view == "history");
        FilesPanel.Visibility = Vis(view == "files");
        BranchPanel.Visibility = Vis(view == "branches");
        RunPanel.Visibility = Vis(view == "run");
        InfoPanel.Visibility = Vis(view == "info");
        foreach (var t in new[] { Tab_changes, Tab_history, Tab_files, Tab_branches, Tab_run, Tab_info }) t.IsChecked = (string)t.Tag == view;

        // Each repository has its own file browser and runner, so folders and running processes survive tab switches.
        if (!fileViews.TryGetValue(r.Id, out var files))
        {
            fileViews[r.Id] = files = new FilesView { Edit = LaunchEditor };
            var created = files;
            created.Editor.WideChanged += () => SetWide(created.Editor.Wide);
        }
        if (!runViews.TryGetValue(r.Id, out var run)) runViews[r.Id] = run = new RunView();
        FilesPanel.Child = files;
        SetWide(view == "files" && files.Editor.Wide);
        RunPanel.Child = run;
        if (view == "files") files.Show(r.Path);
        if (view == "run") run.Show(r.Path);
        if (view == "changes") ShowWorkingDiff(this, new RoutedEventArgs());
        AnimatePanel(view is "changes" or "history" ? DesktopView : view == "files" ? FilesPanel : view == "run" ? RunPanel
            : view == "branches" ? BranchPanel : InfoPanel);
    }

    void SetView(string view)
    {
        if (workspace.Active is not { Kind: Workspace.Repo } tab) return;
        tab.View = view;
        Present();
    }

    void Select(Repo r)
    {
        workspace.Open(Workspace.Repo, r.Id);
        Present();
    }

    void GoHome(object s, RoutedEventArgs e) { workspace.Home(); Present(); }

    void CloseRepository(object s, RoutedEventArgs e) { if (workspace.Active is { } t) CloseTab(t.Key); }

    bool CloseTab(string key)
    {
        if (workspace.Find(key) is not { } tab) return false;
        if (tab.Kind == Workspace.Repo && runViews.TryGetValue(tab.RepoId, out var run) && run.IsRunning
            && !Dialog.Confirm(this, Localization.T("Зупинити процес і закрити вкладку?"),
                Localization.T("У цій вкладці ще виконується команда."), Localization.T("Зупинити"))) return false;
        if (tab.Kind == Workspace.Clone && cloneView is { IsCloning: true }
            && !Dialog.Confirm(this, Localization.T("Скасувати клонування?"),
                Localization.T("Незавершену папку буде видалено."), Localization.T("Скасувати клонування"))) return false;

        KeepDraft();
        if (tab.Kind == Workspace.Repo && fileViews.TryGetValue(tab.RepoId, out var open) && !open.Editor.CanClose()) return false;
        if (tab.Kind == Workspace.Repo) DropViews(tab.RepoId);
        if (tab.Kind == Workspace.Clone) DropClone();
        workspace.Close(key);
        if (shownKey == key) shownKey = null;
        Present();
        return true;
    }

    void DropViews(long repoId)
    {
        if (runViews.Remove(repoId, out var run)) run.Stop();
        if (fileViews.Remove(repoId, out var files)) files.Editor.Backup();
    }

    void DropClone()
    {
        cloneView?.Cancel();
        cloneView = null;
        CloneHost.Content = null;
        var dialog = cloneDialog;
        cloneDialog = null;
        if (dialog?.IsVisible == true) dialog.Close();
    }

    void StopAllRuns() { foreach (var run in runViews.Values) run.Stop(); }

    void DrawTabs()
    {
        TabStrip.Children.Clear();
        // "My day" is highlighted only while its tab is the one on screen.
        if (workspace.Active?.Kind == Workspace.Day) MyDayButton.SetResourceReference(BackgroundProperty, "AccentSoft");
        else MyDayButton.Background = Brushes.Transparent;
        HomeTab.Tag = workspace.Active == null ? "on" : null;
        foreach (var tab in workspace.Tabs)
        {
            var title = tab.Kind switch
            {
                Workspace.Repo => repos.FirstOrDefault(r => r.Id == tab.RepoId)?.Name ?? "…",
                Workspace.Day => Localization.T("Мій день"),
                Workspace.Clone => Localization.T("Клонувати"),
                _ => Localization.T("Налаштування")
            };
            var key = tab.Key;
            var close = new Button { Style = (Style)FindResource("TabClose"), Content = "✕", ToolTip = Localization.T("Закрити вкладку (Ctrl+W)") };
            close.Click += (_, e) => { e.Handled = true; CloseTab(key); };
            var label = new TextBlock { Text = title, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var chip = new Button
            {
                Style = (Style)FindResource("TabChip"),
                Tag = key == workspace.ActiveKey ? "on" : null,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { label, close } },
                AllowDrop = true,
                ToolTip = tab.Kind == Workspace.Repo ? repos.FirstOrDefault(r => r.Id == tab.RepoId)?.Path : null
            };
            chip.Click += (_, _) => { workspace.ActiveKey = key; Present(); };
            chip.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) CloseTab(key); };
            chip.PreviewMouseLeftButtonDown += (_, e) => dragStart = e.GetPosition(this);
            chip.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed) return;
                var moved = e.GetPosition(this) - dragStart;
                if (Math.Abs(moved.X) > SystemParameters.MinimumHorizontalDragDistance)
                    DragDrop.DoDragDrop(chip, new DataObject("nexus-tab", key), DragDropEffects.Move);
            };
            chip.Drop += (_, e) =>
            {
                if (e.Data.GetData("nexus-tab") is not string from) return;
                e.Handled = true;
                workspace.Move(from, key);
                DrawTabs();
                SaveWorkspace();
            };
            var others = new MenuItem { Header = Localization.T("Закрити інші вкладки") };
            others.Click += (_, _) => { foreach (var k in workspace.Tabs.Select(t => t.Key).Where(k => k != key).ToList()) if (!CloseTab(k)) break; };
            var self = new MenuItem { Header = Localization.T("Закрити вкладку") };
            self.Click += (_, _) => CloseTab(key);
            chip.ContextMenu = new ContextMenu { Items = { self, others } };
            TabStrip.Children.Add(chip);
            if (key == workspace.ActiveKey) chip.Loaded += (_, _) => chip.BringIntoView();
        }
    }

    void OpenDay(object s, RoutedEventArgs e) { workspace.Open(Workspace.Day); Present(); }

    void CloneFromGitHub(object s, RoutedEventArgs e)
    {
        if (cloneDialog?.IsVisible == true) { cloneDialog.Activate(); return; }

        cloneView = new CloneView(db);
        cloneView.Cloned += OnCloned;
        cloneView.CloseRequested += () => cloneDialog?.Close();
        cloneDialog = new Window
        {
            Title = Localization.T("Клонувати з GitHub"),
            Owner = this,
            Content = cloneView,
            Width = 960,
            Height = 700,
            MinWidth = 720,
            MinHeight = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)Application.Current.Resources["WindowBg"]
        };
        cloneDialog.Closing += (_, args) =>
        {
            if (cloneView is not { IsCloning: true }) return;
            if (!Dialog.Confirm(this, Localization.T("Скасувати клонування?"),
                    Localization.T("Незавершену папку буде видалено."), Localization.T("Скасувати клонування")))
            {
                args.Cancel = true;
                return;
            }
            cloneView.Cancel();
        };
        Localization.Apply(cloneDialog);
        cloneDialog.ShowDialog();
    }

    async void OnCloned(string path, string name, string login)
    {
        db.Add(name, path);
        var added = db.All().FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
        // The repository keeps using the account it was cloned with.
        if (added != null) db.Bind(added.Id, login);
        NotifyWindows(Localization.T("Клонування завершено"),
            Localization.T("Репозиторій {win.ClonedName} клоновано.").Replace("{win.ClonedName}", name),
            System.Windows.Forms.ToolTipIcon.Info, "notify_long_ops");
        DropClone();
        await Reload();
        if (added != null && repos.FirstOrDefault(r => r.Id == added.Id) is { } repo) Select(repo);
    }

    async Task OpenSettingsPageAsync()
    {
        if (settingsView == null)
        {
            settingsView = new SettingsView(db);
            settingsView.LanguageChanged += () =>
            {
                Localization.SetLanguage(db.GetSetting("language", "uk"));
                Localization.Apply(this);
                Localization.Apply(settingsView);
                Draw();
                DrawDay();
                UpdateStatusBar();
                DrawTabs();
                UpdatePresence();
            };
            settingsView.PresenceChanged += ReloadPresence;
            settingsView.CloseRequested += CloseSettingsPage;
            settingsView.LessonRequested += StartLesson;
            settingsView.AppearanceChanged += () => { ApplySettings(); Draw(); };
            settingsView.GitSettingsChanged += ConfigureAutoFetch;
            settingsView.DataImported += async () => { ApplySettings(); await Reload(); };
            settingsView.CacheCleared += () => { history.Clear(); states.Clear(); _ = Reload(); };
            settingsView.DataReset += () =>
            {
                history.Clear();
                states.Clear();
                branches.Clear();
                allMeta.Clear();
                repos.Clear();
                StopAllRuns();
                runViews.Clear();
                foreach (var files in fileViews.Values) files.Editor.Backup();
                fileViews.Clear();
                DropClone();
                settingsView = null;
                SettingsHost.Content = null;
                workspace = new Workspace();
                shownKey = null;
                Output.Text = "";
                ApplySettings();
                Present();
                Draw();
                ShowSetup();
            };
            settingsView.AccountsChanged += async () => await Reload();
            settingsView.PluginsChanged += RefreshPluginActions;
            SettingsHost.Content = settingsView;
        }
        var view = settingsView;
        workspace.Open(Workspace.Settings);
        Present();
        await view.LoadAsync();
    }

    void CloseSettingsPage() => CloseTab(Workspace.Settings);

    void ShowSetup()
    {
        var setup = new FirstRunView(db);
        setup.Finished += async () =>
        {
            SetupHost.Content = null;
            SetupOverlay.Visibility = Visibility.Collapsed;
            ContentGrid.IsEnabled = true;
            Localization.SetLanguage(db.GetSetting("language", "uk"));
            await Reload();
        };
        SetupHost.Content = setup;
        SetupOverlay.Visibility = Visibility.Visible;
        ContentGrid.IsEnabled = false; // the keyboard must not reach what is behind the wizard
        Localization.Apply(this);
    }

    bool SettingUp => SetupOverlay.Visibility == Visibility.Visible;

    void SetPanel(bool open)
    {
        workspace.PanelOpen = open;
        if (open && BottomPanel.Visibility != Visibility.Visible) Motion.Enter(BottomPanel, 0, 16);
        BottomPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    void TogglePanel(object s, RoutedEventArgs e) { SetPanel(!workspace.PanelOpen); SaveWorkspace(); }

    void ResizePanel(object s, DragDeltaEventArgs e) =>
        BottomPanel.Height = workspace.PanelHeight = Math.Clamp(workspace.PanelHeight - e.VerticalChange, 80, 420);

    void PanelResized(object s, DragCompletedEventArgs e) => SaveWorkspace();

    void OutputChanged(object s, TextChangedEventArgs e) { if (Output.Text.Length > 0) SetPanel(true); }

    void UpdateStatusBar()
    {
        if (selected is not { } r) { StatusRepo.Text = Localization.T("Репозиторіїв: {0}", repos.Count); StatusDetail.Text = ""; return; }
        var parts = new List<string> { branches.GetValueOrDefault(r.Id, "—") };
        if (states.TryGetValue(r.Id, out var v) && v.Badge != "")
            parts.Add(v.Color == "#D8B47A" ? Localization.T("змінених файлів: ") + v.Badge : Localization.T(v.Badge));
        parts.Add(AccountService.Effective(db, r.Id) ?? Localization.T("системний Git"));
        StatusRepo.Text = r.Name;
        StatusDetail.Text = string.Join("   ·   ", parts);
    }
}

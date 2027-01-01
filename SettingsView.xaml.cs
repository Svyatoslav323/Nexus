using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nexus;

public partial class SettingsView : UserControl
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly Db db;
    bool loading;
    List<Repo> repos = new();
    string[] accounts = Array.Empty<string>();
    List<NexusTheme> themes = new();
    List<LoadedPlugin> plugins = new();
    CancellationTokenSource? authCts;
    string accAuthCodeValue = "";
    string accAuthUrl = "https://github.com/login/device";

    public event Action? CloseRequested;
    public event Action? LanguageChanged;
    public event Action? AppearanceChanged;
    public event Action? GitSettingsChanged;
    public event Action? DataImported;
    public event Action? CacheCleared;
    public event Action? DataReset;
    public event Action? AccountsChanged;
    public event Action? PluginsChanged;
    public event Action? PresenceChanged;
    public event Action<string>? LessonRequested;

    void StartLesson(object s, RoutedEventArgs e)
    {
        if (LessonCombo.SelectedItem is ComboBoxItem { Tag: string id }) LessonRequested?.Invoke(id);
    }

    public SettingsView(Db db)
    {
        this.db = db;
        InitializeComponent();
        Localization.Apply(this);
    }

    public void ShowSection(int index)
    {
        var radio = index switch
        {
            0 => SecGeneral,
            1 => SecAppearance,
            2 => SecGit,
            3 => SecAccounts,
            4 => SecNotify,
            5 => SecPlugins,
            _ => SecData
        };
        radio.IsChecked = true;
        SwitchSection(radio, new RoutedEventArgs());
    }

    public async Task LoadAsync()
    {
        loading = true;
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            AutoStartBox.IsChecked = key?.GetValue("NEXUS") != null;

        SelectTag(CloseBehaviorCombo, db.GetSetting("close_behavior", "tray"));
        SelectTag(LanguageCombo, db.GetSetting("language", "uk"));

        SelectTag(StartupViewCombo, db.GetSetting("startup_view", "menu"));
        LoadThemesList();
        SelectTag(AccentCombo, db.GetSetting("accent_color", "#D8B76E"));
        SelectTag(DensityCombo, db.GetSetting("density", "normal"));
        SelectTag(ScaleCombo, db.GetSetting("ui_scale", "1.0"));
        SelectTag(MotionCombo, db.GetSetting("motion_level", db.GetSetting("disable_animations") == "1" ? "off" : "full"));

        GitPathBox.Text = db.GetSetting("git_path", "git");
        GhPathBox.Text = db.GetSetting("gh_path", "gh");
        SelectTag(EditorCombo, db.GetSetting("default_editor", "code"));
        SelectTag(AutoFetchCombo, db.GetSetting("auto_fetch_minutes", "0"));

        NotifyLongBox.IsChecked = db.GetSetting("notify_long_ops", "1") == "1";
        NotifyErrorBox.IsChecked = db.GetSetting("notify_errors", "1") == "1";
        NotifyConflictBox.IsChecked = db.GetSetting("notify_conflicts", "1") == "1";

        SelectTag(HotkeyPaletteCombo, db.GetSetting("hotkey_palette", "Ctrl+K"));
        SelectTag(HotkeyRefreshCombo, db.GetSetting("hotkey_refresh", "F5"));

        var presence = PresenceOptions.Load(db);
        PresenceEnabledBox.IsChecked = presence.Enabled;
        PresenceHideRepoBox.IsChecked = presence.HideRepository;
        PresenceHideBranchBox.IsChecked = presence.HideBranch;
        PresenceHideAllBox.IsChecked = presence.HideAll;

        loading = false;
        PresenceChanged?.Invoke();
        LoadPluginsList();
        await RefreshAccountsAsync();
        await VerifyPathsAsync();
        Localization.Apply(this);
    }

    static void SelectTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if ((string)item.Tag == tag)
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    static string SelectedTag(ComboBox combo, string fallback = "") =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    void SwitchSection(object s, RoutedEventArgs e)
    {
        if (Pane0 == null) return;
        var idx = int.Parse((string)((RadioButton)s).Tag);
        var panes = new[] { Pane0, Pane1, Pane2, Pane3, Pane4, Pane5, Pane6, Pane7 };
        for (var i = 0; i < panes.Length; i++)
            panes[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
    }

    void CloseSettings(object s, RoutedEventArgs e) => CloseRequested?.Invoke();

    void SaveGeneral(object s, RoutedEventArgs e)
    {
        if (loading) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (AutoStartBox.IsChecked == true)
            key.SetValue("NEXUS", $"\"{Environment.ProcessPath}\"");
        else
            key.DeleteValue("NEXUS", false);
    }

    void SaveGeneralCombo(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        db.SetSetting("close_behavior", SelectedTag(CloseBehaviorCombo, "tray"));
        db.SetSetting("language", SelectedTag(LanguageCombo, "uk"));
        LanguageChanged?.Invoke();
    }

    async void CheckUpdates(object s, RoutedEventArgs e)
    {
        UpdateStatus.Text = "Перевірка GitHub Releases…";
        var result = await UpdateService.Check(default);
        if (!result.Ok) { UpdateStatus.Text = result.Error; return; }
        if (result.Update == null) { UpdateStatus.Text = "Встановлена версія актуальна."; return; }
        var u = result.Update;
        if (Window.GetWindow(this) is not { } owner || !Dialog.Confirm(owner, "Доступне оновлення",
            $"NEXUS {u.Version} доступний. Завантажити й запустити інсталятор?", "Завантажити")) return;
        UpdateStatus.Text = "Завантаження інсталятора…";
        var dl = await UpdateService.Download(u, default);
        if (!dl.Ok) { UpdateStatus.Text = dl.Error; return; }
        var install = UpdateService.InstallAndRestart(dl.Path);
        if (!install.Ok) { UpdateStatus.Text = install.Error; return; }

        UpdateStatus.Text = "NEXUS закриється, встановить оновлення та запуститься знову…";
        Application.Current.Shutdown();
    }

    void SaveAppearanceCombo(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        db.SetSetting("startup_view", SelectedTag(StartupViewCombo, "menu"));
        db.SetSetting("accent_color", SelectedTag(AccentCombo, "#D8B76E"));
        db.SetSetting("density", SelectedTag(DensityCombo, "normal"));
        db.SetSetting("ui_scale", SelectedTag(ScaleCombo, "1.0"));
        AppearanceChanged?.Invoke();
    }

    void SaveMotion(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        db.SetSetting("motion_level", SelectedTag(MotionCombo, "full"));
        AppearanceChanged?.Invoke();
    }

    void LoadThemesList()
    {
        themes = ThemeManager.LoadAll();
        ThemeCombo.ItemsSource = themes.Select(t => t.Name).ToArray();
        var cur = db.GetSetting("theme_id", "default");
        var idx = themes.FindIndex(t => string.Equals(t.Id, cur, StringComparison.OrdinalIgnoreCase));
        ThemeCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    void SaveThemeCombo(object s, SelectionChangedEventArgs e)
    {
        if (loading || ThemeCombo.SelectedIndex < 0 || ThemeCombo.SelectedIndex >= themes.Count) return;
        db.SetSetting("theme_id", themes[ThemeCombo.SelectedIndex].Id);
        AppearanceChanged?.Invoke();
    }

    void OpenThemesFolder(object s, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ThemeManager.ThemesDir);
        var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true };
        psi.ArgumentList.Add(ThemeManager.ThemesDir);
        System.Diagnostics.Process.Start(psi);
    }

    void CreateSampleTheme(object s, RoutedEventArgs e)
    {
        var path = ThemeManager.CreateSampleTheme();
        LoadThemesList();
        var idx = themes.FindIndex(t => t.Id == "obsidian-brass");
        if (idx >= 0) ThemeCombo.SelectedIndex = idx;
    }

    void RefreshThemes(object s, RoutedEventArgs e)
    {
        loading = true;
        LoadThemesList();
        loading = false;
        AppearanceChanged?.Invoke();
    }

    void LoadPluginsList()
    {
        // The ready-made plugins are offered once; each still has to be switched on before it can run.
        if (db.GetSetting("plugins_seeded") != "1")
        {
            try { PluginManager.CreateSamplePlugin(); db.SetSetting("plugins_seeded", "1"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        plugins = PluginManager.LoadAll(db);
        PluginsList.ItemsSource = plugins.Count == 0
            ? new[] { Localization.T("Плагінів не знайдено. Створіть приклад або додайте файли в папку plugins.") }
            : plugins.Select(p => $"{Localization.T(p.Enabled ? "Увімкнено" : "Вимкнено")}  {p.Name} v{p.Version} [{p.Kind}] — {p.Description}").ToArray();
    }

    void TogglePlugin(object s, RoutedEventArgs e)
    {
        if (PluginsList.SelectedIndex < 0 || PluginsList.SelectedIndex >= plugins.Count) return;
        var p = plugins[PluginsList.SelectedIndex];
        if (!p.Enabled && (Window.GetWindow(this) is not { } owner || !Dialog.Confirm(owner, Localization.T("Довірити плагін?"),
            Localization.T("Плагін «{0}» виконуватиме зовнішній код із вашими правами: матиме доступ до файлів і акаунтів. Вмикайте лише те, чому довіряєте.", p.Name),
            Localization.T("Увімкнути")))) return;
        PluginManager.SetEnabled(db, p.Id, !p.Enabled);
        LoadPluginsList();
        PluginsChanged?.Invoke();
    }

    void OpenPluginsFolder(object s, RoutedEventArgs e)
    {
        Directory.CreateDirectory(PluginManager.PluginsDir);
        var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true };
        psi.ArgumentList.Add(PluginManager.PluginsDir);
        System.Diagnostics.Process.Start(psi);
    }

    void CreateSamplePlugin(object s, RoutedEventArgs e)
    {
        var path = PluginManager.CreateSamplePlugin();
        LoadPluginsList();
        PluginsChanged?.Invoke();
        PluginStatusText.Text = Localization.T("Готові плагіни додано. Увімкніть потрібні. Папка: {0}", Path.GetDirectoryName(path)!);
    }

    void ReloadPluginsClick(object s, RoutedEventArgs e)
    {
        LoadPluginsList();
        PluginsChanged?.Invoke();
        PluginStatusText.Text = Localization.T("Завантажено плагінів: {0}", plugins.Count);
    }

    void SaveGitPaths(object s, RoutedEventArgs e)
    {
        if (loading) return;
        var gitExe = string.IsNullOrWhiteSpace(GitPathBox.Text) ? "git" : GitPathBox.Text.Trim();
        var ghExe = string.IsNullOrWhiteSpace(GhPathBox.Text) ? "gh" : GhPathBox.Text.Trim();
        Git.GitExe = gitExe;
        Git.GhExe = ghExe;
        db.SetSetting("git_path", gitExe);
        db.SetSetting("gh_path", ghExe);
    }

    async void VerifyGitPaths(object s, RoutedEventArgs e)
    {
        SaveGitPaths(s, e);
        await VerifyPathsAsync();
    }

    async Task VerifyPathsAsync()
    {
        var g = await Git.CheckTool(Git.GitExe, "--version");
        var h = await Git.CheckTool(Git.GhExe, "--version");
        GitCheckInfo.Text = g.Installed ? Localization.T("Доступно: {0}", g.Version) : Localization.T("Не знайдено");
        GhCheckInfo.Text = h.Installed ? Localization.T("Доступно: {0}", h.Version) : Localization.T("Не знайдено");
        Localization.Apply(this);
    }

    async void ResetGitPaths(object s, RoutedEventArgs e)
    {
        GitPathBox.Text = "git";
        GhPathBox.Text = "gh";
        SaveGitPaths(s, e);
        await VerifyPathsAsync();
    }

    void BrowseGit(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = Localization.T("Виконувані файли (*.exe)|*.exe|Усі файли|*.*"), Title = Localization.T("Виберіть git.exe") };
        if (d.ShowDialog() == true) { GitPathBox.Text = d.FileName; SaveGitPaths(s, e); _ = VerifyPathsAsync(); }
    }

    void BrowseGh(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = Localization.T("Виконувані файли (*.exe)|*.exe|Усі файли|*.*"), Title = Localization.T("Виберіть gh.exe") };
        if (d.ShowDialog() == true) { GhPathBox.Text = d.FileName; SaveGitPaths(s, e); _ = VerifyPathsAsync(); }
    }

    void SaveGitCombo(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        db.SetSetting("default_editor", SelectedTag(EditorCombo, "code"));
        db.SetSetting("auto_fetch_minutes", SelectedTag(AutoFetchCombo, "0"));
        GitSettingsChanged?.Invoke();
    }

    async Task RefreshAccountsAsync()
    {
        accounts = await AccountService.Visible(db);
        AccountsList.ItemsSource = accounts.Length > 0 ? accounts : new[] { Localization.T("Немає підключених акаунтів") };
        var def = db.GetSetting("default_account");
        DefaultAccountLabel.Text = string.IsNullOrEmpty(def)
            ? Localization.T("Типовий акаунт: системний Git")
            : Localization.T("Типовий акаунт: {0}", def);

        loading = true;
        repos = db.All();
        BindRepoCombo.ItemsSource = repos.Select(r => r.Name).ToArray();
        BindAccountCombo.ItemsSource = new[] { Localization.T("Типовий акаунт ({0})", def.Length > 0 ? def : Localization.T("системний Git")), Localization.T("Системні налаштування Git") }
            .Concat(accounts).ToArray();
        if (repos.Count > 0)
        {
            BindRepoCombo.SelectedIndex = 0;
            SyncRepoBindSelection();
        }
        loading = false;
        Localization.Apply(this);
    }

    void SyncRepoBindSelection()
    {
        if (BindRepoCombo.SelectedIndex < 0 || BindRepoCombo.SelectedIndex >= repos.Count) return;
        var repo = repos[BindRepoCombo.SelectedIndex];
        var login = db.Login(repo.Id);
        if (login == null) BindAccountCombo.SelectedIndex = 0;
        else if (login.Length == 0) BindAccountCombo.SelectedIndex = 1;
        else BindAccountCombo.SelectedItem = login; // a removed account shows as empty
    }

    void BindRepoChanged(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        loading = true;
        SyncRepoBindSelection();
        loading = false;
    }

    void BindAccountChanged(object s, SelectionChangedEventArgs e)
    {
        if (loading || BindRepoCombo.SelectedIndex < 0 || BindRepoCombo.SelectedIndex >= repos.Count) return;
        var repo = repos[BindRepoCombo.SelectedIndex];
        if (BindAccountCombo.SelectedIndex < 0) return;
        db.Bind(repo.Id, BindAccountCombo.SelectedIndex switch { 0 => null, 1 => "", _ => (string)BindAccountCombo.SelectedItem });
    }

    async void RefreshAccountsClick(object s, RoutedEventArgs e) => await RefreshAccountsAsync();

    async void AddAccount(object s, RoutedEventArgs e)
    {
        authCts?.Cancel();
        authCts = new CancellationTokenSource();
        AddAccBtn.IsEnabled = false;
        AccAuthBox.Visibility = Visibility.Visible;
        AccAuthCode.Text = Localization.T("Отримання коду…");
        AccAuthStatus.Text = Localization.T("Запуск gh auth login…");
        accAuthCodeValue = "";
        accAuthUrl = "https://github.com/login/device";

        var previous = (await Git.AccountStatus()).Active;
        var (ok, msg) = await Git.AuthLoginWeb(
            code => Dispatcher.Invoke(() =>
            {
                accAuthCodeValue = code;
                AccAuthCode.Text = Localization.T("Код для браузера: {0}", code);
            }),
            url => Dispatcher.Invoke(() => accAuthUrl = url),
            st => Dispatcher.Invoke(() => AccAuthStatus.Text = st),
            authCts.Token
        );

        AddAccBtn.IsEnabled = true;
        AccAuthStatus.Text = msg;
        if (ok)
        {
            if ((await Git.AccountStatus()).Active is { } added) AccountService.Restore(db, added);
            await AccountService.RestoreActive(previous);
            await RefreshAccountsAsync();
            AccountsChanged?.Invoke();
        }
        Localization.Apply(this);
    }

    void CancelAccountAuth(object s, RoutedEventArgs e) => authCts?.Cancel();

    void OpenAccountBrowser(object s, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(accAuthUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AccAuthStatus.Text = ex.Message;
        }
    }

    void CopyAccountCode(object s, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(accAuthCodeValue))
            Clipboard.SetText(accAuthCodeValue);
    }

    void SetDefaultAccount(object s, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not string acc || !accounts.Contains(acc)) return;
        db.SetSetting("default_account", acc);
        _ = RefreshAccountsAsync();
        AccountsChanged?.Invoke();
    }

    void ClearDefaultAccount(object s, RoutedEventArgs e)
    {
        db.SetSetting("default_account", "");
        _ = RefreshAccountsAsync();
        AccountsChanged?.Invoke();
    }

    async void LogoutAccount(object s, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not string acc || !accounts.Contains(acc)) return;
        if (Window.GetWindow(this) is not { } owner || !Dialog.Confirm(owner, Localization.T("Вийти з акаунта?"),
            Localization.T("Акаунт {0} буде видалено з GitHub CLI. Репозиторії, теми, плагіни та налаштування NEXUS залишаться.", acc),
            Localization.T("Вийти"))) return;
        var (ok, text) = await AccountService.Logout(acc);
        if (!ok) { DefaultAccountLabel.Text = text; return; }
        await RefreshAccountsAsync();
        AccountsChanged?.Invoke();
    }

    void SaveNotify(object s, RoutedEventArgs e)
    {
        if (loading) return;
        db.SetSetting("notify_long_ops", NotifyLongBox.IsChecked == true ? "1" : "0");
        db.SetSetting("notify_errors", NotifyErrorBox.IsChecked == true ? "1" : "0");
        db.SetSetting("notify_conflicts", NotifyConflictBox.IsChecked == true ? "1" : "0");
    }

    void SavePresence(object s, RoutedEventArgs e)
    {
        if (loading) return;
        new PresenceOptions(PresenceEnabledBox.IsChecked == true, PresenceHideAllBox.IsChecked == true,
            PresenceHideRepoBox.IsChecked == true, PresenceHideBranchBox.IsChecked == true).Save(db);
        PresenceChanged?.Invoke();
    }

    public void ShowPresence(string status, string preview)
    {
        if (PresenceStatusText.Text != status) PresenceStatusText.Text = status;
        if (PresencePreviewText.Text != preview) PresencePreviewText.Text = preview;
    }

    void SaveHotkeys(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        db.SetSetting("hotkey_palette", SelectedTag(HotkeyPaletteCombo, "Ctrl+K"));
        db.SetSetting("hotkey_refresh", SelectedTag(HotkeyRefreshCombo, "F5"));
    }

    void ExportData(object s, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "nexus-backup.json", Title = Localization.T("Експорт даних NEXUS") };
        if (d.ShowDialog() != true) return;
        File.WriteAllText(d.FileName, db.ExportJson());
        DataStatusText.Text = Localization.T("Дані експортовано у {0}", d.FileName);
    }

    void ImportData(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "JSON (*.json)|*.json", Title = Localization.T("Імпорт даних NEXUS") };
        if (d.ShowDialog() != true) return;
        try
        {
            var (added, updated) = db.ImportJson(File.ReadAllText(d.FileName));
            DataStatusText.Text = Localization.T("Імпортовано репозиторіїв: {0}, налаштувань: {1}.", added, updated);
            DataImported?.Invoke();
            _ = LoadAsync();
        }
        catch (Exception ex)
        {
            DataStatusText.Text = Localization.T("Помилка імпорту: {0}", ex.Message);
        }
    }

    void ClearCache(object s, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        if (owner != null && !Dialog.Confirm(owner, Localization.T("Очистити кеш?"),
            Localization.T("Буде очищено історію подій сесії та оптимізовано локальну базу даних."),
            Localization.T("Очистити")))
            return;
        db.Vacuum();
        CacheCleared?.Invoke();
        DataStatusText.Text = Localization.T("Кеш очищено та базу даних оптимізовано.");
    }

    async void RemoveAccount(object s, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not string acc || !accounts.Contains(acc)) return;
        if (Window.GetWindow(this) is not { } owner || !Dialog.Confirm(owner, Localization.T("Видалити акаунт?"),
            Localization.T("Акаунт {0} зникне лише з NEXUS. Вхід у GitHub CLI та всі дані залишаться. Репозиторії з цим акаунтом чекатимуть, доки ви виберете інший.", acc),
            Localization.T("Видалити"))) return;
        AccountService.RemoveFromNexus(db, acc);
        await RefreshAccountsAsync();
        AccountsChanged?.Invoke();
    }

    void ResetAllData(object s, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        if (owner != null && !Dialog.Confirm(owner, Localization.T("Видалити всі дані NEXUS?"),
            Localization.T("Будуть видалені проєкти, налаштування, прив'язки акаунтів і локальний кеш. Файли репозиторіїв на диску залишаться."),
            Localization.T("Видалити всі дані")))
            return;
        db.ResetAllData();
        DataStatusText.Text = Localization.T("Усі дані NEXUS видалено.");
        DataReset?.Invoke();
    }
}






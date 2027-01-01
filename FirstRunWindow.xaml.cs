using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace Nexus;

public partial class FirstRunWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    readonly Db db;
    int step;
    bool cliReady;
    bool authReady;
    string authCode = "";
    string authUrl = "https://github.com/login/device";
    string selectedFolder = "";
    List<string> foundRepos = new();
    CancellationTokenSource? authCts;

    static readonly string[] StepTitles =
    {
        "Ласкаво просимо",
        "Перевірка інструментів",
        "Вхід у GitHub",
        "Папка з проєктами",
        "Основний вигляд"
    };

    public FirstRunWindow(Db db)
    {
        this.db = db;
        InitializeComponent();
        Localization.Apply(this);
        SourceInitialized += (_, _) =>
        {
            var on = 1;
            DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 20, ref on, 4);
        };
        Closing += (_, _) => authCts?.Cancel();
        ShowStep(0);
    }

    void ShowStep(int next)
    {
        step = next;
        StepTitle.Text = StepTitles[step];

        Page0.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        Page1.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Page2.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Page3.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        Page4.Visibility = step == 4 ? Visibility.Visible : Visibility.Collapsed;

        BackBtn.Visibility = step > 0 ? Visibility.Visible : Visibility.Collapsed;
        SkipFolderBtn.Visibility = step == 3 && foundRepos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NextBtn.Content = step == 0 ? "Почати" : step == 4 ? "Завершити" : "Далі";

        UpdateStepDots();
        UpdateNextState();

        if (step == 1) _ = CheckCliAsync();
        else if (step == 2) _ = CheckExistingAuthAsync();
        Localization.Apply(this);
    }

    void UpdateStepDots()
    {
        StepDots.Children.Clear();
        for (var i = 0; i < StepTitles.Length; i++)
        {
            StepDots.Children.Add(new Ellipse
            {
                Width = i == step ? 10 : 7,
                Height = i == step ? 10 : 7,
                Margin = new Thickness(4, 0, 4, 0),
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(i <= step ? "#B9C9E4" : "#2D3540"))
            });
        }
    }

    void UpdateNextState()
    {
        NextBtn.IsEnabled = step switch
        {
            1 => cliReady,
            2 => authReady,
            _ => true
        };
    }

    async Task CheckCliAsync()
    {
        cliReady = false;
        UpdateNextState();
        RecheckBtn.IsEnabled = false;
        GitStatusText.Text = Localization.T("Перевірка…");
        GhStatusText.Text = Localization.T("Перевірка…");
        GitMissingBtns.Visibility = Visibility.Collapsed;
        GhMissingBtns.Visibility = Visibility.Collapsed;

        var gitTask = Git.CheckTool(Git.GitExe, "--version");
        var ghTask = Git.CheckTool(Git.GhExe, "--version");
        await Task.WhenAll(gitTask, ghTask);

        var git = await gitTask;
        var gh = await ghTask;

        if (git.Installed)
        {
            GitStatusText.Text = Localization.T("Встановлено: {0}", git.Version);
            GitStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B9C9E4"));
        }
        else
        {
            GitStatusText.Text = Localization.T("Не знайдено. Встановіть Git або вкажіть шлях до git.exe вручну.");
            GitStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D98F86"));
            GitMissingBtns.Visibility = Visibility.Visible;
        }

        if (gh.Installed)
        {
            GhStatusText.Text = Localization.T("Встановлено: {0}", gh.Version);
            GhStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B9C9E4"));
        }
        else
        {
            GhStatusText.Text = Localization.T("Не знайдено. Встановіть GitHub CLI (gh) або вкажіть шлях до gh.exe вручну.");
            GhStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D98F86"));
            GhMissingBtns.Visibility = Visibility.Visible;
        }

        cliReady = git.Installed && gh.Installed;
        RecheckBtn.IsEnabled = true;
        UpdateNextState();
        Localization.Apply(this);
    }

    async void RecheckCli(object s, RoutedEventArgs e) => await CheckCliAsync();

    async void BrowseGit(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "git.exe|git.exe|" + Localization.T("Виконувані файли (*.exe)|*.exe"), Title = Localization.T("Вкажіть git.exe") };
        if (d.ShowDialog(this) == true) { Git.GitExe = d.FileName; db.SetSetting("git_path", d.FileName); await CheckCliAsync(); }
    }

    async void BrowseGh(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "gh.exe|gh.exe|" + Localization.T("Виконувані файли (*.exe)|*.exe"), Title = Localization.T("Вкажіть gh.exe") };
        if (d.ShowDialog(this) == true) { Git.GhExe = d.FileName; db.SetSetting("gh_path", d.FileName); await CheckCliAsync(); }
    }

    void OpenGitDownload(object s, RoutedEventArgs e) => OpenUrl("https://git-scm.com/downloads");
    void OpenGhDownload(object s, RoutedEventArgs e) => OpenUrl("https://cli.github.com/");
    void OpenDeviceUrl(object s, RoutedEventArgs e) => OpenUrl(authUrl);

    static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    async Task CheckExistingAuthAsync()
    {
        var accounts = await Git.Accounts();
        if (accounts.Length > 0)
        {
            authReady = true;
            AuthReadyCard.Visibility = Visibility.Visible;
            AuthAccountText.Text = string.Join(", ", accounts);
            LoginStartBtn.Content = Localization.T("Додати інший акаунт");
            LoginStartBtn.Visibility = Visibility.Visible;
            LoginRetryBtn.Visibility = Visibility.Collapsed;
            AuthErrorCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            authReady = false;
            AuthReadyCard.Visibility = Visibility.Collapsed;
            LoginStartBtn.Content = Localization.T("Увійти через браузер");
            LoginStartBtn.Visibility = Visibility.Visible;
        }
        UpdateNextState();
        Localization.Apply(this);
    }

    async void StartAuth(object s, RoutedEventArgs e)
    {
        authCts?.Cancel();
        authCts = new CancellationTokenSource();

        authCode = "";
        authUrl = "https://github.com/login/device";
        AuthCodeText.Text = Localization.T("Отримання коду…");
        AuthWaitText.Text = Localization.T("Запуск gh auth login…");
        AuthCodeCard.Visibility = Visibility.Visible;
        AuthProgress.Visibility = Visibility.Visible;
        AuthErrorCard.Visibility = Visibility.Collapsed;
        LoginStartBtn.Visibility = Visibility.Collapsed;
        LoginRetryBtn.Visibility = Visibility.Collapsed;
        LoginCancelBtn.Visibility = Visibility.Visible;
        BackBtn.IsEnabled = false;

        var (ok, message) = await Git.AuthLoginWeb(
            code => Dispatcher.Invoke(() =>
            {
                authCode = code;
                AuthCodeText.Text = code;
            }),
            url => Dispatcher.Invoke(() => authUrl = url),
            status => Dispatcher.Invoke(() => AuthWaitText.Text = status),
            authCts.Token
        );

        AuthProgress.Visibility = Visibility.Collapsed;
        LoginCancelBtn.Visibility = Visibility.Collapsed;
        BackBtn.IsEnabled = true;

        if (ok)
        {
            AuthWaitText.Text = message;
            await CheckExistingAuthAsync();
        }
        else
        {
            AuthCodeCard.Visibility = Visibility.Collapsed;
            AuthErrorText.Text = message;
            AuthErrorCard.Visibility = Visibility.Visible;
            LoginRetryBtn.Visibility = Visibility.Visible;
            authReady = false;
            UpdateNextState();
        }
        Localization.Apply(this);
    }

    void CancelAuth(object s, RoutedEventArgs e)
    {
        authCts?.Cancel();
        AuthWaitText.Text = Localization.T("Скасування…");
    }

    void CopyAuthCode(object s, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(authCode))
            Clipboard.SetText(authCode);
    }

    async void PickFolder(object s, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Localization.T("Виберіть папку з проєктами") };
        if (dialog.ShowDialog(this) != true) return;

        selectedFolder = dialog.FolderName;
        FolderPathBox.Text = selectedFolder;
        ScanStatusText.Text = Localization.T("Сканування папки…");
        ScannedReposList.ItemsSource = null;

        foundRepos = await Task.Run(() => Git.ScanRepositories(selectedFolder));
        if (foundRepos.Count == 0)
        {
            ScanStatusText.Text = Localization.T("Git-репозиторіїв у цій папці не знайдено. Ви зможете додати їх пізніше.");
        }
        else
        {
            ScanStatusText.Text = Localization.T("Знайдено репозиторіїв: {0}", foundRepos.Count);
            ScannedReposList.ItemsSource = foundRepos;
        }
        SkipFolderBtn.Visibility = foundRepos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Localization.Apply(this);
    }

    void GoBack(object s, RoutedEventArgs e)
    {
        if (step > 0) ShowStep(step - 1);
    }

    void GoNext(object s, RoutedEventArgs e)
    {
        if (step < StepTitles.Length - 1)
        {
            ShowStep(step + 1);
            return;
        }

        // Finish onboarding
        var view = ViewDesktop.IsChecked == true ? "changes" : "menu";
        db.SetSetting("startup_view", view);
        db.SetSetting("last_view", view);
        if (!string.IsNullOrEmpty(selectedFolder))
            db.SetSetting("projects_folder", selectedFolder);

        foreach (var path in foundRepos)
            db.Add(new DirectoryInfo(path).Name, path);

        db.SetSetting("first_run_done", "1");
        DialogResult = true;
        Close();
    }
}

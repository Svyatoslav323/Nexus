using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
namespace Nexus;

public partial class CreateRepositoryWindow : UserControl
{
    readonly Db db;
    CancellationTokenSource? cts;
    public event Action<string, string, string>? Completed;
    public event Action? CloseRequested;

    public CreateRepositoryWindow(Db db)
    {
        this.db = db;
        InitializeComponent();
        FolderBox.Text = db.GetSetting("projects_folder");
        Loaded += async (_, _) => await LoadAccounts();
        Localization.Apply(this);
    }

    async Task LoadAccounts()
    {
        var accs = await AccountService.Visible(db);
        AccountCombo.ItemsSource = accs;
        AccountCombo.SelectedIndex = Math.Max(0, Array.IndexOf(accs, db.GetSetting("default_account")));
        if (accs.Length > 0) OwnerBox.Text = accs[AccountCombo.SelectedIndex];
        StatusText.Text = "Немає авторизованих акаунтів GitHub CLI.";
    }

    void AccountChanged(object s, SelectionChangedEventArgs e)
    {
        if (AccountCombo.SelectedItem is string login) OwnerBox.Text = login;
    }

    void Cancel(object s, RoutedEventArgs e)
    {
        if (cts != null)
        {
            cts.Cancel();
            StatusText.Text = "Скасування операції…";
        }
        else CloseRequested?.Invoke();
    }

    void ModeChanged(object s, RoutedEventArgs e)
    {
        if (FolderBox == null) return;
        FolderBox.Text = CreateMode.IsChecked == true
            ? db.GetSetting("projects_folder")
            : "";
    }

    void PickFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = CreateMode.IsChecked == true ? "Папка для нового проєкту" : "Папка репозиторію" };
        if (d.ShowDialog(Window.GetWindow(this)!) == true) FolderBox.Text = d.FolderName;
    }

    async void Create(object s, RoutedEventArgs e)
    {
        if (AccountCombo.SelectedItem is not string login || string.IsNullOrWhiteSpace(OwnerBox.Text)
            || !Regex.IsMatch(NameBox.Text.Trim(), @"^[A-Za-z0-9_.-]+$"))
        {
            StatusText.Text = "Вкажіть акаунт, власника й коректну назву репозиторію.";
            return;
        }
        var owner = OwnerBox.Text.Trim();
        var name = NameBox.Text.Trim();
        var create = CreateMode.IsChecked == true;
        var folder = create ? Path.Combine(FolderBox.Text.Trim(), name) : FolderBox.Text.Trim();
        if (folder.Length == 0 || (create && Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()))
        {
            StatusText.Text = "Папка вже існує й не порожня.";
            return;
        }
        if (!create && !Directory.Exists(folder))
        {
            StatusText.Text = "Папка не існує.";
            return;
        }
        CreateBtn.IsEnabled = false;
        CreateProgress.Visibility = Visibility.Visible;
        cts = new CancellationTokenSource();
        var madeFolder = create && !Directory.Exists(folder);
        var githubCreated = false;
        try
        {
            if (create) Directory.CreateDirectory(folder);
            StatusText.Text = "Ініціалізація Git…";
            var gitDir = Path.Combine(folder, ".git");
            if (!Directory.Exists(gitDir) && !File.Exists(gitDir))
            {
                var init = await Git.Run(folder, "init", "-b", "main");
                if (!init.Ok) throw new Exception(init.Text);
            }
            var head = await Git.Run(folder, "rev-parse", "--verify", "HEAD");
            if (!head.Ok)
            {
                var staged = await Git.Run(folder, "add", "-A");
                if (!staged.Ok) throw new Exception(staged.Text);
                var commit = await Git.Run(folder, "-c", "user.name=" + login,
                    "-c", "user.email=" + login + "@users.noreply.github.com", "commit", "--allow-empty", "-m", "Initial commit");
                if (!commit.Ok) throw new Exception(commit.Text);
            }
            StatusText.Text = "Створення GitHub репозиторію…";
            var visibility = ((ComboBoxItem)VisibilityCombo.SelectedItem).Tag?.ToString() == "public" ? "--public" : "--private";
            var created = await Git.Gh(login, folder, cts.Token, "repo", "create", owner + "/" + name, visibility, "--confirm");
            if (!created.Ok) throw new Exception(created.Text);
            githubCreated = true;
            var url = $"https://github.com/{owner}/{name}.git";
            var origin = await Git.Read(folder, "remote", "get-url", "origin");
            if (origin.Ok)
            {
                if (!origin.Text.Trim().Equals(url, StringComparison.OrdinalIgnoreCase)
                    && !Dialog.Confirm(Window.GetWindow(this)!, "Замінити origin?", "Поточний origin буде замінено на новий GitHub репозиторій.", "Замінити"))
                    throw new Exception("Підключення скасовано.");
                var set = await Git.Run(folder, "remote", "set-url", "origin", url);
                if (!set.Ok) throw new Exception(set.Text);
            }
            else
            {
                var add = await Git.Run(folder, "remote", "add", "origin", url);
                if (!add.Ok) throw new Exception(add.Text);
            }
            StatusText.Text = "Надсилання поточної гілки…";
            var push = await Git.Remote(folder, login, cts.Token, "push", "-u", "origin", "HEAD");
            if (!push.Ok) throw new Exception(push.Text);
            Completed?.Invoke(Path.GetFullPath(folder), name, login);
            StatusText.Text = "Готово. Репозиторій створено й підключено.";
            CloseRequested?.Invoke();
        }
        catch (Exception ex)
        {
            if (madeFolder && !githubCreated)
            {
                try { Directory.Delete(folder, recursive: true); } catch { }
            }
            StatusText.Text = "Помилка: " + ex.Message;
        }
        finally
        {
            CreateBtn.IsEnabled = true;
            CreateProgress.Visibility = Visibility.Collapsed;
            cts?.Dispose();
            cts = null;
        }
    }
}




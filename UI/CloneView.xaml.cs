using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nexus;

public record GhRepoItem(string NameWithOwner, string Name, string Description, string Visibility, string? Parent = null);

public partial class CloneView : UserControl
{
    readonly List<GhRepoItem> allRepos = new();
    string destFolder;
    /// <summary>Path, name and account of a finished clone.</summary>
    public event Action<string, string, string>? Cloned;
    public event Action? CloseRequested;
    public bool IsCloning { get; private set; }
    bool accountsLoaded;
    readonly Db db;
    System.Threading.CancellationTokenSource? cts;

    public CloneView(Db db)
    {
        this.db = db;
        var initialFolder = db.GetSetting("projects_folder");
        destFolder = string.IsNullOrWhiteSpace(initialFolder)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : initialFolder;
        InitializeComponent();
        Localization.Apply(this);
        DestBox.Text = destFolder;
        // Loaded fires again on every return to the tab; the list is loaded once.
        Loaded += async (_, _) =>
        {
            if (accountsLoaded) return;
            accountsLoaded = true;
            await LoadAccountsAsync();
        };
    }

    public void Cancel() => cts?.Cancel();

    void CancelClick(object s, RoutedEventArgs e) => CloseRequested?.Invoke();

    async Task LoadAccountsAsync()
    {
        StatusText.Text = Localization.T("Пошук акаунтів GitHub…");
        var accs = await AccountService.Visible(db);
        if (accs.Length == 0)
        {
            StatusText.Text = Localization.T("Немає авторизованих акаунтів GitHub CLI.");
            CloneBtn.IsEnabled = false;
            CloneProgress.Visibility = Visibility.Visible;
            accountsLoaded = false; // try again after the user signs in
            return;
        }
        CloneBtn.IsEnabled = true;
        AccountCombo.ItemsSource = accs;
        AccountCombo.SelectedIndex = Math.Max(0, Array.IndexOf(accs, db.GetSetting("default_account")));
        Localization.Apply(this);
    }

    async void AccountChanged(object s, SelectionChangedEventArgs e)
    {
        if (AccountCombo.SelectedItem is not string owner) return;
        StatusText.Text = Localization.T("Завантаження репозиторіїв {0}…", owner);
        allRepos.Clear();
        RepoList.ItemsSource = null;

        var (ok, text) = await Git.Gh(owner, null, default, "repo", "list", owner, "--limit", "100", "--json", "nameWithOwner,name,description,isPrivate,parent");
        if (AccountCombo.SelectedItem as string != owner) return; // the user already picked another account
        if (!ok)
        {
            StatusText.Text = Localization.T("Не вдалося отримати список: {0}", text.Split('\n')[0]);
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var nwo = el.GetProperty("nameWithOwner").GetString() ?? "";
                var name = el.GetProperty("name").GetString() ?? "";
                var desc = el.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                var priv = el.TryGetProperty("isPrivate", out var p) && p.ValueKind == JsonValueKind.True;
                string? parent = null;
                if (el.TryGetProperty("parent", out var f) && f.ValueKind == JsonValueKind.Object)
                    parent = f.GetProperty("owner").GetProperty("login").GetString() + "/" + f.GetProperty("name").GetString();
                allRepos.Add(new GhRepoItem(nwo, name, desc, priv
                    ? Localization.T("приватний")
                    : Localization.T("публічний"), parent));
            }
            ApplyFilter();
            StatusText.Text = Localization.T("Знайдено репозиторіїв: {0}", allRepos.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = Localization.T("Помилка розбору відповіді: {0}", ex.Message);
        }
        Localization.Apply(this);
    }

    void FilterChanged(object s, TextChangedEventArgs e) => ApplyFilter();

    void ApplyFilter()
    {
        var q = FilterBox.Text.Trim();
        RepoList.ItemsSource = string.IsNullOrEmpty(q)
            ? allRepos.ToList()
            : allRepos.Where(r => r.NameWithOwner.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || r.Description.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (RepoList.Items.Count > 0 && RepoList.SelectedIndex < 0)
            RepoList.SelectedIndex = 0;
    }

    void PickDest(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = Localization.T("Папка для клонування"), InitialDirectory = Directory.Exists(destFolder) ? destFolder : "" };
        if (d.ShowDialog(Window.GetWindow(this)) == true)
        {
            destFolder = d.FolderName;
            DestBox.Text = destFolder;
        }
    }

    async void StartClone(object s, RoutedEventArgs e)
    {
        if (RepoList.SelectedItem is not GhRepoItem item || AccountCombo.SelectedItem is not string login) return;
        var target = Path.Combine(destFolder, item.Name);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            StatusText.Text = Localization.T("Папка вже існує і не порожня: {0}", target);
            return;
        }

        CloneBtn.IsEnabled = false;
        StatusText.Text = Localization.T("Клонування {0}…", item.NameWithOwner);
        cts = new System.Threading.CancellationTokenSource();
        var token = cts.Token;
        IsCloning = true;
        var (ok, text) = await Git.Clone(item.NameWithOwner, target, login, token);
        IsCloning = false;
        CloneProgress.Visibility = Visibility.Collapsed;
        if (token.IsCancellationRequested) return;
        if (ok && item.Parent != null) // a fork keeps its link to the original, as "gh repo clone" does
            await Git.Run(target, "remote", "add", "upstream", $"{Git.GitHubUrl}/{item.Parent}.git");
        CloneBtn.IsEnabled = true;

        if (ok) Cloned?.Invoke(Path.GetFullPath(target), item.Name, login);
        else
        {
            StatusText.Text = Localization.T("Помилка клонування: {0}", text.Split('\n')[0]);
        }
        Localization.Apply(this);
    }
}

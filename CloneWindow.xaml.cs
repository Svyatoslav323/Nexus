using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nexus;

public record GhRepoItem(string NameWithOwner, string Name, string Description, string Visibility);

public partial class CloneWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    readonly List<GhRepoItem> allRepos = new();
    string destFolder;
    public string? ClonedPath { get; private set; }
    public string? ClonedName { get; private set; }

    public CloneWindow(string initialFolder)
    {
        destFolder = string.IsNullOrWhiteSpace(initialFolder)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : initialFolder;
        InitializeComponent();
        Localization.Apply(this);
        DestBox.Text = destFolder;
        SourceInitialized += (_, _) =>
        {
            var on = 1;
            DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 20, ref on, 4);
        };
        Loaded += async (_, _) => await LoadAccountsAsync();
    }

    async Task LoadAccountsAsync()
    {
        StatusText.Text = Localization.T("Пошук акаунтів GitHub…");
        var accs = await Git.Accounts();
        if (accs.Length == 0)
        {
            StatusText.Text = Localization.T("Немає авторизованих акаунтів GitHub CLI.");
            CloneBtn.IsEnabled = false;
            return;
        }
        AccountCombo.ItemsSource = accs;
        AccountCombo.SelectedIndex = 0;
        Localization.Apply(this);
    }

    async void AccountChanged(object s, SelectionChangedEventArgs e)
    {
        if (AccountCombo.SelectedItem is not string owner) return;
        StatusText.Text = Localization.T("Завантаження репозиторіїв {0}…", owner);
        allRepos.Clear();
        RepoList.ItemsSource = null;

        var (ok, text) = await Git.RunGh("repo", "list", owner, "--limit", "100", "--json", "nameWithOwner,name,description,isPrivate");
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
                allRepos.Add(new GhRepoItem(nwo, name, desc, priv
                    ? Localization.T("приватний")
                    : Localization.T("публічний")));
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
        if (d.ShowDialog(this) == true)
        {
            destFolder = d.FolderName;
            DestBox.Text = destFolder;
        }
    }

    async void StartClone(object s, RoutedEventArgs e)
    {
        if (RepoList.SelectedItem is not GhRepoItem item) return;
        var target = Path.Combine(destFolder, item.Name);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            StatusText.Text = Localization.T("Папка вже існує і не порожня: {0}", target);
            return;
        }

        CloneBtn.IsEnabled = false;
        StatusText.Text = Localization.T("Клонування {0}…", item.NameWithOwner);
        var (ok, text) = await Git.RunGh("repo", "clone", item.NameWithOwner, target);
        CloneBtn.IsEnabled = true;

        if (ok)
        {
            ClonedPath = Path.GetFullPath(target);
            ClonedName = item.Name;
            DialogResult = true;
            Close();
        }
        else
        {
            StatusText.Text = Localization.T("Помилка клонування: {0}", text.Split('\n')[0]);
        }
        Localization.Apply(this);
    }
}

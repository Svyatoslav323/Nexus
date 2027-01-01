using System;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
namespace Nexus;

public partial class MainWindow
{
    void DrawDay()
    {
        DayRepos.Children.Clear();
        var waiting = repos.Where(r => states.TryGetValue(r.Id, out var v) && v.Badge != "").ToList();
        if (waiting.Count == 0) DayRepos.Children.Add(new TextBlock { Text = Localization.T("Усе чисто: незбережених і ненадісланих змін немає."), TextWrapping = TextWrapping.Wrap });
        foreach (var r in waiting)
        {
            var v = states[r.Id];
            var label = v.Color == "#D8B47A"
                ? Localization.T("змінених файлів: ") + v.Badge
                : Localization.T(v.Badge);
            var b = new Button { Content = $"{r.Name} — {label}", HorizontalContentAlignment = HorizontalAlignment.Left };
            b.Click += (_, _) => Select(r);
            DayRepos.Children.Add(b);
        }
    }

    async void CheckReviews(object s, RoutedEventArgs e)
    {
        DayReviews.Text = Localization.T("Перевіряю…");
        // "@me" means a different person for every account, so each one is asked separately.
        var accounts = await AccountService.Visible(db);
        var lines = new System.Collections.Generic.List<string>();
        foreach (var login in accounts.Length > 0 ? accounts : new string?[] { null })
        {
            var (ok, json) = await Git.Gh(login, null, default, "search", "prs", "--review-requested=@me", "--state=open", "--json", "number,title,repository");
            if (!ok) { lines.Add($"{login}: {json}"); continue; }
            try
            {
                using var doc = JsonDocument.Parse(json);
                lines.AddRange(doc.RootElement.EnumerateArray().Select(p =>
                    $"{p.GetProperty("repository").GetProperty("nameWithOwner").GetString()} #{p.GetProperty("number").GetInt32()}: {p.GetProperty("title").GetString()}" + (login == null ? "" : $"  ({login})")));
            }
            catch (Exception ex) { lines.Add(ex.Message); }
        }
        DayReviews.Text = lines.Count == 0 ? Localization.T("Ніхто не чекає на вашу перевірку.") : string.Join("\n", lines);
    }
}

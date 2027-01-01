using System;
namespace Nexus;

public enum PresenceActivity { Background, Home, Day, Clone, Settings, Changes, History, Files, Editing, Branches, RunPanel, Running, Info, Commit, Push, Pull, Fetch, Merge, Sync }

/// <summary>What the user chose to share. The defaults share as little as possible.</summary>
public sealed record PresenceOptions(bool Enabled = false, bool HideAll = false, bool HideRepository = true, bool HideBranch = true)
{
    public static PresenceOptions Load(Db db) => new(
        db.GetSetting("presence_enabled", "0") == "1",
        db.GetSetting("presence_hide_all", "0") == "1",
        db.GetSetting("presence_hide_repo", "1") != "0",
        db.GetSetting("presence_hide_branch", "1") != "0");

    public void Save(Db db)
    {
        db.SetSetting("presence_enabled", Enabled ? "1" : "0");
        db.SetSetting("presence_hide_all", HideAll ? "1" : "0");
        db.SetSetting("presence_hide_repo", HideRepository ? "1" : "0");
        db.SetSetting("presence_hide_branch", HideBranch ? "1" : "0");
    }
}

/// <summary>What NEXUS is doing. There is deliberately no room for paths, file names, commit messages or accounts.</summary>
public sealed record PresenceContext(PresenceActivity Activity, string? Repository = null, string? Branch = null, int? Participants = null);

/// <summary>Exactly what Discord will be shown.</summary>
public sealed record PresenceCard(string Details, string? State, string SmallImage);

public static class PresenceBuilder
{
    /// <summary>Null means: publish nothing and clear what is there.</summary>
    public static PresenceCard? Build(PresenceOptions options, PresenceContext context)
    {
        if (!options.Enabled || options.HideAll) return null;
        var (label, image) = Describe(context.Activity);
        var details = Localization.T(label);

        var repo = options.HideRepository ? null : Clean(context.Repository);
        var branch = options.HideBranch ? null : Branch(context.Branch);
        var state = repo != null && branch != null ? $"{repo} · {branch}"
            : repo != null ? Localization.T("Проєкт: {0}", repo)
            : branch != null ? Localization.T("Гілка: {0}", branch)
            : null;
        if (context.Participants is > 0 and var people)
        {
            var together = Localization.T("Спільна сесія: {0}", people);
            state = state == null ? together : $"{Fit(state, 100)} · {together}";
        }
        return new(Fit(details, 128), state == null ? null : Fit(state, 128), image);
    }

    static (string Label, string Image) Describe(PresenceActivity activity) => activity switch
    {
        PresenceActivity.Background => ("Працює у фоні", "activity_view"),
        PresenceActivity.Home => ("У головному меню", "activity_view"),
        PresenceActivity.Day => ("Переглядає свій день", "activity_view"),
        PresenceActivity.Clone => ("Клонує репозиторій", "activity_git"),
        PresenceActivity.Settings => ("Налаштовує NEXUS", "activity_view"),
        PresenceActivity.Changes => ("Переглядає зміни", "activity_git"),
        PresenceActivity.History => ("Переглядає історію комітів", "activity_git"),
        PresenceActivity.Files => ("Переглядає файли", "activity_view"),
        PresenceActivity.Editing => ("Редагує код", "activity_edit"),
        PresenceActivity.Branches => ("Працює з гілками", "activity_git"),
        PresenceActivity.RunPanel => ("Відкрив панель запуску", "activity_run"),
        PresenceActivity.Running => ("Запускає проєкт", "activity_run"),
        PresenceActivity.Info => ("Переглядає відомості про проєкт", "activity_view"),
        PresenceActivity.Commit => ("Створює коміт", "activity_git"),
        PresenceActivity.Push => ("Надсилає зміни", "activity_git"),
        PresenceActivity.Pull => ("Отримує зміни", "activity_git"),
        PresenceActivity.Fetch => ("Перевіряє віддалений репозиторій", "activity_git"),
        PresenceActivity.Merge => ("Об'єднує гілки", "activity_git"),
        _ => ("Синхронізує проєкт", "activity_git")
    };

    static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) || text == "—" ? null : text.Trim();

    // Status texts such as "HEAD (no branch)" contain spaces; a real branch name never does.
    static string? Branch(string? text) => Clean(text) is { } b && !b.Contains(' ') ? b : null;

    /// <summary>Discord rejects longer fields. Surrogate pairs are not cut in half.</summary>
    static string Fit(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }
}

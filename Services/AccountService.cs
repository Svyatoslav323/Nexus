using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
namespace Nexus;

/// <summary>Which account a repository uses, and the two account removal operations.</summary>
public static class AccountService
{
    static HashSet<string> Hidden(Db db) => db.GetSetting("removed_accounts")
        .Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static async Task<string[]> Visible(Db db)
    {
        var hidden = Hidden(db);
        return (await Git.Accounts()).Where(a => !hidden.Contains(a)).ToArray();
    }

    /// <summary>
    /// The repository's own choice, otherwise the default account. null means system Git.
    /// A removed account stays assigned on purpose: see Check.
    /// </summary>
    public static string? Effective(Db db, long repoId)
    {
        var own = db.Login(repoId);
        if (own != null) return own.Length == 0 ? null : own; // "" = explicitly system Git
        var def = db.GetSetting("default_account");
        return def.Length == 0 ? null : def;
    }

    /// <summary>Refuses to continue rather than silently switching to another account.</summary>
    public static string? Check(Db db, string? login) => login != null && Hidden(db).Contains(login)
        ? Localization.T("Акаунт {0} видалено з NEXUS. Виберіть для репозиторію інший акаунт.", login)
        : null;

    /// <summary>Hides the account in NEXUS. gh stays logged in; no data is deleted.</summary>
    public static void RemoveFromNexus(Db db, string login)
    {
        var hidden = Hidden(db);
        hidden.Add(login);
        db.SetSetting("removed_accounts", string.Join(";", hidden));
    }

    public static void Restore(Db db, string login)
    {
        var hidden = Hidden(db);
        if (hidden.Remove(login)) db.SetSetting("removed_accounts", string.Join(";", hidden));
    }

    /// <summary>Logs one account out of GitHub CLI. NEXUS data is left alone.</summary>
    public static async Task<(bool Ok, string Text)> Logout(string login)
    {
        if (!Git.IsValidLogin(login)) return (false, Localization.T("Некоректне ім'я акаунта."));
        return await Git.Gh(null, null, default, "auth", "logout", "--hostname", "github.com", "--user", login);
    }

    /// <summary>gh makes a newly added account active; this puts the previous one back.</summary>
    public static async Task RestoreActive(string? login)
    {
        if (login != null) await Git.Gh(null, null, default, "auth", "switch", "--hostname", "github.com", "--user", login);
    }
}

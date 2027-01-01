using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
namespace Nexus;

public record Identity(string Name, string Email);

/// <summary>Blocking problems stop the commit; the others ask for confirmation.</summary>
public record IdentityCheck(List<string> Blocking, List<string> Warnings, bool CanSync);

public record AccountEmails(string Name, List<string> Emails, bool Complete);

public static class IdentityService
{
    static readonly Regex NoReply = new(@"^(?:\d+\+)?([^@+]+)@users\.noreply\.github\.com$", RegexOptions.IgnoreCase);
    public static bool IsEmail(string s) => Regex.IsMatch(s, @"^[^@\s<>]+@[^@\s<>]+$");

    static async Task<string> Config(string repo, string key, bool local)
    {
        var args = local ? new[] { "config", "--local", "--get", key } : new[] { "config", "--get", key };
        var (ok, text) = await Git.Read(repo, args);
        return ok ? text.Trim() : "";
    }

    public static async Task<Identity> Local(string repo) => new(await Config(repo, "user.name", true), await Config(repo, "user.email", true));
    /// <summary>What a commit would really use (local config, then global).</summary>
    public static async Task<Identity> Effective(string repo) => new(await Config(repo, "user.name", false), await Config(repo, "user.email", false));

    /// <summary>Writes the profile to the repository's local config. The global config is never touched.</summary>
    public static async Task<(bool Ok, string Text)> Apply(Db db, long repoId, string repo)
    {
        var p = db.Profile(repoId);
        if (p.Name.Length == 0 || !IsEmail(p.Email)) return (false, Localization.T("Заповніть ім'я та email профілю."));
        var a = await Git.Run(repo, "config", "--local", "--replace-all", "user.name", p.Name);
        if (!a.Ok) return a;
        var b = await Git.Run(repo, "config", "--local", "--replace-all", "user.email", p.Email);
        if (!b.Ok) return b;
        db.SetApplied(repoId, p.Name, p.Email);
        return (true, "");
    }

    /// <summary>
    /// Auto-apply on open. Writes only where the local value is empty or is still what NEXUS wrote last,
    /// so manual edits are reported, not overwritten.
    /// </summary>
    public static async Task AutoApply(Db db, long repoId, string repo)
    {
        var p = db.Profile(repoId);
        if (!p.AutoApply || p.Name.Length == 0 || !IsEmail(p.Email)) return;
        var local = await Local(repo);
        bool Ours(string value, string applied) => value.Length == 0 || value == applied;
        if (Ours(local.Name, p.AppliedName) && Ours(local.Email, p.AppliedEmail)
            && (local.Name != p.Name || local.Email != p.Email))
            await Apply(db, repoId, repo);
    }

    public static async Task<IdentityCheck> Check(Db db, long repoId, string repo, string? login)
    {
        var blocking = new List<string>();
        var warnings = new List<string>();
        var now = await Effective(repo);
        var p = db.Profile(repoId);
        var hasProfile = p.Name.Length > 0 && p.Email.Length > 0;
        var canSync = false;

        if (now.Name.Length == 0) blocking.Add(Localization.T("Не задано Git Author Name."));
        if (now.Email.Length == 0) blocking.Add(Localization.T("Не задано Git Author Email."));
        if (hasProfile && (now.Name != p.Name || now.Email != p.Email))
        {
            canSync = true;
            warnings.Add(Localization.T("Git config відрізняється від профілю NEXUS: зараз {0} <{1}>, у профілі {2} <{3}>.", now.Name, now.Email, p.Name, p.Email));
        }
        if (login != null && now.Email.Length > 0)
        {
            var known = Cached(db, login);
            var noreply = NoReply.Match(now.Email);
            var mine = noreply.Success
                ? noreply.Groups[1].Value.Equals(login, StringComparison.OrdinalIgnoreCase)
                : known?.Emails.Contains(now.Email, StringComparer.OrdinalIgnoreCase) == true;
            if (!mine)
            {
                if (noreply.Success || known?.Complete == true)
                    warnings.Add(Localization.T("Email {0} не належить акаунту {1}.", now.Email, login));
                else
                    warnings.Add(Localization.T("Не вдалося підтвердити, що email {0} належить акаунту {1}.", now.Email, login));
            }
        }
        return new(blocking, warnings, canSync);
    }

    public static AccountEmails? Cached(Db db, string login)
    {
        var json = db.GetSetting("emails:" + login);
        try { return json.Length == 0 ? null : JsonSerializer.Deserialize<AccountEmails>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Verified addresses of the account. Listing them needs the user:email scope; without it
    /// only the public address and GitHub's noreply address are offered (Complete = false).
    /// </summary>
    public static async Task<(bool Ok, AccountEmails? Value, string Error)> Fetch(Db db, string login)
    {
        var me = await Git.Gh(login, null, default, "api", "user");
        if (!me.Ok) return (false, null, me.Text);
        var emails = new List<string>();
        var complete = false;
        string name;
        try
        {
            var list = await Git.Gh(login, null, default, "api", "user/emails");
            if (list.Ok)
            {
                using var doc = JsonDocument.Parse(list.Text);
                emails.AddRange(doc.RootElement.EnumerateArray().Where(e => e.GetProperty("verified").GetBoolean())
                    .OrderByDescending(e => e.GetProperty("primary").GetBoolean()).Select(e => e.GetProperty("email").GetString()!));
                complete = true;
            }
            using var user = JsonDocument.Parse(me.Text);
            var u = user.RootElement;
            name = u.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : login;
            if (!complete && u.TryGetProperty("email", out var pub) && pub.ValueKind == JsonValueKind.String) emails.Add(pub.GetString()!);
            var noreply = $"{u.GetProperty("id").GetInt64()}+{login}@users.noreply.github.com";
            if (!emails.Contains(noreply)) emails.Add(noreply);
        }
        catch (Exception x) when (x is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (false, null, x.Message);
        }
        var value = new AccountEmails(name, emails, complete);
        db.SetSetting("emails:" + login, JsonSerializer.Serialize(value));
        return (true, value, "");
    }
}

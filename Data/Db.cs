using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace Nexus;

public record Repo(long Id, string Name, string Path);
public record RepoMeta(long RepoId, string Group, string Tags, bool Favorite);
public record RepoProfile(string Name, string Email, bool AutoApply, string AppliedName, string AppliedEmail);

public class Db
{
    readonly string cs;
    public const int SchemaVersion = 2;
    readonly string appDir;

    public Db(string? directory = null)
    {
        appDir = directory ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NEXUS");
        Directory.CreateDirectory(appDir);
        cs = new SqliteConnectionStringBuilder { DataSource = System.IO.Path.Combine(appDir, "nexus.db"), Pooling = false }.ToString();
        Migrate();
    }

    public string BackupDir => System.IO.Path.Combine(appDir, "backups");

    void Migrate()
    {
        using var c = Open();
        long Scalar(string sql) { using var q = c.CreateCommand(); q.CommandText = sql; return (long)q.ExecuteScalar()!; }
        var version = Scalar("PRAGMA user_version");
        if (version >= SchemaVersion) return;

        // Keep a copy of an existing database before changing it.
        if (Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='repos'") > 0)
        {
            Directory.CreateDirectory(BackupDir);
            var copy = System.IO.Path.Combine(BackupDir, $"nexus-before-v{SchemaVersion}-{DateTime.Now:yyyyMMdd-HHmmss}.db");
            using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString());
            target.Open();
            c.BackupDatabase(target);
        }

        using var tx = c.BeginTransaction();
        foreach (var sql in new[]
        {
            "CREATE TABLE IF NOT EXISTS repos(id INTEGER PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL UNIQUE)",
            "CREATE TABLE IF NOT EXISTS bind(repo INTEGER PRIMARY KEY, login TEXT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS repo_meta(repo INTEGER PRIMARY KEY, grp TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '', favorite INTEGER NOT NULL DEFAULT 0)",
            "CREATE TABLE IF NOT EXISTS repo_profile(repo INTEGER PRIMARY KEY, name TEXT NOT NULL DEFAULT '', email TEXT NOT NULL DEFAULT '', auto_apply INTEGER NOT NULL DEFAULT 0, applied_name TEXT NOT NULL DEFAULT '', applied_email TEXT NOT NULL DEFAULT '')",
            // Rows left behind by removed repositories would be inherited by the next one that gets the same id.
            "DELETE FROM bind WHERE repo NOT IN (SELECT id FROM repos)",
            "DELETE FROM repo_meta WHERE repo NOT IN (SELECT id FROM repos)",
            "CREATE TRIGGER IF NOT EXISTS repos_cleanup AFTER DELETE ON repos BEGIN DELETE FROM bind WHERE repo=OLD.id; DELETE FROM repo_meta WHERE repo=OLD.id; DELETE FROM repo_profile WHERE repo=OLD.id; END",
            $"PRAGMA user_version={SchemaVersion}"
        })
        {
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = sql;
            q.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public RepoProfile Profile(long repoId)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT name,email,auto_apply,applied_name,applied_email FROM repo_profile WHERE repo=$p0";
        q.Parameters.AddWithValue("$p0", repoId);
        using var r = q.ExecuteReader();
        return r.Read() ? new(r.GetString(0), r.GetString(1), r.GetInt64(2) != 0, r.GetString(3), r.GetString(4)) : new("", "", false, "", "");
    }

    static bool SafeIdentity(string s) => s.Length <= 200 && s.IndexOfAny(new[] { '\n', '\r', '\0', '<', '>' }) < 0;

    public void SetProfile(long repoId, string name, string email, bool autoApply)
    {
        name = name.Trim(); email = email.Trim();
        if (!SafeIdentity(name) || !SafeIdentity(email) || (email.Length > 0 && !IdentityService.IsEmail(email)))
            throw new ArgumentException(Localization.T("Некоректне ім'я або email."));
        Exec("INSERT INTO repo_profile(repo,name,email,auto_apply) VALUES($p0,$p1,$p2,$p3) ON CONFLICT(repo) DO UPDATE SET name=$p1,email=$p2,auto_apply=$p3",
            repoId, name, email, autoApply ? 1 : 0);
    }

    public void SetApplied(long repoId, string name, string email) =>
        Exec("UPDATE repo_profile SET applied_name=$p1,applied_email=$p2 WHERE repo=$p0", repoId, name, email);

    public string GetSetting(string key, string fallback = "")
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT value FROM settings WHERE key=$p0";
        q.Parameters.AddWithValue("$p0", key);
        return q.ExecuteScalar() as string ?? fallback;
    }
    public void SetSetting(string key, string value) => Exec("INSERT OR REPLACE INTO settings(key,value) VALUES($p0,$p1)", key, value);
    public Dictionary<string, string> AllSettings()
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT key,value FROM settings";
        using var r = q.ExecuteReader();
        var dict = new Dictionary<string, string>();
        while (r.Read()) dict[r.GetString(0)] = r.GetString(1);
        return dict;
    }
    public void Bind(long id, string? login) { if (login == null) Exec("DELETE FROM bind WHERE repo=$p0", id); else Exec("INSERT OR REPLACE INTO bind VALUES($p0,$p1)", id, login); }
    public string? Login(long id)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT login FROM bind WHERE repo=$p0";
        q.Parameters.AddWithValue("$p0", id);
        return q.ExecuteScalar() as string;
    }
    SqliteConnection Open() { var c = new SqliteConnection(cs); c.Open(); return c; }
    void Exec(string sql, params object[] v)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = sql;
        for (var i = 0; i < v.Length; i++) q.Parameters.AddWithValue("$p" + i, v[i]);
        q.ExecuteNonQuery();
    }
    public void Add(string name, string path) => Exec("INSERT OR IGNORE INTO repos(name,path) VALUES($p0,$p1)", name, path);
    public void Remove(long id) => Exec("DELETE FROM repos WHERE id=$p0", id);
    public List<Repo> All()
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id,name,path FROM repos ORDER BY name";
        using var r = q.ExecuteReader();
        var list = new List<Repo>();
        while (r.Read()) list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    public RepoMeta GetMeta(long repoId)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT grp,tags,favorite FROM repo_meta WHERE repo=$p0";
        q.Parameters.AddWithValue("$p0", repoId);
        using var r = q.ExecuteReader();
        return r.Read() ? new(repoId, r.GetString(0), r.GetString(1), r.GetInt64(2) != 0) : new(repoId, "", "", false);
    }

    public Dictionary<long, RepoMeta> AllMeta()
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT repo,grp,tags,favorite FROM repo_meta";
        using var r = q.ExecuteReader();
        var dict = new Dictionary<long, RepoMeta>();
        while (r.Read())
        {
            var id = r.GetInt64(0);
            dict[id] = new(id, r.GetString(1), r.GetString(2), r.GetInt64(3) != 0);
        }
        return dict;
    }

    public void SetMeta(long repoId, string group, string tags, bool favorite) =>
        Exec("INSERT OR REPLACE INTO repo_meta(repo,grp,tags,favorite) VALUES($p0,$p1,$p2,$p3)", repoId, group.Trim(), tags.Trim(), favorite ? 1 : 0);

    public void Vacuum() => Exec("VACUUM");

    public void ResetAllData()
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var sql in new[] { "DELETE FROM repo_profile", "DELETE FROM repo_meta", "DELETE FROM bind", "DELETE FROM repos", "DELETE FROM settings" })
        {
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = sql;
            q.ExecuteNonQuery();
        }
        tx.Commit();

        // Database backups made before migrations are part of NEXUS data too.
        foreach (var folder in new[] { "backups", "crashes", "themes", "plugins" })
        {
            var path = Path.Combine(appDir, folder);
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        Exec("VACUUM");
    }

    public string ExportJson()
    {
        var repos = All();
        var meta = AllMeta();
        var bindings = new Dictionary<string, string>();
        var profiles = new Dictionary<string, object>();
        foreach (var r in repos)
        {
            if (Login(r.Id) is { } l) bindings[r.Path] = l;
            var p = Profile(r.Id);
            if (p.Name.Length > 0 || p.Email.Length > 0) profiles[r.Path] = new { p.Name, p.Email, p.AutoApply };
        }
        var settings = AllSettings();
        foreach (var key in new List<string>(settings.Keys))
            if (!Importable(key, settings[key])) settings.Remove(key);
        return JsonSerializer.Serialize(new
        {
            exportedAt = DateTime.UtcNow.ToString("O"),
            settings,
            repos = repos.ConvertAll(r =>
            {
                var m = meta.GetValueOrDefault(r.Id);
                return new { r.Name, r.Path, Group = m?.Group ?? "", Tags = m?.Tags ?? "", Favorite = m?.Favorite ?? false };
            }),
            bindings,
            profiles
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    // Only harmless preferences travel in a backup file. Executable paths and plugin trust never do:
    // importing someone's file must not be able to run a program.
    static readonly HashSet<string> Preferences = new()
    {
        "language", "startup_view", "last_view", "close_behavior", "theme_id", "accent_color", "density", "ui_scale",
        "disable_animations", "motion_level", "auto_fetch_minutes", "notify_long_ops", "notify_errors", "notify_conflicts",
        "hotkey_palette", "hotkey_refresh", "projects_folder", "filter_state", "filter_fav", "filter_group", "sidebar_width"
    };

    static bool Importable(string key, string value) => value.Length <= 4000 && (Preferences.Contains(key)
        || (key == "default_editor" && value is "code" or "cursor" or "notepad")
        || (key == "default_account" && (value.Length == 0 || Git.IsValidLogin(value))));

    static string Str(JsonElement item, string property) =>
        item.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static IEnumerable<JsonProperty> Properties(JsonElement root, string name) =>
        root.TryGetProperty(name, out var o) && o.ValueKind == JsonValueKind.Object ? o.EnumerateObject() : new JsonElement.ObjectEnumerator();

    /// <summary>All or nothing: any failure leaves the database as it was.</summary>
    public (int ReposAdded, int SettingsUpdated) ImportJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException(Localization.T("Це не файл резервної копії NEXUS."));
        var added = 0;
        var updated = 0;

        using var c = Open();
        using var tx = c.BeginTransaction();
        int Write(string sql, params object[] v)
        {
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = sql;
            for (var i = 0; i < v.Length; i++) q.Parameters.AddWithValue("$p" + i, v[i]);
            return q.ExecuteNonQuery();
        }
        long? IdOf(string path)
        {
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "SELECT id FROM repos WHERE path=$p0";
            q.Parameters.AddWithValue("$p0", path);
            return q.ExecuteScalar() as long?;
        }

        foreach (var s in Properties(root, "settings"))
            if (s.Value.ValueKind == JsonValueKind.String && Importable(s.Name, s.Value.GetString()!))
                updated += Write("INSERT OR REPLACE INTO settings(key,value) VALUES($p0,$p1)", s.Name, s.Value.GetString()!);

        if (root.TryGetProperty("repos", out var repos) && repos.ValueKind == JsonValueKind.Array)
            foreach (var item in repos.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new JsonException(Localization.T("Це не файл резервної копії NEXUS."));
                var name = Str(item, "Name");
                var path = Str(item, "Path");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) continue;
                added += Write("INSERT OR IGNORE INTO repos(name,path) VALUES($p0,$p1)", name, path);
                var group = Str(item, "Group");
                var tags = Str(item, "Tags");
                var favorite = item.TryGetProperty("Favorite", out var f) && f.ValueKind == JsonValueKind.True;
                if ((group.Length > 0 || tags.Length > 0 || favorite) && IdOf(path) is { } id)
                    Write("INSERT OR REPLACE INTO repo_meta(repo,grp,tags,favorite) VALUES($p0,$p1,$p2,$p3)", id, group, tags, favorite ? 1 : 0);
            }

        foreach (var b in Properties(root, "bindings"))
            if (b.Value.ValueKind == JsonValueKind.String && IdOf(b.Name) is { } id)
            {
                var login = b.Value.GetString()!;
                if (login.Length == 0 || Git.IsValidLogin(login)) Write("INSERT OR REPLACE INTO bind VALUES($p0,$p1)", id, login);
            }

        foreach (var p in Properties(root, "profiles"))
            if (p.Value.ValueKind == JsonValueKind.Object && IdOf(p.Name) is { } id)
            {
                var name = Str(p.Value, "Name");
                var email = Str(p.Value, "Email");
                if (!SafeIdentity(name) || !SafeIdentity(email) || (email.Length > 0 && !IdentityService.IsEmail(email))) continue;
                var auto = p.Value.TryGetProperty("AutoApply", out var a) && a.ValueKind == JsonValueKind.True;
                Write("INSERT OR REPLACE INTO repo_profile(repo,name,email,auto_apply) VALUES($p0,$p1,$p2,$p3)", id, name, email, auto ? 1 : 0);
            }

        tx.Commit();
        return (added, updated);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace Nexus;

public record Repo(long Id, string Name, string Path);
public record RepoMeta(long RepoId, string Group, string Tags, bool Favorite);

public class Db
{
    readonly string cs;
    public Db()
    {
        var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NEXUS");
        Directory.CreateDirectory(dir);
        cs = "Data Source=" + System.IO.Path.Combine(dir, "nexus.db");
        Exec("CREATE TABLE IF NOT EXISTS repos(id INTEGER PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL UNIQUE)");
        Exec("CREATE TABLE IF NOT EXISTS bind(repo INTEGER PRIMARY KEY, login TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS repo_meta(repo INTEGER PRIMARY KEY, grp TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '', favorite INTEGER NOT NULL DEFAULT 0)");
    }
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

    public void RemoveAccountBindings(string login)
    {
        Exec("DELETE FROM bind WHERE login=$p0", login);
        if (GetSetting("default_account") == login)
            SetSetting("default_account", "");
    }

    public void ResetAllData()
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var sql in new[]
                 {
                     "DELETE FROM repo_meta",
                     "DELETE FROM bind",
                     "DELETE FROM repos",
                     "DELETE FROM settings"
                 })
        {
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = sql;
            q.ExecuteNonQuery();
        }
        tx.Commit();

        var appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NEXUS");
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
        foreach (var r in repos)
        {
            var l = Login(r.Id);
            if (!string.IsNullOrEmpty(l)) bindings[r.Path] = l;
        }
        var payload = new
        {
            exportedAt = DateTime.UtcNow.ToString("O"),
            settings = AllSettings(),
            repos = repos.ConvertAll(r =>
            {
                var m = meta.GetValueOrDefault(r.Id);
                return new { r.Name, r.Path, Group = m?.Group ?? "", Tags = m?.Tags ?? "", Favorite = m?.Favorite ?? false };
            }),
            bindings
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public (int ReposAdded, int SettingsUpdated) ImportJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var reposAdded = 0;
        var settingsUpdated = 0;

        if (root.TryGetProperty("settings", out var sObj) && sObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in sObj.EnumerateObject())
            {
                if (prop.Name.Contains("token", StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    SetSetting(prop.Name, prop.Value.GetString() ?? "");
                    settingsUpdated++;
                }
            }
        }

        if (root.TryGetProperty("repos", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rArr.EnumerateArray())
            {
                var name = item.TryGetProperty("Name", out var n) ? n.GetString() : null;
                var path = item.TryGetProperty("Path", out var p) ? p.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;
                Add(name, path);
                reposAdded++;
            }
        }

        var allRepos = All();
        var byPath = new Dictionary<string, Repo>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in allRepos) byPath[r.Path] = r;

        if (root.TryGetProperty("repos", out rArr) && rArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rArr.EnumerateArray())
            {
                var path = item.TryGetProperty("Path", out var p) ? p.GetString() : null;
                if (path == null || !byPath.TryGetValue(path, out var repo)) continue;
                var grp = item.TryGetProperty("Group", out var g) ? g.GetString() ?? "" : "";
                var tags = item.TryGetProperty("Tags", out var t) ? t.GetString() ?? "" : "";
                var fav = item.TryGetProperty("Favorite", out var f) && f.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrEmpty(grp) || !string.IsNullOrEmpty(tags) || fav)
                    SetMeta(repo.Id, grp, tags, fav);
            }
        }

        if (root.TryGetProperty("bindings", out var bObj) && bObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in bObj.EnumerateObject())
            {
                if (byPath.TryGetValue(prop.Name, out var repo) && prop.Value.ValueKind == JsonValueKind.String)
                    Bind(repo.Id, prop.Value.GetString());
            }
        }

        return (reposAdded, settingsUpdated);
    }
}

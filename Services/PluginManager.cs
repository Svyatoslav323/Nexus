using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nexus;

public record PluginContext(string RepoName, string RepoPath, string Branch);
public record PluginAction(string Title, Func<PluginContext, Task<string>> Run);

public interface INexusPlugin
{
    string Name { get; }
    string Description { get; }
    string Version { get; }
    IEnumerable<PluginAction> GetActions(PluginContext context);
}

public record LoadedPlugin(string Id, string Name, string Description, string Version, string Kind, bool Enabled, Func<PluginContext, IEnumerable<PluginAction>> ActionsFactory);

sealed class JsonPluginManifest
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "1.0";
    public List<JsonPluginCommand> Commands { get; set; } = new();
}

sealed class JsonPluginCommand
{
    public string Title { get; set; } = "";
    public string Executable { get; set; } = "";
    public List<string> Args { get; set; } = new();
    public bool UseShell { get; set; }
}

public static class PluginManager
{
    public static string PluginsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NEXUS", "plugins");

    public static List<LoadedPlugin> LoadAll(Db db)
    {
        Directory.CreateDirectory(PluginsDir);
        var trusted = Trusted(db);
        var list = new List<LoadedPlugin>();

        foreach (var file in Directory.EnumerateFiles(PluginsDir).OrderBy(f => f))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".json" or ".dll")) continue;
            try
            {
                var id = Fingerprint(file);
                var on = trusted.Contains(id);
                if (ext == ".json")
                {
                    var manifest = JsonSerializer.Deserialize<JsonPluginManifest>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (manifest == null || string.IsNullOrWhiteSpace(manifest.Name)) continue;
                    list.Add(new LoadedPlugin(id, manifest.Name, manifest.Description, manifest.Version, "JSON", on,
                        _ => manifest.Commands.Where(c => !string.IsNullOrWhiteSpace(c.Title) && !string.IsNullOrWhiteSpace(c.Executable))
                            .Select(c => new PluginAction(c.Title, ctx => RunJsonCommandAsync(c, ctx)))));
                    continue;
                }
                if (!on) // loading an assembly runs its code, so an untrusted one is only listed
                {
                    list.Add(new LoadedPlugin(id, Path.GetFileName(file), Localization.T("Ще не завантажено: увімкніть, щоб довірити."), "?", ".NET DLL", false,
                        _ => Array.Empty<PluginAction>()));
                    continue;
                }
                var asm = Assembly.LoadFrom(file);
                foreach (var type in asm.GetTypes().Where(t => typeof(INexusPlugin).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract))
                {
                    if (Activator.CreateInstance(type) is not INexusPlugin instance) continue;
                    list.Add(new LoadedPlugin(id, instance.Name, instance.Description, instance.Version, ".NET DLL", true,
                        ctx => instance.GetActions(ctx)));
                }
            }
            catch { /* a broken plugin must not break the application */ }
        }

        return list;
    }

    // Name plus content hash: replacing the file withdraws the trust.
    static string Fingerprint(string file) =>
        Path.GetFileName(file) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    static HashSet<string> Trusted(Db db) =>
        db.GetSetting("trusted_plugins").Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static void SetEnabled(Db db, string pluginId, bool enabled)
    {
        var set = Trusted(db);
        if (enabled) set.Add(pluginId);
        else set.Remove(pluginId);
        db.SetSetting("trusted_plugins", string.Join(";", set));
    }

    public static string CreateSamplePlugin()
    {
        Directory.CreateDirectory(PluginsDir);
        var path = Path.Combine(PluginsDir, "repo-stats.json");
        var sample = new JsonPluginManifest
        {
            Name = Localization.T("Статистика репозиторію"),
            Description = Localization.T("Показує коротку інформацію про останні теги та розмір .git"),
            Version = "1.0",
            Commands = new List<JsonPluginCommand>
            {
                new()
                {
                    Title = Localization.T("Останні теги (git tag)"),
                    Executable = Git.GitExe,
                    Args = new List<string> { "-C", "{repo_path}", "tag", "--sort=-creatordate", "-n1" }
                },
                new()
                {
                    Title = Localization.T("Контриб'ютори (shortlog)"),
                    Executable = Git.GitExe,
                    Args = new List<string> { "-C", "{repo_path}", "shortlog", "-sn", "--all", "-n" }
                }
            }
        };
        Save("repo-stats.json", sample);

        JsonPluginCommand GitCommand(string title, params string[] args) => new()
        {
            Title = Localization.T(title), Executable = Git.GitExe,
            Args = new[] { "-C", "{repo_path}" }.Concat(args).ToList()
        };
        void Add(string file, string name, string description, params JsonPluginCommand[] commands) =>
            Save(file, new JsonPluginManifest { Name = Localization.T(name), Description = Localization.T(description), Commands = commands.ToList() });

        Add("daily-report.json", "Звіт за день", "Що зроблено сьогодні й за тиждень",
            GitCommand("Коміти за сьогодні", "log", "--all", "--since=midnight", "--format=%h  %an  %s"),
            GitCommand("Коміти за тиждень", "log", "--all", "--since=1.week", "--date=short", "--format=%ad  %an  %s"));
        Add("todo-finder.json", "Пошук TODO", "Знаходить позначки TODO та FIXME у коді",
            GitCommand("Знайти TODO / FIXME", "grep", "-n", "-I", "-E", "TODO|FIXME"));
        Add("branch-cleanup.json", "Огляд гілок", "Показує, які гілки вже злиті, а які ще ні",
            GitCommand("Злиті гілки", "branch", "--merged"),
            GitCommand("Незлиті гілки", "branch", "--no-merged"));
        Add("health-check.json", "Здоров'я репозиторію", "Перевіряє цілісність і розмір репозиторію",
            GitCommand("Перевірити цілісність", "fsck", "--no-progress"),
            GitCommand("Розмір репозиторію", "count-objects", "-vH"));
        Add("zip-export.json", "Архів проєкту", "Пакує останній коміт у ZIP поруч із папкою проєкту",
            GitCommand("Створити ZIP (замінить попередній)", "archive", "--format=zip", "-o", "../{repo_name}-archive.zip", "HEAD"));
        return path;
    }

    // An existing file is kept: it may have been edited, and rewriting it would withdraw the trust.
    static void Save(string file, JsonPluginManifest manifest)
    {
        var target = Path.Combine(PluginsDir, file);
        if (!File.Exists(target))
            File.WriteAllText(target, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }

    static async Task<string> RunJsonCommandAsync(JsonPluginCommand cmd, PluginContext ctx)
    {
        static string Sub(string s, PluginContext c) =>
            s.Replace("{repo_path}", c.RepoPath)
             .Replace("{repo_name}", c.RepoName)
             .Replace("{branch}", c.Branch);

        var psi = new ProcessStartInfo(Sub(cmd.Executable, ctx))
        {
            WorkingDirectory = Directory.Exists(ctx.RepoPath) ? ctx.RepoPath : Environment.CurrentDirectory,
            UseShellExecute = cmd.UseShell
        };
        if (!cmd.UseShell)
        {
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
        }
        foreach (var a in cmd.Args)
            psi.ArgumentList.Add(Sub(a, ctx));

        try
        {
            using var p = Process.Start(psi);
            if (p == null) return Localization.T("Не вдалося запустити процес.");
            if (cmd.UseShell) return Localization.T("Запущено.");
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            using var limit = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
            try { await p.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                return Localization.T("Перевищено час очікування процесу.");
            }
            var stdout = await o;
            var stderr = await e;
            return !string.IsNullOrWhiteSpace(stdout) ? stdout : string.IsNullOrWhiteSpace(stderr) ? Localization.T("Виконано.") : stderr;
        }
        catch (Exception ex)
        {
            return Localization.T("Помилка плагіна: {0}", ex.Message);
        }
    }
}

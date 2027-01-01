using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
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
        var disabled = new HashSet<string>(
            db.GetSetting("disabled_plugins").Split(';', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);

        var list = new List<LoadedPlugin>();

        // 1. Declarative JSON plugins
        foreach (var file in Directory.EnumerateFiles(PluginsDir, "*.json").OrderBy(f => f))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<JsonPluginManifest>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (manifest == null || string.IsNullOrWhiteSpace(manifest.Name)) continue;
                var id = "json:" + Path.GetFileNameWithoutExtension(file);
                list.Add(new LoadedPlugin(
                    id,
                    manifest.Name,
                    manifest.Description,
                    manifest.Version,
                    "JSON",
                    !disabled.Contains(id),
                    _ => manifest.Commands.Where(c => !string.IsNullOrWhiteSpace(c.Title) && !string.IsNullOrWhiteSpace(c.Executable))
                        .Select(c => new PluginAction(c.Title, ctx => RunJsonCommandAsync(c, ctx)))
                ));
            }
            catch { }
        }

        // 2. .NET assembly plugins implementing INexusPlugin
        foreach (var dll in Directory.EnumerateFiles(PluginsDir, "*.dll").OrderBy(f => f))
        {
            try
            {
                var asm = Assembly.LoadFrom(dll);
                foreach (var type in asm.GetTypes().Where(t => typeof(INexusPlugin).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract))
                {
                    if (Activator.CreateInstance(type) is not INexusPlugin instance) continue;
                    var id = "dll:" + Path.GetFileNameWithoutExtension(dll) + ":" + type.Name;
                    list.Add(new LoadedPlugin(
                        id,
                        instance.Name,
                        instance.Description,
                        instance.Version,
                        ".NET DLL",
                        !disabled.Contains(id),
                        ctx => instance.GetActions(ctx)
                    ));
                }
            }
            catch { }
        }

        return list;
    }

    public static void SetEnabled(Db db, string pluginId, bool enabled)
    {
        var set = new HashSet<string>(
            db.GetSetting("disabled_plugins").Split(';', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);
        if (enabled) set.Remove(pluginId);
        else set.Add(pluginId);
        db.SetSetting("disabled_plugins", string.Join(";", set));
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
        File.WriteAllText(path, JsonSerializer.Serialize(sample, new JsonSerializerOptions { WriteIndented = true }));
        return path;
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
            var stdout = await p.StandardOutput.ReadToEndAsync();
            var stderr = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return !string.IsNullOrWhiteSpace(stdout) ? stdout : string.IsNullOrWhiteSpace(stderr) ? Localization.T("Виконано.") : stderr;
        }
        catch (Exception ex)
        {
            return Localization.T("Помилка плагіна: {0}", ex.Message);
        }
    }
}

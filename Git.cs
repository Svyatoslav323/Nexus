using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
namespace Nexus;

public static class Git
{
    public static string GitExe { get; set; } = "git";
    public static string GhExe { get; set; } = "gh";

    public static Task<(bool Ok, string Text)> Run(string path, params string[] args) => Exec(GitExe, null, new[] { "-C", path }.Concat(args));

    public static Task<(bool Ok, string Text)> RunGh(params string[] args) => Exec(GhExe, null, args);

    public static Task<(bool Ok, string Text)> RunGhIn(string workingDir, params string[] args) => Exec(GhExe, null, args, workingDir);

    public static async Task<(bool Ok, string Text)> Remote(string path, string? login, params string[] args)
    {
        if (login == null) return await Run(path, args);
        var (ok, token) = await Exec(GhExe, null, new[] { "auth", "token", "--hostname", "github.com", "--user", login });
        if (!ok) return (false, Localization.T("Немає доступу до акаунта {0}: {1}", login, token));
        const string key = "credential.https://github.com.helper=";
        var auth = new[] { "-C", path, "-c", key, "-c", key + "!f() { echo username=x-access-token; echo password=$NEXUS_TOKEN; }; f" };
        return await Exec(GitExe, token.Trim(), auth.Concat(args));
    }

    public static async Task<string[]> Accounts()
    {
        var (_, text) = await Exec(GhExe, null, new[] { "auth", "status", "--hostname", "github.com" });
        return Regex.Matches(text, @"Logged in to github\.com (?:account|as) (\S+)").Select(m => m.Groups[1].Value).Distinct().ToArray();
    }

    public static async Task<(bool Installed, string Version, string Error)> CheckTool(string exe, params string[] args)
    {
        var resolved = ResolveExe(exe);
        var (ok, text) = await Exec(resolved, null, args);
        if (ok)
        {
            if (exe == GitExe) GitExe = resolved;
            else if (exe == GhExe) GhExe = resolved;
            return (true, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? resolved, "");
        }
        return (false, "", text);
    }

    public static string ResolveExe(string exe)
    {
        if (Path.IsPathRooted(exe) && File.Exists(exe)) return exe;

        // Refresh PATH from Windows Registry (handles tools installed while NEXUS is running)
        var machinePath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "";
        var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
        var combinedPath = string.Join(";", new[] { machinePath, userPath, Environment.GetEnvironmentVariable("PATH") ?? "" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        Environment.SetEnvironmentVariable("PATH", combinedPath);

        var fileName = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe : exe + ".exe";
        foreach (var dir in combinedPath.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        // Check standard Windows install locations
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var known = exe.Equals("gh", StringComparison.OrdinalIgnoreCase)
            ? new[]
            {
                Path.Combine(pf, "GitHub CLI", "gh.exe"),
                Path.Combine(pf86, "GitHub CLI", "gh.exe"),
                Path.Combine(local, "Programs", "GitHub CLI", "gh.exe"),
                Path.Combine(local, "Microsoft", "WinGet", "Links", "gh.exe")
            }
            : exe.Equals("git", StringComparison.OrdinalIgnoreCase)
            ? new[]
            {
                Path.Combine(pf, "Git", "cmd", "git.exe"),
                Path.Combine(pf, "Git", "bin", "git.exe"),
                Path.Combine(pf86, "Git", "cmd", "git.exe"),
                Path.Combine(local, "Programs", "Git", "cmd", "git.exe")
            }
            : Array.Empty<string>();

        foreach (var k in known)
            if (File.Exists(k)) return k;

        return exe;
    }

    public static async Task<(bool Ok, string Message)> AuthLoginWeb(
        Action<string> onCode,
        Action<string> onUrl,
        Action<string> onStatus,
        CancellationToken ct)
    {
        var info = new ProcessStartInfo(GhExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in new[] { "auth", "login", "--hostname", "github.com", "--git-protocol", "https", "--web", "--skip-ssh-key" })
            info.ArgumentList.Add(a);

        Process p;
        try
        {
            p = Process.Start(info)!;
        }
        catch (System.ComponentModel.Win32Exception x)
        {
            return (false, Localization.T("Не вдалося запустити gh: {0}", x.Message));
        }

        using var _ = p;
        using var reg = ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        });

        var allOutput = new StringBuilder();
        void HandleLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (allOutput) allOutput.AppendLine(line);
            var codeMatch = Regex.Match(line, @"\b([A-Z0-9]{4}-[A-Z0-9]{4})\b");
            if (codeMatch.Success) onCode(codeMatch.Groups[1].Value);
            var urlMatch = Regex.Match(line, @"https://github\.com/login/device\S*");
            if (urlMatch.Success) onUrl(urlMatch.Value);
            if (line.Contains("code", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("browser", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("authentication", StringComparison.OrdinalIgnoreCase))
                onStatus(Localization.T("Очікування підтвердження в браузері…"));
        }

        async Task ReadStream(StreamReader reader)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line == null) break;
                HandleLine(line);
            }
        }

        var tOut = ReadStream(p.StandardOutput);
        var tErr = ReadStream(p.StandardError);

        try
        {
            await p.WaitForExitAsync(ct);
            await Task.WhenAll(tOut, tErr);
        }
        catch (OperationCanceledException)
        {
            return (false, Localization.T("Вхід скасовано користувачем."));
        }

        var combined = allOutput.ToString().Trim();
        if (p.ExitCode == 0)
            return (true, Localization.T("Вхід у GitHub успішно виконано."));

        if (combined.Contains("network", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("dial tcp", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("no such host", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("connection", StringComparison.OrdinalIgnoreCase))
            return (false, Localization.T("Немає з'єднання з мережею або GitHub недоступний.\n{0}", combined));

        return (false, string.IsNullOrWhiteSpace(combined) ? Localization.T("Процес завершився з кодом {0}.", p.ExitCode) : combined);
    }

    public static List<string> ScanRepositories(string rootFolder, int maxDepth = 3)
    {
        var found = new List<string>();
        if (!Directory.Exists(rootFolder)) return found;
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs", "packages", "dist", "build" };

        void Walk(string dir, int depth)
        {
            try
            {
                var gitEntry = Path.Combine(dir, ".git");
                if (Directory.Exists(gitEntry) || File.Exists(gitEntry))
                {
                    found.Add(Path.GetFullPath(dir));
                    return;
                }
                if (depth >= maxDepth) return;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (!skip.Contains(name) && !name.StartsWith('.'))
                        Walk(sub, depth + 1);
                }
            }
            catch { }
        }

        Walk(rootFolder, 0);
        return found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToList();
    }

    static async Task<(bool Ok, string Text)> Exec(string exe, string? token, IEnumerable<string> args, string? workingDir = null)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrEmpty(workingDir)) info.WorkingDirectory = workingDir;
        if (token != null) info.Environment["NEXUS_TOKEN"] = token;
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // Ukrainian file names stay readable; a new branch pushes without manual upstream setup.
        info.Environment["GIT_CONFIG_COUNT"] = "2";
        info.Environment["GIT_CONFIG_KEY_0"] = "core.quotepath";
        info.Environment["GIT_CONFIG_VALUE_0"] = "false";
        info.Environment["GIT_CONFIG_KEY_1"] = "push.autoSetupRemote";
        info.Environment["GIT_CONFIG_VALUE_1"] = "true";
        try
        {
            using var p = Process.Start(info)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            var ok = p.ExitCode == 0;
            var text = await o; var errors = await e;
            return (ok, ok && text.Length > 0 ? text : errors);
        }
        catch (System.ComponentModel.Win32Exception x) { return (false, Localization.T("Не вдалося запустити {0}: {1}", exe, x.Message)); }
    }
}

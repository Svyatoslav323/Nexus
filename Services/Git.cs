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

    /// <summary>Web address of GitHub. Only tests replace it, with a local server.</summary>
    public static string GitHubUrl { get; set; } = "https://github.com";
    static readonly TimeSpan Network = TimeSpan.FromMinutes(30);
    static readonly Regex LoginPattern = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,38}$");

    public static bool IsValidLogin(string? login) => login != null && LoginPattern.IsMatch(login);

    public static async Task<(bool Ok, string Text)> Run(string path, params string[] args)
    {
        var r = await Exec(GitExe, new[] { "-C", path }.Concat(args));
        return (r.Ok, r.Text);
    }

    /// <summary>Like Run, but on success returns stdout only, so warnings never get parsed as data.</summary>
    public static async Task<(bool Ok, string Text)> Read(string path, params string[] args)
    {
        var r = await Exec(GitExe, new[] { "-C", path }.Concat(args));
        return (r.Ok, r.Ok ? r.Out : r.Text);
    }

    /// <summary>For commands that take file names: names like "a[1].txt" must not act as patterns.</summary>
    public static Task<(bool Ok, string Text)> Files(string path, params string[] args) =>
        Run(path, args.Prepend("--literal-pathspecs").ToArray());

    /// <summary>
    /// Returns the token of one account without touching the active gh account.
    /// The token is never stored, logged or put on a command line.
    /// </summary>
    static async Task<(bool Ok, string Token, string Error)> Token(string login)
    {
        if (!IsValidLogin(login)) return (false, "", Localization.T("Некоректне ім'я акаунта."));
        var r = await Exec(GhExe, new[] { "auth", "token", "--hostname", "github.com", "--user", login },
            new Dictionary<string, string?> { ["GH_TOKEN"] = null, ["GITHUB_TOKEN"] = null }, timeout: TimeSpan.FromSeconds(30));
        var token = r.Out.Trim();
        return r.Ok && token.Length > 0 ? (true, token, "")
            : (false, "", Localization.T("Немає доступу до акаунта {0}: {1}", login, r.Err.Trim()));
    }

    /// <summary>Runs gh as the given account (null keeps whatever gh is set up to use).</summary>
    public static async Task<(bool Ok, string Text)> Gh(string? login, string? workingDir, CancellationToken ct, params string[] args)
    {
        Dictionary<string, string?>? env = null;
        if (login != null)
        {
            var t = await Token(login);
            if (!t.Ok) return (false, t.Error);
            env = new() { ["GH_TOKEN"] = t.Token, ["GITHUB_TOKEN"] = null };
        }
        var r = await Exec(GhExe, args, env, workingDir, TimeSpan.FromMinutes(2), ct);
        return (r.Ok, r.Ok ? r.Out : r.Text);
    }

    /// <summary>
    /// Git options and environment that make this one process authenticate as the account.
    /// The credential helper asks gh for the token itself, so hooks never see it in their environment.
    /// </summary>
    static (string[] Options, Dictionary<string, string?> Env) Credentials(string login)
    {
        var key = $"credential.{GitHubUrl}.helper=";
        var helper = "!f() { test \"$1\" = get || return 0; t=$(\"$NEXUS_GH\" auth token --hostname github.com --user \"$NEXUS_LOGIN\") || return 1; " +
                     "echo username=x-access-token; echo \"password=$t\"; }; f";
        return (new[] { "-c", key, "-c", key + helper },
            new() { ["NEXUS_GH"] = GhExe.Replace('\\', '/'), ["NEXUS_LOGIN"] = login, ["GH_TOKEN"] = null, ["GITHUB_TOKEN"] = null });
    }

    /// <summary>Network git command (fetch, pull, push) as the given account.</summary>
    public static async Task<(bool Ok, string Text)> Remote(string path, string? login, CancellationToken ct, params string[] args)
    {
        var options = Array.Empty<string>();
        Dictionary<string, string?>? env = null;
        if (login != null)
        {
            var t = await Token(login); // fail early with a readable message
            if (!t.Ok) return (false, t.Error);
            (options, env) = Credentials(login);
        }
        var r = await Exec(GitExe, new[] { "-C", path }.Concat(options).Concat(args), env, timeout: Network, ct: ct);
        var text = r.Text;
        if (login != null && await UsesSsh(path))
            text = Localization.T("Увага: remote використовує SSH, тому акаунт {0} не застосовується — діє ваш SSH-ключ.", login) + "\n" + text;
        return (r.Ok, text);
    }

    static async Task<bool> UsesSsh(string path)
    {
        var (ok, url) = await Read(path, "remote", "get-url", "origin");
        return ok && (url.StartsWith("git@") || url.StartsWith("ssh://"));
    }

    public static async Task<(bool Ok, string Text)> Clone(string nameWithOwner, string target, string? login, CancellationToken ct)
    {
        if (!Regex.IsMatch(nameWithOwner, @"^[A-Za-z0-9_-]+/[A-Za-z0-9._-]+$"))
            return (false, Localization.T("Некоректна назва репозиторію."));
        var options = Array.Empty<string>();
        Dictionary<string, string?>? env = null;
        if (login != null)
        {
            var t = await Token(login);
            if (!t.Ok) return (false, t.Error);
            (options, env) = Credentials(login);
        }
        var existed = Directory.Exists(target);
        var r = await Exec(GitExe, options.Concat(new[] { "clone", "--", $"{GitHubUrl}/{nameWithOwner}.git", target }), env, timeout: Network, ct: ct);
        if (!r.Ok && !existed) DeleteFolder(target); // only what this clone created
        return (r.Ok, r.Text);
    }

    static void DeleteFolder(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
        catch { /* a leftover folder is reported by the next clone attempt */ }
    }

    /// <summary>All accounts gh knows about, and which of them is gh's active one.</summary>
    public static async Task<(string[] All, string? Active)> AccountStatus()
    {
        var r = await Exec(GhExe, new[] { "auth", "status", "--hostname", "github.com" },
            new Dictionary<string, string?> { ["GH_TOKEN"] = null, ["GITHUB_TOKEN"] = null }, timeout: TimeSpan.FromSeconds(30));
        var text = r.Out + "\n" + r.Err;
        var found = Regex.Matches(text, @"Logged in to github\.com (?:account|as) (\S+)");
        var active = Regex.Match(text, @"Logged in to github\.com (?:account|as) (\S+)[^\n]*\n\s*- Active account: true");
        return (found.Select(m => m.Groups[1].Value).Distinct().ToArray(), active.Success ? active.Groups[1].Value : null);
    }

    public static async Task<string[]> Accounts() => (await AccountStatus()).All;

    public static async Task<(bool Installed, string Version, string Error)> CheckTool(string exe, params string[] args)
    {
        var resolved = ResolveExe(exe);
        var r = await Exec(resolved, args, timeout: TimeSpan.FromSeconds(30));
        var (ok, text) = (r.Ok, r.Text);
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
            .SelectMany(s => s.Split(';', StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase));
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

    static Task<ProcResult> Exec(string exe, IEnumerable<string> args, IDictionary<string, string?>? extra = null,
        string? workingDir = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var env = new Dictionary<string, string?>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GH_PROMPT_DISABLED"] = "1",
            // Ukrainian file names stay readable; a new branch pushes without manual upstream setup.
            ["GIT_CONFIG_COUNT"] = "2",
            ["GIT_CONFIG_KEY_0"] = "core.quotepath",
            ["GIT_CONFIG_VALUE_0"] = "false",
            ["GIT_CONFIG_KEY_1"] = "push.autoSetupRemote",
            ["GIT_CONFIG_VALUE_1"] = "true"
        };
        if (extra != null) foreach (var (k, v) in extra) env[k] = v;
        return ProcessRunner.Run(exe, args, env, workingDir, timeout, ct);
    }
}

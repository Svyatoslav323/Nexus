using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
namespace Nexus;

/// <summary>One line of "git status --porcelain -z". OrigPath is set for renames and copies.</summary>
public record StatusEntry(string Xy, string Path, string? OrigPath = null)
{
    public bool IsUntracked => Xy == "??";
    public bool IsConflict => Xy is "UU" or "AA" or "DD" or "AU" or "UA" or "DU" or "UD";
    public bool IsStaged => !IsUntracked && !IsConflict && Xy[0] != ' ';
}

public record RepoStatus(bool Ok, string Error, string Head, List<StatusEntry> Files);

public static class GitStatus
{
    public static async Task<RepoStatus> Read(string repo)
    {
        var (ok, text) = await Git.Read(repo, "status", "--porcelain=v1", "-z", "--branch", "--untracked-files=all");
        return ok ? Parse(text) : new(false, text, "", new());
    }

    public static RepoStatus Parse(string z)
    {
        var parts = z.Split('\0');
        var head = "";
        var files = new List<StatusEntry>();
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.StartsWith("## ")) { head = p; continue; }
            if (p.Length < 4) continue;
            var xy = p[..2];
            string? orig = (xy.Contains('R') || xy.Contains('C')) && i + 1 < parts.Length ? parts[++i] : null;
            files.Add(new(xy, p[3..], orig));
        }
        return new(true, "", head, files);
    }

    /// <summary>"+added -removed" per path, from "git diff --numstat -z".</summary>
    public static Dictionary<string, string> ParseNumstat(string z)
    {
        var result = new Dictionary<string, string>();
        var parts = z.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var c = parts[i].Split('\t', 3);
            if (c.Length != 3) continue;
            var path = c[2];
            if (path.Length == 0 && i + 2 < parts.Length) { path = parts[i + 2]; i += 2; } // rename
            result[path] = $"+{c[0]} -{c[1]}";
        }
        return result;
    }

    /// <summary>
    /// Throws away the local changes of the entries, after copying every affected file into backupDir.
    /// Nothing is changed if any copy fails.
    /// </summary>
    public static async Task<(bool Ok, string Text)> Discard(string repo, IReadOnlyList<StatusEntry> entries, string backupDir)
    {
        try
        {
            foreach (var e in entries)
            {
                var source = System.IO.Path.Combine(repo, e.Path);
                if (e.IsUntracked && Directory.Exists(source))
                    return (false, Localization.T("Це вкладена папка з власним Git. Видаліть її вручну: {0}", e.Path));
                if (!File.Exists(source)) continue;
                var copy = System.IO.Path.Combine(backupDir, e.Path);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(copy)!);
                File.Copy(source, copy, true);
            }
        }
        catch (Exception ex) { return (false, Localization.T("Не вдалося зробити копію, зміни не відкинуто: {0}", ex.Message)); }

        var errors = new List<string>();
        foreach (var e in entries)
        {
            (bool Ok, string Text) r = (true, "");
            try
            {
                if (e.IsUntracked) File.Delete(System.IO.Path.Combine(repo, e.Path));
                else if (e.OrigPath != null)
                {
                    r = await Git.Files(repo, "rm", "-f", "-q", "--", e.Path);
                    if (r.Ok) r = await Git.Files(repo, "checkout", "HEAD", "--", e.OrigPath);
                }
                else if ((await Git.Run(repo, "cat-file", "-e", "HEAD:" + e.Path)).Ok)
                    r = await Git.Files(repo, "checkout", "HEAD", "--", e.Path);
                else r = await Git.Files(repo, "rm", "-f", "-q", "--", e.Path); // added, not in HEAD yet
            }
            catch (Exception ex) { r = (false, ex.Message); }
            if (!r.Ok) errors.Add(e.Path + ": " + r.Text.Trim());
        }
        return errors.Count == 0 ? (true, "") : (false, string.Join("\n", errors));
    }
}

using System;
using System.IO;
namespace Nexus;

/// <summary>File operations that never leave the repository, never touch .git and never overwrite.</summary>
public static class FileOps
{
    public static string Guard(string root, string path, bool allowRoot = false)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var rel = Path.GetRelativePath(Path.GetFullPath(root), full);
        var parts = rel.Split(Path.DirectorySeparatorChar);
        if (rel == "." && allowRoot) return full;
        if (rel == "." || parts[0] == ".." || Path.IsPathRooted(rel) || Array.Exists(parts, p => p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new IOException(Localization.T("Цю дію можна виконати лише з файлами репозиторію (крім .git)."));
        // A junction inside the repository may point anywhere on the disk.
        var at = Path.GetFullPath(root);
        for (var i = 0; i < parts.Length - 1; i++)
        {
            at = Path.Combine(at, parts[i]);
            if (IsLink(at)) throw new IOException(Localization.T("Шлях проходить через посилання на іншу папку."));
        }
        if (allowRoot && IsLink(full)) throw new IOException(Localization.T("Шлях проходить через посилання на іншу папку."));
        return full;
    }

    static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    static string Free(string folder, string name)
    {
        var to = Path.Combine(folder, name);
        for (var n = 2; File.Exists(to) || Directory.Exists(to); n++)
            to = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
        return to;
    }

    /// <summary>Copies or moves into a folder of the repository. A source from outside is only ever copied.</summary>
    public static void Transfer(string root, string source, string folder, bool move)
    {
        folder = Guard(root, folder, true);
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        if (move) Guard(root, source);
        if ((folder + Path.DirectorySeparatorChar).StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException(Localization.T("Папку не можна вставити в саму себе."));
        if (move && string.Equals(Path.GetDirectoryName(source), folder, StringComparison.OrdinalIgnoreCase)) return;
        var to = Free(folder, Path.GetFileName(source));
        if (!move) Copy(source, to);
        else if (Directory.Exists(source)) Directory.Move(source, to);
        else File.Move(source, to);
    }

    static void Copy(string from, string to)
    {
        if (IsLink(from) || Path.GetFileName(from).Equals(".git", StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(from)) { File.Copy(from, to); return; }
        Directory.CreateDirectory(to);
        foreach (var item in Directory.GetFileSystemEntries(from)) Copy(item, Path.Combine(to, Path.GetFileName(item)));
    }
}

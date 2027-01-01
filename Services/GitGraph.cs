using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus;

/// <summary>A line inside one graph row. Half: -1 upper (into the commit), 1 lower (to a parent), 0 passes through.</summary>
public record GraphLine(int From, int To, int Half, int Color);

public record GraphRow(string Hash, string Subject, string Author, long Time, string[] Refs, string[] Parents,
    int Lane, int Color, IReadOnlyList<GraphLine> Lines)
{
    public bool IsMerge => Parents.Length > 1;
}

/// <summary>Where a commit sits in the tree: column 0 is the main branch, side branches grow to the right.</summary>
public record TreeNode(GraphRow Row, int Column, int Slot, int Chain);

/// <summary>Turns git log output into rows with lanes, ready to draw.</summary>
public static class GitGraph
{
    public const int Limit = 150;

    public static readonly string[] LogArguments =
    {
        "log", "--branches", "--remotes", "HEAD", "--topo-order", "-" + Limit, "--decorate=full",
        "--format=%H%x1f%P%x1f%D%x1f%an%x1f%ct%x1f%s"
    };

    /// <summary>Sums `git show --numstat`; binary files count as files without lines.</summary>
    public static (int Added, int Removed, int Files) Count(string numstat)
    {
        int added = 0, removed = 0, files = 0;
        foreach (var line in numstat.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.Split('\t');
            if (p.Length < 3) continue;
            files++;
            added += int.TryParse(p[0], out var a) ? a : 0;
            removed += int.TryParse(p[1], out var r) ? r : 0;
        }
        return (added, removed, files);
    }

    /// <summary>Why git would refuse this branch name, or null when it is fine.</summary>
    public static string? BranchNameProblem(string name, IEnumerable<string> taken)
    {
        if (name.Length == 0) return "Введіть назву гілки";
        if (taken.Contains(name, StringComparer.OrdinalIgnoreCase)) return "Така гілка вже є";
        var bad = name == "HEAD" || name == "@" || name.StartsWith('-') || name.EndsWith('.') || name.Contains("..") || name.Contains("@{")
            || name.Any(c => c <= ' ' || c == 127 || "~^:?*[\\".Contains(c))
            || name.Split('/').Any(part => part.Length == 0 || part.StartsWith('.') || part.EndsWith(".lock"));
        return bad ? "Така назва недопустима в Git" : null;
    }

    /// <summary>Places commits so that the main branch is one vertical line and every other chain has a level of its own.</summary>
    public static List<TreeNode> Layout(IReadOnlyList<GraphRow> rows, string head)
    {
        var byHash = rows.ToDictionary(r => r.Hash);
        string? First(GraphRow r) => r.Parents.Length > 0 && byHash.ContainsKey(r.Parents[0]) ? r.Parents[0] : null;
        List<GraphRow> Walk(GraphRow? from)
        {
            var path = new List<GraphRow>();
            for (; from != null; from = First(from) is { } p ? byHash[p] : null) path.Add(from);
            return path;
        }
        GraphRow? Tip(params string[] refs) => rows.FirstOrDefault(r => r.Refs.Any(refs.Contains));

        var local = Tip("refs/heads/main", "refs/heads/master") ?? Tip("refs/heads/" + head) ?? rows.FirstOrDefault();
        var trunk = Walk(local);
        // A remote copy that is simply ahead of the local main branch continues the same line.
        var remote = Walk(Tip("refs/remotes/origin/main", "refs/remotes/origin/master"));
        if (local != null && remote.Contains(local)) trunk = remote;

        var chainOf = trunk.ToDictionary(r => r.Hash, _ => 0);
        var chains = new List<List<GraphRow>> { trunk };
        // Rows are newest first, so the first unclaimed commit met is always the tip of its chain.
        foreach (var row in rows)
        {
            if (chainOf.ContainsKey(row.Hash)) continue;
            var chain = Walk(row).TakeWhile(r => !chainOf.ContainsKey(r.Hash)).ToList();
            foreach (var r in chain) chainOf[r.Hash] = chains.Count;
            chains.Add(chain);
        }

        var column = new Dictionary<string, int>();
        foreach (var row in rows.Reverse())
            column[row.Hash] = chainOf[row.Hash] == 0 ? 0 : 1 + row.Parents.Select(p => column.GetValueOrDefault(p)).DefaultIfEmpty(0).Max();

        // Chains are grouped under the commit they grew from; -1 collects those older than the drawn history.
        var grown = Enumerable.Range(1, chains.Count - 1).ToLookup(i => First(chains[i][^1]) ?? "");
        var slot = new Dictionary<string, int>();
        var level = 0;
        void Emit(int chain)
        {
            foreach (var commit in chains[chain])
                foreach (var child in grown[commit.Hash]) Emit(child);
            foreach (var commit in chains[chain]) slot[commit.Hash] = level;
            level++;
        }
        foreach (var commit in trunk)
        {
            foreach (var child in grown[commit.Hash]) Emit(child);
            slot[commit.Hash] = level++;
        }
        foreach (var orphan in grown[""]) Emit(orphan);

        return rows.Select(r => new TreeNode(r, column[r.Hash], slot[r.Hash], chainOf[r.Hash])).ToList();
    }

    public static List<GraphRow> Build(string log)
    {
        var rows = new List<GraphRow>();
        var lanes = new List<(string? Next, int Color)>();
        var nextColor = 0;

        int Free()
        {
            var i = lanes.FindIndex(l => l.Next == null);
            if (i >= 0) return i;
            lanes.Add((null, 0));
            return lanes.Count - 1;
        }

        foreach (var line in log.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.TrimEnd('\r').Split('\x1f');
            if (p.Length < 6) continue;
            var hash = p[0];
            var parents = p[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var lines = new List<GraphLine>();

            var lane = lanes.FindIndex(l => l.Next == hash);
            var tip = lane < 0;
            if (tip) { lane = Free(); lanes[lane] = (null, nextColor++); }
            var color = lanes[lane].Color;

            for (var i = 0; i < lanes.Count; i++)
            {
                if (lanes[i].Next == null) continue;
                if (lanes[i].Next == hash)
                {
                    lines.Add(new(i, lane, -1, lanes[i].Color));
                    lanes[i] = (null, lanes[i].Color);
                }
                else lines.Add(new(i, i, 0, lanes[i].Color));
            }

            for (var n = 0; n < parents.Length; n++)
            {
                var target = n == 0 ? lane : lanes.FindIndex(l => l.Next == parents[n]);
                if (target < 0) { target = Free(); lanes[target] = (null, nextColor++); }
                if (n == 0 || lanes[target].Next == null)
                    lanes[target] = (parents[n], n == 0 ? color : lanes[target].Color);
                lines.Add(new(lane, target, 1, n == 0 ? color : lanes[target].Color));
            }

            var refs = p[2].Split(", ", StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Replace("HEAD -> ", "")).ToArray();
            rows.Add(new(hash, p[5], p[3], long.TryParse(p[4], out var time) ? time : 0, refs, parents, lane, color, lines));
        }
        return rows;
    }
}

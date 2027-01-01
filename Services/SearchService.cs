using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Nexus;

/// <summary>A branch or commit found in one of the repositories. Value is the branch name or the full hash.</summary>
public record SearchHit(long RepoId, string Repo, bool IsCommit, string Value, string Title);

public static class SearchService
{
    public const int PerRepo = 5;

    public static async Task<List<SearchHit>> Find(IReadOnlyList<Repo> repos, string query, CancellationToken ct = default)
    {
        query = query.Trim();
        if (query.Length < 2) return new();
        using var gate = new SemaphoreSlim(4); // do not start dozens of git processes at once
        var results = await Task.WhenAll(repos.Select(async repo =>
        {
            await gate.WaitAsync(ct);
            try { return await InRepo(repo, query, ct); }
            finally { gate.Release(); }
        }));
        return results.SelectMany(r => r).ToList();
    }

    static async Task<List<SearchHit>> InRepo(Repo repo, string query, CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        var branches = await Git.Read(repo.Path, "for-each-ref", "--format=%(refname:short)", "refs/heads");
        if (branches.Ok)
            hits.AddRange(branches.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(b => b.Trim())
                .Where(b => b.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(PerRepo)
                .Select(b => new SearchHit(repo.Id, repo.Name, false, b, b)));

        if (query.Length < 3) return hits;
        ct.ThrowIfCancellationRequested();
        const string format = "--format=%H%x09%h%x09%s";
        var log = await Git.Read(repo.Path, "log", "--all", "-i", "--fixed-strings", "--grep=" + query, "-n", PerRepo.ToString(), format);
        var lines = log.Ok ? log.Text : "";
        if (query.Length is >= 6 and <= 40 && query.All(Uri.IsHexDigit))
        {
            var byHash = await Git.Read(repo.Path, "log", "-n", "1", format, query, "--");
            if (byHash.Ok) lines = byHash.Text + lines;
        }
        hits.AddRange(lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', 3))
            .Where(p => p.Length == 3).DistinctBy(p => p[0])
            .Select(p => new SearchHit(repo.Id, repo.Name, true, p[0], p[1] + "  " + p[2].Trim())));
        return hits;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
namespace Nexus;

public sealed class WorkTab
{
    public string Kind { get; set; } = "";
    public long RepoId { get; set; }
    public string View { get; set; } = "changes";
    public string Draft { get; set; } = "";
    public string Key => Kind == Workspace.Repo ? Kind + ":" + RepoId : Kind;
}

/// <summary>The open tabs and panels of the single main window. No active tab means the home page.</summary>
public sealed class Workspace
{
    public const string Repo = "repo", Day = "day", Clone = "clone", Settings = "settings";
    static readonly string[] Views = { "changes", "history", "files", "branches", "run", "info" };

    public List<WorkTab> Tabs { get; set; } = new();
    public string? ActiveKey { get; set; }
    public bool PanelOpen { get; set; }
    public double PanelHeight { get; set; } = 140;

    public WorkTab? Active => Tabs.FirstOrDefault(t => t.Key == ActiveKey);
    public WorkTab? Find(string key) => Tabs.FirstOrDefault(t => t.Key == key);

    /// <summary>Activates the tab, creating it to the right of the active one if needed.</summary>
    public WorkTab Open(string kind, long repoId = 0)
    {
        var wanted = new WorkTab { Kind = kind, RepoId = repoId };
        var tab = Find(wanted.Key);
        if (tab == null)
        {
            var at = Active is { } a ? Tabs.IndexOf(a) + 1 : Tabs.Count;
            Tabs.Insert(at, tab = wanted);
        }
        ActiveKey = tab.Key;
        return tab;
    }

    public void Home() => ActiveKey = null;

    public void Close(string key)
    {
        var i = Tabs.FindIndex(t => t.Key == key);
        if (i < 0) return;
        Tabs.RemoveAt(i);
        if (ActiveKey == key) ActiveKey = Tabs.Count == 0 ? null : Tabs[Math.Min(i, Tabs.Count - 1)].Key;
    }

    public void Move(string key, string onto)
    {
        var from = Tabs.FindIndex(t => t.Key == key);
        var to = Tabs.FindIndex(t => t.Key == onto);
        if (from < 0 || to < 0 || from == to) return;
        var tab = Tabs[from];
        Tabs.RemoveAt(from);
        Tabs.Insert(to, tab);
    }

    public void Cycle(int step)
    {
        if (Tabs.Count == 0) return;
        var i = Active is { } a ? Tabs.IndexOf(a) : (step > 0 ? -1 : 0);
        ActiveKey = Tabs[((i + step) % Tabs.Count + Tabs.Count) % Tabs.Count].Key;
    }

    /// <summary>Closes tabs of repositories that no longer exist.</summary>
    public void Prune(ICollection<long> repoIds)
    {
        foreach (var key in Tabs.Where(t => t.Kind == Repo && !repoIds.Contains(t.RepoId)).Select(t => t.Key).ToList())
            Close(key);
    }

    public string Save() => JsonSerializer.Serialize(this);

    /// <summary>Never fails: a damaged or outdated state gives an empty workspace or drops the bad tabs.</summary>
    public static Workspace Load(string json)
    {
        Workspace w;
        try { w = json.Length == 0 ? new() : JsonSerializer.Deserialize<Workspace>(json) ?? new(); }
        catch (JsonException) { w = new(); }
        // A clone cannot be resumed after a restart, so its tab is not restored.
        w.Tabs = (w.Tabs ?? new()).Where(t => t != null && t.Kind is Repo or Day or Settings).DistinctBy(t => t.Key).ToList();
        foreach (var t in w.Tabs)
        {
            if (!Views.Contains(t.View)) t.View = "changes";
            t.Draft ??= "";
        }
        if (w.Active == null) w.ActiveKey = null;
        w.PanelHeight = double.IsFinite(w.PanelHeight) ? Math.Clamp(w.PanelHeight, 80, 420) : 140;
        return w;
    }
}

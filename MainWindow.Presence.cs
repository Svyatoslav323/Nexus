using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
namespace Nexus;

/// <summary>Collects what NEXUS is doing and hands it to Discord Rich Presence.</summary>
public partial class MainWindow
{
    readonly DiscordPresence presence = new(DiscordConfig.ApplicationId);
    PresenceOptions presenceOptions = new();
    PresenceActivity? presenceOperation;
    DispatcherTimer? presenceTimer;

    /// <summary>Participants of the active shared session, or null. The future Collaboration feature sets this.</summary>
    public int? CollaborationParticipants { get; set; }

    void StartPresence()
    {
        presenceOptions = PresenceOptions.Load(db);
        // A timer catches changes that have no single event: an opened file, a finished process, a new branch.
        presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        presenceTimer.Tick += (_, _) => UpdatePresence();
        presenceTimer.Start();
        IsVisibleChanged += (_, _) => UpdatePresence();
        Application.Current.Exit += (_, _) =>
        {
            presenceTimer.Stop();
            presence.StopAsync().Wait(TimeSpan.FromSeconds(2.5));
        };
        UpdatePresence();
    }

    /// <summary>Re-reads the settings; used after they are changed, imported or reset.</summary>
    void ReloadPresence()
    {
        if (presenceTimer == null) return; // still starting; StartPresence reads the settings itself
        presenceOptions = PresenceOptions.Load(db);
        UpdatePresence(immediately: true);
    }

    void UpdatePresence(bool immediately = false)
    {
        var context = CurrentPresence();
        presence.Update(presenceOptions.Enabled, PresenceBuilder.Build(presenceOptions, context), immediately);
        if (settingsView != null && SettingsOverlay.IsVisible) ShowPresenceInSettings();
    }

    PresenceContext CurrentPresence()
    {
        var people = CollaborationParticipants;
        if (presenceOperation is { } operation && busyRepo is { } busy) return ForRepository(operation, busy);
        if (!IsVisible) return new(PresenceActivity.Background, Participants: people);

        var tab = workspace.Active;
        if (tab is not { Kind: Workspace.Repo })
            return new(tab?.Kind switch
            {
                Workspace.Day => PresenceActivity.Day,
                Workspace.Clone => PresenceActivity.Clone,
                Workspace.Settings => PresenceActivity.Settings,
                _ => PresenceActivity.Home
            }, Participants: people);

        var activity = tab.View switch
        {
            "history" => PresenceActivity.History,
            "files" => fileViews.TryGetValue(tab.RepoId, out var f) && f.Editor.HasOpenFile ? PresenceActivity.Editing : PresenceActivity.Files,
            "branches" => PresenceActivity.Branches,
            "run" => runViews.TryGetValue(tab.RepoId, out var run) && run.IsRunning ? PresenceActivity.Running : PresenceActivity.RunPanel,
            "info" => PresenceActivity.Info,
            _ => PresenceActivity.Changes
        };
        return ForRepository(activity, tab.RepoId);
    }

    PresenceContext ForRepository(PresenceActivity activity, long id) =>
        new(activity, repos.FirstOrDefault(r => r.Id == id)?.Name, branches.GetValueOrDefault(id), CollaborationParticipants);

    void BeginPresenceOperation(string command)
    {
        presenceOperation = command switch
        {
            "commit" => PresenceActivity.Commit,
            "push" => PresenceActivity.Push,
            "pull" => PresenceActivity.Pull,
            "fetch" => PresenceActivity.Fetch,
            "merge" => PresenceActivity.Merge,
            "sync" => PresenceActivity.Sync,
            _ => null
        };
        UpdatePresence();
    }

    void EndPresenceOperation()
    {
        presenceOperation = null;
        UpdatePresence();
    }

    void ShowPresenceInSettings()
    {
        // The settings page is itself the current activity, so the preview shows the most telling case instead.
        var repo = repos.FirstOrDefault(r => workspace.Tabs.Any(t => t.RepoId == r.Id)) ?? repos.FirstOrDefault();
        var sample = repo != null ? ForRepository(PresenceActivity.Editing, repo.Id)
            : new PresenceContext(PresenceActivity.Editing, "my-project", "main", CollaborationParticipants);
        var card = PresenceBuilder.Build(presenceOptions with { Enabled = true }, sample);

        var status = presence.Status switch
        {
            _ when !presenceOptions.Enabled => Localization.T("Вимкнено"),
            PresenceStatus.NotConfigured => Localization.T("Не налаштовано: у збірці немає Application ID"),
            PresenceStatus.Connected => Localization.T("Підключено до Discord"),
            PresenceStatus.Rejected => Localization.T("Discord відхилив підключення: {0}", presence.Error),
            _ => Localization.T("Очікування Discord…")
        };
        if (presence.Status == PresenceStatus.Connected && presence.Error.Length > 0) status += " · " + presence.Error;
        var preview = card == null ? Localization.T("Нічого не показується")
            : string.Join("\n", new[] { "NEXUS", card.Details, card.State }.Where(line => line != null));
        settingsView?.ShowPresence(status, preview);
    }
}

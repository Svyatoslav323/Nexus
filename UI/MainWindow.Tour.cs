using System;
using System.Linq;
using System.Windows.Threading;
namespace Nexus;

public partial class MainWindow
{
    bool tourOffered;

    void StartLesson(string id)
    {
        var lesson = Lessons.All.FirstOrDefault(l => l.Id == id);
        if (lesson == null || RootGrid.Children.OfType<Tour>().Any()) return;
        if (workspace.Active?.Kind == Workspace.Settings) { workspace.Home(); Present(); }
        var key = "tour_" + lesson.Id + "_v2"; // v2: the longer lessons are offered again
        int.TryParse(db.GetSetting(key), out var from); // "done" or empty starts from the beginning
        // Wait until the page has been laid out, otherwise the target has no size yet.
        Dispatcher.BeginInvoke(() => RootGrid.Children.Add(new Tour(this, lesson, from, v => db.SetSetting(key, v), ShowForLesson)), DispatcherPriority.ApplicationIdle);
    }

    void ShowForLesson(string view)
    {
        if ((selected ?? repos.FirstOrDefault()) is not { } repo) return;
        workspace.Open(Workspace.Repo, repo.Id).View = view;
        Present();
    }

    void OfferTour()
    {
        if (tourOffered || !IsLoaded || SettingUp || db.GetSetting("first_run_done") != "1") return;
        tourOffered = true;
        if (db.GetSetting("tour_start_v2") != "done") StartLesson("start");
    }
}

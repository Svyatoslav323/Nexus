using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
namespace Nexus;

public partial class App : Application
{
    Mutex? mutex;
    bool crashShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);
        mutex = new Mutex(true, "NEXUS.Single", out var first);
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, "NEXUS.Show");
        if (!first) { signal.Set(); Shutdown(); return; }

        var db = new Db();
        Motion.Register();
        Localization.SetLanguage(db.GetSetting("language", "uk"));
        var gitPath = db.GetSetting("git_path");
        var ghPath = db.GetSetting("gh_path");
        Git.GitExe = Git.ResolveExe(string.IsNullOrWhiteSpace(gitPath) ? "git" : gitPath);
        Git.GhExe = Git.ResolveExe(string.IsNullOrWhiteSpace(ghPath) ? "gh" : ghPath);

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var w = new MainWindow();
        MainWindow = w;
        ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Dispatcher.Invoke(w.Reveal), null, -1, false);
        w.Show();
    }

    void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        ShowCrashAndShutdown(e.Exception, "UI");
    }

    void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception ?? new Exception("Unknown fatal exception");
        CrashWindow.WriteLog(exception, "AppDomain");
        CrashWindow.ShowFatal(exception, "AppDomain");
    }

    void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() => ShowCrashAndShutdown(e.Exception, "Task"));
    }

    void ShowCrashAndShutdown(Exception exception, string source)
    {
        if (crashShown) return;
        crashShown = true;
        try
        {
            var restart = CrashWindow.Show(exception, source);
            if (restart)
                CrashWindow.RestartApplication();
        }
        finally
        {
            Shutdown();
        }
    }
}

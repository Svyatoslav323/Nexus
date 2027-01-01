using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Nexus;

public partial class CrashWindow : Window
{
    readonly Exception exception;
    readonly string source;
    readonly string logPath;

    public bool RestartRequested { get; private set; }

    public CrashWindow(Exception exception, string source)
    {
        this.exception = exception;
        this.source = source;
        InitializeComponent();
        try
        {
            logPath = WriteLog(exception, source);
        }
        catch (Exception logError)
        {
            logPath = "Log write failed: " + logError.Message;
        }
        ErrorText.Text = exception.GetType().FullName + ": " + exception.Message;
        SourceText.Text = "SOURCE / " + source;
        DetailsBox.Text = exception.ToString() + "\n\nLOG / " + logPath;
        Localization.Apply(this);

        CopyBtn.Click += (_, _) => Clipboard.SetText(DetailsBox.Text);
        OpenLogBtn.Click += (_, _) => OpenLog();
        ExitBtn.Click += (_, _) => DialogResult = false;
        RestartBtn.Click += (_, _) =>
        {
            RestartRequested = true;
            DialogResult = true;
        };
    }

    public static bool Show(Exception exception, string source)
    {
        var window = new CrashWindow(exception, source);
        window.ShowDialog();
        return window.RestartRequested;
    }

    public static void ShowFatal(Exception exception, string source)
    {
        var thread = new System.Threading.Thread(() =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var window = new CrashWindow(exception, source);
            app.Run(window);
            if (window.RestartRequested)
                RestartApplication();
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.IsBackground = false;
        thread.Start();
        thread.Join();
    }

    void OpenLog()
    {
        try
        {
            Process.Start(new ProcessStartInfo(logPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DetailsBox.Text += "\n\nCould not open log: " + ex.Message;
        }
    }

    public static string WriteLog(Exception exception, string source)
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NEXUS", "crashes");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
        var report =
            $"NEXUS crash report\n" +
            $"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
            $"Source: {source}\n" +
            $"OS: {Environment.OSVersion}\n" +
            $"Runtime: {Environment.Version}\n" +
            $"Process: {Environment.ProcessPath}\n\n" +
            exception;
        File.WriteAllText(path, report);
        return path;
    }

    public static void RestartApplication()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
            path = Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                WriteLog(ex, "Restart");
            }
        }
    }
}

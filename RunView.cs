using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
namespace Nexus;

public class RunView : DockPanel
{
    readonly WrapPanel buttons = new();
    readonly TextBlock state = new() { Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
    readonly TextBox log = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = new("Cascadia Mono, Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly Button stop = new() { Content = "Зупинити", IsEnabled = false };
    readonly ProgressBar progress = new() { Height = 3, IsIndeterminate = true, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };
    Process? process;
    string repo = "";

    public RunView()
    {
        SetDock(buttons, Dock.Top); SetDock(state, Dock.Top); SetDock(progress, Dock.Top);
        Children.Add(buttons); Children.Add(state); Children.Add(progress); Children.Add(log);
        stop.Click += (_, _) => Stop();
        Localization.Apply(this);
    }

    public bool IsRunning => process != null;

    public void Stop()
    {
        try { process?.Kill(entireProcessTree: true); }
        catch (Exception ex) { log.AppendText(ex.Message + "\n"); }
    }

    public void Show(string path)
    {
        repo = path;
        buttons.Children.Clear();
        try
        {
            var project = Directory.EnumerateFiles(path, "*.csproj", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                .OrderByDescending(f => File.ReadAllText(f).Contains("Exe</OutputType>")).FirstOrDefault();
            if (project != null)
            {
                var p = "\"" + Path.GetRelativePath(path, project) + "\"";
                Add("Встановити", "dotnet restore " + p);
                Add("Запустити", "dotnet run --project " + p);
                Add("Тести", "dotnet test");
            }
            var package = Path.Combine(path, "package.json");
            if (File.Exists(package))
            {
                using var json = JsonDocument.Parse(File.ReadAllText(package));
                Add("Встановити (npm)", "npm install");
                if (json.RootElement.TryGetProperty("scripts", out var scripts))
                    foreach (var s in scripts.EnumerateObject().Where(s => s.Name is "dev" or "start" or "build" or "test"))
                        Add("npm: " + s.Name, "npm run " + s.Name);
            }
            if (File.Exists(Path.Combine(path, "requirements.txt"))) Add("Встановити (pip)", "python -m pip install -r requirements.txt");
            if (File.Exists(Path.Combine(path, "main.py"))) Add("Запустити main.py", "python main.py");
        }
        catch (Exception ex) { log.AppendText(ex.Message + "\n"); }
        if (process == null) state.Text = buttons.Children.Count > 0
            ? Localization.T("Оберіть дію.")
            : Localization.T("Не знайшов тут проєкту .NET, Node чи Python.");
        buttons.Children.Add(stop);
        Localization.Apply(this);
    }

    void Add(string title, string command)
    {
        var b = new Button { Content = title, ToolTip = command };
        b.Click += (_, _) => Start(command);
        buttons.Children.Add(b);
    }

    async void Start(string command)
    {
        if (process != null) { state.Text = Localization.T("Спершу зупиніть поточний процес."); return; }
        if (!Dialog.Confirm(Window.GetWindow(this), Localization.T("Запустити команду?"),
            Localization.T("{command}\n\nПапка: {repo}\nЗапускайте лише код, якому довіряєте.")
                .Replace("{command}", command).Replace("{repo}", repo),
            Localization.T("Запустити"))) return;
        var info = new ProcessStartInfo("cmd.exe", "/d /s /c \"chcp 65001>nul & " + command + "\"")
        {
            WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        log.Text = "> " + command + "\n";
        progress.Visibility = Visibility.Visible;
        progress.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Motion.Ms(140)));
        var p = new Process { StartInfo = info };
        DataReceivedEventHandler write = (_, e) =>
        {
            if (e.Data == null) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (log.Text.Length > 200_000) log.Text = log.Text[^100_000..];
                log.AppendText(e.Data + "\n");
                log.ScrollToEnd();
            });
        };
        p.OutputDataReceived += write; p.ErrorDataReceived += write;
        try
        {
            p.Start();
            process = p; stop.IsEnabled = true;
            state.Text = Localization.T("Виконується: {0} ({1})", command, Path.GetFileName(repo));
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            await p.WaitForExitAsync();
            state.Text = p.ExitCode == 0
                ? Localization.T("Завершено успішно.")
                : Localization.T("Завершено з помилкою (код {0}).", p.ExitCode);
        }
        catch (Exception ex) { state.Text = ex.Message; }
        finally
        {
            process = null;
            stop.IsEnabled = false;
            var fade = new DoubleAnimation(1, 0, Motion.Ms(140));
            fade.Completed += (_, _) => progress.Visibility = Visibility.Collapsed;
            progress.BeginAnimation(OpacityProperty, fade);
            p.Dispose();
            Localization.Apply(this);
        }
    }
}

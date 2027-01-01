using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus;

public record UpdateInfo(string Version, string Url, string AssetName, string AssetUrl);

public static class UpdateService
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    const string ApplyUpdateScript = """
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$InstallerPath,
    [Parameter(Mandatory=$true)][string]$AppPath
)
$ErrorActionPreference = 'Stop'
$logPath = Join-Path $env:TEMP 'NEXUS-update.log'

try {
    if (-not (Test-Path -LiteralPath $InstallerPath)) {
        throw "Installer not found: $InstallerPath"
    }

    if (-not (Test-Path -LiteralPath $AppPath)) {
        throw "NEXUS executable not found: $AppPath"
    }

    # The current process owns the NEXUS.Single mutex and locks application files.
    # Wait for it to exit before asking Inno Setup to replace those files.
    try {
        Wait-Process -Id $ProcessId -Timeout 180 -ErrorAction Stop
    }
    catch {
        if (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) {
            throw "NEXUS did not close within 180 seconds."
        }
    }

    $installDir = Split-Path -Parent $AppPath
    $backupDir = Join-Path $env:TEMP ("NEXUS-rollback-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null

    # Keep a local copy of the installed program so a failed update can be reverted.
    & robocopy.exe $installDir $backupDir /E /COPY:DAT /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "Could not create a backup of the current NEXUS installation."
    }

    $installer = Start-Process -FilePath $InstallerPath `
        -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS' `
        -Wait -PassThru

    if ($installer.ExitCode -ne 0) {
        & robocopy.exe $backupDir $installDir /MIR /COPY:DAT /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) {
            throw "Installer failed and automatic rollback also failed. Backup: $backupDir"
        }
        throw "Installer exited with code $($installer.ExitCode). The previous version was restored."
    }

    $newProcess = Start-Process -FilePath $AppPath -PassThru
    Start-Sleep -Seconds 6
    $newProcess.Refresh()
    if ($newProcess.HasExited) {
        & robocopy.exe $backupDir $installDir /MIR /COPY:DAT /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) {
            throw "NEXUS failed to start and automatic rollback also failed. Backup: $backupDir"
        }
        Start-Process -FilePath $AppPath
        throw "The updated NEXUS closed during startup. The previous version was restored."
    }

    Add-Content -LiteralPath $logPath -Value "$(Get-Date -Format o) Update installed and launched successfully."
    Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $InstallerPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
catch {
    $message = "NEXUS could not be updated automatically.`n$($_.Exception.Message)`n`nLog: $logPath"
    Add-Content -LiteralPath $logPath -Value "$(Get-Date -Format o) $($_ | Out-String)"
    try {
        Add-Type -AssemblyName PresentationFramework
        [System.Windows.MessageBox]::Show($message, 'NEXUS Update', 'OK', 'Error') | Out-Null
    }
    catch {
        try {
            $shell = New-Object -ComObject WScript.Shell
            $shell.Popup($message, 0, 'NEXUS Update', 16) | Out-Null
        }
        catch {}
    }

    # If the update did not complete, make sure the existing installation is
    # still available to the user instead of leaving NEXUS closed.
    try {
        if (Test-Path -LiteralPath $AppPath) {
            Start-Process -FilePath $AppPath
        }
    }
    catch {}
}
""";

    public static string Repository => Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(x => x.Key == "UpdateRepository")?.Value ?? "";

    public static string CurrentVersion()
    {
        var v = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        return v.Split('+')[0];
    }

    public static async Task<(bool Ok, UpdateInfo? Update, string Error)> Check(CancellationToken ct)
    {
        var repo = Repository;
        if (!repo.Contains('/') || repo.Split('/').Length != 2 || repo.Split('/').Any(string.IsNullOrWhiteSpace))
            return (false, null, "Вкажіть GitHub репозиторій у форматі owner/repo.");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
            request.Headers.UserAgent.ParseAdd("NEXUS-Updater");
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return (false, null, $"GitHub API: {(int)response.StatusCode}");

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var version = root.GetProperty("tag_name").GetString()?.TrimStart('v') ?? "";
            var url = root.GetProperty("html_url").GetString() ?? "";
            var assets = root.GetProperty("assets").EnumerateArray()
                .Select(e => (
                    Name: e.GetProperty("name").GetString() ?? "",
                    Url: e.GetProperty("browser_download_url").GetString() ?? ""))
                .ToArray();

            var asset = assets.FirstOrDefault(a =>
                a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                (a.Name.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                 a.Name.Contains("installer", StringComparison.OrdinalIgnoreCase)));

            if (asset.Name.Length == 0)
                asset = assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

            if (asset.Name.Length == 0)
                return (false, null, "У latest release немає .exe інсталятора.");

            if (!Version.TryParse(version, out var latest))
                return (false, null, $"Некоректна версія релізу: {version}");

            if (!Version.TryParse(CurrentVersion(), out var current))
                return (false, null, $"Некоректна встановлена версія: {CurrentVersion()}");

            return (true, latest > current ? new(version, url, asset.Name, asset.Url) : null, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public static async Task<(bool Ok, string Path, string Error)> Download(UpdateInfo info, CancellationToken ct)
    {
        string? partialPath = null;
        try
        {
            if (!Uri.TryCreate(info.AssetUrl, UriKind.Absolute, out var assetUri) ||
                assetUri.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(assetUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                return (false, "", "GitHub повернув некоректне посилання на інсталятор.");

            var safeName = Path.GetFileName(info.AssetName);
            if (string.IsNullOrWhiteSpace(safeName) || !safeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return (false, "", "Некоректна назва інсталятора.");

            var path = Path.Combine(Path.GetTempPath(), $"NEXUS-{info.Version}-{safeName}");
            partialPath = path + ".download";

            using var response = await Http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var finalHost = response.RequestMessage?.RequestUri?.Host ?? "";
            if (!string.Equals(finalHost, "github.com", StringComparison.OrdinalIgnoreCase) &&
                !finalHost.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
                return (false, "", "Завантаження перенаправлено на невідомий сервер.");

            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var target = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None))
                await source.CopyToAsync(target, ct);

            // Refuse HTML/error pages saved with an .exe extension.
            await using (var check = File.OpenRead(partialPath))
            {
                if (check.Length < 2 || check.ReadByte() != 0x4D || check.ReadByte() != 0x5A)
                    return (false, "", "Завантажений файл не схожий на Windows-інсталятор.");
            }

            File.Move(partialPath, path, true);
            return (true, path, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
        finally
        {
            if (partialPath != null && File.Exists(partialPath))
            {
                try { File.Delete(partialPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Starts a detached PowerShell helper which waits for NEXUS to exit,
    /// runs the Inno Setup installer silently, then starts NEXUS again.
    /// </summary>
    public static (bool Ok, string Error) InstallAndRestart(string installerPath)
    {
        try
        {
            var appPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(appPath))
                appPath = Path.Combine(AppContext.BaseDirectory, "Nexus.exe");

            if (!File.Exists(appPath))
                return (false, "Не вдалося визначити шлях до Nexus.exe.");
            if (!File.Exists(installerPath))
                return (false, "Завантажений інсталятор не знайдено.");

            var scriptPath = Path.Combine(Path.GetTempPath(), $"NEXUS-Update-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, ApplyUpdateScript, new UTF8Encoding(false));

            var powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");

            var start = new ProcessStartInfo
            {
                FileName = File.Exists(powershell) ? powershell : "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetTempPath()
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-WindowStyle");
            start.ArgumentList.Add("Hidden");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(scriptPath);
            start.ArgumentList.Add("-ProcessId");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add("-InstallerPath");
            start.ArgumentList.Add(Path.GetFullPath(installerPath));
            start.ArgumentList.Add("-AppPath");
            start.ArgumentList.Add(Path.GetFullPath(appPath));

            if (Process.Start(start) == null)
            {
                File.Delete(scriptPath);
                return (false, "Не вдалося запустити помічник оновлення.");
            }

            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}

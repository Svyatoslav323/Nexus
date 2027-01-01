using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus;

public record UpdateInfo(
    string Version,
    string Url,
    string AssetName,
    string AssetUrl,
    string Sha256);

public static class UpdateService
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    static readonly object LogGate = new();

    const string ApplyUpdateScript = """
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$InstallerPath,
    [Parameter(Mandatory=$true)][string]$AppPath,
    [Parameter(Mandatory=$true)][string]$LogPath
)
$ErrorActionPreference = 'Stop'

function Write-UpdateLog([string]$Message) {
    $line = "$(Get-Date -Format o) [updater] $Message"
    try {
        $directory = Split-Path -Parent $LogPath
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
    }
    catch {
        try { Add-Content -LiteralPath (Join-Path $env:TEMP 'NEXUS-update.log') -Value $line -Encoding UTF8 } catch {}
    }
}

function Start-AppAsUser {
    $name = [IO.Path]::GetFileNameWithoutExtension($AppPath)
    $before = @(Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    $startedAt = Get-Date
    $shell = New-Object -ComObject Shell.Application
    $shell.ShellExecute($AppPath, '', (Split-Path -Parent $AppPath), 'open', 1)

    $limit = (Get-Date).AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 250
        $candidate = Get-Process -Name $name -ErrorAction SilentlyContinue |
            Where-Object { $before -notcontains $_.Id -and $_.StartTime -ge $startedAt.AddSeconds(-2) } |
            Select-Object -First 1
        if ($candidate) { return $candidate }
    } while ((Get-Date) -lt $limit)

    throw 'NEXUS did not start in the current user session.'
}

function Restore-Installation([string]$BackupDir, [string]$InstallDir) {
    Write-UpdateLog "Restoring files from $BackupDir"
    & robocopy.exe $BackupDir $InstallDir /MIR /COPY:DAT /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    $code = $LASTEXITCODE
    if ($code -ge 8) { throw "Rollback failed; robocopy exit code $code. Backup: $BackupDir" }
    Write-UpdateLog 'Previous installation restored.'
}

$backupDir = $null
try {
    Write-UpdateLog "Updater started. App='$AppPath'; installer='$InstallerPath'"
    if (-not (Test-Path -LiteralPath $InstallerPath -PathType Leaf)) { throw 'Downloaded installer was not found.' }
    if (-not (Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw 'NEXUS executable was not found.' }

    try { Wait-Process -Id $ProcessId -Timeout 180 -ErrorAction Stop }
    catch {
        if (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) { throw 'NEXUS did not close within 180 seconds.' }
    }
    Write-UpdateLog 'NEXUS closed. Preparing a backup.'

    $installDir = Split-Path -Parent $AppPath
    $backupDir = Join-Path $env:TEMP ("NEXUS-rollback-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    & robocopy.exe $installDir $backupDir /E /COPY:DAT /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    $backupCode = $LASTEXITCODE
    if ($backupCode -ge 8) { throw "Could not back up the installed files; robocopy exit code $backupCode." }
    Write-UpdateLog "Backup created at '$backupDir'. Starting the installer."

    $installer = Start-Process -FilePath $InstallerPath `
        -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS' `
        -Wait -PassThru

    Write-UpdateLog "Installer exited with code $($installer.ExitCode)."
    if ($installer.ExitCode -ne 0) {
        Restore-Installation $backupDir $installDir
        throw "Installer exited with code $($installer.ExitCode); previous files were restored."
    }

    Write-UpdateLog 'Starting the updated app in the signed-in user session.'
    $newProcess = Start-AppAsUser
    Start-Sleep -Seconds 6
    $newProcess.Refresh()
    if ($newProcess.HasExited) {
        Restore-Installation $backupDir $installDir
        $oldProcess = Start-AppAsUser
        Write-UpdateLog "Updated app closed during startup. Previous version was restored and started (PID $($oldProcess.Id))."
        throw 'The updated app closed during startup; the previous version was restored.'
    }

    Write-UpdateLog "Update installed and started successfully (PID $($newProcess.Id))."
    Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $InstallerPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
catch {
    Write-UpdateLog "ERROR: $($_.Exception.ToString())"
    $message = "NEXUS could not be updated automatically.`n$($_.Exception.Message)`n`nLog: $LogPath"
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

    try {
        if (Test-Path -LiteralPath $AppPath -PathType Leaf) {
            $process = Start-AppAsUser
            Write-UpdateLog "App restarted after updater failure (PID $($process.Id))."
        }
    }
    catch { Write-UpdateLog "Could not restart NEXUS after failure: $($_.Exception.Message)" }
}
""";

    public static string Repository => Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(x => x.Key == "UpdateRepository")?.Value ?? "";

    public static string LogFilePath
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
            return Path.Combine(local, "NEXUS", "NEXUS-update.log");
        }
    }

    public static string CurrentVersion()
    {
        var value = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        return value.Split('+')[0];
    }

    public static async Task<(bool Ok, UpdateInfo? Update, string Error)> Check(CancellationToken ct)
    {
        var repo = Repository;
        if (!ValidRepository(repo))
            return (false, null, Localization.T("Некоректний GitHub репозиторій."));

        var manifestUrl = $"https://github.com/{repo}/releases/latest/download/latest.json";
        Log($"Checking {manifestUrl}; installed version {CurrentVersion()}.");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
            request.Headers.UserAgent.ParseAdd("NEXUS-Updater");
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(ct);
            if (!TryValidateManifest(json, repo, CurrentVersion(), out var update, out var error))
            {
                Log($"Manifest rejected: {error}");
                return (false, null, error);
            }

            Log(update == null ? "No update is available." : $"Update {update.Version} is available.");
            return (true, update, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log("Update check was cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            Log("Update check failed.", ex);
            return (false, null, ex.Message);
        }
    }

    public static bool TryValidateManifest(string json, string repo, string currentVersion,
        out UpdateInfo? update, out string error)
    {
        update = null;
        error = "";
        if (!ValidRepository(repo))
        {
            error = Localization.T("Некоректний GitHub репозиторій.");
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var version = root.GetProperty("version").GetString() ?? "";
            var releaseUrl = root.GetProperty("releaseUrl").GetString() ?? "";
            var assetName = root.GetProperty("assetName").GetString() ?? "";
            var assetUrl = root.GetProperty("downloadUrl").GetString() ?? "";
            var sha256 = root.GetProperty("sha256").GetString() ?? "";

            if (!Version.TryParse(version, out var latest))
            {
                error = Localization.T("Некоректна версія оновлення.");
                return false;
            }
            if (!Version.TryParse(currentVersion, out var current))
            {
                error = Localization.T("Некоректна поточна версія.");
                return false;
            }
            if (!SafeAssetName(assetName) || !ValidSha256(sha256))
            {
                error = Localization.T("Некоректні дані інсталятора.");
                return false;
            }

            var tag = $"v{version}";
            var expectedReleaseUrl = $"https://github.com/{repo}/releases/tag/{tag}";
            var expectedAssetUrl = $"https://github.com/{repo}/releases/download/{tag}/{assetName}";
            if (!string.Equals(releaseUrl, expectedReleaseUrl, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(assetUrl, expectedAssetUrl, StringComparison.OrdinalIgnoreCase))
            {
                error = Localization.T("Некоректне посилання на інсталятор.");
                return false;
            }

            if (latest > current) update = new UpdateInfo(version, releaseUrl, assetName, assetUrl, sha256);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            error = Localization.T("Некоректний файл оновлення.");
            return false;
        }
    }

    public static Task<(bool Ok, string Path, string Error)> Download(UpdateInfo info, CancellationToken ct) =>
        Download(info, Http, Repository, ct);

    public static async Task<(bool Ok, string Path, string Error)> Download(
        UpdateInfo info, HttpClient client, string repository, CancellationToken ct)
    {
        if (!ValidDownloadInfo(info, repository, out var error))
        {
            Log($"Download rejected: {error}");
            return (false, "", error);
        }

        var path = Path.Combine(Path.GetTempPath(), $"NEXUS-{info.Version}-{info.AssetName}");
        var partialPath = path + ".download";
        Log($"Downloading {info.AssetName} for version {info.Version}.");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, info.AssetUrl);
            request.Headers.UserAgent.ParseAdd("NEXUS-Updater");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var finalHost = response.RequestMessage?.RequestUri?.Host ?? "";
            if (!string.Equals(finalHost, "github.com", StringComparison.OrdinalIgnoreCase) &&
                !finalHost.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installer download redirected to an unexpected host.");

            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var target = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None))
                await source.CopyToAsync(target, ct);

            var verification = await VerifyInstallerFileAsync(partialPath, info.Sha256, ct);
            if (!verification.Ok)
            {
                Log($"Downloaded installer failed validation: {verification.Error}");
                return (false, "", verification.Error);
            }

            File.Move(partialPath, path, true);
            Log($"Installer downloaded and SHA256 verified: {path}");
            return (true, path, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log("Installer download was cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            Log("Installer download failed.", ex);
            return (false, "", ex.Message);
        }
        finally
        {
            if (File.Exists(partialPath))
            {
                try { File.Delete(partialPath); }
                catch (Exception ex) { Log("Could not remove the partial installer download.", ex); }
            }
        }
    }

    public static async Task<(bool Ok, string Error)> VerifyInstallerFileAsync(string path, string expectedSha256,
        CancellationToken ct)
    {
        if (!ValidSha256(expectedSha256))
            return (false, Localization.T("Некоректна контрольна сума інсталятора."));

        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            if (file.Length < 2 || file.ReadByte() != 0x4D || file.ReadByte() != 0x5A)
                return (false, Localization.T("Завантажений файл не схожий на Windows-інсталятор."));

            file.Position = 0;
            var actual = await SHA256.HashDataAsync(file, ct);
            var expected = Convert.FromHexString(expectedSha256);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                return (false, Localization.T("SHA256 інсталятора не збігається з manifest."));
            return (true, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool Ok, string Error) InstallAndRestart(string installerPath)
    {
        string? scriptPath = null;
        try
        {
            var appPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(appPath)) appPath = Path.Combine(AppContext.BaseDirectory, "Nexus.exe");
            if (!File.Exists(appPath)) return (false, Localization.T("Не вдалося визначити шлях до Nexus.exe."));
            if (!File.Exists(installerPath)) return (false, Localization.T("Завантажений інсталятор не знайдено."));

            scriptPath = Path.Combine(Path.GetTempPath(), $"NEXUS-Update-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, ApplyUpdateScript, new UTF8Encoding(false));
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");

            var start = new ProcessStartInfo
            {
                FileName = File.Exists(powershell) ? powershell : "powershell.exe",
                UseShellExecute = true,
                Verb = "runas",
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
            start.ArgumentList.Add("-LogPath");
            start.ArgumentList.Add(LogFilePath);

            Log($"Starting elevated updater for '{Path.GetFullPath(appPath)}'.");
            if (Process.Start(start) == null)
            {
                Log("Windows did not start the update helper.");
                return (false, Localization.T("Не вдалося запустити помічник оновлення."));
            }
            return (true, "");
        }
        catch (Exception ex)
        {
            Log("Could not start the update helper. This can happen if the UAC prompt was cancelled.", ex);
            if (scriptPath != null && File.Exists(scriptPath))
            {
                try { File.Delete(scriptPath); } catch { }
            }
            return (false, ex.Message);
        }
    }

    static bool ValidDownloadInfo(UpdateInfo info, string repository, out string error)
    {
        error = "";
        if (!ValidRepository(repository) || !Version.TryParse(info.Version, out _) ||
            !SafeAssetName(info.AssetName) || !ValidSha256(info.Sha256))
        {
            error = Localization.T("Некоректні дані інсталятора.");
            return false;
        }

        var tag = $"v{info.Version}";
        var releaseUrl = $"https://github.com/{repository}/releases/tag/{tag}";
        var assetUrl = $"https://github.com/{repository}/releases/download/{tag}/{info.AssetName}";
        if (!string.Equals(info.Url, releaseUrl, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(info.AssetUrl, assetUrl, StringComparison.OrdinalIgnoreCase))
        {
            error = Localization.T("Некоректне посилання на інсталятор.");
            return false;
        }
        return true;
    }

    static bool ValidRepository(string repo)
    {
        var parts = repo.Split('/');
        return parts.Length == 2 && parts.All(part => part.Length > 0 &&
            part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'));
    }

    static bool SafeAssetName(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_');

    static bool ValidSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    static void Log(string message, Exception? exception = null)
    {
        var line = $"{DateTimeOffset.UtcNow:O} [app] {message}" +
            (exception == null ? Environment.NewLine : Environment.NewLine + exception + Environment.NewLine);
        lock (LogGate)
        {
            try
            {
                var path = LogFilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
            catch { }
        }
    }
}

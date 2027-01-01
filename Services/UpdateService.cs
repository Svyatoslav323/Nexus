using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
namespace Nexus;

public record UpdateInfo(string Version, string Url, string AssetName, string AssetUrl);

public static class UpdateService
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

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
            if (!response.IsSuccessStatusCode) return (false, null, $"GitHub API: {(int)response.StatusCode}");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var version = root.GetProperty("tag_name").GetString()?.TrimStart('v') ?? "";
            var url = root.GetProperty("html_url").GetString() ?? "";
            var asset = root.GetProperty("assets").EnumerateArray()
                .Select(e => (Name: e.GetProperty("name").GetString() ?? "", Url: e.GetProperty("browser_download_url").GetString() ?? ""))
                .FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && (a.Name.Contains("setup", StringComparison.OrdinalIgnoreCase) || a.Name.Contains("installer", StringComparison.OrdinalIgnoreCase)));
            if (asset.Name.Length == 0)
                asset = root.GetProperty("assets").EnumerateArray()
                    .Select(e => (Name: e.GetProperty("name").GetString() ?? "", Url: e.GetProperty("browser_download_url").GetString() ?? ""))
                    .FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            if (asset.Name.Length == 0) return (false, null, "У latest release немає .exe asset.");
            var current = Version.Parse(CurrentVersion());
            var latest = Version.Parse(version);
            return (true, latest > current ? new(version, url, asset.Name, asset.Url) : null, "");
        }
        catch (Exception ex) { return (false, null, ex.Message); }
    }

    public static async Task<(bool Ok, string Path, string Error)> Download(UpdateInfo info, CancellationToken ct)
    {
        try
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NEXUS-" + info.Version + "-" + info.AssetName);
            using var response = await Http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = File.Create(path);
            await source.CopyToAsync(target, ct);
            return (true, path, "");
        }
        catch (Exception ex) { return (false, "", ex.Message); }
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;

namespace SVL.Avalonia.Services;

public sealed record AndroidSmapiRelease(string Name, string Version, string Source, string? DownloadUrl, long FileId, long Size)
{
    public string Display => $"{Version} · {Name}";
}

public static class AndroidSmapiReleaseCatalog
{
    public const long MaxZipBytes = 24L * 1024 * 1024;
    private const string Repo = "NRTnarathip/SMAPI-Android-1.6";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public static bool IsGithubAsset(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == "https" &&
        url.Host == "github.com" && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo) &&
        (url.AbsolutePath.StartsWith("/" + Repo + "/releases/download/", StringComparison.OrdinalIgnoreCase) ||
         url.AbsolutePath.StartsWith("/NRTnarathip/SMAPI-Android/releases/download/", StringComparison.OrdinalIgnoreCase)) &&
        url.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public static async Task<IReadOnlyList<AndroidSmapiRelease>> LoadGithubAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases?per_page=30");
        request.Headers.UserAgent.ParseAdd("SVL-Android/1.0");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return ParseGithub(document.RootElement);
    }

    internal static IReadOnlyList<AndroidSmapiRelease> ParseGithub(JsonElement root)
    {
        var entries = new List<AndroidSmapiRelease>();
        if (root.ValueKind != JsonValueKind.Array) return entries;
        foreach (var release in root.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True ||
                release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) continue;
            var tag = ReadString(release, "tag_name");
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = ReadString(asset, "name");
                var url = ReadString(asset, "browser_download_url");
                if (!name.StartsWith("SMAPI", StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !IsGithubAsset(url) ||
                    !asset.TryGetProperty("size", out var size) || !size.TryGetInt64(out var bytes) ||
                    bytes <= 0 || bytes > MaxZipBytes) continue;
                entries.Add(new(name, tag, "github", url, 0, bytes));
            }
        }
        return entries;
    }

    internal static IReadOnlyList<AndroidSmapiRelease> ParseNexus(IEnumerable<string> options)
    {
        var entries = new List<AndroidSmapiRelease>();
        foreach (var option in options)
        {
            var m = Regex.Match(option, @"^File (\d+):\s*(.+?)(?:\s+~~.*)?$");
            if (!m.Success || !long.TryParse(m.Groups[1].Value, out var fileId) || fileId <= 0) continue;
            var title = m.Groups[2].Value.Trim();
            if (!title.Contains("SMAPI", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("APK", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("source code", StringComparison.OrdinalIgnoreCase)) continue;
            var version = Regex.Match(title, @"\d+\.\d+\.\d+(?:\.\d+)?").Value;
            entries.Add(new(title, string.IsNullOrEmpty(version) ? "文件 " + fileId : version, "nexus", null, fileId, 0));
        }
        return entries;
    }

    private static string ReadString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;
}

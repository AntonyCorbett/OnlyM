using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using OnlyM.Core.Utils;
using Serilog;

namespace OnlyM.AutoUpdates;

/// <summary>
/// Used to get the installed OnlyM version and the latest OnlyM
/// release version (from the GitHub API, checked at most once a day).
/// </summary>
internal static class VersionDetection
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/AntonyCorbett/OnlyM/releases/latest";

    private const string CacheFileName = "UpdateCheck.json";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    public static string LatestReleaseUrl => "https://github.com/AntonyCorbett/OnlyM/releases/latest";

    /// <summary>
    /// Gets how long a successful check is reused before checking again.
    /// </summary>
    internal static TimeSpan CheckInterval { get; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Gets how long to wait after a failed check (e.g. offline or rate limited) before trying again.
    /// </summary>
    internal static TimeSpan RetryInterval { get; } = TimeSpan.FromHours(4);

    public static Version? GetLatestReleaseVersion() =>
        GetLatestReleaseVersion(Path.Combine(FileUtils.GetAppDataFolder(), CacheFileName), DateTime.UtcNow, GetLatestReleaseTag);

    public static Version? GetCurrentVersion() =>
        Assembly.GetExecutingAssembly().GetName().Version;

    internal static Version? GetLatestReleaseVersion(string cacheFilePath, DateTime nowUtc, Func<string?> fetchLatestTag)
    {
        var cache = ReadCache(cacheFilePath);
        if (!IsCheckDue(cache, nowUtc))
        {
            return ParseVersion(cache!.LatestVersion);
        }

        var tag = fetchLatestTag();
        var updated = new VersionCheckCache
        {
            LastAttemptUtc = nowUtc,
            LastCheckSucceeded = tag != null,

            // keep the last known version if this check failed
            LatestVersion = tag ?? cache?.LatestVersion,
        };

        WriteCache(cacheFilePath, updated);
        return ParseVersion(updated.LatestVersion);
    }

    internal static bool IsCheckDue(VersionCheckCache? cache, DateTime nowUtc)
    {
        if (cache == null)
        {
            return true;
        }

        var elapsed = nowUtc - cache.LastAttemptUtc;
        var interval = cache.LastCheckSucceeded ? CheckInterval : RetryInterval;

        // a negative value means the clock has gone back, so don't trust the saved time
        return elapsed < TimeSpan.Zero || elapsed >= interval;
    }

    internal static Version? ParseVersion(string? versionString)
    {
        if (string.IsNullOrWhiteSpace(versionString))
        {
            return null;
        }

        var tokens = versionString.Trim().Split('.');
        if (tokens.Length != 4)
        {
            return null;
        }

        if (!int.TryParse(tokens[0], out var major) ||
            !int.TryParse(tokens[1], out var minor) ||
            !int.TryParse(tokens[2], out var build) ||
            !int.TryParse(tokens[3], out var revision))
        {
            return null;
        }

        return new Version(major, minor, build, revision);
    }

    internal static VersionCheckCache? ReadCache(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<VersionCheckCache>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex)
        {
            Log.Logger.Warning(ex, "Could not read the update check file");
            return null;
        }
    }

    private static void WriteCache(string path, VersionCheckCache cache)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(cache));
        }
        catch (Exception ex)
        {
            // e.g. another OnlyM instance writing it at the same time
            Log.Logger.Warning(ex, "Could not save the update check file");
        }
    }

    private static string? GetLatestReleaseTag()
    {
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = WebUtils.SharedClient.Send(request, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                // 403 or 429 when the per-IP rate limit is exceeded
                Log.Logger.Warning("Could not get the latest release version (HTTP {StatusCode})", (int)response.StatusCode);
                return null;
            }

            using var stream = response.Content.ReadAsStream(cts.Token);
            using var json = JsonDocument.Parse(stream);
            return json.RootElement.TryGetProperty("tag_name", out var tagName) &&
                   tagName.ValueKind == JsonValueKind.String
                ? tagName.GetString()
                : null;
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Getting latest release version");
            return null;
        }
    }
}

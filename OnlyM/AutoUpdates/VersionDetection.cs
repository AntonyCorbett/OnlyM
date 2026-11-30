using System;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using OnlyM.Core.Utils;
using Serilog;

namespace OnlyM.AutoUpdates;

/// <summary>
/// Used to get the installed OnlyM version and the 
/// latest OnlyM release version from the GitHub webpage.
/// </summary>
internal static class VersionDetection
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    public static string LatestReleaseUrl => "https://github.com/AntonyCorbett/OnlyM/releases/latest";

    public static Version? GetLatestReleaseVersion()
    {
        var versionString = GetLatestReleaseVersionString();

        if (string.IsNullOrEmpty(versionString))
        {
            return null;
        }

        var tokens = versionString.Split('.');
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

    public static Version? GetCurrentVersion() =>
        Assembly.GetExecutingAssembly().GetName().Version;

    private static string? GetLatestReleaseVersionString()
    {
        string? version = null;

        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);

            // GitHub redirects ".../releases/latest" to ".../releases/tag/<version>";
            // only the final URL is needed, so stop once the headers arrive.
            using var response = WebUtils.SharedClient.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (response.IsSuccessStatusCode)
            {
                var latestVersionUri = response.RequestMessage?.RequestUri;
                if (latestVersionUri != null)
                {
                    var segments = latestVersionUri.Segments;
                    if (segments.Length > 0)
                    {
                        version = segments[^1];
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Getting latest release version");
        }

        return version;
    }
}

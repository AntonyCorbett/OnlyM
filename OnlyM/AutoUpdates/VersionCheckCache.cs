using System;

namespace OnlyM.AutoUpdates;

/// <summary>
/// The result of the last check for a new release, saved so that the check
/// (a GitHub API call, rate limited per IP address) is made at most once a day.
/// </summary>
internal sealed class VersionCheckCache
{
    public DateTime LastAttemptUtc { get; set; }

    public bool LastCheckSucceeded { get; set; }

    /// <summary>
    /// Gets or sets the latest release version (e.g. "2.7.0.5") from the last successful check.
    /// </summary>
    public string? LatestVersion { get; set; }
}

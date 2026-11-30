using OnlyM.AutoUpdates;

namespace OnlyM.Tests;

public sealed class VersionDetectionTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _cacheFile = Path.Combine(Path.GetTempPath(), $"OnlyM-UpdateCheck-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_cacheFile);

    [Theory]
    [InlineData("2.7.0.5", "2.7.0.5")]
    [InlineData(" 2.7.0.5 ", "2.7.0.5")]
    [InlineData("2.7.0", null)]
    [InlineData("v2.7.0.5", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseVersion(string? input, string? expected) =>
        Assert.Equal(expected == null ? null : Version.Parse(expected), VersionDetection.ParseVersion(input));

    [Fact]
    public void FirstCallFetchesAndSaves()
    {
        var fetches = 0;
        var result = VersionDetection.GetLatestReleaseVersion(_cacheFile, Now, () => { fetches++; return "2.7.0.5"; });

        Assert.Equal(new Version(2, 7, 0, 5), result);
        Assert.Equal(1, fetches);

        var cache = VersionDetection.ReadCache(_cacheFile);
        Assert.NotNull(cache);
        Assert.True(cache.LastCheckSucceeded);
        Assert.Equal("2.7.0.5", cache.LatestVersion);
        Assert.Equal(Now, cache.LastAttemptUtc);
    }

    [Fact]
    public void SuccessIsReusedForADay()
    {
        VersionDetection.GetLatestReleaseVersion(_cacheFile, Now, () => "2.7.0.5");

        var fetches = 0;
        string? Fetch()
        {
            fetches++;
            return "2.7.0.6";
        }

        var withinDay = VersionDetection.GetLatestReleaseVersion(_cacheFile, Now.AddHours(23), Fetch);
        Assert.Equal(new Version(2, 7, 0, 5), withinDay);
        Assert.Equal(0, fetches);

        var nextDay = VersionDetection.GetLatestReleaseVersion(_cacheFile, Now.AddDays(1), Fetch);
        Assert.Equal(new Version(2, 7, 0, 6), nextDay);
        Assert.Equal(1, fetches);
    }

    [Fact]
    public void FailureKeepsLastVersionAndRetriesAfterFourHours()
    {
        VersionDetection.GetLatestReleaseVersion(_cacheFile, Now, () => "2.7.0.5");

        // the day is up, but the check fails (offline / rate limited)
        var failed = VersionDetection.GetLatestReleaseVersion(_cacheFile, Now.AddDays(1), () => null);
        Assert.Equal(new Version(2, 7, 0, 5), failed);

        var fetches = 0;
        string? Fetch()
        {
            fetches++;
            return "2.7.0.6";
        }

        VersionDetection.GetLatestReleaseVersion(_cacheFile, Now.AddDays(1).AddHours(3), Fetch);
        Assert.Equal(0, fetches);

        var retried = VersionDetection.GetLatestReleaseVersion(_cacheFile, Now.AddDays(1).AddHours(4), Fetch);
        Assert.Equal(1, fetches);
        Assert.Equal(new Version(2, 7, 0, 6), retried);
    }

    [Fact]
    public void ClockGoingBackForcesACheck()
    {
        var cache = new VersionCheckCache { LastAttemptUtc = Now, LastCheckSucceeded = true, LatestVersion = "2.7.0.5" };

        Assert.False(VersionDetection.IsCheckDue(cache, Now.AddHours(1)));
        Assert.True(VersionDetection.IsCheckDue(cache, Now.AddMinutes(-1)));
    }

    [Fact]
    public void CorruptCacheFileIsIgnored()
    {
        File.WriteAllText(_cacheFile, "not json");

        var result = VersionDetection.GetLatestReleaseVersion(_cacheFile, Now, () => "2.7.0.5");

        Assert.Equal(new Version(2, 7, 0, 5), result);
    }
}

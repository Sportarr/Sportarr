using FluentAssertions;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The health notice for files that are no longer on disk says when their
/// records go, which records stay and why, and which setting keeps them.
/// It reads the records with the same rule as the disk scan.
/// </summary>
public sealed class MissingFilesNoticeTests : IDisposable
{
    private static readonly DateTime FirstMissing = new(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _healthy = NewFolder(withFile: true);
    private readonly string _other = NewFolder(withFile: true);
    private readonly string _gone = Path.Combine(Path.GetTempPath(), "sportarr-notice-" + Guid.NewGuid());

    [Fact]
    public void TheNotice_SaysWhenTheRecordsGo_AndHowToKeepThem()
    {
        var details = HealthCheckService.MissingFilesDetails(FirstMissing, 30);

        details.Should().Contain("2026-12-20")
            .And.Contain("Missing File Deletion Grace Period")
            .And.Contain("to 0")
            .And.Contain("GET /api/events/{id}?includeMissing=true")
            .And.Contain("DELETE /api/events/{eventId}/files/{fileId}")
            .And.Contain("where {id} and {eventId} are the same event id")
            .And.NotContain("unmonitor", "unmonitoring an event removes no record");
    }

    [Fact]
    public void TheNotice_SaysTheRecordsStay_WhenTheGracePeriodIsZero()
    {
        var details = HealthCheckService.MissingFilesDetails(FirstMissing, 0);

        details.Should().Contain("keeps their records").And.NotContain("removes");
    }

    [Fact]
    public void TheRemovalDate_LeavesOutRecordsUnderARootFolderThatIsGone()
    {
        var records = new (string? Path, bool Exists, DateTime? MissingSince)[]
        {
            (Path.Combine(_gone, "a.mkv"), false, FirstMissing.AddDays(-50)),
            (Path.Combine(_healthy, "b.mkv"), false, FirstMissing),
        };

        var (first, held) = HealthCheckService.RemovableMissing(records, new[] { _healthy, _gone }, graceDays: 30);

        first.Should().Be(FirstMissing);
        held.Should().Be(1);
    }

    [Fact]
    public void TheRemovalDate_LeavesOutARootFolderWhereMostRecordsAreMissing()
    {
        // 6 records went missing long ago and 6 more lately, of 20. The scan
        // keeps all 12, so the notice must not promise a removal date.
        var records = new List<(string? Path, bool Exists, DateTime? MissingSince)>();
        for (var i = 0; i < 8; i++) records.Add((Path.Combine(_healthy, $"present{i}.mkv"), true, null));
        for (var i = 0; i < 6; i++) records.Add((Path.Combine(_healthy, $"old{i}.mkv"), false, FirstMissing.AddDays(-50)));
        for (var i = 0; i < 6; i++) records.Add((Path.Combine(_healthy, $"new{i}.mkv"), false, FirstMissing.AddDays(-1)));
        records.Add((Path.Combine(_other, "gone.mkv"), false, FirstMissing));

        var (first, held) = HealthCheckService.RemovableMissing(records, new[] { _healthy, _other }, graceDays: 30);

        first.Should().Be(FirstMissing);
        held.Should().Be(12);
    }

    [Fact]
    public void TheNotice_SaysWhyHeldRecordsStay_AndWhenTheyGo()
    {
        var details = HealthCheckService.MissingFilesDetails(null, 30, heldCount: 12);

        details.Should().Contain("12 of them")
            .And.Contain("more than half of the records under their root folder are missing")
            .And.NotContain("the first on");
    }

    private static string NewFolder(bool withFile)
    {
        var path = Path.Combine(Path.GetTempPath(), "sportarr-notice-" + Guid.NewGuid());
        Directory.CreateDirectory(path);
        if (withFile) File.WriteAllText(Path.Combine(path, "other.mkv"), "video");
        return path;
    }

    public void Dispose()
    {
        foreach (var path in new[] { _healthy, _other, _gone })
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}

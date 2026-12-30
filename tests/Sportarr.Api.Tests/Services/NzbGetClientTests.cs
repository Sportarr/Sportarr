using Sportarr.Api.Services;
using FluentAssertions;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Coverage for NZBGet history status mapping. A user hit an import loop where the
/// same F1 event was re-grabbed repeatedly; NZBGet refused each duplicate with a
/// DELETED/COPY history status, but Sportarr's old mapping defaulted everything
/// that wasn't an exact "success"/"failure" string to "completed" and then tried
/// to import the unfinished intermediate directory (/incomplete/<name>.#<id>)
/// over and over. These tests pin the category-based mapping. The client-level
/// health-only-failure coverage (issue #517) lives in
/// NzbGetHealthOnlyFailureTests, which sticks to the pre-change client API so
/// it compiles and fails against the old code.
/// </summary>
public class NzbGetClientTests
{
    [Theory]
    [InlineData("SUCCESS/ALL")]
    [InlineData("SUCCESS/UNPACK")]
    [InlineData("SUCCESS/PAR")]
    [InlineData("SUCCESS/HEALTH")]
    [InlineData("SUCCESS/GOOD")]
    [InlineData("success")]
    public void MapHistoryStatus_Success_IsCompleted(string raw)
    {
        NzbGetClient.MapHistoryStatus(Item(raw)).Should().Be("completed");
    }

    [Theory]
    [InlineData("FAILURE/PAR")]
    [InlineData("FAILURE/UNPACK")]
    [InlineData("FAILURE/MOVE")]
    [InlineData("FAILURE/BAD")]
    public void MapHistoryStatus_Failure_IsFailed(string raw)
    {
        NzbGetClient.MapHistoryStatus(Item(raw)).Should().Be("failed");
    }

    [Theory]
    [InlineData("DELETED/COPY")]   // the user's case: NZBGet already had an identical download
    [InlineData("DELETED/DUPE")]
    [InlineData("DELETED/MANUAL")]
    [InlineData("DELETED/HEALTH")]
    [InlineData("DELETED/GOOD")]
    public void MapHistoryStatus_Deleted_IsNullGone(string raw)
    {
        NzbGetClient.MapHistoryStatus(Item(raw)).Should().BeNull(
            because: "DELETED/* downloads were removed or refused and have no finished files to import");
    }

    [Theory]
    [InlineData("WARNING/HEALTH")]
    [InlineData("WARNING/SPACE")]
    [InlineData("WARNING/SCRIPT")]
    public void MapHistoryStatus_Warning_IsCompleted(string raw)
    {
        // WARNING items finished with non-fatal warnings; files are present, let the
        // importer decide.
        NzbGetClient.MapHistoryStatus(Item(raw)).Should().Be("completed");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("SOMETHING_UNEXPECTED")]
    public void MapHistoryStatus_UnknownOrEmpty_DefaultsToCompleted(string? raw)
    {
        NzbGetClient.MapHistoryStatus(Item(raw)).Should().Be("completed");
    }

    // Issue #517: a bare .mkv with no par2 files ends as FAILURE/HEALTH when one
    // small side file, a 1-article .nfo the servers never held, is missing, even
    // though the whole video is on disk. With no par or unpack result the item is
    // completed, and the import decode-checks the video before it transfers it,
    // instead of the release being blocklisted and removed.
    [Theory]
    [InlineData("FAILURE/HEALTH", "NONE", "NONE")]
    [InlineData("FAILURE/HEALTH", null, null)]
    [InlineData("failure/health", "none", "none")]
    public void MapHistoryStatus_HealthOnlyFailure_IsCompleted(string raw, string? parStatus, string? unpackStatus)
    {
        var item = new NzbGetHistoryItem { Status = raw, ParStatus = parStatus, UnpackStatus = unpackStatus };
        NzbGetClient.MapHistoryStatus(item).Should().Be("completed");
    }

    // The move and script stages must show no failure, and the delete stage
    // must be clean. A successful script is allowed: NZBGet runs the script
    // stage even when health is below 100%, so a working post-script must not
    // send the .nfo case back to "failed". DeleteStatus HEALTH means NZBGet
    // deleted or parked the job for health; the files may be gone or heavily
    // incomplete.
    [Theory]
    [InlineData("NONE", "NONE", "NONE")]
    [InlineData(null, null, null)]
    [InlineData("NONE", "SUCCESS", "NONE")]
    [InlineData("SUCCESS", "SUCCESS", "NONE")]
    public void MapHistoryStatus_HealthOnlyFailure_CleanMoveScriptDelete_IsCompleted(string? moveStatus, string? scriptStatus, string? deleteStatus)
    {
        var item = new NzbGetHistoryItem
        {
            Status = "FAILURE/HEALTH", ParStatus = "NONE", UnpackStatus = "NONE",
            MoveStatus = moveStatus, ScriptStatus = scriptStatus, DeleteStatus = deleteStatus
        };
        NzbGetClient.MapHistoryStatus(item).Should().Be("completed");
    }

    [Theory]
    [InlineData("FAILURE", "NONE", "NONE")]  // failed move: the files may not be in place
    [InlineData("NONE", "FAILURE", "NONE")]  // failed post-script: post-processing broke
    [InlineData("NONE", "NONE", "HEALTH")]   // NZBGet deleted or parked the job for health
    [InlineData("NONE", "NONE", "MANUAL")]   // any non-NONE delete status is not clean
    public void MapHistoryStatus_HealthOnlyFailure_StageFailure_IsFailed(string? moveStatus, string? scriptStatus, string? deleteStatus)
    {
        var item = new NzbGetHistoryItem
        {
            Status = "FAILURE/HEALTH", ParStatus = "NONE", UnpackStatus = "NONE",
            MoveStatus = moveStatus, ScriptStatus = scriptStatus, DeleteStatus = deleteStatus
        };
        NzbGetClient.MapHistoryStatus(item).Should().Be("failed");
    }

    [Theory]
    [InlineData("FAILURE/HEALTH", "SUCCESS", "NONE")]
    [InlineData("FAILURE/HEALTH", "NONE", "FAILURE")]
    [InlineData("FAILURE/HEALTH", "NONE", "PASSWORD")]
    [InlineData("FAILURE/MOVE", "NONE", "NONE")]
    [InlineData("FAILURE/PAR", "FAILURE", "NONE")]
    public void MapHistoryStatus_FailureWithStageOrOtherDetail_IsFailed(string raw, string? parStatus, string? unpackStatus)
    {
        var item = new NzbGetHistoryItem { Status = raw, ParStatus = parStatus, UnpackStatus = unpackStatus };
        NzbGetClient.MapHistoryStatus(item).Should().Be("failed");
    }

    private static NzbGetHistoryItem Item(string? raw) => new() { Status = raw! };
}

using System.Net;
using System.Text;
using System.Text.Json;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #517: NZBGet ends a bare .mkv post that has no par2 files as
/// FAILURE/HEALTH when one small side file, a 1-article .nfo the servers
/// never held, is missing, even though the whole video is on disk. The
/// client-level status must report completed for a grabbed release, so the
/// video is decode-checked and imported instead of the release being
/// blocklisted and removed. External adoption keeps its clean-successes-only
/// rule: an item added directly in NZBGet is adopted on a plain SUCCESS/ALL.
/// </summary>
/// <remarks>
/// This file sticks to the client surface that existed before the fix: the
/// NzbGetClient(HttpClient, ILogger) constructor, GetDownloadStatusAsync,
/// GetAllDownloadsByCategoryAsync, the pre-change DownloadClientStatus
/// fields, and the MoveStatus/ScriptStatus stage fields passed through the
/// JSON history payload rather than as property assignments. The integrity
/// flag is read by name through reflection. Against the old code the file
/// compiles and the status tests fail behaviourally: the status poll
/// reported "failed" with "Download failed: FAILURE/HEALTH", and the flag
/// property did not exist yet. The category listing test pins the rule the
/// fix restored: external adoption takes only clean "SUCCESS/ALL"
/// successes.
/// </remarks>
public class NzbGetHealthOnlyFailureTests
{
    // The reporter's case through the status poll. On the old code
    // FAILURE/HEALTH mapped to "failed" with "Download failed:
    // FAILURE/HEALTH", the message the monitor fed to the blocklist.
    [Fact]
    public async Task HealthOnlyFailureHistory_ReportsCompletedAndKeepsSavePath()
    {
        var status = await MissingNfoHistoryStatusAsync();

        status.Should().NotBeNull();
        status!.Status.Should().Be("completed");
        status.Progress.Should().Be(100);
        status.SavePath.Should().Be("/downloads/complete/MISSINGNFO");
        status.ErrorMessage.Should().BeNull();
    }

    // The flag is new, so on the old code the reflection read returns null
    // and this test fails behaviourally instead of the file failing to
    // compile.
    [Fact]
    public async Task HealthOnlyFailureHistory_FlagsVideoIntegrityUnverified()
    {
        var status = await MissingNfoHistoryStatusAsync();

        ReadVideoIntegrityFlag(status!).Should().Be(true,
            because: "the video file can be full size with a hole in it; the import must decode-check it");
    }

    // External adoption takes clean successes only. A FAILURE/HEALTH item
    // with clean stages or a WARNING/* item added directly in NZBGet stays
    // out of the listing: the external auto-import runs no video integrity
    // check. A grabbed release reaches Sportarr through the status poll
    // above, never through this listing.
    [Fact]
    public async Task GetAllDownloadsByCategory_TakesOnlyCleanSuccesses()
    {
        var rpc = new StatusRpc
        {
            History = """
                [{"NZBID":5,"Name":"NHL.2026.12.22.Toronto.Maple.Leafs.Vs.Detroit.Red.Wings.720p.WEB.H264-MISSINGNFO",
                  "Status":"FAILURE/HEALTH","DeleteStatus":"NONE","ParStatus":"NONE","UnpackStatus":"NONE",
                  "MoveStatus":"NONE","ScriptStatus":"NONE",
                  "DestDir":"/downloads/complete/MISSINGNFO","Category":"sportarr","FileSizeLo":1000,"FileSizeHi":0,"HistoryTime":1766566088},
                 {"NZBID":6,"Name":"DUPE","Status":"DELETED/COPY","DestDir":"/downloads/complete/DUPE","Category":"sportarr"},
                 {"NZBID":7,"Name":"HOLED","Status":"FAILURE/PAR","ParStatus":"FAILURE","DestDir":"/downloads/complete/HOLED","Category":"sportarr"},
                 {"NZBID":8,"Name":"OTHER","Status":"SUCCESS/ALL","DestDir":"/downloads/complete/OTHER","Category":"otherapp"},
                 {"NZBID":9,"Name":"WARNED","Status":"WARNING/DAMAGED","DestDir":"/downloads/complete/WARNED","Category":"sportarr"},
                 {"NZBID":10,"Name":"CLEAN","Status":"SUCCESS/ALL","DestDir":"/downloads/complete/CLEAN","Category":"sportarr"}]
                """
        };
        var client = new NzbGetClient(new HttpClient(rpc), NullLogger<NzbGetClient>.Instance);

        var found = await client.GetAllDownloadsByCategoryAsync(new DownloadClient
        {
            Name = "Isolated NZBGet",
            Type = DownloadClientType.NzbGet,
            Host = "localhost",
            Port = 6789,
            Category = "sportarr"
        }, "sportarr");

        // The health-only-failure item (id 5) and the WARNING/DAMAGED item
        // (id 9) are not listed, and neither is the other category's
        // SUCCESS/ALL item (id 8): only the clean success in the sportarr
        // category is adopted.
        var item = found.Should().ContainSingle(
            because: "only the clean SUCCESS/ALL item in the sportarr category is adopted").Subject;
        item.DownloadId.Should().Be("10");
        item.Title.Should().Be("CLEAN");
        item.FilePath.Should().Be("/downloads/complete/CLEAN");
        item.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task CompletedHistoryWithoutMissingArticles_DoesNotFlagIntegrity()
    {
        var rpc = new StatusRpc
        {
            History = """
                [{"NZBID":3,"Name":"NHL.2026.12.22.Toronto.Maple.Leafs.Vs.Detroit.Red.Wings.720p.WEB.H264-WHOLE",
                  "Status":"SUCCESS/HEALTH","DeleteStatus":"NONE","ParStatus":"NONE","UnpackStatus":"NONE",
                  "MoveStatus":"NONE","ScriptStatus":"NONE",
                  "DestDir":"/downloads/complete/WHOLE","Category":"sportarr"}]
                """
        };
        var client = new NzbGetClient(new HttpClient(rpc), NullLogger<NzbGetClient>.Instance);

        var status = await client.GetDownloadStatusAsync(new DownloadClient
        {
            Name = "Isolated NZBGet",
            Type = DownloadClientType.NzbGet,
            Host = "localhost",
            Port = 6789,
            Category = "sportarr"
        }, 3, "sportarr");

        status.Should().NotBeNull();
        status!.Status.Should().Be("completed");
        ReadVideoIntegrityFlag(status!).Should().Be(false,
            because: "only a FAILURE/HEALTH item with missing articles needs the decode check");
    }

    // Pre-change members only, like the tests above. The MoveStatus and
    // ScriptStatus JSON fields are unmapped on the old history model and
    // ignored there.
    private static async Task<DownloadClientStatus?> MissingNfoHistoryStatusAsync()
    {
        var rpc = new StatusRpc
        {
            History = """
                [{"NZBID":2,"Name":"NHL.2026.12.22.Toronto.Maple.Leafs.Vs.Detroit.Red.Wings.720p.WEB.H264-MISSINGNFO",
                  "Status":"FAILURE/HEALTH","DeleteStatus":"NONE","ParStatus":"NONE","UnpackStatus":"NONE",
                  "MoveStatus":"NONE","ScriptStatus":"NONE",
                  "DestDir":"/downloads/complete/MISSINGNFO","Category":"sportarr"}]
                """
        };
        var client = new NzbGetClient(new HttpClient(rpc), NullLogger<NzbGetClient>.Instance);

        return await client.GetDownloadStatusAsync(new DownloadClient
        {
            Name = "Isolated NZBGet",
            Type = DownloadClientType.NzbGet,
            Host = "localhost",
            Port = 6789,
            Category = "sportarr"
        }, 2, "sportarr");
    }

    // The flag does not exist on the pre-change DownloadClientStatus, so it
    // is read through reflection; on the old code the read returns null and
    // the assertions fail instead of the file failing to compile.
    private static bool? ReadVideoIntegrityFlag(DownloadClientStatus status) =>
        status.GetType().GetProperty("VideoIntegrityUnverified")?.GetValue(status) as bool?;

    private sealed class StatusRpc : HttpMessageHandler
    {
        public string History { get; init; } = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var method = json.RootElement.GetProperty("method").GetString();
            var payload = method == "listgroups" ? "[]" : History;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"result\":" + payload + "}", Encoding.UTF8, "application/json")
            };
        }
    }
}

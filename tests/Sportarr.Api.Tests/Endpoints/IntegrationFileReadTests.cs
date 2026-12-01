using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;
using Sportarr.Api.Tests.Services;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// The event reads of the integration API give one name for each codec and
/// language, and queue a probe for a file that has no stored values.
/// </summary>
public class IntegrationFileReadTests
{
    [Theory]
    [InlineData("/api/events/{0}")]
    [InlineData("/api/leagues/{1}/events")]
    [InlineData("/api/leagues/{1}/events?page=1&pageSize=50&showAll=true")]
    public async Task AnEventRead_GivesTheContractNames_AndQueuesAProbe(string route)
    {
        // The paged read runs in a transaction, which needs a relational store.
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true);
        var file = new EventFile
        {
            EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Main Card.mkv", Size = 4096,
            Codec = "x264", PartName = "Main Card", PartNumber = 3,
            Languages = new List<string> { "eng" }, Exists = true,
        };
        rig.Db.EventFiles.Add(file);
        await rig.Db.SaveChangesAsync();
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();

        var body = await client.GetFromJsonAsync<JsonElement>(string.Format(route, rig.Event.Id, rig.Event.LeagueId));

        var evt = body.ValueKind == JsonValueKind.Array ? body[0]
            : body.TryGetProperty("records", out var records) ? records[0] : body;
        var sent = evt.GetProperty("files")[0];
        sent.GetProperty("codec").GetString().Should().Be("H.264");
        sent.GetProperty("audioCodec").ValueKind.Should().Be(JsonValueKind.Null);
        sent.GetProperty("languages").EnumerateArray().Select(l => l.GetString()).Should().Equal("English");
        app.Services.GetRequiredService<MediaInfoBackfillService>().IsWaiting(file.Id)
            .Should().BeTrue("a file without an audio codec gets a background probe");
    }

    [Theory]
    [InlineData("/api/events/{0}")]
    [InlineData("/api/leagues/{1}/events")]
    [InlineData("/api/leagues/{1}/events?page=1&pageSize=50&showAll=true")]
    public async Task AMissingFile_IsListedOnlyWhenAsked_WithItsState(string route)
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true);
        var missingSince = new DateTime(2026, 11, 20, 8, 30, 0, DateTimeKind.Utc);
        rig.Db.EventFiles.AddRange(
            new EventFile
            {
                EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Prelims.mkv", Size = 10,
                PartName = "Prelims", PartNumber = 2, AudioCodec = "AAC", Exists = true,
            },
            new EventFile
            {
                EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Main Card.mkv", Size = 20,
                PartName = "Main Card", PartNumber = 3, AudioCodec = "AAC", Exists = false, MissingSince = missingSince,
            });
        await rig.Db.SaveChangesAsync();
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();
        var url = string.Format(route, rig.Event.Id, rig.Event.LeagueId);

        var plain = FilesOf(await client.GetFromJsonAsync<JsonElement>(url));
        var withMissing = FilesOf(await client.GetFromJsonAsync<JsonElement>(
            url + (url.Contains('?') ? "&" : "?") + "includeMissing=true"));

        plain.Select(f => f.GetProperty("partName").GetString()).Should().Equal("Prelims");
        plain[0].TryGetProperty("missingSince", out _).Should().BeFalse("a file on disk has no missing time");
        var gone = withMissing.Should().ContainSingle(f => f.GetProperty("partName").GetString() == "Main Card").Subject;
        gone.GetProperty("exists").GetBoolean().Should().BeFalse();
        gone.GetProperty("missingSince").GetDateTime().ToUniversalTime().Should().Be(missingSince);
        withMissing.Should().HaveCount(2);
    }

    // The file fields of a read without includeMissing, before that flag existed.
    private static readonly string[] FileFieldsBefore =
    {
        "id", "eventId", "filePath", "size", "quality", "qualityScore", "customFormatScore", "codec",
        "audioCodec", "source", "releaseGroup", "originalTitle", "releaseTitle", "languages", "indexerFlags",
        "partName", "partNumber", "added", "lastVerified", "exists", "isParked",
    };

    [Theory]
    [InlineData("/api/events/{0}")]
    [InlineData("/api/leagues/{1}/events")]
    [InlineData("/api/leagues/{1}/events?page=1&pageSize=50&showAll=true")]
    public async Task AReadWithoutTheFlag_SendsTheFilesAndFieldsOfBefore(string route)
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true);
        rig.Db.EventFiles.AddRange(
            new EventFile
            {
                EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Early Prelims.mkv", Size = 5,
                PartName = "Early Prelims", PartNumber = 1, AudioCodec = "AAC", Exists = false,
            },
            new EventFile
            {
                EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Prelims.mkv", Size = 10,
                PartName = "Prelims", PartNumber = 2, AudioCodec = "AAC", Exists = true,
            },
            new EventFile
            {
                EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Main Card.mkv", Size = 20,
                PartName = "Main Card", PartNumber = 3, AudioCodec = "AAC", Exists = false,
                MissingSince = new DateTime(2026, 11, 20, 8, 30, 0, DateTimeKind.Utc),
            });
        await rig.Db.SaveChangesAsync();
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();
        var url = string.Format(route, rig.Event.Id, rig.Event.LeagueId);

        var plain = EventOf(await client.GetFromJsonAsync<JsonElement>(url));
        var withMissing = EventOf(await client.GetFromJsonAsync<JsonElement>(
            url + (url.Contains('?') ? "&" : "?") + "includeMissing=true"));

        var files = plain.GetProperty("files").EnumerateArray().ToList();
        files.Select(f => f.GetProperty("partName").GetString()).Should().Equal("Prelims");
        files[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(FileFieldsBefore);
        files[0].GetProperty("exists").GetBoolean().Should().BeTrue();
        // The flag changes the file list only. hasFile and the part fields stay.
        WithoutFiles(withMissing).Should().Be(WithoutFiles(plain));
        // A record that an older version marked missing has no time until the next disk scan.
        var unstamped = withMissing.GetProperty("files").EnumerateArray()
            .Single(f => f.GetProperty("partName").GetString() == "Early Prelims");
        unstamped.GetProperty("exists").GetBoolean().Should().BeFalse();
        unstamped.TryGetProperty("missingSince", out _).Should().BeFalse();
    }

    private static JsonElement EventOf(JsonElement body) =>
        body.ValueKind == JsonValueKind.Array ? body[0]
            : body.TryGetProperty("records", out var records) ? records[0] : body;

    private static string WithoutFiles(JsonElement evt) => string.Join(",",
        evt.EnumerateObject().Where(p => p.Name != "files").Select(p => p.Name + "=" + p.Value.GetRawText()));

    private static List<JsonElement> FilesOf(JsonElement body) =>
        EventOf(body).GetProperty("files").EnumerateArray().ToList();

    private static async Task<WebApplication> HostAsync(PartIdentityIntegrationHarness rig)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(rig.Db);
        foreach (var type in new[] {
            typeof(ConfigService), typeof(NotificationService), typeof(FileNamingService), typeof(SportarrApiClient),
            typeof(EventQueryService), typeof(IMetadataWriterService), typeof(LibraryImportService), typeof(FileImportService),
            typeof(EventPartDetector), typeof(DownloadClientService), typeof(PackImportService), typeof(CustomFormatService) })
            builder.Services.AddSingleton(type, rig.Services.GetRequiredService(type));
        builder.Services.AddSingleton(_ => ActivatorUtilities.CreateInstance<FileRenameService>(rig.Services));
        builder.Services.AddSingleton(_ => ActivatorUtilities.CreateInstance<TaskService>(rig.Services));
        builder.Services.AddSingleton(_ => ActivatorUtilities.CreateInstance<LeagueMoveService>(rig.Services));
        builder.Services.AddSingleton(_ => new ImportMatchingService(rig.Db,
            rig.Services.GetRequiredService<MediaFileParser>(),
            rig.Services.GetRequiredService<SportsFileNameParser>(),
            rig.Services.GetRequiredService<EventPartDetector>(),
            rig.Services.GetRequiredService<ILogger<ImportMatchingService>>()));
        // The backfill is not started, so a queued file stays queued.
        builder.Services.AddSingleton<MediaInfoBackfillService>();
        // Sibling routes must resolve as services and must never run here.
        builder.Services.AddSingleton<EventStreamService>(_ => throw new InvalidOperationException("Unexpected event stream route"));
        builder.Services.AddSingleton<LeagueAddService>(_ => throw new InvalidOperationException("Unexpected league add route"));
        builder.Services.AddSingleton<LeagueEventSyncService>(_ => throw new InvalidOperationException("Unexpected league sync route"));
        builder.Services.AddSingleton<EventDvrService>(_ => throw new InvalidOperationException("Unexpected DVR route"));
        builder.Services.AddSingleton<SearchQueueService>(_ => throw new InvalidOperationException("Unexpected search queue route"));
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles);
        var app = builder.Build();
        app.MapLeagueEndpoints();
        app.MapEventEndpoints();
        await app.StartAsync();
        return app;
    }
}

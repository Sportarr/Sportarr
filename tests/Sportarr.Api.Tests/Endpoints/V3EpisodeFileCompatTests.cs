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
/// The compatibility file reads send what they sent before the missing-file
/// grace period and the codec names. Their clients know only that contract.
/// </summary>
public class V3EpisodeFileCompatTests
{
    private static readonly DateTime MissingSince = new(2026, 11, 20, 8, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("H.264")]
    [InlineData("HEVC")]
    [InlineData("MPEG-2")]
    [InlineData("x264")]
    [InlineData("x265")]
    [InlineData("AVC")]
    [InlineData("XviD")]
    [InlineData(null)]
    public async Task TheFileList_SendsTheStoredCodec_AndOnlyFilesOnDisk(string? codec)
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true);
        rig.Db.EventFiles.AddRange(
            new EventFile
            {
                EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Prelims.mkv", Size = 10,
                PartName = "Prelims", PartNumber = 2, Codec = codec, Exists = true,
            },
            new EventFile
            {
                EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Main Card.mkv", Size = 20,
                PartName = "Main Card", PartNumber = 3, Codec = "x264", Exists = false, MissingSince = MissingSince,
            });
        await rig.Db.SaveChangesAsync();
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();

        foreach (var query in new[] { "", "&includeMissing=true" })
        {
            var files = (await client.GetFromJsonAsync<JsonElement>(
                $"/api/v3/episodefile?seriesId={rig.Event.LeagueId}{query}")).EnumerateArray().ToList();

            files.Should().ContainSingle();
            files[0].GetProperty("path").GetString().Should().Be("/media/UFC 9999 - Prelims.mkv");
            files[0].GetProperty("mediaInfo").GetProperty("videoCodec").GetString()
                .Should().Be(codec ?? "", "the compatibility API sends the stored value as it did before");
        }
    }

    [Fact]
    public async Task AnEventWithOnlyAMissingFile_HasNoFile()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true);
        rig.Db.EventFiles.Add(new EventFile
        {
            EventId = rig.Event.Id, FilePath = "/media/UFC 9999 - Main Card.mkv", Size = 20,
            PartName = "Main Card", PartNumber = 3, Exists = false, MissingSince = MissingSince,
        });
        await rig.Db.SaveChangesAsync();
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();

        foreach (var query in new[] { "", "&includeMissing=true" })
        {
            var files = await client.GetFromJsonAsync<JsonElement>(
                $"/api/v3/episodefile?seriesId={rig.Event.LeagueId}{query}");
            files.GetArrayLength().Should().Be(0);

            var episode = (await client.GetFromJsonAsync<JsonElement>(
                $"/api/v3/episode?seriesId={rig.Event.LeagueId}{query}")).EnumerateArray()
                .Single(e => e.GetProperty("id").GetInt32() == rig.Event.Id);
            episode.GetProperty("hasFile").GetBoolean().Should().BeFalse();
            episode.GetProperty("episodeFileId").GetInt32().Should().Be(0);
        }
    }

    internal static async Task<WebApplication> HostAsync(PartIdentityIntegrationHarness rig)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(rig.Db);
        builder.Services.AddSingleton(rig.Services.GetRequiredService<ConfigService>());
        builder.Services.AddSingleton(rig.Services.GetRequiredService<IMetadataWriterService>());
        var app = builder.Build();
        app.MapSonarrEpisodeFileEndpoints();
        await app.StartAsync();
        return app;
    }
}

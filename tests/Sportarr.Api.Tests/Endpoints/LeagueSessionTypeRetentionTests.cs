using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;
using Sportarr.Api.Tests.Services;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// The per-type retention map must reject a value that is neither null nor a
/// JSON object of type name to days on both the PUT and POST routes, and must
/// round-trip through GET. Only the sessionTypeRetentionDays key is sent, so
/// the monitoring-related paths never run.
/// </summary>
public class LeagueSessionTypeRetentionTests
{
    [Fact]
    public async Task BadValues_AreRejected_AndAValidMapRoundTrips()
    {
        await using var rig = await CreateRigAsync();
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();
        var league = await rig.Db.Leagues.SingleAsync();

        foreach (var value in new object[] { 14, true, new[] { 1 }, "not json" })
        {
            var rejected = await client.PutAsJsonAsync($"/api/leagues/{league.Id}",
                new { sessionTypeRetentionDays = value });
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        var negative = await client.PutAsJsonAsync($"/api/leagues/{league.Id}",
            new { sessionTypeRetentionDays = "{\"Race\":-1}" });
        negative.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var post = await client.PostAsJsonAsync("/api/leagues",
            new { name = "Formula E", sport = "Motorsport", externalId = "f1-retention-test", sessionTypeRetentionDays = "not json" });
        post.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var valid = await client.PutAsJsonAsync($"/api/leagues/{league.Id}",
            new { sessionTypeRetentionDays = "{\"Qualifying\":14}" });
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        rig.Db.ChangeTracker.Clear();
        GetSessionTypeRetentionDays(await rig.Db.Leagues.SingleAsync()).Should().Be("{\"Qualifying\":14}");
        var fetched = await client.GetFromJsonAsync<JsonElement>($"/api/leagues/{league.Id}");
        fetched.GetProperty("sessionTypeRetentionDays").GetString().Should().Be("{\"Qualifying\":14}");
    }

    // The map property does not exist on the pre-fix league, so it is read
    // through reflection and the saved value is only asserted when present.
    private static string? GetSessionTypeRetentionDays(object league) =>
        league.GetType().GetProperty("SessionTypeRetentionDays")?.GetValue(league) as string;

    private static async Task<PartIdentityIntegrationHarness> CreateRigAsync()
    {
        var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true, multipart: false,
            title: "Monaco Grand Prix - Qualifying", sport: "Motorsport", leagueName: "Formula 1");
        return rig;
    }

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
        builder.Services.AddSingleton(_ => new LeagueAddService(
            rig.Db,
            ActivatorUtilities.CreateInstance<TaskService>(rig.Services),
            rig.Services.GetRequiredService<SportarrApiClient>(),
            rig.Services.GetRequiredService<NotificationService>(),
            NullLogger<LeagueAddService>.Instance));
        builder.Services.AddSingleton(_ => ActivatorUtilities.CreateInstance<LeagueMoveService>(rig.Services));
        builder.Services.AddSingleton(_ => new ImportMatchingService(rig.Db,
            rig.Services.GetRequiredService<MediaFileParser>(),
            rig.Services.GetRequiredService<SportsFileNameParser>(),
            rig.Services.GetRequiredService<EventPartDetector>(),
            NullLogger<ImportMatchingService>.Instance));
        // Sibling routes must resolve as services and must never run here.
        builder.Services.AddSingleton<EventStreamService>(_ => throw new InvalidOperationException("Unexpected event stream route"));
        builder.Services.AddSingleton<LeagueEventSyncService>(_ => throw new InvalidOperationException("Unexpected league sync route"));
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles);
        var app = builder.Build();
        app.MapLeagueEndpoints();
        await app.StartAsync();
        return app;
    }
}

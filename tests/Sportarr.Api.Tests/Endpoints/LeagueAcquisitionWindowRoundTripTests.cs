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
/// The per-league automatic acquisition windows round-trip through
/// GET /api/leagues/{id}. The edit modal restores its switches and ages
/// from this response, and a field the GET omits is re-saved as the
/// default on the next save, which would lose the stored window.
/// </summary>
public class LeagueAcquisitionWindowRoundTripTests
{
    [Fact]
    public async Task TheAutomaticAcquisitionFieldsRoundTripThroughGet()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true, multipart: false,
            title: "Monaco Grand Prix", sport: "Motorsport", leagueName: "Formula 1");
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();
        var league = await rig.Db.Leagues.SingleAsync();

        var put = await client.PutAsJsonAsync($"/api/leagues/{league.Id}", new
        {
            automaticMissingEnabled = false,
            automaticMissingMaxAgeDays = 14,
            automaticUpgradeEnabled = true,
            automaticUpgradeMaxAgeDays = 7,
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        rig.Db.ChangeTracker.Clear();

        var saved = await rig.Db.Leagues.SingleAsync();
        saved.AutomaticMissingEnabled.Should().BeFalse();
        saved.AutomaticMissingMaxAgeDays.Should().Be(14);
        saved.AutomaticUpgradeEnabled.Should().BeTrue();
        saved.AutomaticUpgradeMaxAgeDays.Should().Be(7);

        var fetched = await client.GetFromJsonAsync<JsonElement>($"/api/leagues/{league.Id}");
        fetched.GetProperty("automaticMissingEnabled").GetBoolean().Should().BeFalse();
        fetched.GetProperty("automaticMissingMaxAgeDays").GetInt32().Should().Be(14);
        fetched.GetProperty("automaticUpgradeEnabled").GetBoolean().Should().BeTrue();
        fetched.GetProperty("automaticUpgradeMaxAgeDays").GetInt32().Should().Be(7);
    }

    private static async Task<WebApplication> HostAsync(PartIdentityIntegrationHarness rig)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(rig.Db);
        foreach (var type in new[]
        {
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

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FluentAssertions;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// The list behind the two missing-file health notices. With the missing
/// flag, the route lists the file records behind the MissingFilesOnDisk
/// warning, newest stamp first, so the warning names the files it counts.
/// Without the flag, the response stays the events behind the
/// OrphanedEvents notice. Issue #497: a deleted file raised the warning
/// while the list said no orphaned events found.
/// </summary>
public sealed class SystemHealthOrphanedEventsTests : IAsyncLifetime
{
    private const string PartOnePath = "/data/library/Hull City/hull-everton-part1.mkv";
    private const string PartTwoPath = "/data/library/Hull City/hull-everton-part2.mkv";

    private readonly string _dbName = "orphaned-events-" + Guid.NewGuid();
    private readonly DateTime _olderStamp = DateTime.UtcNow.AddDays(-5);
    private readonly DateTime _newerStamp = DateTime.UtcNow.AddDays(-1);

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private int _eventAId;
    private int _eventBId;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<SportarrDbContext>(options =>
            options.UseInMemoryDatabase(_dbName));
        builder.Services.AddSingleton<ConfigService>();
        // The health route is in the same group but is not under test. Its
        // service has no cheap real instance, so the factory throws.
        builder.Services.AddSingleton<HealthCheckService>(_ =>
            throw new InvalidOperationException("Unexpected health route"));
        _app = builder.Build();
        _app.MapSystemStatusEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var league = new League { Name = "EFL Championship", Sport = "Soccer" };
        db.Leagues.Add(league);

        // The event the warning counts: its file records are stamped
        // missing, but its own file path is not empty, so the plain
        // orphaned-events list never showed it.
        var eventA = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            HasFile = true,
            FilePath = PartOnePath,
            League = league,
            EventDate = DateTime.UtcNow.AddDays(-3),
        };
        var eventB = new Event
        {
            Title = "Everton vs Liverpool",
            Sport = "Soccer",
            HasFile = true,
            FilePath = "",
            League = league,
            EventDate = DateTime.UtcNow.AddDays(-2),
        };
        db.Events.AddRange(eventA, eventB);
        await db.SaveChangesAsync();
        _eventAId = eventA.Id;
        _eventBId = eventB.Id;

        db.EventFiles.AddRange(
            new EventFile
            {
                EventId = eventA.Id,
                FilePath = PartOnePath,
                Exists = false,
                MissingSince = _olderStamp,
            },
            new EventFile
            {
                EventId = eventA.Id,
                FilePath = PartTwoPath,
                Exists = false,
                MissingSince = _newerStamp,
            });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task TheMissingFlagListsTheFileRecordsBehindTheWarning()
    {
        using var response = await _client.GetAsync("/api/system/health/orphaned-events?missing=true");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var rows = body.EnumerateArray().ToList();
        rows.Should().HaveCount(2, "both stamped records are gone from disk");

        rows[0].GetProperty("filePath").GetString().Should().Be(PartTwoPath, "the newest stamp comes first");
        rows[0].GetProperty("missingSince").GetDateTime().Should().BeCloseTo(_newerStamp, TimeSpan.FromSeconds(30));
        rows[1].GetProperty("missingSince").GetDateTime().Should().BeCloseTo(_olderStamp, TimeSpan.FromSeconds(30));

        var row = rows[0];
        row.GetProperty("fileId").GetInt32().Should().BeGreaterThan(0);
        row.GetProperty("eventId").GetInt32().Should().Be(_eventAId);
        row.GetProperty("title").GetString().Should().Be("Hull City vs Everton");
        row.GetProperty("eventDate").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("leagueId").GetInt32().Should().BeGreaterThan(0);
        row.GetProperty("league").GetString().Should().Be("EFL Championship");
    }

    [Fact]
    public async Task WithoutTheFlagTheResponseStaysTheEventsList()
    {
        using var response = await _client.GetAsync("/api/system/health/orphaned-events");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var rows = body.EnumerateArray().ToList();

        var orphaned = rows.Should()
            .ContainSingle(r => r.GetProperty("title").GetString() == "Everton vs Liverpool").Subject;
        orphaned.GetProperty("id").GetInt32().Should().Be(_eventBId);
        orphaned.GetProperty("fileRecordCount").GetInt32().Should().Be(0);
        rows.Should().NotContain(r => r.GetProperty("title").GetString() == "Hull City vs Everton",
            "the warning's event has a file path, so the events list does not show it");
    }
}

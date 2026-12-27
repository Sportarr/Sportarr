using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;
using Sportarr.Api.Startup;
using Sportarr.Api.Tests.SearchValidation;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// The v3 routes that sync tools and dashboards read and write.
/// </summary>
[Collection(IndexerStatusFixtureCollection.Name)]
public class V3SyncRoutesTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sportarr-v3-" + Guid.NewGuid().ToString("N"));
    private readonly CapturedLogs _logs = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Configuration["Sportarr:DataPath"] = _directory;
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(_logs);
        // A rule for this provider alone. The level from the settings file would hide the debug lines.
        builder.Logging.AddFilter<CapturedLogs>(_ => true);
        builder.Services.AddSportarrBackgroundServices();
        // The hosted loops are not part of these tests.
        foreach (var hosted in builder.Services.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            && (d.ImplementationType?.Namespace?.StartsWith("Sportarr") == true || d.ImplementationFactory != null)).ToList())
            builder.Services.Remove(hosted);
        builder.Services.AddDbContext<SportarrDbContext>(options =>
            options.UseSqlite("Data Source=" + Path.Combine(_directory, "test.db") + ";Pooling=False"));
        builder.Services.AddSingleton<ConfigService>();
        builder.Services.AddScoped<FileNamingService>();
        builder.Services.AddSingleton<SearchQueueService>();
        builder.Services.AddSingleton<CustomFormatMatchCache>();
        builder.Services.AddMemoryCache();
        // The import list tests save disabled lists, so no route here calls a method of it.
        builder.Services.AddSingleton(_ => (ImportListService)RuntimeHelpers.GetUninitializedObject(typeof(ImportListService)));
        // Unused routes in these groups still need their service types registered.
        builder.Services.AddHttpClient<SportarrApiClient>();
        builder.Services.AddHttpClient<NotificationService>();
        builder.Services.AddScoped<LeagueAddService>();
        builder.Services.AddSingleton<IMetadataWriterService>(_ => null!);
        builder.Services.AddSingleton(_ => (FileImportService)RuntimeHelpers.GetUninitializedObject(typeof(FileImportService)));
        builder.Services.AddSingleton(_ => (LibraryImportService)RuntimeHelpers.GetUninitializedObject(typeof(LibraryImportService)));
        _app = builder.Build();
        _app.MapSonarrConfigEndpoints();
        _app.MapSonarrNamingEndpoints();
        _app.MapSonarrLanguageEndpoints();
        _app.MapTagsManagementEndpoints();
        _app.MapSonarrCommandEndpoints();
        _app.MapSonarrSeriesEndpoints();
        await WithDbAsync(db => db.Database.EnsureCreatedAsync());
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        // The search queue is static. Searches left in it delay other tests.
        await _app.Services.GetRequiredService<SearchQueueService>().ClearPendingSearchesAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_directory, true); }
        catch (IOException) { /* A background search can still hold the database. */ }
    }

    private async Task<T> WithDbAsync<T>(Func<SportarrDbContext, Task<T>> action)
    {
        using var scope = _app.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<SportarrDbContext>());
    }

    private async Task<JsonNode> GetAsync(string url)
    {
        var response = await _client.GetAsync(url);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!;
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(HttpMethod method, string url, JsonNode body)
    {
        var response = await _client.SendAsync(new HttpRequestMessage(method, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        });
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text));
    }

    // Sends text that is not valid JSON, which a JsonNode cannot hold.
    private async Task<HttpStatusCode> SendTextAsync(HttpMethod method, string url, string text)
    {
        var response = await _client.SendAsync(new HttpRequestMessage(method, url)
        {
            Content = new StringContent(text, Encoding.UTF8, "application/json")
        });
        return response.StatusCode;
    }

    // The search queue is shared by the whole process and joins searches by event id.
    private static int _nextEventId = 5_000_000;

    private static int NextEventId() => Interlocked.Increment(ref _nextEventId);

    private async Task<(int League, int Past, int Future)> AddLeagueAsync(string sport = "Motorsport", DateTime? pastDate = null)
    {
        return await WithDbAsync(async db =>
        {
            var league = new League { Name = "Formula 1", Sport = sport, Monitored = true };
            db.Leagues.Add(league);
            await db.SaveChangesAsync();
            var past = new Event
            {
                Id = NextEventId(), Title = "Past Grand Prix", Sport = sport, LeagueId = league.Id, Monitored = true,
                EventDate = pastDate ?? DateTime.UtcNow.AddDays(-2), SeasonNumber = 2026, EpisodeNumber = 1
            };
            var future = new Event
            {
                Id = NextEventId(), Title = "Next Grand Prix", Sport = sport, LeagueId = league.Id, Monitored = true,
                EventDate = DateTime.UtcNow.AddDays(3), SeasonNumber = 2026, EpisodeNumber = 2
            };
            db.Events.AddRange(past, future);
            await db.SaveChangesAsync();
            return (league.Id, past.Id, future.Id);
        });
    }

    // ----- Quality profiles -----

    [Fact]
    public async Task ProfileScoresSurviveAReadChangeWriteCycle()
    {
        var profile = (await GetAsync("/api/v3/qualityprofile")).AsArray()[0]!;
        var id = (int)profile["id"]!;
        var formats = profile["formatItems"]!.AsArray();
        formats.Should().NotBeEmpty("every custom format is listed, scored or not");
        var formatId = (int)formats[0]!["format"]!;
        formats[0]!["score"] = 1234;
        profile["minFormatScore"] = 10;
        profile["cutoffFormatScore"] = 5000;

        var (status, body) = await SendAsync(HttpMethod.Put, $"/api/v3/qualityprofile/{id}", profile.DeepClone());
        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());

        var saved = await GetAsync($"/api/v3/qualityprofile/{id}");
        saved["formatItems"]!.AsArray().Single(f => (int)f!["format"]! == formatId)!["score"]!.GetValue<int>().Should().Be(1234);
        ((int)saved["minFormatScore"]!).Should().Be(10);
        ((int)saved["cutoffFormatScore"]!).Should().Be(5000);

        var stored = await WithDbAsync(db => db.QualityProfiles.AsNoTracking().SingleAsync(p => p.Id == id));
        stored.FormatItems.Single(f => f.FormatId == formatId).Score.Should().Be(1234);
        stored.IsCustomized.Should().BeTrue();
    }

    [Fact]
    public async Task AnUnchangedProfileWriteKeepsQualitiesCutoffAndOrder()
    {
        foreach (var profile in (await GetAsync("/api/v3/qualityprofile")).AsArray())
        {
            var id = (int)profile!["id"]!;
            var before = await WithDbAsync(db => db.QualityProfiles.AsNoTracking().SingleAsync(p => p.Id == id));

            var (status, body) = await SendAsync(HttpMethod.Put, $"/api/v3/qualityprofile/{id}", profile.DeepClone());
            status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());

            var after = await WithDbAsync(db => db.QualityProfiles.AsNoTracking().SingleAsync(p => p.Id == id));
            after.Items.Select(i => (i.Name, i.Allowed)).Should().Equal(before.Items.Select(i => (i.Name, i.Allowed)));
            after.UpgradesAllowed.Should().Be(before.UpgradesAllowed);
            // The wire has no empty score. A missing one is sent as 0 and comes back as 0.
            after.MinFormatScore.Should().Be(before.MinFormatScore ?? 0);
            after.CutoffFormatScore.Should().Be(before.CutoffFormatScore ?? 0);
            (await GetAsync($"/api/v3/qualityprofile/{id}")).ToJsonString().Should().Be(profile.ToJsonString());
        }
    }

    [Fact]
    public async Task ASchemaCanBeFilledInAndCreated()
    {
        var schema = await GetAsync("/api/v3/qualityprofile/schema");
        schema["name"] = "From a sync tool";
        var item = schema["items"]!.AsArray().First(i => i!["quality"]?["name"]?.GetValue<string>() is { } n && n.Contains("1080p"))!;
        item["allowed"] = true;
        schema["cutoff"] = (int)item["quality"]!["id"]!;

        var (status, body) = await SendAsync(HttpMethod.Post, "/api/v3/qualityprofile", schema.DeepClone());

        ((int)status).Should().BeInRange(200, 201, body?.ToJsonString());
        var id = (int)body!["id"]!;
        var stored = await WithDbAsync(db => db.QualityProfiles.AsNoTracking().SingleAsync(p => p.Id == id));
        stored.Name.Should().Be("From a sync tool");
        stored.Items.Count(i => i.Allowed).Should().Be(1);
    }

    [Fact]
    public async Task AProfileWithNoAllowedQualityIsRefused()
    {
        var profile = (await GetAsync("/api/v3/qualityprofile")).AsArray()[0]!;
        foreach (var item in profile["items"]!.AsArray()) item!["allowed"] = false;

        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/v3/qualityprofile/{profile["id"]}", profile.DeepClone());

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LanguagesAreListedForProfileSync()
    {
        var languages = (await GetAsync("/api/v3/language")).AsArray();

        languages.Select(l => (int)l!["id"]!).Should().OnlyHaveUniqueItems();
        ((string)languages.Single(l => (int)l!["id"]! == 4)!["nameLower"]!).Should().Be("german");
        ((string)(await GetAsync("/api/v3/language/-2"))["name"]!).Should().Be("Original");
        (await _client.GetAsync("/api/v3/language/999")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TheSchemaListsQualitiesFromWorstToBest()
    {
        var names = (await GetAsync("/api/v3/qualityprofile/schema"))["items"]!.AsArray()
            .Select(i => (string)i!["quality"]!["name"]!).ToList();

        names.IndexOf("WEBRip-480p").Should().BeLessThan(names.IndexOf("HDTV-1080p"));
        names.IndexOf("Bluray-576p").Should().BeLessThan(names.IndexOf("HDTV-720p"));
        names.IndexOf("WEBDL-1080p").Should().BeLessThan(names.IndexOf("Bluray-1080p"));
        names.IndexOf("Bluray-1080p").Should().BeLessThan(names.IndexOf("Bluray-2160p"));
    }

    [Fact]
    public async Task AZeroMinimumScoreTurnsTheLimitOn()
    {
        var id = await WithDbAsync(async db =>
        {
            var stored = await db.QualityProfiles.OrderBy(p => p.Id).FirstAsync();
            stored.MinFormatScore = null;
            await db.SaveChangesAsync();
            return stored.Id;
        });

        await SendAsync(HttpMethod.Put, $"/api/v3/qualityprofile/{id}", new JsonObject { ["minFormatScore"] = 0 });

        (await WithDbAsync(db => db.QualityProfiles.AsNoTracking().SingleAsync(p => p.Id == id))).MinFormatScore.Should().Be(0);
    }

    [Fact]
    public async Task ACutoffFollowsTheIdTheClientSent()
    {
        // The id is not ours, so the name decides the quality.
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/v3/qualityprofile", JsonNode.Parse("""
            {"name":"Foreign ids","cutoff":3,"items":[
              {"quality":{"id":5,"name":"WEBDL-720p"},"allowed":true},
              {"quality":{"id":3,"name":"WEBDL-1080p"},"allowed":true}]}
            """)!);

        ((int)status).Should().BeInRange(200, 201, body?.ToJsonString());
        ((int)body!["cutoff"]!).Should().Be(15);
    }

    // ----- Naming -----

    [Fact]
    public async Task NamingReadAndWriteKeepBothStoresInStep()
    {
        var naming = await GetAsync("/api/v3/config/naming");
        ((int)naming["id"]!).Should().Be(1);
        var rename = !(bool)naming["renameEpisodes"]!;
        naming["renameEpisodes"] = rename;
        naming["standardEpisodeFormat"] = "{Series} - {Event Title}{Part}";

        var (status, body) = await SendAsync(HttpMethod.Put, "/api/v3/config/naming/1", naming.DeepClone());

        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());
        var saved = await GetAsync("/api/v3/config/naming");
        ((bool)saved["renameEpisodes"]!).Should().Be(rename);
        ((string)saved["standardEpisodeFormat"]!).Should().Be("{Series} - {Event Title}{Part}");
        var settings = await WithDbAsync(db => db.MediaManagementSettings.AsNoTracking().SingleAsync());
        settings.RenameEvents.Should().Be(rename);
        (await _app.Services.GetRequiredService<ConfigService>().GetConfigAsync()).RenameEvents.Should().Be(rename);
    }

    [Theory]
    [InlineData("{Series Title} - S{season:00}E{episode:00} - {Episode Title}")]
    [InlineData("{Series}/{Event Title}{Part}")]
    [InlineData("{Series} - {Event Title}")]
    [InlineData("{Series}")]
    [InlineData("plain text")]
    [InlineData("")]
    public async Task ANamingFormatThatCannotWorkKeepsTheStoredOne(string format)
    {
        var before = await GetAsync("/api/v3/config/naming");
        var change = before.DeepClone();
        change["standardEpisodeFormat"] = format;

        var (status, body) = await SendAsync(HttpMethod.Put, "/api/v3/config/naming", change);

        status.Should().Be(HttpStatusCode.OK);
        ((string)body!["standardEpisodeFormat"]!).Should().Be((string)before["standardEpisodeFormat"]!);
    }

    // ----- Notifications and tags -----

    [Fact]
    public async Task TheGrabTriggerIsKept()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/v3/notification", JsonNode.Parse("""
            {"name":"Hook","implementation":"Webhook","onGrab":true,"onDownload":true,
             "fields":[{"name":"webhook","value":"https://example.test/hook"}]}
            """)!);
        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());

        var saved = await GetAsync($"/api/v3/notification/{body!["id"]}");
        ((bool)saved["onGrab"]!).Should().BeTrue();
        ((bool)saved["supportsOnGrab"]!).Should().BeTrue();
    }

    [Theory]
    [InlineData("/api/v3/tag")]
    [InlineData("/api/tag")]
    public async Task RenamingATagToATakenNameIsABadRequest(string route)
    {
        var ids = await WithDbAsync(async db =>
        {
            var one = new Tag { Label = "one" };
            var two = new Tag { Label = "two" };
            db.Tags.AddRange(one, two);
            await db.SaveChangesAsync();
            return (one.Id, Two: two.Id);
        });

        var (taken, _) = await SendAsync(HttpMethod.Put, $"{route}/{ids.Two}", new JsonObject { ["id"] = ids.Two, ["label"] = "ONE" });
        var (same, _) = await SendAsync(HttpMethod.Put, $"{route}/{ids.Two}", new JsonObject { ["id"] = ids.Two, ["label"] = "two" });

        taken.Should().Be(HttpStatusCode.BadRequest);
        same.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task APartialNotificationWriteKeepsTheAddressAndTriggers()
    {
        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/notification", JsonNode.Parse("""
            {"name":"Hook","implementation":"Webhook","onGrab":true,
             "fields":[{"name":"webhook","value":"https://example.test/hook"}]}
            """)!);
        var id = (int)created!["id"]!;

        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}", new JsonObject { ["name"] = "Renamed" });

        status.Should().Be(HttpStatusCode.OK);
        var stored = await WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id));
        stored.Name.Should().Be("Renamed");
        stored.Implementation.Should().Be("Webhook");
        stored.ConfigJson.Should().Contain("https://example.test/hook");
        ((bool)(await GetAsync($"/api/v3/notification/{id}"))["onGrab"]!).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("webhook")]
    public async Task ANotificationWriteWithAnOddImplementationKeepsTheConfig(string? implementation)
    {
        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/notification", JsonNode.Parse("""
            {"name":"Hook","implementation":"Webhook","onGrab":true,"tags":[7],
             "fields":[{"name":"webhook","value":"https://example.test/hook"}]}
            """)!);
        var id = (int)created!["id"]!;

        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}",
            new JsonObject { ["name"] = null, ["implementation"] = implementation });

        status.Should().Be(HttpStatusCode.OK);
        var stored = await WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id));
        stored.Name.Should().Be("Hook");
        stored.Implementation.Should().Be("Webhook");
        stored.Tags.Should().Equal(7);
        stored.ConfigJson.Should().Contain("https://example.test/hook").And.Contain("onGrab");
    }

    [Fact]
    public async Task ANotificationWithDamagedConfigCanBeRepaired()
    {
        var id = await WithDbAsync(async db =>
        {
            var row = new Notification { Name = "Hook", Implementation = "Webhook", ConfigJson = "{broken" };
            db.Notifications.Add(row);
            await db.SaveChangesAsync();
            return row.Id;
        });

        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}", new JsonObject { ["onGrab"] = true });

        status.Should().Be(HttpStatusCode.OK);
        ((bool)(await GetAsync($"/api/v3/notification/{id}"))["onGrab"]!).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task ATagWithoutALabelIsABadRequest(string? label)
    {
        var (status, _) = await SendAsync(HttpMethod.Post, "/api/tag", new JsonObject { ["label"] = label });

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("SeriesSearch")]
    [InlineData("MissingEpisodeSearch")]
    public async Task ALeagueSearchSkipsUnmonitoredEventsAndEventsWithAFile(string command)
    {
        var ids = await AddLeagueAsync();
        await WithDbAsync(db =>
        {
            db.Events.AddRange(
                new Event
                {
                    Id = NextEventId(), Title = "Has a file", Sport = "Motorsport", LeagueId = ids.League, Monitored = true,
                    HasFile = true, EventDate = DateTime.UtcNow.AddDays(-5), SeasonNumber = 2026, EpisodeNumber = 3
                },
                new Event
                {
                    Id = NextEventId(), Title = "Not monitored", Sport = "Motorsport", LeagueId = ids.League, Monitored = false,
                    EventDate = DateTime.UtcNow.AddDays(-6), SeasonNumber = 2026, EpisodeNumber = 4
                });
            return db.SaveChangesAsync();
        });

        await CommandAsync($$"""{"name":"{{command}}","seriesId":{{ids.League}}}""");

        (await TasksAsync()).Should().ContainSingle().Which.Name.Should().Contain("Past Grand Prix");
    }

    [Fact]
    public async Task SentNotificationFieldsReplaceTheStoredAddress()
    {
        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/notification", JsonNode.Parse("""
            {"name":"Hook","implementation":"webhook","onGrab":true,
             "fields":[{"name":"webhook","value":"https://old.test/hook"}]}
            """)!);
        var id = (int)created!["id"]!;
        ((string)created["implementation"]!).Should().Be("Webhook", "delivery compares the name with case");

        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}", JsonNode.Parse("""
            {"fields":[{"name":"url","value":"https://new.test/hook"}]}
            """)!);

        status.Should().Be(HttpStatusCode.OK);
        var stored = await WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id));
        stored.ConfigJson.Should().Contain("https://new.test/hook").And.NotContain("https://old.test/hook");
        ((bool)(await GetAsync($"/api/v3/notification/{id}"))["onGrab"]!).Should().BeTrue();
    }

    [Fact]
    public async Task AWronglyCasedImplementationIsRepairedByAWrite()
    {
        var id = await AddNotificationAsync("webhook", "{\"webhook\":\"https://example.test/hook\"}");

        await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}", new JsonObject { ["implementation"] = "Webhook" });

        var stored = await WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id));
        stored.Implementation.Should().Be("Webhook");
        stored.ConfigJson.Should().Contain("https://example.test/hook");
    }

    [Theory]
    [InlineData(" spaced", "spaced")]
    [InlineData("\u00c9lan", "\u00e9lan")]
    public async Task ALabelThatMatchesAStoredOneIsNotAddedTwice(string stored, string sent)
    {
        var id = await WithDbAsync(async db =>
        {
            var tag = new Tag { Label = stored };
            db.Tags.Add(tag);
            await db.SaveChangesAsync();
            return tag.Id;
        });

        var (native, _) = await SendAsync(HttpMethod.Post, "/api/tag", new JsonObject { ["label"] = sent });
        var (v3, body) = await SendAsync(HttpMethod.Post, "/api/v3/tag", new JsonObject { ["label"] = sent });

        native.Should().Be(HttpStatusCode.BadRequest);
        v3.Should().Be(HttpStatusCode.OK);
        ((int)body!["id"]!).Should().Be(id);
    }

    [Fact]
    public async Task ATagColorCanChangeWhenAnotherLabelIsNearlyTheSame()
    {
        var id = await WithDbAsync(async db =>
        {
            var tag = new Tag { Label = " foo" };
            db.Tags.AddRange(new Tag { Label = "foo" }, tag);
            await db.SaveChangesAsync();
            return tag.Id;
        });

        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/tag/{id}", new JsonObject { ["label"] = " foo", ["color"] = "#123456" });

        status.Should().Be(HttpStatusCode.OK);
        (await WithDbAsync(db => db.Tags.AsNoTracking().SingleAsync(t => t.Id == id))).Color.Should().Be("#123456");

        var (unchanged, _) = await SendAsync(HttpMethod.Put, $"/api/v3/tag/{id}", new JsonObject { ["label"] = " foo" });
        unchanged.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ANullTagColorKeepsAUsableColor()
    {
        var (created, body) = await SendAsync(HttpMethod.Post, "/api/tag", JsonNode.Parse("{\"label\":\"plain\",\"color\":null}")!);
        await SendAsync(HttpMethod.Put, $"/api/tag/{body!["id"]}", new JsonObject { ["label"] = "plain", ["color"] = "#123456" });
        var (updated, after) = await SendAsync(HttpMethod.Put, $"/api/tag/{body!["id"]}", JsonNode.Parse("{\"label\":\"plain\",\"color\":null}")!);

        created.Should().Be(HttpStatusCode.Created);
        ((string)body["color"]!).Should().NotBeNullOrEmpty();
        updated.Should().Be(HttpStatusCode.OK);
        ((string)after!["color"]!).Should().Be("#123456");
    }

    [Fact]
    public async Task ARenameKeepsTheSettingsOfASpacedImplementation()
    {
        var id = await AddNotificationAsync("webhook ", "{\"webhook\":\"https://example.test/hook\"}");

        await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}", new JsonObject { ["name"] = "Renamed" });

        var stored = await WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id));
        stored.Implementation.Should().Be("Webhook");
        stored.ConfigJson.Should().Contain("https://example.test/hook");
    }

    [Fact]
    public async Task ANewImplementationKeepsTheTriggersButNotTheOldSettings()
    {
        var id = await AddNotificationAsync("Webhook", "{\"url\":\"https://old.test/hook\",\"onRecordingFailed\":true}");

        await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}", JsonNode.Parse("""
            {"implementation":"Discord","fields":[{"name":"webhook","value":"https://new.test/hook"}]}
            """)!);

        var stored = await WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id));
        stored.Implementation.Should().Be("Discord");
        stored.ConfigJson.Should().Contain("onRecordingFailed").And.Contain("https://new.test/hook").And.NotContain("https://old.test/hook");
    }

    private Task<int> AddNotificationAsync(string implementation, string configJson) => WithDbAsync(async db =>
    {
        var row = new Notification { Name = "Hook", Implementation = implementation, ConfigJson = configJson };
        db.Notifications.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    });

    [Fact]
    public async Task ATagWithOuterSpacesCannotBeAddedTwice()
    {
        var (first, body) = await SendAsync(HttpMethod.Post, "/api/tag", new JsonObject { ["label"] = " spaced" });
        var (second, _) = await SendAsync(HttpMethod.Post, "/api/tag", new JsonObject { ["label"] = " spaced" });

        first.Should().Be(HttpStatusCode.Created);
        ((string)body!["label"]!).Should().Be("spaced");
        second.Should().Be(HttpStatusCode.BadRequest);
    }

    // ----- Import lists -----

    // The lists are saved disabled, so no write here starts a sync.
    private static JsonObject V3ImportList(string implementation, string? apiKey) => new()
    {
        ["name"] = "Fixture",
        ["enableAutomaticAdd"] = false,
        ["implementation"] = implementation,
        ["qualityProfileId"] = 1,
        ["rootFolderPath"] = "/data",
        ["tags"] = new JsonArray(),
        ["fields"] = new JsonArray(
            new JsonObject { ["name"] = "url", ["value"] = "https://example.invalid/feed" },
            new JsonObject { ["name"] = "apiKey", ["value"] = apiKey }),
    };

    [Theory]
    [InlineData("SportarrCustomApiList", "the-key")]
    [InlineData("SportarrRssList", null)]
    [InlineData("SportarrCalendarList", null)]
    [InlineData("SportarrList", null)]
    public async Task AnImportListKeepsItsKeyOnlyAsACustomApiList(string implementation, string? stored)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/v3/importlist", V3ImportList(implementation, "the-key"));

        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());
        var id = (int)body!["id"]!;
        (await WithDbAsync(db => db.ImportLists.AsNoTracking().SingleAsync(l => l.Id == id))).ApiKey.Should().Be(stored);
    }

    [Fact]
    public async Task AnImportListKeepsItsKeyOnAReadChangeWriteCycle()
    {
        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/importlist", V3ImportList("SportarrCustomApiList", "the-key"));
        var id = (int)created!["id"]!;
        var read = await GetAsync($"/api/v3/importlist/{id}");
        read["name"] = "Renamed";

        var (status, body) = await SendAsync(HttpMethod.Put, $"/api/v3/importlist/{id}", read.DeepClone());

        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());
        var stored = await WithDbAsync(db => db.ImportLists.AsNoTracking().SingleAsync(l => l.Id == id));
        stored.Name.Should().Be("Renamed");
        stored.ApiKey.Should().Be("the-key");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankImportListKeyIsStoredAsNoKey(string sent)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/v3/importlist", V3ImportList("SportarrCustomApiList", sent));

        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());
        var id = (int)body!["id"]!;
        (await WithDbAsync(db => db.ImportLists.AsNoTracking().SingleAsync(l => l.Id == id))).ApiKey.Should().BeNull();
    }

    [Fact]
    public async Task AnImportListLosesItsKeyWhenAWriteChangesItsType()
    {
        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/importlist", V3ImportList("SportarrCustomApiList", "the-key"));
        var id = (int)created!["id"]!;

        // The key is sent again, as a tool that edits one field would do.
        var (status, body) = await SendAsync(HttpMethod.Put, $"/api/v3/importlist/{id}", V3ImportList("SportarrRssList", "the-key"));

        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());
        var stored = await WithDbAsync(db => db.ImportLists.AsNoTracking().SingleAsync(l => l.Id == id));
        stored.ListType.Should().Be(ImportListType.RSS);
        stored.ApiKey.Should().BeNull();
        body!.ToJsonString().Should().NotContain("the-key");
    }

    [Fact]
    public async Task ASportarrListKeepsItsTypeOnAReadChangeWriteCycle()
    {
        var id = await WithDbAsync(async db =>
        {
            var list = new ImportList
            {
                Name = "From sportarr.net", Enabled = false, ListType = ImportListType.SportarrList,
                Url = "https://sportarr.net/lists/fixture", QualityProfileId = 1, RootFolderPath = "/data",
            };
            db.ImportLists.Add(list);
            await db.SaveChangesAsync();
            return list.Id;
        });
        var read = await GetAsync($"/api/v3/importlist/{id}");
        read["name"] = "Renamed";

        var (status, body) = await SendAsync(HttpMethod.Put, $"/api/v3/importlist/{id}", read.DeepClone());

        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());
        var stored = await WithDbAsync(db => db.ImportLists.AsNoTracking().SingleAsync(l => l.Id == id));
        stored.Name.Should().Be("Renamed");
        stored.ListType.Should().Be(ImportListType.SportarrList);
        stored.Url.Should().Be("https://sportarr.net/lists/fixture");
    }

    [Fact]
    public async Task AnUnknownListTypeIsNotReadAsAKnownOne()
    {
        // A newer version can store a type that this one does not know.
        var id = await WithDbAsync(async db =>
        {
            var list = new ImportList
            {
                Name = "From a newer version", Enabled = false, ListType = (ImportListType)99,
                Url = "https://example.invalid/feed", QualityProfileId = 1, RootFolderPath = "/data",
            };
            db.ImportLists.Add(list);
            await db.SaveChangesAsync();
            return list.Id;
        });

        var read = await GetAsync($"/api/v3/importlist/{id}");

        ((string)read["implementation"]!).Should().Be("SportarrUnknownList");
    }

    [Fact]
    public async Task AnImportListWriteKeepsItsSecretsOutOfTheLog()
    {
        var body = V3ImportList("SportarrCustomApiList", "key-in-the-body");
        // The address holds a login, a secret in its path and a token under
        // a compound name. The name holds a line break and a token.
        body["name"] = "Fixture\nlist?token=token-in-the-name";
        body["fields"]![0]!["value"] =
            "https://user:pass-in-the-address@example.invalid/secret-in-the-path/feed?format=rss&access_token=token-in-the-address";

        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/importlist", body.DeepClone());
        var id = (int)created!["id"]!;
        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/v3/importlist/{id}", body.DeepClone());

        status.Should().Be(HttpStatusCode.OK);
        // The lines of the routes themselves, not the framework's lines about them.
        var lines = _logs.Messages.Where(m => m.StartsWith("[V3-COMPAT]") && m.Contains("/api/v3/importlist")).ToList();
        lines.Should().Contain("[V3-COMPAT] POST /api/v3/importlist - \"Fixture list?token=***\" (CustomAPI) at https://example.invalid");
        lines.Should().Contain($"[V3-COMPAT] PUT /api/v3/importlist/{id} - \"Fixture list?token=***\" (CustomAPI) at https://example.invalid");
        string.Join("\n", _logs.Messages).Should().NotContain("key-in-the-body").And.NotContain("pass-in-the-address")
            .And.NotContain("token-in-the-address").And.NotContain("secret-in-the-path").And.NotContain("token-in-the-name");
        // The list itself keeps what it needs to fetch the feed.
        var stored = await WithDbAsync(db => db.ImportLists.AsNoTracking().SingleAsync(l => l.Id == id));
        stored.Url.Should().Contain("token-in-the-address");
        stored.ApiKey.Should().Be("key-in-the-body");
    }

    [Fact]
    public async Task AnImportListWriteWithABadBodyLogsNoPartOfIt()
    {
        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/importlist", V3ImportList("SportarrRssList", null));
        var id = (int)created!["id"]!;
        const string broken = "{\"name\":\"marker-in-a-bad-body\",\"fields\":[";

        var post = await SendTextAsync(HttpMethod.Post, "/api/v3/importlist", broken);
        var put = await SendTextAsync(HttpMethod.Put, $"/api/v3/importlist/{id}", broken);

        post.Should().Be(HttpStatusCode.BadRequest);
        put.Should().Be(HttpStatusCode.BadRequest);
        _logs.Messages.Should().Contain("[V3-COMPAT] POST /api/v3/importlist - the body is not valid JSON");
        _logs.Messages.Should().Contain($"[V3-COMPAT] PUT /api/v3/importlist/{id} - the body is not valid JSON");
        string.Join("\n", _logs.Messages).Should().NotContain("marker-in-a-bad-body");
    }

    [Fact]
    public async Task AnImportListWithNoAddressSaysSoInTheLog()
    {
        var body = V3ImportList("SportarrRssList", null);
        body["fields"]![0]!["value"] = "";

        var (status, _) = await SendAsync(HttpMethod.Post, "/api/v3/importlist", body);

        status.Should().Be(HttpStatusCode.OK);
        _logs.Messages.Should().Contain("[V3-COMPAT] POST /api/v3/importlist - \"Fixture\" (RSS) at no address");
    }

    [Fact]
    public async Task ANotificationWriteKeepsItsSecretsOutOfTheLog()
    {
        // A webhook address holds its secret in the path. The other fields
        // hold a secret under a name of their own. The name holds a line
        // break and a token.
        var body = JsonNode.Parse("""
            {"name":"Fixture\nhook?token=token-in-the-name","implementation":"Discord","enabled":false,
             "fields":[{"name":"webHookUrl","value":"https://discord.example/api/webhooks/123/secret-in-the-path"},
                       {"name":"botToken","value":"token-in-a-field"},
                       {"name":"userKey","value":"key-in-a-field"},
                       {"name":"password","value":"password-in-a-field"}]}
            """)!;

        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/notification", body.DeepClone());
        var id = (int)created!["id"]!;
        var (status, _) = await SendAsync(HttpMethod.Put, $"/api/v3/notification/{id}", body.DeepClone());

        status.Should().Be(HttpStatusCode.OK);
        var lines = _logs.Messages.Where(m => m.StartsWith("[V3-COMPAT]") && m.Contains("/api/v3/notification")).ToList();
        lines.Should().Contain("[V3-COMPAT] POST /api/v3/notification - \"Fixture hook?token=***\" (Discord)");
        lines.Should().Contain($"[V3-COMPAT] PUT /api/v3/notification/{id} - \"Fixture hook?token=***\" (Discord)");
        string.Join("\n", _logs.Messages).Should().NotContain("secret-in-the-path").And.NotContain("token-in-a-field")
            .And.NotContain("key-in-a-field").And.NotContain("password-in-a-field").And.NotContain("token-in-the-name");
        // The connection itself keeps what it needs to send.
        var stored = await WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id));
        stored.ConfigJson.Should().Contain("secret-in-the-path").And.Contain("token-in-a-field");
    }

    [Fact]
    public async Task ANotificationWriteWithABadBodyLogsNoPartOfIt()
    {
        var (_, created) = await SendAsync(HttpMethod.Post, "/api/v3/notification",
            JsonNode.Parse("""{"name":"Fixture hook","implementation":"Webhook","enabled":false}""")!);
        var id = (int)created!["id"]!;
        const string broken = "{\"name\":\"marker-in-a-bad-body\",\"fields\":[";

        var post = await SendTextAsync(HttpMethod.Post, "/api/v3/notification", broken);
        var put = await SendTextAsync(HttpMethod.Put, $"/api/v3/notification/{id}", broken);

        post.Should().Be(HttpStatusCode.BadRequest);
        put.Should().Be(HttpStatusCode.BadRequest);
        _logs.Messages.Should().Contain("[V3-COMPAT] POST /api/v3/notification - the body is not valid JSON");
        _logs.Messages.Should().Contain($"[V3-COMPAT] PUT /api/v3/notification/{id} - the body is not valid JSON");
        string.Join("\n", _logs.Messages).Should().NotContain("marker-in-a-bad-body");
    }

    // ----- Series and history -----

    [Fact]
    public async Task SeriesReportTheNextAndPreviousMonitoredEvent()
    {
        var ids = await AddLeagueAsync();

        var series = (await GetAsync("/api/v3/series")).AsArray().Single()!;
        var single = await GetAsync($"/api/v3/series/{ids.League}");

        DateTime.Parse((string)series["nextAiring"]!).ToUniversalTime().Should().BeAfter(DateTime.UtcNow.AddDays(2));
        DateTime.Parse((string)series["previousAiring"]!).ToUniversalTime().Should().BeBefore(DateTime.UtcNow.AddDays(-1));
        ((string)single["nextAiring"]!).Should().Be((string)series["nextAiring"]!).And.EndWith("Z");
        ((string)single["path"]!).Should().Be((string)series["path"]!);
    }

    [Fact]
    public async Task SeriesPathUsesTheLeagueRootAndFolderFormat()
    {
        var ids = await AddLeagueAsync();
        await WithDbAsync(async db =>
        {
            db.RootFolders.Add(new RootFolder { Path = "/first" });
            var second = new RootFolder { Path = "/second" };
            db.RootFolders.Add(second);
            await db.SaveChangesAsync();
            (await db.Leagues.SingleAsync(l => l.Id == ids.League)).RootFolderId = second.Id;
            return await db.SaveChangesAsync();
        });

        var series = await GetAsync($"/api/v3/series/{ids.League}");

        ((string)series["path"]!).Should().Be("/second/Formula 1");
        ((string)series["rootFolderPath"]!).Should().Be("/second");
    }

    [Fact]
    public async Task HistoryCarriesTheSeriesAndHonorsFilters()
    {
        var ids = await AddLeagueAsync();
        await WithDbAsync(db =>
        {
            db.GrabHistory.Add(new GrabHistory
            {
                EventId = ids.Past, Title = "Grab", Indexer = "i", DownloadUrl = "u", Guid = "g", Protocol = "Torrent",
                TorrentInfoHash = "ABC", GrabbedAt = DateTime.UtcNow.AddHours(-2)
            });
            db.ImportHistories.Add(new ImportHistory
            {
                EventId = ids.Past, SourcePath = "/dl/a.mkv", DestinationPath = "/m/a.mkv", Quality = "HDTV-1080p",
                ImportedAt = DateTime.UtcNow.AddHours(-1)
            });
            return db.SaveChangesAsync();
        });

        async Task<string[]> TypesAsync(string query)
        {
            var page = await GetAsync("/api/v3/history" + query);
            var records = page["records"]!.AsArray();
            ((int)page["totalRecords"]!).Should().Be(records.Count, query);
            records.All(r => (int)r!["seriesId"]! == ids.League && (int)r["episodeId"]! == ids.Past).Should().BeTrue(query);
            return records.Select(r => (string)r!["eventType"]!).ToArray();
        }

        (await TypesAsync("")).Should().Equal("downloadFolderImported", "grabbed");
        (await TypesAsync("?eventType=3")).Should().Equal("downloadFolderImported");
        (await TypesAsync("?eventType=grabbed")).Should().Equal("grabbed");
        (await TypesAsync("?eventType=1&eventType=3")).Should().HaveCount(2);
        (await TypesAsync("?eventType=4")).Should().BeEmpty();
        (await TypesAsync($"?seriesIds={ids.League}&episodeId={ids.Past}")).Should().HaveCount(2);
        (await TypesAsync($"?seriesIds={ids.League + 1}")).Should().BeEmpty();
        (await TypesAsync("?downloadId=abc")).Should().Equal("grabbed");
    }

    // ----- Commands -----

    private async Task<JsonNode> CommandAsync(string json)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/v3/command", JsonNode.Parse(json)!);
        status.Should().Be(HttpStatusCode.OK, body?.ToJsonString());
        ((string)body!["name"]!).Should().Be((string)JsonNode.Parse(json)!["name"]!);
        return body;
    }

    private Task<List<AppTask>> TasksAsync() => WithDbAsync(db => db.Tasks.AsNoTracking().OrderBy(t => t.Id).ToListAsync());

    [Theory]
    [InlineData("RssSync", "RssSync")]
    [InlineData("RefreshMonitoredDownloads", "RefreshDownloads")]
    public async Task ACommandWithAMatchingTaskQueuesIt(string command, string taskCommand)
    {
        var body = await CommandAsync($$"""{"name":"{{command}}"}""");

        var task = (await TasksAsync()).Single();
        task.CommandName.Should().Be(taskCommand);
        ((int)body["id"]!).Should().Be(task.Id);
        ((int)(await GetAsync($"/api/v3/command/{task.Id}"))["id"]!).Should().Be(task.Id);
        (await GetAsync("/api/v3/command")).AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task ARefreshOfOneSeriesQueuesOnceInsideTheCooldown()
    {
        // The cooldown is shared by the whole process, so use an id no other test uses.
        const int leagueId = 987_654;
        await WithDbAsync(db =>
        {
            db.Leagues.Add(new League { Id = leagueId, Name = "Refreshed", Sport = "Soccer" });
            return db.SaveChangesAsync();
        });

        await CommandAsync($$"""{"name":"RefreshSeries","seriesId":{{leagueId}}}""");
        var second = await CommandAsync($$"""{"name":"RefreshSeries","seriesId":{{leagueId}}}""");

        (await TasksAsync()).Should().ContainSingle().Which.CommandName.Should().Be("RefreshLeague");
        ((string)second["status"]!).Should().Be("completed");
    }

    [Theory]
    [InlineData("SeriesSearch", "\"seriesId\":{0}")]
    [InlineData("SeasonSearch", "\"seriesId\":{0},\"seasonNumber\":2026")]
    [InlineData("MissingEpisodeSearch", "\"seriesId\":{0}")]
    [InlineData("EpisodeSearch", "\"episodeIds\":[{1},{2}]")]
    public async Task ASearchCommandSearchesOnlyEventsThatStarted(string command, string arguments)
    {
        var ids = await AddLeagueAsync();
        var filled = arguments.Replace("{0}", ids.League.ToString())
            .Replace("{1}", ids.Past.ToString()).Replace("{2}", ids.Future.ToString());

        var body = await CommandAsync($$"""{"name":"{{command}}",{{filled}}}""");

        var tasks = await TasksAsync();
        tasks.Should().ContainSingle().Which.Name.Should().Contain("Past Grand Prix");
        ((int)body["id"]!).Should().Be(tasks[0].Id);
    }

    [Fact]
    public async Task ASearchWithNothingToDoSaysSo()
    {
        var ids = await AddLeagueAsync();

        var body = await CommandAsync($$"""{"name":"SeasonSearch","seriesId":{{ids.League}},"seasonNumber":1999}""");

        ((string)body["status"]!).Should().Be("completed");
        ((string)body["message"]!).Should().Be("No events are ready to search");
        (await TasksAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnknownCommandStillCompletes()
    {
        var body = await CommandAsync("""{"name":"SomethingElse"}""");

        ((string)body["status"]!).Should().Be("completed");
        ((string)(await GetAsync($"/api/v3/command/{body["id"]}"))["status"]!).Should().Be("completed");
        (await TasksAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ACommandSearchIsLimitedToTheNewestEvents()
    {
        var ids = await AddLeagueAsync();
        await WithDbAsync(db =>
        {
            db.Events.AddRange(Enumerable.Range(1, 120).Select(n => new Event
            {
                Id = NextEventId(), Title = $"Old race {n}", Sport = "Motorsport", LeagueId = ids.League, Monitored = true,
                EventDate = DateTime.UtcNow.AddDays(-10 - n), SeasonNumber = 2025, EpisodeNumber = n
            }));
            return db.SaveChangesAsync();
        });

        await CommandAsync($$"""{"name":"SeriesSearch","seriesId":{{ids.League}}}""");

        var names = (await TasksAsync()).Select(t => t.Name).ToList();
        names.Should().HaveCount(100);
        names.Should().Contain(n => n.Contains("Past Grand Prix"));
        names.Should().NotContain(n => n.EndsWith("Old race 120"));
    }

    [Fact]
    public async Task ACancelledSearchLeavesTheSearchQueue()
    {
        var ids = await AddLeagueAsync();
        var older = await WithDbAsync(async db =>
        {
            var events = Enumerable.Range(1, 4).Select(n => new Event
            {
                Id = NextEventId(), Title = $"Old race {n}", Sport = "Motorsport", LeagueId = ids.League, Monitored = true,
                EventDate = DateTime.UtcNow.AddDays(-10 - n), SeasonNumber = 2025, EpisodeNumber = n
            }).ToList();
            db.Events.AddRange(events);
            await db.SaveChangesAsync();
            return events.Select(e => e.Id).ToList();
        });
        var queue = _app.Services.GetRequiredService<SearchQueueService>();

        // The queue pauses between searches, so the last of five is still waiting.
        var body = await CommandAsync($$"""{"name":"EpisodeSearch","episodeIds":[{{ids.Past}},{{string.Join(',', older)}}]}""");
        var taskId = (int)body["id"]!;
        var search = queue.GetQueueStatus().PendingSearches.Single(s => s.EventId == older[^1]);
        search.TaskId.Should().Be(taskId);

        var reply = await _client.DeleteAsync($"/api/v3/command/{taskId}");

        reply.StatusCode.Should().Be(HttpStatusCode.OK);
        search.Status.Should().Be(SearchQueueStatus.Cancelled);
        ((string)(await GetAsync($"/api/v3/command/{taskId}"))["status"]!).Should().Be("cancelled");
    }

    [Fact]
    public async Task ARefreshOfEverythingRunsOnceInsideTheCooldown()
    {
        LeagueEndpoints.TryStartRefreshCooldown(0);

        var body = await CommandAsync("""{"name":"RefreshSeries"}""");

        ((string)body["message"]!).Should().Be("Refreshed a short time ago, skipped");
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(Messages);
        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
        }
    }
}

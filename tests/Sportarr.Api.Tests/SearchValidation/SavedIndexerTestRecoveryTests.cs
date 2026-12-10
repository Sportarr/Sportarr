using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Models;
using Xunit.Abstractions;

namespace Sportarr.Api.Tests.SearchValidation;

[Collection(WallClockFixtureCollection.Name)]
public sealed class SavedIndexerTestRecoveryTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(IndexerType.Torznab)]
    [InlineData(IndexerType.Newznab)]
    public async Task SavedTestUsesPersistedRowAndUpdatesOnlyQueryHealth(IndexerType type)
    {
        await using var rig = await QuotaIncompleteCacheHarness.CreateAsync(output);
        rig.Transport.SupportsSportarrId = false;
        rig.Transport.SearchQueries = new[] { "" };
        rig.Indexer.Type = type;
        var state = await rig.Db.IndexerStatuses.SingleAsync();
        var past = DateTime.UtcNow.AddMinutes(-2);
        var grabDeadline = DateTime.UtcNow.AddMinutes(10);
        state.QueryFailures = 2;
        state.LastQueryFailure = past;
        state.QueryDisabledUntil = past;
        state.ConsecutiveFailures = 2;
        state.LastFailure = past;
        state.DisabledUntil = past;
        state.GrabFailures = 3;
        state.GrabDisabledUntil = grabDeadline;
        state.GrabsThisHour = 2;
        var window = state.HourResetTime;
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        using var response = await rig.Client.PostAsync($"/api/indexer/{rig.Indexer.Id}/test", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var attempt = Assert.Single(rig.Transport.Attempts);
        Assert.Equal("search", attempt.Mode);
        Assert.Equal(rig.Indexer.Id.ToString(), attempt.RowId);
        Assert.Empty(rig.Transport.Violations);

        var after = await rig.Db.IndexerStatuses.AsNoTracking().SingleAsync();
        Assert.NotNull(after.LastSuccess);
        Assert.Equal(0, after.QueryFailures);
        Assert.Equal(0, after.ConsecutiveFailures);
        Assert.Null(after.QueryDisabledUntil);
        Assert.Null(after.DisabledUntil);
        Assert.Equal(7, after.QueriesThisHour);
        Assert.Equal(2, after.GrabsThisHour);
        Assert.Equal(window, after.HourResetTime);
        Assert.Equal(3, after.GrabFailures);
        Assert.Equal(grabDeadline, after.GrabDisabledUntil);
    }

    [Theory]
    [InlineData("rateLimit")]
    [InlineData("queryCooldown")]
    [InlineData("legacyCooldown")]
    [InlineData("quota")]
    [InlineData("disabled")]
    public async Task SavedTestRespectsAdmissionAndDoesNotReachProvider(string restriction)
    {
        await using var rig = await QuotaIncompleteCacheHarness.CreateAsync(output);
        var state = await rig.Db.IndexerStatuses.SingleAsync();
        var future = DateTime.UtcNow.AddMinutes(3);
        state.QueryFailures = 2;
        switch (restriction)
        {
            case "rateLimit": state.RateLimitedUntil = future; break;
            case "queryCooldown": state.QueryDisabledUntil = future; break;
            case "legacyCooldown": state.DisabledUntil = future; break;
            case "quota": state.QueriesThisHour = 8; break;
            case "disabled": rig.Indexer.Enabled = false; break;
        }
        var expectedCount = state.QueriesThisHour;
        var expectedRateLimit = state.RateLimitedUntil;
        var expectedQueryCooldown = state.QueryDisabledUntil;
        var expectedLegacyCooldown = state.DisabledUntil;
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        using var response = await rig.Client.PostAsync($"/api/indexer/{rig.Indexer.Id}/test", null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(result.GetProperty("success").GetBoolean());
        var message = result.GetProperty("message").GetString()!;
        Assert.Contains(restriction switch
        {
            "rateLimit" => "provider rate limit",
            "queryCooldown" or "legacyCooldown" => "query cooldown",
            "quota" => "window resets at",
            _ => "enabled saved"
        }, message);
        Assert.Empty(rig.Transport.Attempts);
        var after = await rig.Db.IndexerStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(expectedCount, after.QueriesThisHour);
        Assert.Equal(2, after.QueryFailures);
        Assert.Equal(expectedRateLimit, after.RateLimitedUntil);
        Assert.Equal(expectedQueryCooldown, after.QueryDisabledUntil);
        Assert.Equal(expectedLegacyCooldown, after.DisabledUntil);
        Assert.Null(after.LastSuccess);
    }

    [Fact]
    public async Task EmptyValidQueryCanRecoverAfterCooldown()
    {
        await using var rig = await QuotaIncompleteCacheHarness.CreateAsync(output);
        rig.Transport.SavedTestReply = (200, "<rss><channel><title>Empty feed</title></channel></rss>");
        var state = await rig.Db.IndexerStatuses.SingleAsync();
        state.QueryFailures = 2;
        state.QueryDisabledUntil = DateTime.UtcNow.AddMinutes(-1);
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        using var response = await rig.Client.PostAsync($"/api/indexer/{rig.Indexer.Id}/test", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(rig.Transport.Attempts);
        var after = await rig.Db.IndexerStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(0, after.QueryFailures);
        Assert.Null(after.QueryDisabledUntil);
        Assert.NotNull(after.LastSuccess);
        Assert.Equal(7, after.QueriesThisHour);
    }

    [Fact]
    public async Task UnknownSavedRowReturnsNotFoundWithoutSendingRequest()
    {
        await using var rig = await QuotaIncompleteCacheHarness.CreateAsync(output);
        using var response = await rig.Client.PostAsync($"/api/indexer/{rig.Indexer.Id + 1000}/test", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(rig.Transport.Attempts);
        var after = await rig.Db.IndexerStatuses.AsNoTracking().SingleAsync();
        Assert.Null(after.LastSuccess);
        Assert.Equal(6, after.QueriesThisHour);
    }

    [Fact]
    public async Task ConfigurationDiagnosticDoesNotRecordSavedQuerySuccess()
    {
        await using var rig = await QuotaIncompleteCacheHarness.CreateAsync(output);
        var state = await rig.Db.IndexerStatuses.SingleAsync();
        state.QueryFailures = 2;
        state.QueryDisabledUntil = DateTime.UtcNow.AddMinutes(-1);
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        var payload = new
        {
            id = rig.Indexer.Id,
            name = rig.Indexer.Name,
            implementation = "Newznab",
            fields = new[]
            {
                new { name = "baseUrl", value = rig.Indexer.Url },
                new { name = "apiPath", value = "/api" },
                new { name = "apiKey", value = "fixture" }
            }
        };
        using var response = await rig.Client.PostAsJsonAsync("/api/indexer/test", payload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("caps", Assert.Single(rig.Transport.Attempts).Mode);
        var after = await rig.Db.IndexerStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(2, after.QueryFailures);
        Assert.NotNull(after.QueryDisabledUntil);
        Assert.Null(after.LastSuccess);
        Assert.Equal(6, after.QueriesThisHour);
    }

    [Theory]
    [InlineData(200, "<caps/>")]
    [InlineData(200, "<error code=\"100\"/>")]
    [InlineData(429, "<error code=\"429\"/>")]
    public async Task SavedTestRejectsNonQuerySuccessAndHonorsRetryAfter(int statusCode, string body)
    {
        await using var rig = await QuotaIncompleteCacheHarness.CreateAsync(output);
        rig.Transport.SavedTestReply = (statusCode, body);
        var state = await rig.Db.IndexerStatuses.SingleAsync();
        state.QueryFailures = 2;
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        using var response = await rig.Client.PostAsync($"/api/indexer/{rig.Indexer.Id}/test", null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var after = await rig.Db.IndexerStatuses.AsNoTracking().SingleAsync();
        Assert.Null(after.LastSuccess);
        Assert.Equal(2, after.QueryFailures);
        Assert.True(after.QueriesThisHour >= 7);
        if (statusCode == 429)
            Assert.True(after.RateLimitedUntil > DateTime.UtcNow);
    }
}

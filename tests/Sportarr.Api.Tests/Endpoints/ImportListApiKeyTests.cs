using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// Only a Custom API list sends its API key. The settings form leaves the
/// key out for the other list types, and the server must do the same for a
/// script or an older page that still sends one.
/// </summary>
public class ImportListApiKeyTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sportarr-importlist-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<SportarrDbContext>(options =>
            options.UseSqlite("Data Source=" + Path.Combine(_directory, "test.db") + ";Pooling=False"));
        // These tests save disabled lists, so no route here calls a method of either service.
        builder.Services.AddSingleton(_ => (ImportListService)RuntimeHelpers.GetUninitializedObject(typeof(ImportListService)));
        builder.Services.AddSingleton(_ => (TrashGuideSyncService)RuntimeHelpers.GetUninitializedObject(typeof(TrashGuideSyncService)));
        _app = builder.Build();
        _app.MapProfileAndListEndpoints();
        using (var scope = _app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().Database.EnsureCreatedAsync();
        }
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        try { Directory.Delete(_directory, true); }
        catch (IOException) { /* The database file can still be open for a moment. */ }
    }

    private async Task<ImportList> StoredAsync(int id)
    {
        using var scope = _app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().ImportLists.AsNoTracking().SingleAsync(l => l.Id == id);
    }

    private static JsonObject List(ImportListType type, string? apiKey) => new()
    {
        ["name"] = "Fixture",
        ["enabled"] = false,
        ["listType"] = (int)type,
        ["url"] = "https://example.invalid/feed",
        ["apiKey"] = apiKey,
        ["qualityProfileId"] = 1,
        ["rootFolderPath"] = "/data",
    };

    private async Task<int> CreateAsync(ImportListType type, string? apiKey)
    {
        var response = await _client.PostAsJsonAsync("/api/importlist", List(type, apiKey));
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, text);
        return (int)JsonNode.Parse(text)!["id"]!;
    }

    [Theory]
    [InlineData(ImportListType.CustomAPI, "the-key")]
    [InlineData(ImportListType.RSS, null)]
    [InlineData(ImportListType.Calendar, null)]
    [InlineData(ImportListType.UFCSchedule, null)]
    [InlineData(ImportListType.BellatorSchedule, null)]
    [InlineData(ImportListType.CustomScript, null)]
    [InlineData(ImportListType.SportarrList, null)]
    public async Task ANewListKeepsItsKeyOnlyAsACustomApiList(ImportListType type, string? stored)
    {
        var id = await CreateAsync(type, "the-key");

        var list = await StoredAsync(id);
        list.ListType.Should().Be(type);
        list.ApiKey.Should().Be(stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ACustomApiListWithoutAKeyStoresNone(string? sent)
    {
        var id = await CreateAsync(ImportListType.CustomAPI, sent);

        (await StoredAsync(id)).ApiKey.Should().BeNull();
    }

    [Fact]
    public async Task AnUpdateKeepsTheKeyOfACustomApiList()
    {
        var id = await CreateAsync(ImportListType.CustomAPI, "the-key");
        var update = List(ImportListType.CustomAPI, "the-key");
        update["name"] = "Renamed";

        var response = await _client.PutAsJsonAsync($"/api/importlist/{id}", update);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var list = await StoredAsync(id);
        list.Name.Should().Be("Renamed");
        list.ApiKey.Should().Be("the-key");
    }

    [Fact]
    public async Task AnUpdateToACustomApiListStoresTheKey()
    {
        var id = await CreateAsync(ImportListType.RSS, null);

        var response = await _client.PutAsJsonAsync($"/api/importlist/{id}", List(ImportListType.CustomAPI, "the-key"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var list = await StoredAsync(id);
        list.ListType.Should().Be(ImportListType.CustomAPI);
        list.ApiKey.Should().Be("the-key");
    }

    [Theory]
    [InlineData(ImportListType.RSS)]
    [InlineData(ImportListType.SportarrList)]
    public async Task AnUpdateToAnotherTypeDropsTheKey(ImportListType type)
    {
        var id = await CreateAsync(ImportListType.CustomAPI, "the-key");

        // The key is sent again, as a script that edits one field would do.
        var response = await _client.PutAsJsonAsync($"/api/importlist/{id}", List(type, "the-key"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var list = await StoredAsync(id);
        list.ListType.Should().Be(type);
        list.ApiKey.Should().BeNull();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("the-key");
    }
}

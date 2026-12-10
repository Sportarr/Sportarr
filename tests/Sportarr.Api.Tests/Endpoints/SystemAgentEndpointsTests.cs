using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Endpoints;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// The agents list, the Silo download route, and the Jellyfin download route.
/// Silo is not built by this repository, so its download link points at
/// Silo-Server's own releases. The Jellyfin download route serves the 10.x
/// plugin zip even when the release carries both plugin zips; the docs send
/// Jellyfin 12 users to the releases page for the 12 build.
/// </summary>
public class SystemAgentEndpointsTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHttpClient();
        builder.Services.AddHttpClient("GitHub").ConfigurePrimaryHttpMessageHandler(() => new StubGitHubHandler());
        _app = builder.Build();
        _app.MapSystemAgentEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task Agent_list_includes_Silo()
    {
        using var response = await _client.GetAsync("/api/system/agents");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<AgentList>(AgentList.Options);
        body.Should().NotBeNull();

        var silo = body!.Agents.Should().ContainSingle(a => a.Name == "Silo", "the agents list should name Silo").Subject;
        silo.Type.Should().Be("silo");
        silo.Available.Should().BeTrue("the Silo entry should be marked available");
        silo.DownloadUrl.Should().Be("/api/system/agents/silo/download");
        silo.RepositoryUrl.Should().Be("https://github.com/Silo-Server/silo-plugin-metadata-sportarr");
    }

    [Fact]
    public async Task Silo_download_redirects_to_plugin_releases()
    {
        using var response = await _client.GetAsync("/api/system/agents/silo/download");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location.Should().NotBeNull();
        response.Headers.Location!.OriginalString.Should().Be("https://github.com/Silo-Server/silo-plugin-metadata-sportarr/releases/latest");
    }

    [Fact]
    public async Task Jellyfin_download_serves_the_10_zip_even_when_the_release_carries_both_plugin_zips()
    {
        using var response = await _client.GetAsync("/api/system/agents/jellyfin/download");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be(StubGitHubHandler.Jellyfin10Url);
    }

    // The real release carries both plugin zips: the Jellyfin 10.x build and
    // the Jellyfin 12 build. The version is one no real release carries, so a
    // hit on these URLs proves the stub answered and not the real GitHub API.
    private sealed class StubGitHubHandler : HttpMessageHandler
    {
        public const string Jellyfin10Url = "https://github.com/Sportarr/Sportarr/releases/download/v4.1.99.9999/sportarr-jellyfin-plugin_4.1.99.9999.zip";
        public const string Jellyfin12Url = "https://github.com/Sportarr/Sportarr/releases/download/v4.1.99.9999/sportarr-jellyfin12-plugin_4.1.99.9999.zip";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = JsonSerializer.Serialize(new
            {
                assets = new object[]
                {
                    new { name = "sportarr-jellyfin-plugin_4.1.99.9999.zip", browser_download_url = Jellyfin10Url },
                    new { name = "sportarr-jellyfin12-plugin_4.1.99.9999.zip", browser_download_url = Jellyfin12Url },
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed record AgentList(List<AgentEntry> Agents)
    {
        public static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    }

    private sealed record AgentEntry(string Name, string Type, bool Available, string DownloadUrl, string? RepositoryUrl);
}

using System.Net;
using System.Net.Http.Json;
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
/// The agents list and the Silo download route. Silo is not built by this
/// repository, so its download link points at Silo-Server's own releases.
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

    private sealed record AgentList(List<AgentEntry> Agents)
    {
        public static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    }

    private sealed record AgentEntry(string Name, string Type, bool Available, string DownloadUrl, string? RepositoryUrl);
}

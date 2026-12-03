using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Tests.Endpoints;

public class AcceptAnyMonitoredPartSettingsTests
{
    [Fact]
    public async Task A_save_block_that_omits_the_field_keeps_the_stored_tick()
    {
        await using var server = await SettingsServer.StartAsync();
        var settings = JsonNode.Parse(await server.Client.GetStringAsync("api/settings"))!.AsObject();
        var media = JsonNode.Parse(settings["mediaManagementSettings"]!.GetValue<string>())!.AsObject();
        media["acceptAnyMonitoredPart"] = true;
        settings["mediaManagementSettings"] = media.ToJsonString();
        using var response = await server.Client.PutAsJsonAsync("api/settings", settings);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        // A cached pre-upgrade page sends its block without the field.
        var fresh = JsonNode.Parse(await server.Client.GetStringAsync("api/settings"))!.AsObject();
        var freshMedia = JsonNode.Parse(fresh["mediaManagementSettings"]!.GetValue<string>())!.AsObject();
        freshMedia["acceptAnyMonitoredPart"]!.GetValue<bool>().Should().BeTrue("the first save should turn the toggle on");
        freshMedia.Remove("acceptAnyMonitoredPart");
        fresh["mediaManagementSettings"] = freshMedia.ToJsonString();
        using var secondResponse = await server.Client.PutAsJsonAsync("api/settings", fresh);
        secondResponse.IsSuccessStatusCode.Should().BeTrue(await secondResponse.Content.ReadAsStringAsync());

        var saved = JsonNode.Parse(await server.Client.GetStringAsync("api/settings"))!.AsObject();
        var savedMedia = JsonNode.Parse(saved["mediaManagementSettings"]!.GetValue<string>())!.AsObject();
        savedMedia["acceptAnyMonitoredPart"]!.GetValue<bool>().Should().BeTrue();
    }

    private sealed class SettingsServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _dataPath;
        public HttpClient Client { get; }

        private SettingsServer(WebApplication app, string dataPath)
        {
            _app = app;
            _dataPath = dataPath;
            Client = app.GetTestClient();
        }

        public static async Task<SettingsServer> StartAsync()
        {
            var dataPath = Path.Combine(Path.GetTempPath(), $"accept-any-monitored-part-settings-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dataPath);
            await File.WriteAllTextAsync(Path.Combine(dataPath, "config.xml"),
                "<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel></Config>");

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = dataPath
            });
            var databaseName = $"accept-any-monitored-part-settings-{Guid.NewGuid():N}";
            builder.Services.AddSingleton<ConfigService>();
            builder.Services.AddDbContext<SportarrDbContext>(options =>
                options.UseInMemoryDatabase(databaseName));
            builder.Services.AddValidatorsFromAssemblyContaining<ScheduleDvrRecordingRequestValidator>();
            builder.Services.AddScoped<SimpleAuthService>();
            builder.Services.AddScoped<FileFormatManager>();
            // The settings page asks how this install updates.
            builder.Services.AddSingleton<IUpdateMethodSource>(new FakeUpdateMethodSource());

            var app = builder.Build();
            app.MapSettingsEndpoints();
            await app.StartAsync();
            return new SettingsServer(app, dataPath);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            Directory.Delete(_dataPath, recursive: true);
        }
    }
}

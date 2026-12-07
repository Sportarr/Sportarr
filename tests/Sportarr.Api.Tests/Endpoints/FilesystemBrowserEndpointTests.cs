using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// The folder browser lists the folders of the root on Unix, with no kernel
/// entries, and keeps every folder below the root unfiltered.
/// </summary>
public sealed class FilesystemBrowserEndpointTests : IDisposable
{
    private readonly string _directory;

    public FilesystemBrowserEndpointTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "sportarr-filesystem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private async Task<JsonElement> GetAsync(string url)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<SportarrDbContext>(options =>
            options.UseSqlite("Data Source=" + Path.Combine(_directory, "test.db") + ";Pooling=False"));
        builder.Services.AddSingleton<DiskSpaceService>();
        builder.Services.AddSingleton<NotificationService>(_ => null!);
        await using var app = builder.Build();
        app.MapRootFolderAndNotificationEndpoints();

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            await db.Database.EnsureCreatedAsync();
        }
        await app.StartAsync();

        var response = await app.GetTestClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static List<string> Names(JsonElement body)
    {
        var directories = body.GetProperty("directories");
        return directories.EnumerateArray()
            .Select(d => d.GetProperty("name").GetString()!)
            .ToList();
    }

    [Fact]
    public async Task Opening_the_browser_without_a_path_lists_root_folders()
    {
        if (OperatingSystem.IsWindows()) return;

        var body = await GetAsync("/api/filesystem");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("parent").ValueKind);
        var directories = body.GetProperty("directories");
        Assert.NotEqual(0, directories.GetArrayLength());
        foreach (var d in directories.EnumerateArray())
            Assert.Equal("folder", d.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("/api/filesystem")]
    [InlineData("/api/filesystem?path=/")]
    public async Task Root_listing_hides_kernel_folders_and_keeps_the_rest(string url)
    {
        if (OperatingSystem.IsWindows()) return;

        var expected = Directory.GetDirectories("/")
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .Where(n => !n.StartsWith("."))
            .Where(n => n != "proc" && n != "sys" && n != "dev")
            .ToList();

        var names = Names(await GetAsync(url));

        Assert.DoesNotContain("proc", names);
        Assert.DoesNotContain("sys", names);
        Assert.DoesNotContain("dev", names);
        if (Directory.Exists("/home"))
            Assert.Contains("home", names);
        Assert.Equivalent(expected, names);
    }

    [Fact]
    public async Task Folders_below_the_root_are_not_filtered()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = Path.Combine(_directory, "root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "proc"));
        Directory.CreateDirectory(Path.Combine(root, "home1"));

        var names = Names(await GetAsync("/api/filesystem?path=" + Uri.EscapeDataString(root)));

        Assert.Equivalent(new[] { "proc", "home1" }, names);
    }
}

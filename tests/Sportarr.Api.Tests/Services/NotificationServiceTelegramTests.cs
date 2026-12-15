using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public class NotificationServiceTelegramTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public NotificationServiceTelegramTests()
    {
        _connection.Open();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task TelegramTest_SendsMarkdownV2WithEscapedPeriod()
    {
        var handler = new BodyCapturingHandler();
        using var httpClient = new HttpClient(handler);
        using var services = MakeServices();
        var service = new NotificationService(
            services,
            NullLogger<NotificationService>.Instance,
            httpClient,
            new FixedHttpClientFactory(httpClient));

        var result = await service.TestNotificationAsync(new Notification
        {
            Implementation = "Telegram",
            ConfigJson = "{\"token\":\"t\",\"chatId\":\"c\"}"
        });

        result.Success.Should().BeTrue();
        var body = JsonDocument.Parse(handler.RequestBody!).RootElement;
        body.GetProperty("parse_mode").GetString().Should().Be("MarkdownV2");
        body.GetProperty("text").GetString().Should().Be("*Test Notification*\n\nThis is a test notification from Sportarr\\.");
    }

    [Fact]
    public async Task TelegramImport_EscapesMarkdownV2ReservedCharacters()
    {
        await using (var setupDb = new SportarrDbContext(MakeOptions()))
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Notifications.Add(new Notification
            {
                Name = "Telegram",
                Implementation = "Telegram",
                Enabled = true,
                ConfigJson = "{\"token\":\"t\",\"chatId\":\"c\",\"onDownload\":true}"
            });
            await setupDb.SaveChangesAsync();
        }

        var handler = new BodyCapturingHandler();
        using var httpClient = new HttpClient(handler);
        using var services = MakeServices();
        var service = new NotificationService(
            services,
            NullLogger<NotificationService>.Instance,
            httpClient,
            new FixedHttpClientFactory(httpClient));

        var delivered = await service.SendNotificationAsync(
            NotificationTrigger.OnDownload,
            "Imported: Qatar Grand Prix - Qualifying",
            "File: Formula 1 - Qatar Grand Prix - Qualifying.mkv\nQuality: WEBDL-2160p");

        delivered.Should().BeTrue();
        var body = JsonDocument.Parse(handler.RequestBody!).RootElement;
        body.GetProperty("parse_mode").GetString().Should().Be("MarkdownV2");
        body.GetProperty("text").GetString().Should().Be("*Imported: Qatar Grand Prix \\- Qualifying*\n\nFile: Formula 1 \\- Qatar Grand Prix \\- Qualifying\\.mkv\nQuality: WEBDL\\-2160p");
    }

    [Fact]
    public async Task TelegramMessage_EscapesBackslashBeforeOtherCharacters()
    {
        await using (var setupDb = new SportarrDbContext(MakeOptions()))
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Notifications.Add(new Notification
            {
                Name = "Telegram",
                Implementation = "Telegram",
                Enabled = true,
                ConfigJson = "{\"token\":\"t\",\"chatId\":\"c\",\"onDownload\":true}"
            });
            await setupDb.SaveChangesAsync();
        }

        var handler = new BodyCapturingHandler();
        using var httpClient = new HttpClient(handler);
        using var services = MakeServices();
        var service = new NotificationService(
            services,
            NullLogger<NotificationService>.Instance,
            httpClient,
            new FixedHttpClientFactory(httpClient));

        var delivered = await service.SendNotificationAsync(
            NotificationTrigger.OnDownload,
            "Health issue: Path\\",
            "C:\\Media\\Sports-Shows");

        delivered.Should().BeTrue();
        var body = JsonDocument.Parse(handler.RequestBody!).RootElement;
        body.GetProperty("parse_mode").GetString().Should().Be("MarkdownV2");
        body.GetProperty("text").GetString().Should().Be("*Health issue: Path\\\\*\n\nC:\\\\Media\\\\Sports\\-Shows");
    }

    [Fact]
    public async Task TelegramImport_EscapesEveryMarkdownV2ReservedCharacter()
    {
        await using (var setupDb = new SportarrDbContext(MakeOptions()))
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Notifications.Add(new Notification
            {
                Name = "Telegram",
                Implementation = "Telegram",
                Enabled = true,
                ConfigJson = "{\"token\":\"t\",\"chatId\":\"c\",\"onDownload\":true}"
            });
            await setupDb.SaveChangesAsync();
        }

        var handler = new BodyCapturingHandler();
        using var httpClient = new HttpClient(handler);
        using var services = MakeServices();
        var service = new NotificationService(
            services,
            NullLogger<NotificationService>.Instance,
            httpClient,
            new FixedHttpClientFactory(httpClient));

        var delivered = await service.SendNotificationAsync(
            NotificationTrigger.OnDownload,
            "E_*[]()~`>#+-=|{}.!\\Z",
            "Ok.");

        delivered.Should().BeTrue();
        var body = JsonDocument.Parse(handler.RequestBody!).RootElement;
        body.GetProperty("parse_mode").GetString().Should().Be("MarkdownV2");
        body.GetProperty("text").GetString().Should().Be("*E\\_\\*\\[\\]\\(\\)\\~\\`\\>\\#\\+\\-\\=\\|\\{\\}\\.\\!\\\\Z*\n\nOk\\.");
    }

    private DbContextOptions<SportarrDbContext> MakeOptions() =>
        new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(_connection)
            .Options;

    private ServiceProvider MakeServices()
    {
        var options = MakeOptions();
        return new ServiceCollection()
            .AddScoped(_ => new SportarrDbContext(options))
            .AddSingleton(new ConfigService(new ConfigurationBuilder().Build(), NullLogger<ConfigService>.Instance))
            .BuildServiceProvider();
    }

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class BodyCapturingHandler : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        }
    }
}

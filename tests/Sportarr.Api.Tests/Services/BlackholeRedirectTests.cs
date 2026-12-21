using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The blackhole fetch follows indexer redirects by hand, with the same
/// rules as the torrent resolver.
/// </summary>
public sealed class BlackholeRedirectTests
{
    [Fact]
    public async Task ARedirectToAPublicHostKeepsCertificateValidation()
    {
        await WithBlackholeAsync(DownloadClientType.TorrentBlackhole, request =>
            request.RequestUri!.Host == "192.168.1.20"
                ? Redirect("https://tracker.example.com/file.torrent")
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("d4:infod4:name1:aee"u8.ToArray())
                },
            async (downloads, config, factory, folder) =>
            {
                var result = await downloads.AddDownloadWithResultAsync(
                    config, "https://192.168.1.20/download/1", "sports", "Fixture.Release");

                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal(["TorrentResolverSkipSsl", "TorrentResolver"], factory.ClientNames);
                Assert.Single(Directory.GetFiles(folder, "*.torrent"));
            });
    }

    [Fact]
    public async Task ARedirectFromHttpsToHttpIsFollowed()
    {
        await WithBlackholeAsync(DownloadClientType.UsenetBlackhole, request =>
            request.RequestUri!.Scheme == "https"
                ? Redirect("http://indexer.example.com/release.nzb")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<nzb></nzb>") },
            async (downloads, config, factory, folder) =>
            {
                var result = await downloads.AddDownloadWithResultAsync(
                    config, "https://indexer.example.com/getnzb/1", "sports", "Fixture.Release");

                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal(2, factory.ClientNames.Count);
                Assert.Single(Directory.GetFiles(folder, "*.nzb"));
            });
    }

    [Fact]
    public async Task ARedirectToAnotherSchemeIsRefused()
    {
        await WithBlackholeAsync(DownloadClientType.UsenetBlackhole,
            _ => Redirect("ftp://indexer.example.com/release.nzb"),
            async (downloads, config, factory, folder) =>
            {
                var result = await downloads.AddDownloadWithResultAsync(
                    config, "https://indexer.example.com/getnzb/1", "sports", "Fixture.Release");

                Assert.False(result.Success);
                Assert.Contains("unsupported URL scheme", result.ErrorMessage);
                Assert.Empty(Directory.GetFiles(folder));
            });
    }

    private static async Task WithBlackholeAsync(
        DownloadClientType type,
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        Func<DownloadClientService, DownloadClient, RoutingFactory, string, Task> body)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), "sportarr-blackhole-redirect-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(dataPath, "drop");
        Directory.CreateDirectory(folder);
        try
        {
            var factory = new RoutingFactory(responder);
            var configService = new ConfigService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Sportarr:DataPath"] = dataPath }).Build(),
                NullLogger<ConfigService>.Instance);
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var downloads = new DownloadClientService(factory, NullLoggerFactory.Instance,
                NullLogger<DownloadClientService>.Instance, cache, configService,
                Mock.Of<IRemotePathMappingService>(), new DownloadOwnershipCoordinator());
            var config = new DownloadClient
            {
                Name = "Blackhole fixture", Type = type, Host = "", Enabled = true,
                BlackholeFolder = folder, DisableSslCertificateValidation = true
            };

            await body(downloads, config, factory, folder);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    private sealed class RoutingFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public List<string> ClientNames { get; } = [];

        public HttpClient CreateClient(string name)
        {
            ClientNames.Add(name);
            return new HttpClient(new Handler(responder));
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}

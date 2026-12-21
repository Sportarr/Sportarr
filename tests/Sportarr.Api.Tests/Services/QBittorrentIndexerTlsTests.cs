using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public sealed class QBittorrentIndexerTlsTests
{
    [Theory]
    [InlineData(false, "TorrentResolver")]
    [InlineData(true, "TorrentResolverSkipSsl")]
    public async Task TorrentFetchUsesDownloadClientCertificateSetting(bool disableValidation, string expectedClient)
    {
        var factory = new RecordingFactory();
        var client = new QBittorrentClient(
            new HttpClient(new FailureHandler()), NullLogger<QBittorrentClient>.Instance, factory);
        var config = new DownloadClient
        {
            Name = "qbit-test", Type = DownloadClientType.QBittorrent,
            Host = "localhost", Port = 8080,
            DisableSslCertificateValidation = disableValidation
        };

        await client.AddTorrentWithResultAsync(config, "https://172.24.8.1/file.torrent", "sportarr");

        Assert.Equal(expectedClient, factory.ClientName);
    }

    // The link belongs to the indexer, so the indexer TLS policy decides.
    // A public address always keeps certificate validation.
    [Theory]
    [InlineData("https://indexer.example.com/file.torrent")]
    [InlineData("https://8.8.8.8/file.torrent")]
    [InlineData("http://172.24.8.1/file.torrent")]
    public async Task TorrentFetchKeepsValidationOutsidePrivateHttpsAddresses(string url)
    {
        var factory = new RecordingFactory();
        var client = new QBittorrentClient(
            new HttpClient(new FailureHandler()), NullLogger<QBittorrentClient>.Instance, factory);
        var config = new DownloadClient
        {
            Name = "qbit-test", Type = DownloadClientType.QBittorrent,
            Host = "localhost", Port = 8080,
            DisableSslCertificateValidation = true
        };

        await client.AddTorrentWithResultAsync(config, url, "sportarr");

        Assert.Equal("TorrentResolver", factory.ClientName);
    }

    private sealed class RecordingFactory : IHttpClientFactory
    {
        public string? ClientName { get; private set; }

        public HttpClient CreateClient(string name)
        {
            ClientName = name;
            return new HttpClient(new FailureHandler());
        }
    }

    private sealed class FailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
    }
}

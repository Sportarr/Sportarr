using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public class RTorrentClientExternalDownloadsTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _responseBody;

        public StubHandler(string responseBody) => _responseBody = responseBody;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseBody, Encoding.UTF8, "text/xml")
            });
    }

    private static string Row(string hash, string name, string directory, string label)
    {
        var fields = new[]
        {
            hash, name, "1000", "1000", "0", "1", "0", "0",
            directory, $"{directory}/{name}", label, "1700000000"
        };
        var values = string.Concat(fields.Select(f => $"<value><string>{f}</string></value>"));
        return $"<value><array><data>{values}</data></array></value>";
    }

    private static string Multicall(params string[] rows) =>
        "<?xml version=\"1.0\"?><methodResponse><params><param><value><array><data>" +
        string.Concat(rows) +
        "</data></array></value></param></params></methodResponse>";

    private static DownloadClient Config(string? directory = null) => new()
    {
        Name = "Test rTorrent",
        Type = DownloadClientType.RTorrent,
        Host = "seedbox.example",
        Port = 8443,
        UseSsl = true,
        Category = "sportarr",
        Directory = directory
    };

    private static async Task<List<string>> ListAsync(DownloadClient config, string category, params string[] rows)
    {
        using var handler = new StubHandler(Multicall(rows));
        using var httpClient = new HttpClient(handler);
        var client = new RTorrentClient(httpClient, NullLogger<RTorrentClient>.Instance);

        var results = await client.GetAllDownloadsByCategoryAsync(config, category);
        return results.Select(r => r.DownloadId).ToList();
    }

    [Fact]
    public async Task GetAllDownloadsByCategoryAsync_ExcludesUnlabelledTorrents_WhenNoDirectoryConfigured()
    {
        var ids = await ListAsync(Config(), "sportarr",
            Row("AAA", "UFC.300.1080p", "/downloads", "sportarr"),
            Row("BBB", "Some.Movie.1080p", "/downloads", ""),
            Row("CCC", "Other.Movie.1080p", "/downloads", "radarr"));

        ids.Should().Equal("AAA");
    }

    [Fact]
    public async Task GetAllDownloadsByCategoryAsync_MatchesUnlabelledTorrentsByDirectory()
    {
        var ids = await ListAsync(Config("/downloads/sportarr"), "sportarr",
            Row("AAA", "UFC.300.1080p", "/downloads/sportarr", ""),
            Row("BBB", "Some.Movie.1080p", "/downloads/movies", ""));

        ids.Should().Equal("AAA");
    }
}

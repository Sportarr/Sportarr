using System.Net;
using System.Text;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Regression coverage for issue #482: on a shared rTorrent with a category set
/// and no download directory, every torrent without a d.custom1 label was still
/// listed as an external download, which filled Activity with pending imports
/// for unrelated content. The listing must require a label match or a directory
/// match. Directory-only setups keep working.
/// </summary>
public class RTorrentClientExternalDownloadsTests
{
    private class FakeRTorrentHandler : HttpMessageHandler
    {
        private readonly Func<string, string> _responder;

        public FakeRTorrentHandler(Func<string, string> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responder(body), Encoding.UTF8, "text/xml")
            };
        }
    }

    // Field order matches RTorrentClient.GetTorrentsAsync multicall:
    // hash, name, size, completed, uploaded, state, dlrate, ulrate, directory,
    // base_path, custom1 (label), timestamp.finished.
    private sealed record TorrentRow(string Hash, string Name, string Directory, string Label);

    private static string BuildMulticallResponse(params TorrentRow[] rows)
    {
        var entries = string.Join("", rows.Select(t => $@"
    <value><array><data>
        <value><string>{t.Hash}</string></value>
        <value><string>{t.Name}</string></value>
        <value><i8>1000000000</i8></value>
        <value><i8>1000000000</i8></value>
        <value><i8>0</i8></value>
        <value><i4>1</i4></value>
        <value><i8>0</i8></value>
        <value><i8>0</i8></value>
        <value><string>{t.Directory}</string></value>
        <value><string>{t.Directory}/{t.Name}</string></value>
        <value><string>{t.Label}</string></value>
        <value><i8>0</i8></value>
    </data></array></value>"));

        return $@"<?xml version=""1.0""?>
<methodResponse><params><param><value><array><data>{entries}
</data></array></value></param></params></methodResponse>";
    }

    private static RTorrentClient CreateClient(Func<string, string> responder) =>
        new(new HttpClient(new FakeRTorrentHandler(responder)), NullLogger<RTorrentClient>.Instance);

    private static DownloadClient MakeConfig(string? directory) => new()
    {
        Name = "Test rTorrent",
        Type = DownloadClientType.RTorrent,
        Host = "localhost",
        Port = 8080,
        Directory = directory
    };

    [Fact]
    public async Task GetAllDownloadsByCategoryAsync_ExcludesUnlabelledTorrents_WhenNoDirectoryConfigured()
    {
        // Shared rTorrent with category "sportarr" and no download directory.
        // BBB has no label and CCC has another app's label. Before the fix BBB
        // was listed anyway and showed up in Activity as a pending import.
        var client = CreateClient(_ => BuildMulticallResponse(
            new TorrentRow("AAA", "Sportarr.Release.2026.1080p.WEB.x264", "/downloads", "sportarr"),
            new TorrentRow("BBB", "Unrelated.Show.S01E01.1080p.WEB.x264", "/downloads", ""),
            new TorrentRow("CCC", "Other.Movie.2026.1080p.WEB.x264", "/downloads", "movies")));

        var results = await client.GetAllDownloadsByCategoryAsync(MakeConfig(directory: null), "sportarr");

        results.Select(r => r.DownloadId).Should().Equal("AAA");
    }

    [Fact]
    public async Task GetAllDownloadsByCategoryAsync_MatchesUnlabelledTorrentsByDirectory()
    {
        // Directory-only setup: an unlabelled torrent inside the configured
        // directory is still listed, one outside it is not.
        var client = CreateClient(_ => BuildMulticallResponse(
            new TorrentRow("AAA", "Sportarr.Release.2026.1080p.WEB.x264", "/downloads/sportarr", ""),
            new TorrentRow("BBB", "Other.Movie.2026.1080p.WEB.x264", "/downloads/movies", "")));

        var results = await client.GetAllDownloadsByCategoryAsync(MakeConfig(directory: "/downloads/sportarr"), "");

        results.Select(r => r.DownloadId).Should().Equal("AAA");
    }
}

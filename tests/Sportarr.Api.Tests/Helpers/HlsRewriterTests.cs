using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Helpers;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Helpers;

/// <summary>
/// Playlist references were resolved by hand from the scheme, host and a
/// guessed port, which produced upstream URLs that could not be fetched.
/// </summary>
public class HlsRewriterTests : IDisposable
{
    private readonly HlsProxyTokenStore _tokens = new();

    public void Dispose() => _tokens.Dispose();

    private string ProxiedTarget(string rewrittenLine)
    {
        var marker = "/api/iptv/stream/url?t=";
        var start = rewrittenLine.IndexOf(marker, StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, "the line should have been rewritten to a proxy URL");
        var tail = rewrittenLine[(start + marker.Length)..];
        // On a tag line the proxy URL sits inside quotes.
        var quote = tail.IndexOf('"');
        if (quote >= 0) tail = tail[..quote];
        var token = tail.Split('&')[0];
        _tokens.TryResolve(token, out var url).Should().BeTrue("the token should name a stored URL");
        return url;
    }

    [Fact]
    public void A_protocol_relative_segment_keeps_its_own_host()
    {
        var playlist = "#EXTM3U\n#EXTINF:6,\n//cdn.example.net/live/seg1.ts\n";
        var rewritten = HlsRewriter.RewritePlaylist(playlist, new Uri("https://provider.example/live/index.m3u8"), _tokens);

        ProxiedTarget(rewritten.Split('\n')[2])
            .Should().Be("https://cdn.example.net/live/seg1.ts");
    }

    [Fact]
    public void A_non_standard_port_survives_a_root_relative_segment()
    {
        var playlist = "#EXTM3U\n#EXTINF:6,\n/live/seg1.ts\n";
        var rewritten = HlsRewriter.RewritePlaylist(playlist, new Uri("http://provider.example:8443/hls/index.m3u8"), _tokens);

        ProxiedTarget(rewritten.Split('\n')[2])
            .Should().Be("http://provider.example:8443/live/seg1.ts");
    }

    [Fact]
    public void A_dot_segment_reference_is_normalised()
    {
        var playlist = "#EXTM3U\n#EXTINF:6,\n../segments/seg1.ts\n";
        var rewritten = HlsRewriter.RewritePlaylist(playlist, new Uri("https://provider.example/hls/live/index.m3u8"), _tokens);

        ProxiedTarget(rewritten.Split('\n')[2])
            .Should().Be("https://provider.example/hls/segments/seg1.ts");
    }

    [Fact]
    public void A_key_uri_resolves_the_same_way()
    {
        var playlist = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"//keys.example.net/k1\"\n#EXTINF:6,\nseg1.ts\n";
        var rewritten = HlsRewriter.RewritePlaylist(playlist, new Uri("https://provider.example/hls/index.m3u8"), _tokens);

        ProxiedTarget(rewritten.Split('\n')[1])
            .Should().Be("https://keys.example.net/k1");
    }

    [Fact]
    public void An_absolute_segment_is_left_pointing_where_it_pointed()
    {
        var playlist = "#EXTM3U\n#EXTINF:6,\nhttps://other.example/a/seg1.ts\n";
        var rewritten = HlsRewriter.RewritePlaylist(playlist, new Uri("https://provider.example/hls/index.m3u8"), _tokens);

        ProxiedTarget(rewritten.Split('\n')[2])
            .Should().Be("https://other.example/a/seg1.ts");
    }

    [Fact]
    public void The_rewritten_playlist_holds_no_upstream_host_or_login()
    {
        var playlist =
            "#EXTM3U\n" +
            "#EXT-X-KEY:METHOD=AES-128,URI=\"https://keys.example.net/k1?password=s3cret\"\n" +
            "#EXTINF:6,\n" +
            "http://provider.example:8080/live/myuser/s3cret/1234/seg1.ts\n";
        var rewritten = HlsRewriter.RewritePlaylist(
            playlist, new Uri("http://provider.example:8080/live/myuser/s3cret/1234.m3u8"), _tokens, channelId: 7);

        rewritten.Should().NotContain("provider.example");
        rewritten.Should().NotContain("keys.example.net");
        rewritten.Should().NotContain("myuser");
        rewritten.Should().NotContain("s3cret");
        rewritten.Should().NotContain("url=");
        rewritten.Split('\n')[3].Should().MatchRegex(@"^/api/iptv/stream/url\?t=[A-Za-z0-9_-]{22}&channelId=7$");
        ProxiedTarget(rewritten.Split('\n')[3])
            .Should().Be("http://provider.example:8080/live/myuser/s3cret/1234/seg1.ts");
    }

    [Fact]
    public void A_refreshed_playlist_reuses_the_token_for_the_same_url()
    {
        var playlist = "#EXTM3U\n#EXTINF:6,\nseg1.ts\n";
        var baseUri = new Uri("https://provider.example/hls/index.m3u8");

        var first = HlsRewriter.RewritePlaylist(playlist, baseUri, _tokens);
        var second = HlsRewriter.RewritePlaylist(playlist, baseUri, _tokens);

        second.Should().Be(first);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_missing_token_gets_bad_request(string? token)
    {
        IptvEndpoints.ResolveProxyToken(_tokens, token, out _)
            .Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public void A_url_over_the_ceiling_gets_an_empty_token()
    {
        var longUrl = "https://cdn.example.net/" + new string('a', HlsProxyTokenStore.MaxUrlLength) + ".ts";

        var rewritten = HlsRewriter.RewritePlaylist("#EXTM3U\n#EXTINF:6,\n" + longUrl + "\n", new Uri("https://cdn.example.net/live.m3u8"), _tokens);

        rewritten.Should().Contain("/api/iptv/stream/url?t=\n").And.NotContain(longUrl);
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("https://example.com/seg1.ts")]
    public void An_unknown_token_gets_not_found(string? token)
    {
        var result = IptvEndpoints.ResolveProxyToken(_tokens, token, out _);

        result.Should().NotBeNull();
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public void A_minted_token_resolves_to_its_url()
    {
        var token = _tokens.GetOrCreateToken("https://cdn.example.net/live/seg1.ts");

        IptvEndpoints.ResolveProxyToken(_tokens, token, out var url).Should().BeNull();
        url.Should().Be("https://cdn.example.net/live/seg1.ts");
    }
}

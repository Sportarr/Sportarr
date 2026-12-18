using FluentAssertions;
using Sportarr.Api.Middleware;
using Xunit;

namespace Sportarr.Api.Tests.Middleware;

public class StreamAuthenticationTests
{
    [Theory]
    [InlineData("/api/v1/stream/abc123/playlist.m3u8")]
    [InlineData("/api/v1/stream/abc123/segment001.ts")]
    public void Hls_assets_are_public_for_media_players(string path)
    {
        DynamicAuthenticationMiddleware.IsPublicPath(path, "GET").Should().BeTrue();
    }

    [Theory]
    [InlineData("POST", "/api/v1/stream/123/start")]
    [InlineData("POST", "/api/v1/stream/123/stop")]
    [InlineData("GET", "/api/v1/stream/sessions")]
    [InlineData("GET", "/api/v1/stream/123/start")]
    public void Stream_control_routes_require_authentication(string method, string path)
    {
        DynamicAuthenticationMiddleware.IsPublicPath(path, method).Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/iptv/stream/1")]
    [InlineData("/api/iptv/stream/42")]
    [InlineData("/api/iptv/stream/1/")]
    [InlineData("/api/iptv/stream/url")]
    public void Iptv_stream_proxy_is_public_for_media_players(string path)
    {
        DynamicAuthenticationMiddleware.IsPublicPath(path, "GET").Should().BeTrue();
    }

    // The debug route returns the provider URL, which holds the login.
    [Theory]
    [InlineData("/api/iptv/stream/1/debug")]
    [InlineData("/api/iptv/stream/1//debug")]
    [InlineData("/api/iptv/stream/1/debug/")]
    [InlineData("/api/iptv/stream/1%2fdebug")]
    [InlineData("/api/iptv/stream/-1/debug")]
    [InlineData("/api/iptv/stream/-1")]
    [InlineData("/api/iptv/stream/+1")]
    [InlineData("/api/iptv/stream/url/debug")]
    [InlineData("/api/iptv/stream/")]
    [InlineData("/api/iptv/stream/abc")]
    public void Iptv_stream_debug_and_other_routes_require_authentication(string path)
    {
        DynamicAuthenticationMiddleware.IsPublicPath(path, "GET").Should().BeFalse();
    }
}

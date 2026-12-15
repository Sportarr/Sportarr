using FluentAssertions;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Tests.Helpers;

/// <summary>
/// An install behind a UrlBase serves the SPA at /sportarr/... The build
/// base is './', so the built index.html carries relative asset paths. A
/// deep route like /iptv/channels resolves ./assets/... against its own
/// directory and every chunk 404s. The rewrite makes the paths absolute
/// and prefixes them with the UrlBase.
/// </summary>
public class SpaIndexHtmlRewriterTests
{
    // The asset tags Vite emits into the built index.html.
    private const string ViteShapedHtml = """
        <link rel="icon" href="./logo-badge.svg" />
        <script type="module" crossorigin src="./assets/index-a.js"></script>
        <link rel="stylesheet" crossorigin href="./assets/index-a.css">
        """;

    [Fact]
    public void RewriteAssetPaths_PrefixesRelativePaths_WithTheUrlBase()
    {
        var html = SpaIndexHtmlRewriter.RewriteAssetPaths(ViteShapedHtml, "/sportarr");

        html.Should().Contain("href=\"/sportarr/logo-badge.svg\"");
        html.Should().Contain("src=\"/sportarr/assets/index-a.js\"");
        html.Should().Contain("href=\"/sportarr/assets/index-a.css\"");
        html.Should().NotContain("\"./");
    }

    [Fact]
    public void RewriteAssetPaths_MakesRelativePaths_AbsoluteForEmptyUrlBase()
    {
        var html = SpaIndexHtmlRewriter.RewriteAssetPaths(ViteShapedHtml, "");

        html.Should().Contain("src=\"/assets/index-a.js\"");
        html.Should().Contain("href=\"/assets/index-a.css\"");
        html.Should().NotContain("/sportarr");
        html.Should().NotContain("\"./");
    }

    [Fact]
    public void RewriteAssetPaths_StillPrefixes_AlreadyAbsolutePaths()
    {
        var html = SpaIndexHtmlRewriter.RewriteAssetPaths(
            "<script type=\"module\" src=\"/assets/b.js\"></script>", "/sportarr");

        html.Should().Contain("src=\"/sportarr/assets/b.js\"");
    }
}
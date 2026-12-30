using FluentAssertions;
using Sportarr.Api.Helpers;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Helpers;

/// <summary>
/// Logs travel in support bundles and issue reports. A key written into one
/// is a key the user has to rotate, so these paths must never carry it.
/// </summary>
public class SecretRedactorTests
{
    [Theory]
    [InlineData("http://idx/api?t=search&apikey=abc123", "http://idx/api?t=search&apikey=***")]
    [InlineData("http://idx/dl?passkey=deadbeef&id=7", "http://idx/dl?passkey=***&id=7")]
    [InlineData("http://idx/rss?rsskey=zzz", "http://idx/rss?rsskey=***")]
    [InlineData("http://idx/search?bind_password=abc123", "http://idx/search?bind_password=***")]
    [InlineData("http://user:hunter2@nzbget:6789/jsonrpc", "http://***@nzbget:6789/jsonrpc")]
    [InlineData("https://tv.example/live/viewer/shortpass/42.ts", "https://tv.example/live/***/***/42.ts")]
    [InlineData("https://tv.example/timeshift/viewer/shortpass/60/2026-10-06:12-00/42.ts", "https://tv.example/timeshift/***/***/60/2026-10-06:12-00/42.ts")]
    [InlineData("https://tv.example/streaming/timeshift.php?username=viewer&password=shortpass", "https://tv.example/streaming/timeshift.php?username=***&password=***")]
    [InlineData("https://tv.example/viewer/shortpass/42.ts", "https://tv.example/***/***/42.ts")]
    [InlineData("https://tv.example/viewer/shortpass/42.m3u", "https://tv.example/***/***/42.m3u")]
    [InlineData("https://tv.example/viewer/shortpass/", "https://tv.example/***/***/")]
    [InlineData("(https://tv.example/viewer/shortpass/42.ts)", "(https://tv.example/***/***/42.ts)")]
    [InlineData("[https://tv.example/viewer/shortpass/42.m3u]", "[https://tv.example/***/***/42.m3u]")]
    public void Url_MasksCredentials(string input, string expected)
    {
        SecretRedactor.Url(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("user:pass@feeds.example/list")]
    [InlineData("mytoken123:x@feeds.example/list")]
    [InlineData("localhost:9696/feed")]
    [InlineData("not a url")]
    public void UrlOrigin_MasksTextWithNoHost(string input)
    {
        // The parser reads the part before the first colon as a scheme.
        // That part can be a user name or a token.
        SecretRedactor.UrlOrigin(input).Should().Be("***");
    }

    [Theory]
    [InlineData("https://user:pass@feeds.example:8443/secret/list?token=abc", "https://feeds.example:8443")]
    [InlineData("rtsp://camera.example:554/stream", "rtsp://camera.example:554")]
    public void UrlOrigin_KeepsTheSchemeAndTheHost(string input, string expected)
    {
        SecretRedactor.UrlOrigin(input).Should().Be(expected);
    }

    [Fact]
    public void Url_LeavesAPlainUrlAlone()
    {
        SecretRedactor.Url("http://idx/api?t=caps&cat=5060").Should().Be("http://idx/api?t=caps&cat=5060");
        SecretRedactor.Url("https://example.com/api/v1/").Should().Be("https://example.com/api/v1/");
    }

    [Fact]
    public void Url_MasksAmbiguousBareBaseForPrivacy()
    {
        SecretRedactor.Url("https://example.com/settings/general/")
            .Should().Be("https://example.com/***/***/");
    }

    [Fact]
    public void LogSanitizer_MasksXtreamCredentialsBeforeWritingTheLog()
    {
        LogSanitizer.Sanitize("Recording https://tv.example/live/viewer/shortpass/42.ts")
            .Should().Be("Recording https://tv.example/live/***/***/42.ts");
    }

    [Fact]
    public void Json_MasksANamedProperty()
    {
        SecretRedactor.Json("{\"name\":\"Nzbs\",\"apiKey\":\"abc123\"}")
            .Should().Be("{\"name\":\"Nzbs\",\"apiKey\":\"***\"}");
    }

    [Fact]
    public void Json_MasksTheProwlarrFieldsShape()
    {
        SecretRedactor.Json("{\"fields\":[{\"name\":\"apiKey\",\"value\":\"abc123\"}]}")
            .Should().Be("{\"fields\":[{\"name\":\"apiKey\",\"value\":\"***\"}]}");
    }

    [Fact]
    public void Json_KeepsTheIndexerNameReadable()
    {
        SecretRedactor.Json("{\"name\":\"My Tracker\",\"baseUrl\":\"http://idx\"}")
            .Should().Be("{\"name\":\"My Tracker\",\"baseUrl\":\"http://idx\"}");
    }
}

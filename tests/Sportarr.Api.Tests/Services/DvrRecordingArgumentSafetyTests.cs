using FluentAssertions;
using Sportarr.Api.Helpers;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A recording title comes from the hub or from a guide. ffmpeg gets the
/// output path inside one argument string, so a quote in the title must not
/// end the quoted path and add extra ffmpeg options.
/// </summary>
public class DvrRecordingArgumentSafetyTests
{
    [Theory]
    [InlineData("Game\" -f null -y \"/tmp/x", "Game_ -f null -y _tmp_x")]
    [InlineData("A\\B/C", "A_B_C")]
    public void TheRecordingNameDropsCharactersThatBreakArgumentQuoting(string title, string expected)
    {
        DvrRecordingService.SanitizeFileName(title).Should().Be(expected);
    }

    [Theory]
    [InlineData("Ohio State vs USC")]
    [InlineData("UFC 300: Main Card")]
    [InlineData("Who wins? <Final> * A|B")]
    public void OtherRecordingNameCharactersDoNotChange(string title)
    {
        DvrRecordingService.SanitizeFileName(title).Should().Be(title);
    }

    [Fact]
    public void AQuotedArgumentRefusesAValueWithAQuote()
    {
        var act = () => FFmpegRecorderService.QuoteArgument("/data/dvr/a\" -f null \"b.ts");

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("/data/dvr\"x/Game.ts", "http://host/live", "recording path")]
    [InlineData("/data/dvr/Game.ts", "http://host/live\"x", "stream URL")]
    [InlineData("/data/dvr/Game.ts", "http://host/live", null)]
    public void AQuoteInAPathOrUrlGivesAClearError(string outputPath, string streamUrl, string? expected)
    {
        var problem = FFmpegRecorderService.FindQuoteProblem(streamUrl, outputPath);

        if (expected == null)
            problem.Should().BeNull();
        else
            problem.Should().Contain(expected);
    }

    [Theory]
    [InlineData("/data/dvr/Game.ts", "\"/data/dvr/Game.ts\"")]
    [InlineData("http://host/stream\\", "\"http://host/stream\\\\\"")]
    public void AQuotedArgumentKeepsTheValueAsOneArgument(string value, string expected)
    {
        FFmpegRecorderService.QuoteArgument(value).Should().Be(expected);
    }

    [Theory]
    [InlineData("http://homeassistant.local:8123/api/webhook/secret-id", "http://homeassistant.local:8123")]
    [InlineData("https://n8n.example/webhook/abc-123?x=1", "https://n8n.example")]
    [InlineData("https://user:pass@hooks.example/path", "https://hooks.example")]
    [InlineData("not a url", "***")]
    public void AWebhookLogLineKeepsOnlyTheOrigin(string url, string expected)
    {
        SecretRedactor.UrlOrigin(url).Should().Be(expected);
    }
}

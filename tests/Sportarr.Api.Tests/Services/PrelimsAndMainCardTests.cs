using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue 449. The detector reads a fight card release that names a prelims part
/// and a main card part joined by "&", "+", or "and" as the prelims part, and
/// the accept-any-monitored-part toggle accepts it when a part it names is
/// monitored.
/// </summary>
public class PrelimsAndMainCardTests
{
    [Theory]
    [InlineData("UFC 9999 2020 09 01 Prelims & Main Card 720p WEB-DL", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2020.09.01.Prelims.and.Main.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2020.09.01.Prelims.+.Main.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC Fight Night 280 Prelims & Main Card 720p", "UFC Fight Night 280", null, "Prelims", 1)]
    [InlineData("UFC.9999.2026.09.01.Preliminary.&.Main.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Prelim.Card.&.Main.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Undercard.&.Main.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("ONE.170.2026.09.01.Prelims.&.Main.Card.720p", "ONE 170", "ONE Championship", "Prelims", 1)]
    [InlineData("UFC.9999.2026.09.01.Prelims-Main-Card.720p", "UFC 9999", null, "Main Card", 3)]
    [InlineData("UFC.9999.2026.09.01.Prelims_Main_Card.720p", "UFC 9999", null, "Main Card", 3)]
    [InlineData("ONE.170.2026.09.01.Lead.Card.&.Main.Card.720p", "ONE 170", "ONE Championship", "Prelims", 1)]
    [InlineData("UFC.9999.2026.09.01.Prelims.PPV.1080p", "UFC 9999", null, "Main Card", 3)]
    [InlineData("UFC.9999.2026.09.01.Prelims.&.PPV.1080p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Prelims.and.PPV.1080p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.300.2026.09.01.Prelims.PPV.1080p", "UFC 300", null, "Main Card", 3)]
    [InlineData("UFC.300.2026.09.01.Prelims.&.PPV.1080p", "UFC 300", null, "Prelims", 2)]
    [InlineData("UFC.300.2026.09.01.Prelims.and.PPV.1080p", "UFC 300", null, "Prelims", 2)]
    [InlineData("UFC Fight Night 280 Prelims PPV 720p", "UFC Fight Night 280", null, "Main Card", 2)]
    [InlineData("UFC.9999.2026.09.01.Preliminary.&.PPV.1080p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Undercard.&.PPV.1080p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Preliminary.and.PPV.1080p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Undercard.and.PPV.1080p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("ONE.170.2026.09.01.Prelims.&.PPV.1080p", "ONE 170", "ONE Championship", "Prelims", 1)]
    [InlineData("ONE.170.2026.09.01.Prelims.&.Main.Show.720p", "ONE 170", "ONE Championship", "Prelims", 1)]
    // A bare 'main' is not a Main Card pattern, so the release reads as nothing.
    [InlineData("UFC.9999.2026.09.01.Prelims.Main.720p", "UFC 9999", null, null, 0)]
    public void DetectPart_ReadsJoinedPrelimsAndMainCardTitlesAsPrelims(string title, string eventTitle,
        string? leagueName, string? expectedPart, int expectedNumber)
    {
        var detector = new EventPartDetector(NullLogger<EventPartDetector>.Instance);
        var part = detector.DetectPart(title, "Fighting", eventTitle, leagueName);
        if (expectedPart is null)
        {
            part.Should().BeNull();
            return;
        }
        part.Should().NotBeNull();
        part!.SegmentName.Should().Be(expectedPart);
        part.PartNumber.Should().Be(expectedNumber);
    }

    [Theory]
    [InlineData("UFC.9999.2020.09.01.Prelims.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Preliminary.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Undercard.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Prelim.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Prelims.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.Early.Prelims.&.Main.Card", "UFC 9999", null, "Early Prelims", 1)]
    [InlineData("UFC.9999.Main.Card.&.Prelims.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.Prelims.Andrade.vs.Smith", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2020.09.01.Prelims.&.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Prelims.&.Cards.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Prelims.&.Main.Cards.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2026.09.01.Prelims.&.Main.Events.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2020.09.01.Prelims.+.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC 9999 2020 09 01 Prelims and Card 720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.2020.09.01.Prelims.and.Card.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC Fight Night 280 Prelims & Card 720p", "UFC Fight Night 280", null, "Prelims", 1)]
    [InlineData("ONE.170.2026.09.01.Prelims.&.Card.720p", "ONE 170", "ONE Championship", "Prelims", 1)]
    [InlineData("UFC.9999.Prelims.&.Main.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.Prelims.+.Main.720p", "UFC 9999", null, "Prelims", 2)]
    [InlineData("UFC.9999.Prelims.and.Main.720p", "UFC 9999", null, "Prelims", 2)]
    public void DetectPart_KeepsOtherPrelimsLabels(string title, string eventTitle, string? leagueName,
        string? expectedPart, int expectedNumber)
    {
        var detector = new EventPartDetector(NullLogger<EventPartDetector>.Instance);
        var part = detector.DetectPart(title, "Fighting", eventTitle, leagueName);
        part.Should().NotBeNull();
        part!.SegmentName.Should().Be(expectedPart);
        part.PartNumber.Should().Be(expectedNumber);
    }

}

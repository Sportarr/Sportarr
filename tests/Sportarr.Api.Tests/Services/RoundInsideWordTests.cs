using FluentAssertions;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Sportarr#514: a bare R or W at the end of a word ("Hotspur 19 12", "HDR10")
/// was read as a round number, so the right release was rejected.
/// </summary>
public class RoundInsideWordTests
{
    [Theory]
    [InlineData("EPL 2026/27 Liverpool vs Tottenham Hotspur 19 12 1080pEN60fps Peacock", null)]
    [InlineData("EPL 2026 Liverpool vs Arsenal 2160p HDR10", null)]
    [InlineData("EPL 2026 Liverpool vs West Ham Utd MW 2026 Newcastle vs Brentford Highlights Show 12", null)]
    [InlineData("EPL.2026.R16.Liverpool.vs.Tottenham.Hotspur.1080p", 16)]
    [InlineData("NFL.2026.W05.Bills.vs.Jets.720p", 5)]
    [InlineData("Formula1.2026.Round08.Monaco.Race.1080p", 8)]
    [InlineData("EPL.2026.MW16.Liverpool.vs.Tottenham.Hotspur.1080p", 16)]
    [InlineData("EPL 2026 GW05 Liverpool vs Arsenal 720p", 5)]
    public void ReadsARoundOnlyFromItsOwnMarker(string title, int? round)
    {
        new ReleaseMatchScorer().ParseReleaseTitle(title).RoundNumber.Should().Be(round);
    }
}

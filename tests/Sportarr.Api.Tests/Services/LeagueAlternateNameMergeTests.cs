using FluentAssertions;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The metadata refresh used to replace a league's alternate names with the
/// upstream list, so a name the user added ("Формула 1") was gone after the
/// next refresh. User names are now kept next to upstream's.
/// </summary>
public class LeagueAlternateNameMergeTests
{
    [Fact]
    public void KeepsANameTheUserAdded()
    {
        LeagueEventSyncService.MergeAlternateNames("F1", "F1, Формула 1")
            .Should().Be("F1, Формула 1");
    }

    [Fact]
    public void StaysTheSameOnTheNextRefresh()
    {
        var first = LeagueEventSyncService.MergeAlternateNames("F1, Formula One", "Формула 1");
        first.Should().Be("F1, Formula One, Формула 1");
        LeagueEventSyncService.MergeAlternateNames("F1, Formula One", first)
            .Should().Be(first);
    }

    [Fact]
    public void TakesUpstreamWhenNothingWasSet()
    {
        LeagueEventSyncService.MergeAlternateNames("F1", null).Should().Be("F1");
        LeagueEventSyncService.MergeAlternateNames("F1", "f1").Should().Be("F1");
    }

    [Fact]
    public void LeavesExistingNamesWhenUpstreamHasNone()
    {
        LeagueEventSyncService.MergeAlternateNames(null, "Формула 1").Should().Be("Формула 1");
        LeagueEventSyncService.MergeAlternateNames("", null).Should().BeNull();
    }
}

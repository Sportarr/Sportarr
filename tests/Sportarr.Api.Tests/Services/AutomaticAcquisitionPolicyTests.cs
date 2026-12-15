using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The per-league automatic acquisition windows (issue #281). Event age,
/// not release publish age. Defaults are enabled and unlimited, the cutoff
/// is inclusive, the two windows are independent, and a restrictive policy
/// cannot verify pack coverage.
/// </summary>
public class AutomaticAcquisitionPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static League League(int missingDays = 0, int upgradeDays = 0,
        bool missingEnabled = true, bool upgradeEnabled = true) => new()
    {
        Name = "UFC",
        Sport = "Fighting",
        AutomaticMissingEnabled = missingEnabled,
        AutomaticMissingMaxAgeDays = missingDays,
        AutomaticUpgradeEnabled = upgradeEnabled,
        AutomaticUpgradeMaxAgeDays = upgradeDays,
    };

    [Fact]
    public void ADefaultLeagueNeverRefuses()
    {
        var league = new League { Name = "UFC", Sport = "Fighting" };
        var tenYearsOld = Now.AddYears(-10);
        Assert.True(league.AutomaticMissingEnabled);
        Assert.True(league.AutomaticUpgradeEnabled);
        Assert.Equal(0, league.AutomaticMissingMaxAgeDays);
        Assert.Equal(0, league.AutomaticUpgradeMaxAgeDays);
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(league, tenYearsOld, hasFile: false, Now));
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(league, tenYearsOld, hasFile: true, Now));
    }

    [Fact]
    public void AMissingSwitchOffRefusesWithThePlainReason()
    {
        var refusal = AutomaticAcquisitionPolicy.RefusalReason(
            League(missingEnabled: false), Now.AddDays(-1), hasFile: false, Now);
        Assert.Equal("Automatic missing downloads are disabled for this league", refusal);
    }

    [Fact]
    public void AnUpgradeSwitchOffRefusesWithThePlainReason()
    {
        var refusal = AutomaticAcquisitionPolicy.RefusalReason(
            League(upgradeEnabled: false), Now.AddDays(-1), hasFile: true, Now);
        Assert.Equal("Automatic upgrade downloads are disabled for this league", refusal);
    }

    [Fact]
    public void AFifteenDayEventIsOutsideTheFourteenDayMissingWindow()
    {
        var refusal = AutomaticAcquisitionPolicy.RefusalReason(
            League(missingDays: 14), Now.AddDays(-15), hasFile: false, Now);
        Assert.Equal("Event is outside the 14-day automatic missing downloads window", refusal);
    }

    [Fact]
    public void AnEventExactlyAtTheCutoffIsEligible()
    {
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            League(missingDays: 14), Now.AddDays(-14), hasFile: false, Now));
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            League(upgradeDays: 7), Now.AddDays(-7), hasFile: true, Now));
    }

    [Fact]
    public void AZeroWindowIsUnlimitedEvenForATenYearOldEvent()
    {
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            League(missingDays: 0), Now.AddYears(-10), hasFile: false, Now));
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            League(upgradeDays: 0), Now.AddYears(-10), hasFile: true, Now));
    }

    [Fact]
    public void TheTwoWindowsAreIndependent()
    {
        var league = League(missingDays: 30, upgradeDays: 7);
        var fourteenDaysOld = Now.AddDays(-14);

        // No file: the missing window (30) decides, and the event is inside it.
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(league, fourteenDaysOld, hasFile: false, Now));

        // With a file: the upgrade window (7) decides, and the event is outside it.
        Assert.Equal("Event is outside the 7-day automatic upgrade window",
            AutomaticAcquisitionPolicy.RefusalReason(league, fourteenDaysOld, hasFile: true, Now));
    }

    [Fact]
    public void ARestrictivePolicyRefusesAPack()
    {
        // A window above 0 on the missing side.
        Assert.Equal("pack coverage cannot be verified", AutomaticAcquisitionPolicy.RefusalReason(
            League(missingDays: 14), Now.AddDays(-1), hasFile: false, Now, isPack: true));

        // A switch off.
        Assert.Equal("pack coverage cannot be verified", AutomaticAcquisitionPolicy.RefusalReason(
            League(missingEnabled: false), Now.AddDays(-1), hasFile: false, Now, isPack: true));

        // A window above 0 on the upgrade side.
        Assert.Equal("pack coverage cannot be verified", AutomaticAcquisitionPolicy.RefusalReason(
            League(upgradeDays: 7), Now.AddDays(-1), hasFile: true, Now, isPack: true));
    }

    [Fact]
    public void AnUnlimitedPolicyJudgesPacksNormally()
    {
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            League(), Now.AddYears(-10), hasFile: false, Now, isPack: true));
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            League(), Now.AddYears(-10), hasFile: true, Now, isPack: true));
    }

    [Fact]
    public void ANonPackReleaseIsJudgedByTheWindowsAlone()
    {
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            League(missingDays: 14), Now.AddDays(-1), hasFile: false, Now, isPack: false));
        Assert.Equal("Event is outside the 14-day automatic missing downloads window",
            AutomaticAcquisitionPolicy.RefusalReason(
                League(missingDays: 14), Now.AddDays(-15), hasFile: false, Now, isPack: false));
    }

    [Fact]
    public void TheFieldOverloadMatchesTheLeagueOverload()
    {
        var league = League(missingDays: 14);
        Assert.Equal(
            AutomaticAcquisitionPolicy.RefusalReason(league, Now.AddDays(-15), hasFile: false, Now),
            AutomaticAcquisitionPolicy.RefusalReason(true, 14, true, 0, Now.AddDays(-15), false, Now));
        Assert.Equal(
            AutomaticAcquisitionPolicy.RefusalReason(league, Now.AddDays(-1), hasFile: false, Now, isPack: true),
            AutomaticAcquisitionPolicy.RefusalReason(true, 14, true, 0, Now.AddDays(-1), false, Now, isPack: true));
    }

    [Fact]
    public void ANullLeagueHasNoPolicy()
    {
        Assert.Null(AutomaticAcquisitionPolicy.RefusalReason(
            null, Now.AddYears(-10), hasFile: false, Now, isPack: true));
    }
}

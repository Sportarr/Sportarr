using System.Reflection;
using Sportarr.Api.Models;
using Xunit;

namespace Sportarr.Api.Tests.Helpers;

/// <summary>
/// The resolver and the per-type map are only touched through reflection so
/// these tests compile against the pre-fix code, where the map and the
/// resolver type do not exist yet - the pre-fix assertions then fail on
/// values, not on a build error.
/// </summary>
public class SessionTypeRetentionResolverTests
{
    private static MethodInfo? FindMethod(string name) =>
        typeof(League).Assembly.GetType("Sportarr.Api.Helpers.SessionTypeRetentionResolver")
            ?.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == name);

    private static League MakeLeague(string name, string sport, string? map)
    {
        var league = new League { Name = name, Sport = sport };
        typeof(League).GetProperty("SessionTypeRetentionDays")?.SetValue(league, map);
        return league;
    }

    private static int? Resolve(League league, string title)
    {
        var method = FindMethod("Resolve");
        if (method == null)
            return null;
        return method.Invoke(null, new object[] { league, title }) is int days ? days : null;
    }

    private static int EffectiveDays(League league, string title)
    {
        var method = FindMethod("EffectiveDays");
        if (method == null)
            return -1;
        return (int)(method.Invoke(null, new object[] { league, title }) ?? -1);
    }

    private static bool TryNormalize(string raw, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        var method = FindMethod("TryNormalize");
        if (method == null)
            return false;
        var args = new object?[] { raw, null, null };
        var ok = (bool)(method.Invoke(null, args) ?? false);
        normalized = args[1] as string;
        error = args[2] as string;
        return ok;
    }

    [Fact]
    public void Resolve_MapsF1SessionToDays()
    {
        var league = MakeLeague("Formula 1", "Motorsport", "{\"Qualifying\":14,\"Race\":0}");

        Assert.Equal(14, Resolve(league, "Monaco Grand Prix - Qualifying"));
        Assert.Equal(0, Resolve(league, "Monaco Grand Prix - Race"));
        Assert.Null(Resolve(league, "Monaco Grand Prix - Practice 1"));
        Assert.Null(Resolve(league, "Unknown Title"));
    }

    [Fact]
    public void Resolve_IsCaseInsensitiveAndNullOnBadJson()
    {
        var league = MakeLeague("Formula 1", "Motorsport", "{\"qualifying\":7}");

        Assert.Equal(7, Resolve(league, "Monaco Grand Prix - Qualifying"));

        var badLeague = MakeLeague("Formula 1", "Motorsport", "not json");
        Assert.Null(Resolve(badLeague, "Monaco Grand Prix - Qualifying"));
    }

    [Fact]
    public void EffectiveDays_FallsBackToLeagueWindow()
    {
        var league = MakeLeague("Formula 1", "Motorsport", "{\"Qualifying\":14}");
        league.RetentionDays = 30;

        Assert.Equal(14, EffectiveDays(league, "Monaco Grand Prix - Qualifying"));
        Assert.Equal(30, EffectiveDays(league, "Monaco Grand Prix - Race"));
        Assert.Equal(30, EffectiveDays(league, "Unknown Title"));

        var noMap = MakeLeague("Formula 1", "Motorsport", null);
        noMap.RetentionDays = 7;
        Assert.Equal(7, EffectiveDays(noMap, "Monaco Grand Prix - Qualifying"));
    }

    [Fact]
    public void TryNormalize_RejectsNegativeAndBadJson_NormalizesEmpty()
    {
        Assert.False(TryNormalize("{\"Race\":-1}", out var normalized, out var error));
        Assert.Null(normalized);
        Assert.NotNull(error);

        Assert.False(TryNormalize("[1]", out normalized, out error));
        Assert.Null(normalized);
        Assert.NotNull(error);

        Assert.True(TryNormalize("{}", out normalized, out _));
        Assert.Null(normalized);

        Assert.True(TryNormalize("", out normalized, out _));
        Assert.Null(normalized);

        Assert.True(TryNormalize("{\"Qualifying\":14}", out normalized, out _));
        Assert.Equal("{\"Qualifying\":14}", normalized);
    }
}

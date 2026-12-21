using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Validators;

/// <summary>
/// The endpoint that sets a channel's quality by hand (#505) validates its
/// body: a whole score in 0 to 1000, a short label, and no label without a
/// score.
/// </summary>
public class SetChannelQualityRequestValidatorTests
{
    // The request type and the validator are new in this fix. The tests reach
    // both through reflection so this file also builds against the code
    // before the fix. There the lookup finds nothing and every case fails on
    // the missing validator, not on the build.

    private static object? NewRequest(int? score, string? label)
    {
        var type = typeof(IptvChannel).Assembly.GetType("Sportarr.Api.Models.SetChannelQualityRequest");
        if (type == null)
            return null;
        var request = Activator.CreateInstance(type);
        type.GetProperty("Score")!.SetValue(request, score);
        type.GetProperty("Label")!.SetValue(request, label);
        return request;
    }

    private static bool IsValid(int? score, string? label)
    {
        var request = NewRequest(score, label);
        var validatorType = typeof(IptvSourceService).Assembly
            .GetType("Sportarr.Api.Validators.SetChannelQualityRequestValidator");
        var validator = validatorType == null ? null : Activator.CreateInstance(validatorType);

        (request != null && validator != null).Should().BeTrue("the fix adds the request and its validator");

        var validate = validatorType!.GetMethod("Validate", new[] { request!.GetType() })!;
        var result = validate.Invoke(validator, new object[] { request });
        return (bool)result!.GetType().GetProperty("IsValid")!.GetValue(result)!;
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1001)]
    public void ScoreOutsideTheRangeIsRejected(int score)
    {
        IsValid(score, null).Should().BeFalse();
    }

    [Fact]
    public void LabelWithoutScoreIsRejected()
    {
        IsValid(null, "FHD").Should().BeFalse();
    }

    [Fact]
    public void ScoreWithLabelIsAccepted()
    {
        IsValid(350, "FHD").Should().BeTrue();
    }
}

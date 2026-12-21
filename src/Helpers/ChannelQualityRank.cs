using Sportarr.Api.Models;

namespace Sportarr.Api.Helpers;

/// <summary>
/// The quality score one channel contributes to a ranking. A manual
/// override wins. Otherwise the last measurement from a finished
/// recording wins over the name. The name score is the fallback.
/// </summary>
public static class ChannelQualityRank
{
    // A frame rate of 45 or more counts as a high frame rate stream.
    private const double HighFrameRate = 45;

    // The bonus stays under one resolution band (100), so a 50 fps
    // channel only outranks a 25 fps channel of the same resolution.
    private const int FrameRateBonus = 50;

    public static int Score(IptvChannel channel, int fallbackScore)
    {
        if (channel.QualityScoreIsManual)
            return channel.QualityScore;

        if (channel.MeasuredHeight is int height)
        {
            var band = height switch
            {
                >= 2160 => 400,
                >= 1080 => 300,
                >= 720 => 200,
                _ => 100,
            };
            return channel.MeasuredFrameRate >= HighFrameRate ? band + FrameRateBonus : band;
        }

        return fallbackScore;
    }
}

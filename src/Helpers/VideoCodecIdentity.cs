namespace Sportarr.Api.Helpers;

public static class VideoCodecIdentity
{
    public static bool Matches(string? reference, string? candidate)
    {
        if (string.IsNullOrEmpty(reference) || string.IsNullOrEmpty(candidate))
            return true;

        return Normalize(reference) == Normalize(candidate);
    }

    // A file record holds names such as "MPEG-2", and a release holds tokens
    // such as "MPEG2". One name for each codec lets the two match.
    private static string Normalize(string value) =>
        (MediaInfoNames.VideoCodec(value) ?? value).Trim().ToUpperInvariant();
}

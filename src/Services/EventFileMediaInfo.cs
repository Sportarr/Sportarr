using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Sets the audio codec and language fields of a file record.
///
/// docs/development/integration-api.md promises these fields to consumers.
/// The audio codec that the probe read comes first, and the codec token in
/// the name is the fallback. Languages come only from the file, so they stay
/// empty when the probe could not read it.
///
/// The video codec is not set here. Each import path stores it as it always
/// did, because the compatibility API sends the stored value as it is.
/// </summary>
public static class EventFileMediaInfo
{
    /// <summary>
    /// Set the fields of a new file record. The caller applies the user's own
    /// overrides after this call, so they still win.
    /// </summary>
    public static void Set(EventFile file, ParsedFileInfo parsed)
    {
        file.AudioCodec = parsed.FileAudioCodec ?? MediaInfoNames.AudioCodec(parsed.AudioCodec);
        file.Languages = MediaInfoNames.LanguageNames(parsed.DetectedLanguages);
        // A file that ffprobe could not read stays open for the background probe.
        file.MediaProbedAt = parsed.MediaProbed ? DateTime.UtcNow : null;
    }

    /// <summary>
    /// Record that the user set the languages. The background probe then
    /// leaves them as they are, also an empty list.
    /// </summary>
    public static void MarkUserSet(EventFile file) => file.MediaProbedAt ??= DateTime.UtcNow;

    /// <summary>
    /// Fill the gaps of a file record that already exists. A stored value
    /// always stays. Returns true when a field changed.
    /// </summary>
    public static bool Fill(EventFile file, bool probed, string? audioCodec, IReadOnlyCollection<string>? languages)
    {
        var changed = false;
        // A record that a probe or a user made final keeps its languages,
        // also an empty list that the user cleared.
        var open = file.MediaProbedAt == null;

        var audio = MediaInfoNames.AudioCodec(audioCodec);
        if (audio != null && string.IsNullOrWhiteSpace(file.AudioCodec))
        {
            file.AudioCodec = audio;
            changed = true;
        }

        if (probed && open && languages != null && languages.Count > 0 &&
            (file.Languages == null || file.Languages.Count == 0))
        {
            file.Languages = MediaInfoNames.LanguageNames(languages);
            changed = true;
        }

        if (probed && open)
        {
            file.MediaProbedAt = DateTime.UtcNow;
            changed = true;
        }

        return changed;
    }

    /// <summary>Fill the gaps of a file record from a parse of its file.</summary>
    public static bool Fill(EventFile file, ParsedFileInfo parsed)
    {
        return Fill(file, parsed.MediaProbed, parsed.FileAudioCodec ?? parsed.AudioCodec, parsed.DetectedLanguages);
    }

    /// <summary>Fill the gaps of a file record from a probe of its file.</summary>
    public static bool Fill(EventFile file, MediaFileInspection probe)
    {
        return Fill(file, true, probe.FileAudioCodec, probe.Languages);
    }

    /// <summary>True when no probe read the file and no user saved its languages.</summary>
    public static bool NeedsProbe(EventFile file) => file.MediaProbedAt == null;
}

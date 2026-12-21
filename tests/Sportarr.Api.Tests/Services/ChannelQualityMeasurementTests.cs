using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A finished recording's probe saves what the stream really delivered, so
/// channel ranking can use the measurement instead of the channel name (#505).
/// </summary>
public class ChannelQualityMeasurementTests
{
    [Fact]
    public async Task ProbeRecordsTheChannelsLastMeasurement()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection)
            .Options);
        await db.Database.EnsureCreatedAsync();

        var source = new IptvSource { Name = "Playlist", Url = "http://iptv.test/m3u", IsActive = true };
        db.IptvSources.Add(source);
        await db.SaveChangesAsync();

        var channel = new IptvChannel
        {
            Name = "UK: TNT Sports 2",
            StreamUrl = "http://iptv.test/tnt2.uk",
            SourceId = source.Id,
            IsEnabled = true,
        };
        db.IptvChannels.Add(channel);
        await db.SaveChangesAsync();

        var directory = Path.Combine(Path.GetTempPath(), "sportarr-quality-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var outputPath = Path.Combine(directory, "capture.ts");
            await File.WriteAllTextAsync(outputPath, "stub");

            var service = new DvrRecordingService(
                NullLogger<DvrRecordingService>.Instance,
                db,
                new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, null!, null!),
                null!, null!, null!, null!, null!, null!, null!, null!);

            var recording = new DvrRecording
            {
                Id = 1,
                ChannelId = channel.Id,
                Title = "Team A vs Team B",
                Status = DvrRecordingStatus.Completed,
                ScheduledStart = DateTime.UtcNow.AddHours(-3),
                ScheduledEnd = DateTime.UtcNow,
                OutputPath = outputPath,
            };

            await ProbeAsync(service, recording, MeasuredStream());

            db.ChangeTracker.Clear();
            var stored = await db.IptvChannels.AsNoTracking().SingleAsync(c => c.Id == channel.Id);
            MeasuredValue(stored, "MeasuredHeight").Should().Be(1080);
            MeasuredValue(stored, "MeasuredFrameRate").Should().Be(50.0);
            MeasuredValue(stored, "MeasuredBitRate").Should().Be(9300000L);
            MeasuredValue(stored, "MeasuredAt").Should().NotBeNull();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The probe seam, the probe call and the measured fields are new in this
    // fix. The test reaches them through reflection so this file also builds
    // against the code before the fix. There the real recorder probes the
    // stub file, finds no ffprobe, and the channel keeps no measurement.

    /// <summary>
    /// The reporter's measurement of "UK: TNT Sports 2": 1920x1080 at 50 fps
    /// and 9.3 Mbps.
    /// </summary>
    private static MediaProbeResult MeasuredStream() => new()
    {
        Success = true,
        Width = 1920,
        Height = 1080,
        VideoCodec = "h264",
        FrameRate = 50,
        VideoBitrate = 9300000,
    };

    private static async Task<MediaProbeResult?> ProbeAsync(
        DvrRecordingService service, DvrRecording recording, MediaProbeResult measured)
    {
        var method = typeof(DvrRecordingService).GetMethod("ProbeCompletedOutputAsync")!;
        var arguments = method.GetParameters().Length == 2
            ? new object?[] { recording, (Func<string, Task<MediaProbeResult>>)(_ => Task.FromResult(measured)) }
            : new object?[] { recording };
        return await (Task<MediaProbeResult?>)method.Invoke(service, arguments)!;
    }

    private static object? MeasuredValue(object channel, string property) =>
        channel.GetType().GetProperty(property)?.GetValue(channel);
}

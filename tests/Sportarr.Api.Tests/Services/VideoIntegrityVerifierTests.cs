using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Helpers;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The verifier keeps the ffmpeg decode off the monitor's poll loop: one
/// check per file state, started once, and its finished result cached for
/// the import's retries.
/// </summary>
public class VideoIntegrityVerifierTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "sportarr-517-verifier-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task FirstCallStartsTheCheckOnceAndLaterCallsReuseTheResult()
    {
        var runs = 0;
        var verifier = NewVerifier((_, _) => { runs++; return Task.FromResult(VideoIntegrityOutcome.Damaged); });
        var file = WriteFile("race.mkv", 1024);

        verifier.GetOrStart(file).Should().BeNull(because: "the check is still running");

        (await WaitUntilFinishedAsync(verifier, file)).Should().Be(VideoIntegrityOutcome.Damaged);

        verifier.GetOrStart(file).Should().Be(VideoIntegrityOutcome.Damaged,
            because: "the cached result is reused without a second decode");
        runs.Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentCallsDoNotStartTheCheckTwice()
    {
        var runs = 0;
        var gate = new TaskCompletionSource<VideoIntegrityOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifier = NewVerifier((_, _) => { runs++; return gate.Task; });
        var file = WriteFile("race.mkv", 2048);

        var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(() => verifier.GetOrStart(file))).ToArray();
        var results = await Task.WhenAll(calls);

        results.Should().OnlyContain(r => r == null, because: "one file state holds one running check");
        runs.Should().Be(1, because: "the duplicate starts find the running check");

        gate.SetResult(VideoIntegrityOutcome.Verified);
        (await WaitUntilFinishedAsync(verifier, file)).Should().Be(VideoIntegrityOutcome.Verified);
    }

    [Fact]
    public async Task AChangedFileGetsANewCheck()
    {
        var runs = 0;
        var verifier = NewVerifier((_, _) => { runs++; return Task.FromResult(VideoIntegrityOutcome.Verified); });
        var file = WriteFile("race.mkv", 1024);

        verifier.GetOrStart(file);
        (await WaitUntilFinishedAsync(verifier, file)).Should().Be(VideoIntegrityOutcome.Verified);

        File.AppendAllText(file, new string('x', 512));

        verifier.GetOrStart(file).Should().BeNull(because: "the changed file is a new cache key");
        (await WaitUntilFinishedAsync(verifier, file)).Should().Be(VideoIntegrityOutcome.Verified);
        runs.Should().Be(2, because: "only the changed file is decoded again");
    }

    private VideoIntegrityVerifier NewVerifier(Func<string, CancellationToken, Task<VideoIntegrityOutcome>> check)
    {
        Directory.CreateDirectory(_directory);
        var config = new ConfigService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _directory })
                .Build(),
            NullLogger<ConfigService>.Instance);
        var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
        return new VideoIntegrityVerifier(config, recorder, Mock.Of<IHostApplicationLifetime>(),
            NullLogger<VideoIntegrityVerifier>.Instance)
        {
            CheckAsync = check
        };
    }

    private string WriteFile(string name, int bytes)
    {
        Directory.CreateDirectory(_directory);
        var file = Path.Combine(_directory, name);
        File.WriteAllBytes(file, new byte[bytes]);
        return file;
    }

    private static async Task<VideoIntegrityOutcome> WaitUntilFinishedAsync(VideoIntegrityVerifier verifier, string path)
    {
        // The check finishes on a background task; poll until its outcome is cached.
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (verifier.GetOrStart(path) is { } outcome) return outcome;
            await Task.Delay(10);
        }
        throw new TimeoutException("The background video integrity check never finished.");
    }
}

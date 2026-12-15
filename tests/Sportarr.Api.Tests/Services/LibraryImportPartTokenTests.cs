using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A remuxed part file keeps its part. The File Watcher sees a tracked
/// .mp4 replaced by a .mkv of the same name and runs a Library Import on
/// it. The file name carries Sportarr's own "- ptN -" marker and an id
/// token, but no part word, so the import read the file as the whole
/// event and renamed it without {Part}. The ptN number now names the
/// part through the matched event's own segment set.
/// </summary>
public class LibraryImportPartTokenTests
{
    // The reporter's real file names and event title.
    private const string PtTwoName =
        "UFC - S2026E58 - pt2 - UFC 335 Oliveira vs Lopes - WEBDL-1080p [BB] sportarr-ev-2609707.mkv";
    private const string PtOneName =
        "UFC - S2026E58 - pt1 - UFC 335 Oliveira vs Lopes - WEBDL-1080p [BB] sportarr-ev-2609707.mkv";

    [Fact]
    public async Task ARemuxedPtTwoFileKeepsItsPart()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(title: "UFC 335 Oliveira vs Lopes");
        var source = WriteSource(rig, PtTwoName);

        var result = await ImportAsTheWatcherDoesAsync(rig, source);

        result.Errors.Should().BeEmpty(string.Join("; ", result.Errors));
        result.Imported.Should().ContainSingle();
        var file = await SingleFileAsync(rig);
        file.PartName.Should().Be("Prelims");
        file.PartNumber.Should().Be(2);
        Path.GetFileName(file.FilePath).Should().Be("UFC 335 Oliveira vs Lopes - pt2 - Prelims.mkv",
            "the renamed file keeps the pt2 marker, so the parts stay stacked");
    }

    [Fact]
    public async Task APtOneFileIsNotSkippedBesideAPartlessHeldFile()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(title: "UFC 335 Oliveira vs Lopes");
        var root = rig.Db.RootFolders.AsNoTracking().Single().Path;
        var heldPath = Path.Combine(root, "UFC 335 Oliveira vs Lopes - 1080p WEB-DL.mkv");
        await File.WriteAllBytesAsync(heldPath, Encoding.UTF8.GetBytes(new string('x', 4096)));
        rig.Db.EventFiles.Add(new EventFile
        {
            EventId = rig.Event.Id, FilePath = heldPath, Exists = true,
            PartName = null, PartNumber = null, Quality = "WEBDL-1080p",
        });
        rig.Event.HasFile = true;
        await rig.Db.SaveChangesAsync();

        var source = WriteSource(rig, PtOneName);
        var result = await ImportAsTheWatcherDoesAsync(rig, source);

        result.Rejected.Should().BeEmpty(
            "the event holding a partless file is not a reason to skip the pt1 part");
        result.Imported.Should().ContainSingle();
        rig.Db.ChangeTracker.Clear();
        var pt1 = (await rig.Db.EventFiles.AsNoTracking().ToListAsync())
            .Single(f => f.EventId == rig.Event.Id && f.PartNumber == 1);
        pt1.PartName.Should().Be("Early Prelims");
    }

    [Fact]
    public async Task APtTokenMapsThroughTheEventsOwnSegmentSet()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(title: "UFC Fight Night 999");
        var source = WriteSource(rig, "UFC - S2026E58 - pt2 - UFC Fight Night 999 - WEBDL-1080p.mkv");

        var result = await ImportAsTheWatcherDoesAsync(rig, source);

        result.Errors.Should().BeEmpty(string.Join("; ", result.Errors));
        result.Imported.Should().ContainSingle();
        var file = await SingleFileAsync(rig);
        file.PartName.Should().Be("Main Card", "a Fight Night has no Early Prelims, so pt2 is the Main Card");
        file.PartNumber.Should().Be(2);
    }

    [Fact]
    public async Task APtTokenSurvivesAnEventWithoutALeague()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(title: "UFC 335 Oliveira vs Lopes");
        // An event can carry no league. The part analysis then has no league
        // context, but the pt2 token still names the part.
        rig.Event.LeagueId = null;
        rig.Event.League = null;
        await rig.Db.SaveChangesAsync();
        var source = WriteSource(rig, PtTwoName);

        var result = await ImportAsTheWatcherDoesAsync(rig, source);

        result.Errors.Should().BeEmpty(string.Join("; ", result.Errors));
        result.Imported.Should().ContainSingle();
        var file = await SingleFileAsync(rig);
        file.PartName.Should().Be("Prelims", "the pt2 token names the part without a league");
        file.PartNumber.Should().Be(2);
    }

    // The File Watcher imports a file it found in a library folder this way:
    // the event is named, and a held file is only replaced by an upgrade.
    private static Task<ImportResult> ImportAsTheWatcherDoesAsync(PartIdentityIntegrationHarness rig, string source) =>
        rig.Services.GetRequiredService<LibraryImportService>().ImportFilesAsync(new List<FileImportRequest>
        {
            new() { FilePath = source, EventId = rig.Event.Id, OnlyIfUpgrade = true },
        });

    private static string WriteSource(PartIdentityIntegrationHarness rig, string name)
    {
        var root = rig.Db.RootFolders.AsNoTracking().Single().Path;
        var source = Path.Combine(root, name);
        File.WriteAllBytes(source, Encoding.UTF8.GetBytes(new string('x', 4096)));
        return source;
    }

    private static async Task<EventFile> SingleFileAsync(PartIdentityIntegrationHarness rig)
    {
        rig.Db.ChangeTracker.Clear();
        return await rig.Db.EventFiles.AsNoTracking().SingleAsync(f => f.EventId == rig.Event.Id);
    }
}

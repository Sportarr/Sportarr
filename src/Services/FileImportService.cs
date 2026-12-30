using System.Runtime.InteropServices;
using System.Text.Json;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Sportarr.Api.Services;

public sealed record ImportVideoCandidate(string RelativePath, long Size);

public sealed class SelectedVideoUnavailableException : Exception
{
    public SelectedVideoUnavailableException() : base("The selected video is no longer in this download. Choose a file again.") { }
}

/// <summary>
/// Thrown by the import path when a file in the download folder matches
/// a category the indexer's FailDownloads policy says should be treated
/// as a hard fail (rather than a soft "warn but keep importing"). The
/// monitor service catches this specifically and skips the retry-count
/// loop — straight to Failed status, which triggers the existing
/// blocklist + research pipeline. Message is the user-facing reason.
/// </summary>
public class IndexerFailDownloadException : Exception
{
    public FailDownloads Reason { get; }

    public IndexerFailDownloadException(FailDownloads reason, string message) : base(message)
    {
        Reason = reason;
    }
}

/// <summary>
/// Thrown by the import path when the download client itself signaled
/// the download as failed — typically by leaving the folder named with
/// a "working folder" prefix like _FAILED_ or _UNPACK_ (SABnzbd's
/// post-processing failure marker; matched against
/// Config.DownloadClientWorkingFolders). Without this guard, an
/// unpack-failed SAB download would keep getting re-grabbed forever —
/// the import retries 3× into the empty FAILED folder, the release
/// never lands on the blocklist, and the next RSS sync grabs the same
/// broken NZB. Catching this in the monitor pins to Failed on the
/// first attempt so HandleFailedDownload's existing blocklist + retry
/// search runs.
/// </summary>
public class DownloadFailedException : Exception
{
    public DownloadFailedException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when a completed download contains only packed archives (.rar/.zip/...)
/// and no video files yet. Unlike <see cref="DownloadFailedException"/> this is NOT
/// terminal: an external extractor (e.g. unpackerr) may still be running, so the
/// monitor holds the item as ImportPending and retries within a grace window instead
/// of blocklisting it and, worse, deleting a healthy still-seeding torrent.
/// </summary>
public class ExtractionPendingException : Exception
{
    public ExtractionPendingException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when the selected video file exists but its bytes haven't finished
/// landing on disk — it is 0 bytes, or its size changed between two probes.
/// Happens when the download client reports "completed" but the path Sportarr
/// reads is filled asynchronously (remote-seedbox mirror synced by rclone or
/// similar, slow copy into the watched path). NOT terminal: the monitor holds
/// the item as ImportPending and retries on every poll without burning retry
/// budget, because importing the placeholder would transfer a 0-byte/partial
/// file over a possibly good one already at the destination.
/// </summary>
public class FileNotReadyException : Exception
{
    public FileNotReadyException(string message) : base(message)
    {
    }
}

/// <summary>
/// Handles importing downloaded media files into the library
/// </summary>
public class FileImportService : IFileImportService
{
    private readonly SportarrDbContext _db;
    private readonly MediaFileParser _parser;
    private readonly FileNamingService _namingService;
    private readonly DownloadClientService _downloadClientService;
    private readonly EventPartDetector _partDetector;
    private readonly ConfigService _configService;
    private readonly ImportFileSuppressionService _importFileSuppression;
    private readonly DiskSpaceService _diskSpaceService;
    private readonly EpisodeNumberResolver _episodeNumberResolver;
    private readonly NotificationService _notificationService;
    private readonly CustomFormatService _customFormatService;
    private readonly IRemotePathMappingService _pathMappingService;
    private readonly IMetadataWriterService _metadataWriterService;
    private readonly ILogger<FileImportService> _logger;
    private readonly VideoIntegrityVerifier _videoIntegrityVerifier;
    private readonly ReleaseChoiceReporter? _releaseChoiceReporter;
    private readonly ReleaseMatchScorer? _releaseMatchScorer;

    /// <summary>
    /// Test seam: replaces the ffmpeg decode check for client-flagged
    /// missing-articles downloads.
    /// </summary>
    internal Func<string, Task<VideoIntegrityOutcome>>? VideoIntegrityCheck { get; set; }

    private static readonly string[] VideoExtensions = SupportedExtensions.Video;

    /// <summary>
    /// The release choice for a grab that imports for the first time, or
    /// null. It never throws, so it cannot fail the import.
    /// </summary>
    private async Task<ReleaseChoice?> BuildReleaseChoiceAsync(GrabHistory grab, DownloadQueueItem download, Event eventInfo)
    {
        if (_releaseChoiceReporter == null || _releaseMatchScorer == null)
            return null;
        try
        {
            var isPack = download.IsPack || download.PackGroupId != null;
            var titleGivesYear = _releaseMatchScorer.ParseReleaseTitle(grab.Title).Year != null;
            var choice = ReleaseChoiceCollector.FromImport(grab, isPack, eventInfo, titleGivesYear, null);
            // Read the indexer only for a choice that passed the other checks.
            if (choice == null || grab.IndexerId == null)
                return choice;
            var indexerType = await _db.Indexers.AsNoTracking()
                .Where(i => i.Id == grab.IndexerId)
                .Select(i => (IndexerType?)i.Type)
                .FirstOrDefaultAsync();
            return choice with { IndexerFamily = ReleaseChoiceCollector.IndexerFamilyOf(indexerType) };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Import] Release choice skipped for {Title}", grab.Title);
            return null;
        }
    }

    internal static void MarkDownloadImported(DownloadQueueItem download, DateTime importedAt)
    {
        download.Status = DownloadStatus.Imported;
        download.Progress = 100;
        if (download.Size > 0)
        {
            download.Downloaded = Math.Max(download.Downloaded, download.Size);
        }

        download.TimeRemaining = null;
        download.CompletedAt ??= importedAt;
        download.ImportedAt = importedAt;
        download.ClientCleanupCompleted = false;
        download.ClientCleanupCheckedAt = null;
        download.LastUpdate = importedAt;
        download.ErrorMessage = null;
    }

    /// <summary>
    /// Decode-checks the video when the download client flagged missing
    /// articles. The check runs in the background (VideoIntegrityVerifier):
    /// while it runs the import throws FileNotReadyException, so the monitor
    /// holds the row as ImportPending and polls again instead of stalling the
    /// download loop on a full ffmpeg decode, and a retry after a later
    /// import error reuses the cached result. Damaged throws
    /// DownloadFailedException: the monitor pins the row to Failed and
    /// blocklists the release instead of transferring a video with a hole in
    /// it. Verified, TimedOut and Unavailable let the import through, the
    /// checker having logged the unfinished or unrunnable check: a timeout,
    /// a missing ffmpeg or a missing video stream does not prove the file
    /// is damaged, and failing the download on any of them would blocklist
    /// a healthy release (issue #517).
    /// </summary>
    internal async Task VerifyVideoIntegrityAsync(string sourceFile, bool videoIntegrityUnverified)
    {
        if (!videoIntegrityUnverified) return;

        VideoIntegrityOutcome outcome;
        if (VideoIntegrityCheck != null)
        {
            // Test seam: run the check inline.
            outcome = await VideoIntegrityCheck(sourceFile);
        }
        else
        {
            var pending = _videoIntegrityVerifier.GetOrStart(sourceFile);
            if (pending == null)
                throw new FileNotReadyException(
                    $"Verifying video integrity (the download client reported missing articles): {sourceFile}");
            outcome = pending.Value;
        }

        if (outcome == VideoIntegrityOutcome.Damaged)
        {
            throw new DownloadFailedException(
                $"Video file did not pass the integrity check (the download client reported missing articles): {sourceFile}");
        }
    }

    public FileImportService(
        SportarrDbContext db,
        MediaFileParser parser,
        FileNamingService namingService,
        DownloadClientService downloadClientService,
        EventPartDetector partDetector,
        ConfigService configService,
        ImportFileSuppressionService importFileSuppression,
        DiskSpaceService diskSpaceService,
        EpisodeNumberResolver episodeNumberResolver,
        NotificationService notificationService,
        CustomFormatService customFormatService,
        IRemotePathMappingService pathMappingService,
        IMetadataWriterService metadataWriterService,
        ILogger<FileImportService> logger,
        VideoIntegrityVerifier videoIntegrityVerifier,
        ReleaseChoiceReporter? releaseChoiceReporter = null,
        ReleaseMatchScorer? releaseMatchScorer = null)
    {
        _db = db;
        _parser = parser;
        _namingService = namingService;
        _downloadClientService = downloadClientService;
        _partDetector = partDetector;
        _configService = configService;
        _importFileSuppression = importFileSuppression;
        _diskSpaceService = diskSpaceService;
        _episodeNumberResolver = episodeNumberResolver;
        _notificationService = notificationService;
        _customFormatService = customFormatService;
        _pathMappingService = pathMappingService;
        _metadataWriterService = metadataWriterService;
        _logger = logger;
        _videoIntegrityVerifier = videoIntegrityVerifier;
        _releaseChoiceReporter = releaseChoiceReporter;
        _releaseMatchScorer = releaseMatchScorer;
    }

    /// <summary>
    /// Import a completed download
    /// </summary>
    /// <param name="download">The download queue item to import</param>
    /// <param name="overridePath">Optional: Use this path instead of querying download client.
    /// Used for manual imports where we already know the file path.</param>
    public Task<ImportHistory> ImportDownloadAsync(
        DownloadQueueItem download,
        string? overridePath = null,
        PostImportMode? manualImportMode = null,
        bool allowPreferenceOverride = false,
        bool allowSavedPath = false,
        string? selectedRelativePath = null) =>
        ImportDownloadWithScopeAsync(download, overridePath, manualImportMode,
            allowPreferenceOverride: allowPreferenceOverride, allowSavedPath: allowSavedPath,
            selectedRelativePath: selectedRelativePath);

    /// <summary>
    /// Identify changes that can alter a rejected upgrade decision.
    /// </summary>
    public async Task<string?> GetRejectedImportDecisionSignatureAsync(DownloadQueueItem download)
    {
        var eventInfo = await _db.Events.AsNoTracking()
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == download.EventId);
        if (eventInfo == null) return null;

        var held = await _db.EventFiles.AsNoTracking()
            .HeldFiles(eventInfo.Id)
            .ToListAsync();
        var config = await _configService.GetConfigAsync();
        var profiles = await _db.QualityProfiles.AsNoTracking().ToListAsync();
        var profile = RssSyncService.ResolveQualityProfile(eventInfo, profiles);
        return JsonSerializer.Serialize(new
        {
            download.EventId,
            download.Part,
            download.Quality,
            download.CustomFormatScore,
            download.Title,
            download.OutputPath,
            config.DvrReplaceRecordingsWithIndexerReleases,
            config.DownloadPropersAndRepacks,
            config.EnableMultiPartEpisodes,
            Profile = profile == null ? null : new
            {
                profile.Id,
                profile.UpgradesAllowed,
                profile.CutoffQuality,
                profile.MinFormatScore,
                profile.CutoffFormatScore,
                profile.FormatScoreIncrement,
                profile.MinSize,
                profile.MaxSize,
                profile.Items,
                FormatItems = profile.FormatItems.Select(item => new
                {
                    item.Id,
                    item.FormatId,
                    item.Score,
                }).ToList(),
            },
            Held = held.Select(file => new
            {
                file.Id,
                file.FilePath,
                file.PartName,
                file.PartNumber,
                file.Quality,
                file.CustomFormatScore,
                file.OriginalTitle,
                file.IsIptvRecording,
            }).ToList(),
        });
    }

    public async Task<IReadOnlyList<ImportVideoCandidate>> ListVideoCandidatesAsync(DownloadQueueItem download)
    {
        var (path, _) = await GetDownloadPathAsync(download, allowSavedPath: true);
        return ListVideoCandidatesAtPath(path);
    }

    public IReadOnlyList<ImportVideoCandidate> ListVideoCandidatesAtPath(string path)
    {
        var root = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
        return FindVideoFiles(path)
            .Select(file => new ImportVideoCandidate(Path.GetRelativePath(root, file), GetFileSizeResolvingSymlinks(file)))
            .OrderBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal Task<ImportHistory> ImportCompletedPackAsync(DownloadQueueItem download, Func<Task> completeImport,
        bool retryHeld = false, bool allowPreferenceOverride = false, bool allowSavedPath = false) =>
        ImportDownloadWithScopeAsync(download, null, null, completeImport, retryHeld, allowPreferenceOverride, allowSavedPath);

    private async Task<ImportHistory> ImportDownloadWithScopeAsync(
        DownloadQueueItem download, string? overridePath, PostImportMode? manualImportMode,
        Func<Task>? completeImport = null, bool retryHeld = false, bool allowPreferenceOverride = false,
        bool allowSavedPath = false, string? selectedRelativePath = null)
    {
        if (download.IsPack && selectedRelativePath != null)
            throw new InvalidOperationException("Choose a pack member through the pack import flow.");
        var resolvePackMember = download.IsPack && (string.IsNullOrEmpty(overridePath) || !File.Exists(overridePath));
        if (!resolvePackMember) return await ImportDownloadCoreAsync(download, overridePath, manualImportMode, allowPreferenceOverride, allowSavedPath, selectedRelativePath);
        if (download.Id == 0 || !download.DownloadClientId.HasValue || string.IsNullOrWhiteSpace(download.DownloadId))
            return await HoldPackMemberAsync(download, "The directory has no persisted client job identity.");

        using var jobScope = await PackImportJobScope.EnterAsync(_db, download);
        var clientId = download.DownloadClientId;
        var downloadId = download.DownloadId;
        var completedAt = download.CompletedAt;
        var outputPath = download.OutputPath;
        if (_db.Entry(download).State == EntityState.Detached) _db.Entry(download).State = EntityState.Unchanged;
        await _db.Entry(download).ReloadAsync();
        if (_db.Entry(download).State == EntityState.Detached) return null!;
        if (download.DownloadClientId != clientId || download.DownloadId != downloadId || !download.IsPack)
        {
            _logger.LogWarning("[Import] The pack job changed while this import waited. Skipping the old request.");
            return null!;
        }
        if (download.Status == DownloadStatus.Imported) return null!;
        if (retryHeld)
        {
            if (!PackImportBoundary.IsHeld(download) || download.Progress < 100) return null!;
            download.Status = DownloadStatus.Importing;
            download.LastUpdate = DateTime.UtcNow;
            download.ErrorMessage = null;
            await _db.SaveChangesAsync();
        }
        download.CompletedAt ??= completedAt;
        download.OutputPath ??= outputPath;

        var owners = await PackImportBoundary.ReadOwnersAsync(_db, download);
        var eventIds = owners.Select(owner => owner.EventId).ToHashSet();
        // Tracked siblings may predate the import that just released this job.
        foreach (var tracked in _db.ChangeTracker.Entries<Event>().Where(x => eventIds.Contains(x.Entity.Id)).ToList())
            await tracked.ReloadAsync();
        foreach (var tracked in _db.ChangeTracker.Entries<EventFile>().Where(x => eventIds.Contains(x.Entity.EventId)).ToList())
            await tracked.ReloadAsync();
        foreach (var tracked in _db.ChangeTracker.Entries<DownloadQueueItem>()
            .Where(x => x.Entity.Id != download.Id && x.Entity.DownloadClientId == clientId && x.Entity.DownloadId == downloadId).ToList())
            await tracked.ReloadAsync();
        var result = await ImportDownloadCoreAsync(download, overridePath, manualImportMode, allowPreferenceOverride, allowSavedPath, selectedRelativePath);
        if (result != null && completeImport != null)
        {
            try
            {
                await completeImport();
            }
            catch (Exception cleanupError)
            {
                _logger.LogWarning(cleanupError, "[Import] Client cleanup failed after the pack member was imported: {Title}", download.Title);
            }
        }
        return result;
    }

    private async Task<ImportHistory> ImportDownloadCoreAsync(
        DownloadQueueItem download, string? overridePath, PostImportMode? manualImportMode,
        bool allowPreferenceOverride, bool allowSavedPath, string? selectedRelativePath)
    {
        _logger.LogInformation("Starting import for download: {Title} (ID: {DownloadId})",
            download.Title, download.DownloadId);

        // Make sure the download row is tracked before we mutate its status.
        // The background monitor reuses one scoped DbContext for every download
        // in a poll, and the catch block below detaches everything except the
        // download whose import just failed — which leaves the *other*
        // still-to-process downloads in that same poll detached. If this row is
        // detached, its status transitions (Importing, then Imported/Failed)
        // would silently not persist and it would be reprocessed every poll.
        // Re-track only the single entity (no graph walk, so a stale Event
        // navigation isn't dragged in). Skip transient rows: manual import
        // builds a DownloadQueueItem with Id == 0 that must not be inserted.
        if (download.Id != 0 && _db.Entry(download).State == EntityState.Detached)
        {
            _db.Entry(download).State = EntityState.Unchanged;
        }

        if (download.DownloadClient == null && download.DownloadClientId is int clientId)
            download.DownloadClient = await _db.DownloadClients.FindAsync(clientId);

        // Update status to importing
        download.Status = DownloadStatus.Importing;
        download.LastUpdate = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        // Track the file we transfer this run so the catch can remove it if the
        // import fails after the transfer — otherwise a half-finished import
        // leaves an untracked copy in the library (duplicate files on disk that
        // never get cleaned up or recorded).
        string? transferredDestPath = null;
        string? transferSourcePath = null;

        // Keep the removed path for a deletion notification after import.
        string? upgradedOldFilePath = null;

        try
        {
            // Get event with related league data (needed for folder structure)
            var eventInfo = await _db.Events
                .Include(e => e.League)
                .FirstOrDefaultAsync(e => e.Id == download.EventId);

            if (eventInfo == null)
            {
                throw new Exception($"Event {download.EventId} not found");
            }

            // Point the download's Event navigation at the instance we just loaded.
            // The background monitor reuses one scoped DbContext across every download
            // in a poll and Includes each row's Event; when a sibling import fails the
            // catch below detaches that shared Event, leaving this download's nav
            // referencing a now-detached duplicate. EF then hits "another instance with
            // the same key value for {'Id'} is already being tracked" while saving the
            // import — AFTER the file is already on disk — which fails the import and
            // loops forever. Re-binding to the tracked instance keeps a single Event in
            // the change tracker. No-op for the manual-import endpoints (same instance).
            download.Event = eventInfo;

            // Get media management settings
            var settings = await GetMediaManagementSettingsAsync();

            // Log import settings at Info level for debugging
            _logger.LogInformation("[Import] Media management settings: CopyFiles={CopyFiles}, UseHardlinks={UseHardlinks}",
                settings.CopyFiles, settings.UseHardlinks);

            // Note: RemoveCompletedDownloads is now a per-client setting (configured in download client settings)
            var shouldRemoveCompleted = download.DownloadClient?.RemoveCompletedDownloads ?? true;

            // Warn about settings that may cause confusion
            if (settings.CopyFiles && shouldRemoveCompleted)
            {
                _logger.LogWarning("[Import] CopyFiles is enabled - RemoveCompletedDownloads will be ignored to preserve source files for seeding");
            }

            // Get download path - use override if provided (manual import), otherwise query download client.
            // A manual import names its own file, so the integrity flag stays off there.
            string downloadPath;
            bool videoIntegrityUnverified;
            if (!string.IsNullOrEmpty(overridePath))
            {
                downloadPath = overridePath;
                videoIntegrityUnverified = false;
            }
            else
            {
                (downloadPath, videoIntegrityUnverified) = await GetDownloadPathAsync(download, allowSavedPath);
            }

            if (!string.IsNullOrEmpty(overridePath))
            {
                _logger.LogDebug("Using override path for manual import: {Path}", overridePath);
            }

            // Debug logging for path accessibility issues
            _logger.LogDebug("Checking path accessibility: {Path}", downloadPath);
            _logger.LogDebug("  Directory.Exists: {DirExists}, File.Exists: {FileExists}",
                Directory.Exists(downloadPath), File.Exists(downloadPath));

            // Try to check parent directory to help diagnose mount issues
            var parentDir = Path.GetDirectoryName(downloadPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                _logger.LogDebug("  Parent directory '{Parent}' exists: {Exists}", parentDir, Directory.Exists(parentDir));
                if (Directory.Exists(parentDir))
                {
                    try
                    {
                        var contents = Directory.GetFileSystemEntries(parentDir).Take(5).ToArray();
                        _logger.LogDebug("  Parent directory contents (first 5): {Contents}", string.Join(", ", contents));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug("  Could not list parent directory: {Error}", ex.Message);
                    }
                }
            }

            if (string.IsNullOrEmpty(downloadPath) || !Directory.Exists(downloadPath) && !File.Exists(downloadPath))
            {
                _logger.LogError("Download path not accessible: {Path}. Download client reported this path but Sportarr cannot access it.", downloadPath);
                _logger.LogError("Possible solutions:");
                _logger.LogError("  1. [PREFERRED] Fix Docker volume mappings so both containers use the same paths");
                _logger.LogError("  2. Configure Remote Path Mapping in Settings > Download Clients if paths must differ");
                _logger.LogError("  3. Verify Sportarr has read permissions to the download directory");

                throw new Exception($"Download path not found or not accessible: {downloadPath}. " +
                    "SOLUTION 1 (Preferred): Ensure Docker volume mappings are consistent between download client and Sportarr. " +
                    "SOLUTION 2: If paths differ between containers, configure Remote Path Mapping in Settings > Download Clients.");
            }

            // Defense-in-depth check for download-client-flagged failures.
            // SABnzbd renames a folder to _FAILED_<original> when post-
            // processing (par2 repair, unpack, post-script, etc.) fails,
            // but its history record may still report status="completed"
            // — so the import path can reach this point on a download
            // that has nothing to import. Walking the empty folder, hitting
            // "no video files," and bumping ImportRetryCount to 3 just
            // wastes the retry budget and never blocklists, so the next
            // RSS sync re-grabs the same broken NZB. Detect the prefix
            // here and throw the typed exception so the monitor pins the
            // download to Failed on the first attempt and the existing
            // HandleFailedDownload status-transition path adds the
            // blocklist entry. Prefix list is configurable via
            // Config.DownloadClientWorkingFolders.
            CheckDownloadClientWorkingFolderPrefix(downloadPath);

            // FailDownloads policy check. Walk every file in the download
            // folder and check its extension against the indexer's
            // configured FailDownloads categories. A match throws an
            // IndexerFailDownloadException that the monitor service
            // routes straight to Failed status (skip retry, blocklist,
            // re-search). Indexers with no FailDownloads opinion (or
            // downloads with no IndexerId) skip this block entirely.
            await CheckFailDownloadsAsync(download, downloadPath);

            var packDirectory = download.IsPack && (string.IsNullOrEmpty(overridePath) || !File.Exists(overridePath));

            // Find video files
            var videoFiles = FindVideoFiles(downloadPath);
            var partialSelection = selectedRelativePath != null && videoFiles.Count > 1;
            if (partialSelection && manualImportMode == PostImportMode.Move &&
                DownloadClientService.IsTorrentDownload(download))
                throw new InvalidOperationException("A selected file from a torrent cannot be moved while other files remain in the download.");

            _logger.LogDebug("Found {Count} video file(s) in: {Path}", videoFiles.Count, downloadPath);

            if (videoFiles.Count == 0)
            {
                // Provide helpful error message - check what files exist
                var allFiles = Directory.Exists(downloadPath)
                    ? Directory.GetFiles(downloadPath, "*.*", SearchOption.AllDirectories)
                    : Array.Empty<string>();

                if (allFiles.Length == 0)
                {
                    throw new Exception($"No files found in download path: {downloadPath}. The download may have been moved or deleted.");
                }

                // A sync tool can create the folder before the video arrives.
                // It writes the video under a temporary name and renames it at
                // the end. That is a wait, not a failure. A partial file that
                // stopped changing is left over from a dead transfer, so it
                // gets the normal failure below.
                var transferringVideo = allFiles
                    .Where(f => IsVideoStillTransferring(Path.GetFileName(f)))
                    .FirstOrDefault(f => IsTransferStillActive(File.GetLastWriteTimeUtc(f), DateTime.UtcNow));
                if (transferringVideo != null)
                {
                    throw new FileNotReadyException(
                        $"Video file is still transferring into {downloadPath}: {Path.GetFileName(transferringVideo)}.");
                }

                // Check for packed files that weren't extracted
                var packedFiles = allFiles.Where(f =>
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    return ext == ".rar" || ext == ".zip" || ext == ".7z" || ext == ".r00" || ext == ".r01";
                }).ToList();

                if (packedFiles.Any())
                {
                    // A release delivered as un-extracted archives (.rar/.zip/.7z/.r00...)
                    // may just be mid-extraction: an external tool (unpackerr, or the
                    // usenet client's own post-processing) can still be unpacking a
                    // multi-GB release when this first fires. Throw the RETRYABLE
                    // ExtractionPendingException, not the terminal DownloadFailedException,
                    // so the monitor holds the item as ImportPending and retries within a
                    // grace window. Only after that window does it give up - and even then
                    // it must never delete a healthy, still-seeding torrent. The hint is
                    // protocol-aware because only usenet clients unpack during post-processing;
                    // torrent clients rely on an external extractor and Sportarr has no
                    // torrent-side extraction yet.
                    var unpackHint = string.Equals(download.Protocol, "Torrent", StringComparison.OrdinalIgnoreCase)
                        ? "If you use an external extractor (e.g. unpackerr) it may still be running; otherwise the torrent client does not extract archives (Sportarr has no torrent-side unpacking yet) - grab a non-packed release or extract the files manually."
                        : "Enable unpacking in your usenet client's post-processing (e.g. SABnzbd or NZBGet) so the archives are extracted before import.";
                    throw new ExtractionPendingException(
                        $"No video files found in {downloadPath}: {packedFiles.Count} packed archive(s) were not extracted. {unpackHint}");
                }

                // Check for SABnzbd incomplete/temporary files
                var sabnzbdTempFiles = allFiles.Where(f =>
                {
                    var fileName = Path.GetFileName(f);
                    return fileName.StartsWith("SABnzbd_nzf_", StringComparison.OrdinalIgnoreCase) ||
                           fileName.EndsWith(".nzb.gz", StringComparison.OrdinalIgnoreCase) ||
                           fileName.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase);
                }).ToList();

                if (sabnzbdTempFiles.Any() || downloadPath.Contains("/incomplete/", StringComparison.OrdinalIgnoreCase) ||
                    downloadPath.Contains("\\incomplete\\", StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception($"No video files found in: {downloadPath}. This appears to be SABnzbd's incomplete folder with temporary files. The download may still be in progress or failed. Check SABnzbd for download status.");
                }

                // Found files but none are video files
                var fileList = string.Join(", ", allFiles.Select(Path.GetFileName).Take(5));
                throw new Exception($"No video files found in: {downloadPath}. Found {allFiles.Length} file(s) but none are recognized video formats. Files: {fileList}");
            }

            string sourceFile;
            if (packDirectory)
            {
                var owners = await PackImportBoundary.ReadOwnersAsync(_db, download);
                var selection = PackImportBoundary.SelectMember(download, owners, videoFiles);
                if (selection.File == null) return await HoldPackMemberAsync(download, selection.Error!);
                sourceFile = selection.File;
            }
            else if (selectedRelativePath != null)
            {
                var root = Directory.Exists(downloadPath) ? downloadPath : Path.GetDirectoryName(downloadPath) ?? downloadPath;
                sourceFile = videoFiles.FirstOrDefault(file =>
                    string.Equals(Path.GetRelativePath(root, file), selectedRelativePath, StringComparison.Ordinal))
                    ?? throw new SelectedVideoUnavailableException();
            }
            else
            {
                sourceFile = Helpers.MainFileSelector.SelectMainVideoFile(videoFiles, GetFileSizeResolvingSymlinks, download.Title)!;
                if (sourceFile == null)
                {
                    download.Status = DownloadStatus.ImportWarning;
                    download.Progress = 100;
                    download.ErrorMessage = ManualQueueImportPolicy.AmbiguousVideoWarning;
                    download.LastUpdate = DateTime.UtcNow;
                    await _db.SaveChangesAsync();
                    return null!;
                }
            }
            var fileInfo = new FileInfo(sourceFile);
            var actualFileSize = GetFileSizeResolvingSymlinks(sourceFile);

            _logger.LogInformation("Found video file: {File} ({Size:N0} bytes)",
                sourceFile, actualFileSize);

            // The client saying "completed" doesn't guarantee the bytes are here:
            // with a remote seedbox mirrored locally by an external sync tool, the
            // local path can hold a 0-byte placeholder (or a partial file) when the
            // import fires. Never import those - the transfer would overwrite a
            // good previously-imported file at the same destination.
            if (actualFileSize == 0)
            {
                throw new FileNotReadyException(
                    $"Video file is empty (0 bytes): {sourceFile}. The bytes may still be transferring into this path.");
            }

            await EnsureFileSizeStableAsync(sourceFile, actualFileSize);

            // The client called this download complete with missing articles.
            // Size and stability do not prove the video is whole: NZBGet
            // pre-allocates the file at its full expected size, so a missing
            // video article hides behind a full-size file. The decode runs in
            // the background; while it runs the import waits and the monitor
            // holds the row as ImportPending, so one slow decode never blocks
            // the download loop. A whole video imports, a holed one is
            // blocklisted.
            await VerifyVideoIntegrityAsync(sourceFile, videoIntegrityUnverified);

            // Parse filename, augmenting with ffprobe inspection when the filename
            // alone doesn't yield a Resolution+Source pair. download.Quality (the
            // original release-title quality) still wins downstream when present.
            var parsed = await _parser.ParseWithInspectionAsync(Path.GetFileName(sourceFile), sourceFile);

            // A download client's post-processing can leave a short sample/
            // trailer clip sitting in the completed folder (e.g. an
            // un-extracted archive's preview file) that otherwise
            // name-matches an event well enough to import. Duration comes
            // from ffprobe, not the filename, so this only fires when the
            // inspector could actually measure it - unset never blocks.
            if (settings.MinimumImportDurationMinutes > 0 && parsed.Duration.HasValue &&
                parsed.Duration.Value.TotalMinutes < settings.MinimumImportDurationMinutes)
            {
                throw new Exception(
                    $"Video file is only {parsed.Duration.Value.TotalMinutes:F1} minutes long, below the configured minimum of {settings.MinimumImportDurationMinutes} minutes: {sourceFile}");
            }

            // Build destination path (use actual file size for debrid symlink compatibility)
            // Pass download.Quality to preserve quality info from original release title (not re-parsed from downloaded filename)
            var rootFolders = await RootFolderLoader.LoadAsync(_db, _diskSpaceService);
        var rootFolder = await GetRootFolderForLeagueAsync(settings, rootFolders, eventInfo.League, actualFileSize);
            // The stored grab quality wins, but adopted/external downloads can
            // carry a literal "Unknown" - fall back to parsing the filename so
            // the rendered {Quality Full} token and the file record stay
            // meaningful instead of naming the file "... - Unknown".
            var qualityString = !string.IsNullOrWhiteSpace(download.Quality) &&
                !string.Equals(download.Quality, "Unknown", StringComparison.OrdinalIgnoreCase)
                ? download.Quality
                : _parser.BuildQualityString(parsed);

            var config = await _configService.GetConfigAsync();
            // A "Full Event" event keeps one whole file, so its import ignores parts.
            var usesParts = EventPartDetector.UsesParts(config.EnableMultiPartEpisodes, eventInfo);
            var partIdentity = PartIdentityResolver.Resolve(
                download.Part, null, Path.GetFileName(sourceFile), eventInfo.Sport,
                eventInfo.Title, eventInfo.League?.Name, usesParts, download.IsPack);

            var partInfo = partIdentity.Part;
            if (string.IsNullOrWhiteSpace(download.Part) &&
                (partIdentity.Kind is PartIdentityKind.Ambiguous or PartIdentityKind.Unlabelled or PartIdentityKind.UnsupportedLabel))
            {
                // Preserve only labels the old basename parser exposed to the detector.
                var legacyPart = _partDetector.DetectPart(
                    parsed.EventTitle, eventInfo.Sport!, eventInfo.Title, eventInfo.League?.Name);
                if (legacyPart != null)
                {
                    var canonicalLegacy = PartIdentityResolver.Resolve(
                        null, legacyPart.SegmentName, null, eventInfo.Sport, eventInfo.Title,
                        eventInfo.League?.Name, usesParts).Part;
                    if (canonicalLegacy != null)
                    {
                        partInfo = canonicalLegacy;
                        _logger.LogDebug("[Import] Preserved legacy basename part {Part}", partInfo.SegmentName);
                    }
                }
            }
            // Remaining nulls retain the existing unknown-coverage behavior.
            _logger.LogDebug("[Import] Part identity {Kind}: {Part}", partIdentity.Kind, partInfo?.SegmentName);
            var destinationPath = await BuildDestinationPath(settings, eventInfo, parsed, fileInfo.Extension,
                rootFolder, sourceFile, partInfo, qualityString, download.IndexerFlags);

            _logger.LogInformation("Destination path: {Path}", destinationPath);
            if (packDirectory && await _db.EventFiles.AsNoTracking()
                .AnyAsync(file => file.FilePath == destinationPath && file.EventId != eventInfo.Id))
                return await HoldPackMemberAsync(download, "The destination belongs to another event.");

            // UPGRADE CHECK: Must happen BEFORE file transfer so we can reject without
            // leaving orphan files on disk, and delete old files before the new one
            // overwrites them (old and new often resolve to the same destination path).
            // A new file replaces the file of its own kind, visible or parked.
            // Reconcile then hides whichever kind the event's mode hides.
            var existingFiles = await _db.EventFiles
                .Where(f => f.EventId == eventInfo.Id && f.Exists)
                .ToListAsync();

            var fullEventFiles = existingFiles.Where(EventPartDetector.IsWholeEventFile).ToList();
            var fullEventFile = fullEventFiles.FirstOrDefault(f =>
                string.Equals(f.FilePath, eventInfo.FilePath, StringComparison.OrdinalIgnoreCase)) ?? fullEventFiles.FirstOrDefault();
            var freeSpaceChecked = false;
            EventFile? upgradedFile = null;
            var manuallyReplaced = false;

            // One rule for every import path (ImportUpgradeRule): a part replaces its
            // part, and a whole file replaces only a whole file. With parts on, a
            // parked file counts like a visible one of its kind. With parts off, the
            // event holds one file of any kind, and parked rows never count.
            upgradedFile = ImportUpgradeRule.ExistingFileForPart(
                existingFiles, partInfo?.PartNumber, null, config.EnableMultiPartEpisodes);
            // A replaced parked file means the new file must be hidden the same way.
            var replacesParkedFile = upgradedFile?.IsParked == true;
            // A file the event's mode hides goes straight into the parked folder,
            // so a media server that watches folders never sees it.
            var parkOnImport = FileParking.ImportWillBeParked(
                existingFiles, upgradedFile, partInfo == null, eventInfo, config.EnableMultiPartEpisodes);
            if (parkOnImport)
                destinationPath = FileParking.ParkedPathFor(destinationPath);
            using var parkedImport = parkOnImport ? FileParking.BeginParkedImport() : null;

            var conflictingFile = existingFiles.FirstOrDefault(f =>
                (upgradedFile == null || f.Id != upgradedFile.Id) &&
                string.Equals(f.FilePath, destinationPath, StringComparison.OrdinalIgnoreCase));
            if (conflictingFile != null)
            {
                // A name without a part token can target a sibling file, and a
                // parked file can hold the parked path of a new whole file.
                // A tracked file is never overwritten.
                download.Status = DownloadStatus.ImportWarning;
                download.ErrorMessage = partInfo != null
                    ? "The part destination matches another existing file. Change the file naming format before importing this part."
                    : conflictingFile.IsParked
                        ? "A file with this name is already hidden from your media server for this event. Remove or rename it in the event's files, then import again."
                        : "A file with this name is already in this event's files. Remove or rename it there, then import again.";
                download.LastUpdate = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                _logger.LogInformation("[Import] Refused {Part} at another existing file's destination: {Path}",
                    partInfo?.SegmentName ?? "the whole event", destinationPath);
                return null!;
            }

            if (upgradedFile != null)
            {
                var qualityProfiles = await _db.QualityProfiles.AsNoTracking().ToListAsync();
                var qualityProfile = RssSyncService.ResolveQualityProfile(eventInfo, qualityProfiles);
                // Automatic imports use this rule. An explicit choice can bypass
                // its preference result, but not the file safety checks.
                var decision = ImportUpgradeRule.Evaluate(
                    upgradedFile.Quality, upgradedFile.CustomFormatScore, upgradedFile.OriginalTitle ?? upgradedFile.Quality,
                    qualityString, download.CustomFormatScore, download.Title,
                    config.DownloadPropersAndRepacks, qualityProfile,
                    SourcePrecedence.Compare(config, incomingIsIptvRecording: false, upgradedFile.IsIptvRecording));
                if (!decision.IsUpgrade && !allowPreferenceOverride)
                {
                    _logger.LogWarning("[Import] {Rejection} ({Title})", decision.Rejection, download.Title);
                    download.Status = DownloadStatus.ImportWarning;
                    download.ErrorMessage = decision.Rejection;
                    download.LastUpdate = DateTime.UtcNow;
                    await _db.SaveChangesAsync();
                    // File was NOT transferred - no orphan cleanup needed
                    return null!;
                }

                manuallyReplaced = !decision.IsUpgrade;
                if (manuallyReplaced)
                    _logger.LogInformation("[Import] Manual preference override for {Title}: {Rejection}", download.Title, decision.Rejection);

                _logger.LogInformation("[Import] Replacing existing file: {OldPath} ({OldQuality}) with {NewQuality}",
                    upgradedFile.FilePath, upgradedFile.Quality, qualityString);

                // Check free space now, before the delete below destroys the old
                // file. A failure after the delete leaves the user with neither
                // file. A hard delete gives its space back, so count it; a move
                // to the recycle bin does not.
                if (!settings.SkipFreeSpaceCheck)
                {
                    var upgradeRecycleBin = (await _configService.GetConfigAsync()).RecycleBin;
                    long reclaimable = 0;
                    var binInUse = !string.IsNullOrEmpty(upgradeRecycleBin) && Directory.Exists(upgradeRecycleBin);

                    // A move into a recycle bin on the destination's own volume
                    // frees nothing there. A bin on another volume does, the
                    // same as a hard delete, and refusing to count that
                    // rejected upgrades that had all the room they needed.
                    var binFreesDestination = !binInUse
                        || !_diskSpaceService.AreOnSameVolume(upgradeRecycleBin, destinationPath);

                    if (binFreesDestination)
                    {
                        try
                        {
                            // Only space on the destination's own filesystem
                            // counts. An upgrade that lands on a different root
                            // frees nothing where the new file is going, and
                            // counting it anyway passed a check that should have
                            // failed, after which the old file was deleted and
                            // the transfer could still run out of room, leaving
                            // neither version.
                            if (!string.IsNullOrEmpty(upgradedFile.FilePath)
                                && File.Exists(upgradedFile.FilePath)
                                && _diskSpaceService.AreOnSameVolume(upgradedFile.FilePath, destinationPath))
                            {
                                reclaimable = new FileInfo(upgradedFile.FilePath).Length;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "[Import] Could not size the old file for the free space check: {Path}", upgradedFile.FilePath);
                        }
                    }

                    CheckFreeSpace(destinationPath, actualFileSize, settings.MinimumFreeSpace, reclaimable);
                    freeSpaceChecked = true;
                }

                // Remove the old file from disk BEFORE transferring the new one.
                // The new file often resolves to the same destination path as the old one
                // (same quality string = same filename). Deleting after transfer would kill
                // the just-imported file. Deleting before transfer avoids this entirely.
                // Honors the recycle bin like manual delete and retention do - an upgrade
                // that replaces a good file with a broken release must be recoverable.
                if (!string.IsNullOrEmpty(upgradedFile.FilePath) && File.Exists(upgradedFile.FilePath))
                {
                    // Tell the watcher this deletion is ours. Without it the
                    // watcher marks the event as having no file and saves that,
                    // and anything reading before the new file lands sees an
                    // event that owns nothing.
                    _importFileSuppression.SuppressDeletion(upgradedFile.FilePath);

                    try
                    {
                        var upgradeConfig = await _configService.GetConfigAsync();
                        var recycleBin = upgradeConfig.RecycleBin;
                        string? recycledVideoPath = null;
                        if (!string.IsNullOrEmpty(recycleBin) && Directory.Exists(recycleBin))
                        {
                            var recyclePath = Sportarr.Api.Helpers.RecyclePaths.FindFree(recycleBin, Path.GetFileName(upgradedFile.FilePath));
                            File.Move(upgradedFile.FilePath, recyclePath);
                            recycledVideoPath = recyclePath;
                            _logger.LogInformation("[Import] Moved old file to recycle bin during upgrade: {Path} -> {RecyclePath}",
                                upgradedFile.FilePath, recyclePath);
                        }
                        else
                        {
                            File.Delete(upgradedFile.FilePath);
                            _logger.LogInformation("[Import] Deleted old file during upgrade: {Path}", upgradedFile.FilePath);
                        }

                        await _metadataWriterService.DeleteEventMetadataAsync(upgradedFile, recycledVideoPath);
                        // A parked folder goes once its last file is gone.
                        FileParking.RemoveParkedFolderIfEmpty(upgradedFile.FilePath, _logger);

                        // Try to clean up empty parent folder
                        var oldFileParentDir = Path.GetDirectoryName(upgradedFile.FilePath);
                        if (!string.IsNullOrEmpty(oldFileParentDir) && Directory.Exists(oldFileParentDir))
                        {
                            var remainingFiles = Directory.GetFiles(oldFileParentDir, "*", SearchOption.AllDirectories);
                            if (remainingFiles.Length == 0)
                            {
                                Directory.Delete(oldFileParentDir, recursive: true);
                                _logger.LogDebug("[Import] Deleted empty folder after upgrade: {Path}", oldFileParentDir);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Import] Failed to delete old file during upgrade: {Path}", upgradedFile.FilePath);
                    }
                }

                // Remove old EventFile record from DB entirely (not just Exists=false).
                // Marking Exists=false left phantom records that accumulated on repeated upgrades
                // and showed as duplicate files in the UI if anything went wrong.
                _db.EventFiles.Remove(upgradedFile);
                upgradedOldFilePath = upgradedFile.FilePath;

                // Record the removal on the event's timeline so the history shows
                // the full chain (old file deleted when the upgrade came in),
                // matching how the other *arr apps log upgrades.
                _db.EventFileHistory.Add(new EventFileHistory
                {
                    EventId = eventInfo.Id,
                    Type = manuallyReplaced ? EventFileHistoryType.ReplacedManually : EventFileHistoryType.DeletedForUpgrade,
                    SourceTitle = System.IO.Path.GetFileName(upgradedFile.FilePath) ?? upgradedFile.FilePath,
                    Quality = upgradedFile.Quality,
                    Reason = manuallyReplaced ? $"Manually replaced with {qualityString}" : $"Upgraded to {qualityString}",
                    Part = upgradedFile.PartName,
                    Date = DateTime.UtcNow
                });
            }

            // Check free space (the upgrade path above already checked it)
            if (!settings.SkipFreeSpaceCheck && !freeSpaceChecked)
            {
                CheckFreeSpace(destinationPath, actualFileSize, settings.MinimumFreeSpace);
            }

            // Create destination directory
            var destDir = Path.GetDirectoryName(destinationPath);
            if (!Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir!);
                _logger.LogDebug("Created directory: {Directory}", destDir);
            }
            if (parkOnImport)
                FileParking.EnsureParkedFolder(destDir!);

            // The upgrade check above has now either passed or found no existing
            // file at all, so it's safe to clear anything stale still sitting at
            // the destination path before the transfer runs.
            await ClearExistingDestinationFileAsync(destinationPath, eventInfo.Id, upgradedFile?.Id);

            // Move or copy file (old file already deleted above if this is an upgrade)
            // Read-only blackhole clients import by copy so the external downloader
            // keeps seeding from the watch folder.
            var blackholeReadOnly = download.DownloadClient is
            {
                Type: DownloadClientType.TorrentBlackhole or DownloadClientType.UsenetBlackhole,
                ReadOnly: true
            };

            // Seeding-aware transfer plan: symlink sources re-link, per-client
            // overrides win, and Auto preserves any torrent its client still
            // tracks so an import can never break seeding.
            var isTorrentDownload = DownloadClientService.IsTorrentDownload(download);
            TransferPlan plan;
            if (blackholeReadOnly)
            {
                plan = new TransferPlan(TransferAction.Copy, PreserveSource: true,
                    "read-only blackhole - external client owns the watch folder");
            }
            else if (manualImportMode is { } requested)
            {
                // A person accepting an import is pointing at a file that
                // already exists. Whether a client still tracks it says
                // nothing about whether it is safe to move.
                plan = ImportTransferPlanner.ResolveManual(
                    requested,
                    settings.UseHardlinks,
                    settings.CopyFiles,
                    IsSymbolicLink(sourceFile));
            }
            else
            {
                // Client status cannot prove a torrent source is safe to move.
                var stillInClient = isTorrentDownload;
                plan = ImportTransferPlanner.Resolve(
                    download.DownloadClient?.PostImportMode ?? PostImportMode.Auto,
                    isTorrentDownload,
                    stillInClient,
                    settings.UseHardlinks,
                    settings.CopyFiles,
                    IsSymbolicLink(sourceFile));
            }
            if (partialSelection && isTorrentDownload && !plan.PreserveSource)
                plan = new TransferPlan(TransferAction.Copy, PreserveSource: true,
                    "selected member of a multi-video torrent - source must stay for the remaining files");
            _logger.LogInformation("[Import] Transfer plan: {Action} (preserve source: {Preserve}) - {Reason}",
                plan.Action, plan.PreserveSource, plan.Reason);

            await TransferFileAsync(sourceFile, destinationPath, settings, forceCopy: blackholeReadOnly, plan: plan);

            // Record what we just transferred so a later failure in this method
            // can roll the file back instead of leaving an orphan in the library.
            transferSourcePath = sourceFile;
            transferredDestPath = destinationPath;

            // Set permissions (Linux/macOS only)
            if (settings.SetPermissions && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                SetFilePermissions(destinationPath, settings);
            }

            // Bring matching sidecar files (subtitles, nfo, ...) along and
            // stamp the file date per the Change File Date setting.
            ImportExtraFiles(settings, sourceFile, destinationPath);
            ApplyChangeFileDate(settings, destinationPath, eventInfo.EventDate);

            // Create import history record
            // Note: Use actualFileSize captured BEFORE transfer - source file no longer exists after move
            // Set the FK ids ONLY — do not also assign the Event /
            // DownloadQueueItem navigation objects. eventInfo is already
            // tracked (loaded at the top of this method) and the relationship
            // is fully expressed by the ids. Assigning the navigations made
            // Add() walk the graph and try to track download.Event, which —
            // when the scoped context had separately reloaded that event as a
            // different instance (the monitor reuses one context per poll and
            // the failure path detaches entities) — collided with eventInfo and
            // threw "another instance with the same key value for {'Id'} is
            // already being tracked", failing every import.
            var history = new ImportHistory
            {
                EventId = eventInfo.Id,
                // Manual import passes a transient DownloadQueueItem (Id == 0)
                // that was never persisted; record no link rather than a
                // dangling FK (or, as the navigation form did, a phantom queue
                // row inserted as a side effect of the import).
                DownloadQueueItemId = download.Id != 0 ? download.Id : (int?)null,
                SourcePath = sourceFile,
                DestinationPath = destinationPath,
                Quality = qualityString,
                Size = actualFileSize,
                Decision = ImportDecision.Approved,
                Part = partInfo?.SegmentName,
                ImportedAt = DateTime.UtcNow
            };

            _db.ImportHistories.Add(history);

            // Imported queue items are no longer polled, so normalize every
            // derived transfer field while the successful import is committed.
            MarkDownloadImported(download, history.ImportedAt);

            // Create EventFile record
            // IMPORTANT: Use quality/codec/source from download queue item (parsed from original release title at grab time)
            // The downloaded file may have a different/stripped filename that loses quality info
            // Note: Use actualFileSize captured BEFORE transfer - source file no longer exists after move
            var eventFile = new EventFile
            {
                EventId = eventInfo.Id,
                FilePath = destinationPath,
                IsParked = parkOnImport,
                Size = actualFileSize,
                Quality = qualityString,
                QualityScore = download.QualityScore,
                CustomFormatScore = download.CustomFormatScore,
                Codec = download.Codec ?? parsed.VideoCodec,
                Source = download.Source ?? parsed.Source,
                PartName = partInfo?.SegmentName,
                PartNumber = partInfo?.PartNumber,
                Added = DateTime.UtcNow,
                LastVerified = DateTime.UtcNow,
                Exists = true,
                OriginalTitle = download.Title, // Store the original grabbed release title for verification
                ReleaseGroup = parsed.ReleaseGroup
            };
            // The probe reads the audio tracks, so record what the file says.
            // A subtitle tool picks languages by comparing against the audio
            // language, and with none known it fetches subtitles in the
            // language already being spoken.
            EventFileMediaInfo.Set(eventFile, parsed);

            // Global UNIQUE(FilePath) guard. The upgrade check above only finds
            // THIS event's Exists=true files, but the index is global on FilePath:
            // a row pointing at this destination from a different event, or a stale
            // Exists=false record, is invisible there and would make the insert
            // below collide ("UNIQUE constraint failed: EventFiles.FilePath"),
            // which in turn loops the importer. Remove any such row first so this
            // becomes an upsert (delete-then-insert, same pattern the upgrade path
            // above already relies on).
            var stalePathRows = await _db.EventFiles
                .Where(f => f.FilePath == destinationPath)
                .ToListAsync();
            foreach (var stale in stalePathRows)
            {
                if (_db.Entry(stale).State == EntityState.Deleted)
                {
                    continue;
                }

                _db.EventFiles.Remove(stale);
                _logger.LogWarning("[Import] Removed existing EventFile (id {Id}, event {EventId}) pointing at destination '{Path}' before re-insert",
                    stale.Id, stale.EventId, destinationPath);

                // The row can belong to a different event. That event has just
                // lost the file to this import, so its own pointers must follow.
                // Left alone it still reports HasFile and points at a path the
                // library now serves for another event.
                if (stale.EventId != eventInfo.Id)
                {
                    await ReleaseFilePointersFromOtherEventAsync(stale, destinationPath, config);
                }
            }

            _db.EventFiles.Add(eventFile);

            // Update event's "latest file" pointers. HasFile itself is recomputed
            // below after the new EventFile is persisted, because for multi-part
            // events one imported part must NOT mark the whole event complete.
            // Note: Use actualFileSize captured BEFORE transfer - source file no longer exists after move
            if (partInfo != null && fullEventFile != null)
            {
                eventInfo.FilePath = fullEventFile.FilePath;
                eventInfo.FileSize = fullEventFile.Size;
                eventInfo.Quality = fullEventFile.Quality;
            }
            else
            {
                eventInfo.FilePath = destinationPath;
                eventInfo.FileSize = actualFileSize;
                eventInfo.Quality = qualityString;
            }

            // Update grab history to mark as imported with file existing
            // This enables the re-grab feature if files are later deleted
            var grabHistoryEntry = await _db.GrabHistory
                .Where(g => g.EventId == download.EventId && g.Title == download.Title)
                .OrderByDescending(g => g.GrabbedAt)
                .FirstOrDefaultAsync();
            ReleaseChoice? releaseChoice = null;
            if (grabHistoryEntry != null)
            {
                // Only the first import of a grab reports. A re-import or a
                // regrab of an imported row sends nothing.
                if (!grabHistoryEntry.WasImported)
                    releaseChoice = await BuildReleaseChoiceAsync(grabHistoryEntry, download, eventInfo);

                grabHistoryEntry.WasImported = true;
                grabHistoryEntry.ImportedAt = DateTime.UtcNow;
                grabHistoryEntry.FileExists = true;
                grabHistoryEntry.DestinationPath = destinationPath;

                // A grab history row is the proof that a real release produced
                // this file, so its title is the only trustworthy scene name.
                // Manual imports, library imports and DVR recordings reach this
                // method too and have no such row, and they must leave the
                // field null rather than borrow a filename.
                eventFile.ReleaseTitle = grabHistoryEntry.Title;
            }

            // Older grabs for this same slot no longer own a file. This import
            // either replaced their file or upgraded past it. Leaving their
            // flag set made every old row still advertise "File Exists", which
            // is what invited the delete that removed the wrong file.
            var importedPartName = partInfo?.SegmentName;
            var replacedGrabs = await _db.GrabHistory
                .Where(g => g.EventId == download.EventId
                            && (g.PartName == importedPartName ||
                                (importedPartName == null && g.PartName == download.Part))
                            && g.FileExists
                            && (grabHistoryEntry == null || g.Id != grabHistoryEntry.Id)
                            && (g.DestinationPath == null || g.DestinationPath != destinationPath))
                .ToListAsync();
            foreach (var replaced in replacedGrabs)
            {
                replaced.FileExists = false;
            }

            try
            {
                await _db.SaveChangesAsync();
            }
            catch when (parkOnImport)
            {
                // Without its row a parked file is lost to the library. Put it
                // where a scan finds it, then report the failure.
                FileParking.ReturnUntrackedParkedFile(destinationPath, _logger);
                throw;
            }

            // The save succeeded, so the pick is now a fact. The send runs
            // detached and the import never waits on the hub.
            if (releaseChoice != null)
            {
                try
                {
                    _ = _releaseChoiceReporter?.Report(releaseChoice);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Import] Release choice report skipped for {Title}", download.Title);
                }
            }

            // Recompute whether the event is fully satisfied now that the new file is
            // persisted. For a multi-part fighting event this is only true once every
            // MONITORED part has a file; a single imported part must leave HasFile=false
            // so the remaining parts stay in Wanted / backlog / RSS search. For every
            // other case (multi-part disabled, non-fighting sport, no defined segments)
            // this collapses to "has a file" - identical to the old behaviour.
            var presentPartNumbers = await _db.EventFiles
                .Where(f => f.EventId == eventInfo.Id && f.Exists && !f.IsParked)
                .Select(f => f.PartNumber)
                .ToListAsync();
            var fullySatisfied = EventPartDetector.AreAllMonitoredPartsPresent(
                eventInfo.Sport,
                eventInfo.Title,
                eventInfo.League?.Name,
                eventInfo.MonitoredParts,
                eventInfo.League?.MonitoredParts,
                presentPartNumbers,
                config.EnableMultiPartEpisodes);
            if (eventInfo.HasFile != fullySatisfied)
            {
                eventInfo.HasFile = fullySatisfied;
                await _db.SaveChangesAsync();
            }

            // The import is saved. Now the files follow the event's mode, so a whole
            // file for a "Full Event" event hides the part files from the media server.
            if (config.EnableMultiPartEpisodes)
            {
                await _db.Entry(eventInfo).Collection(e => e.Files).LoadAsync();
                await FileParking.ReconcileAndSaveAsync(_db, new[] { eventInfo }, true, _notificationService, _logger,
                    applyMode: replacesParkedFile);
            }

            _logger.LogInformation("Successfully imported: {Title} -> {Path}",
                download.Title, destinationPath);

            // POST-IMPORT CATEGORY: Change torrent category after successful import.
            // This allows users to move imported torrents to a different category for automated management
            // (e.g., move to "imported" category which uses different storage tier or seeding rules).
            var packCoverageComplete = !partialSelection &&
                (!packDirectory || await PackImportJobScope.HasCompleteCoverageAsync(_db, download, config));
            if (packCoverageComplete) await ApplyPostImportCategoryAsync(download);

            // KODI LOCAL METADATA: write the NFO/thumb sidecars for any enabled
            // Kodi metadata provider. No-op when none are enabled. Never fails
            // the import - a metadata-write failure is a Kodi-scraping problem,
            // not an import problem.
            try
            {
                await _metadataWriterService.WriteEventMetadataAsync(eventInfo, eventFile, eventInfo.League);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Import] Failed to write local metadata for '{Title}': {Error}", eventInfo.Title, ex.Message);
            }

            // NOTIFICATIONS: Send notifications (Discord, Telegram, Plex, Jellyfin, Emby, etc.) for the import.
            // Media server refresh (Plex/Jellyfin/Emby) is handled through the notification system.
            // A deliberate lower-ranked replacement is a download, not an upgrade.
            try
            {
                var isUpgradeImport = !string.IsNullOrEmpty(upgradedOldFilePath) && !manuallyReplaced;
                await _notificationService.SendNotificationAsync(
                    isUpgradeImport ? NotificationTrigger.OnUpgrade : NotificationTrigger.OnDownload,
                    $"{(isUpgradeImport ? "Upgraded" : "Imported")}: {eventInfo.Title}",
                    $"File: {Path.GetFileName(destinationPath)}\nQuality: {qualityString}",
                    new NotificationEventData
                    {
                        EventId = eventInfo.Id,
                        EventExternalId = eventInfo.ExternalId,
                        EventTitle = eventInfo.Title ?? "",
                        League = eventInfo.League?.Name,
                        Sport = eventInfo.Sport,
                        File = new NotificationFileData { Path = destinationPath, Quality = qualityString, Size = actualFileSize },
                        // Correlates this Download/Upgrade back to the Grab
                        // that produced it - the two previously shared no id.
                        Indexer = download.Indexer,
                        DownloadId = download.DownloadId,
                        DownloadClientName = download.DownloadClient?.Name,
                        IsUpgrade = isUpgradeImport,
                        DeletedFiles = isUpgradeImport && upgradedFile != null
                            ? new List<NotificationFileData> { new() { Path = upgradedFile.FilePath, Quality = upgradedFile.Quality, Size = upgradedFile.Size } }
                            : null
                    },
                    eventInfo.League?.Tags);
            }
            catch (Exception ex)
            {
                // Don't fail the import if notifications fail
                _logger.LogWarning(ex, "[Import] Failed to send notifications about import: {Error}", ex.Message);
            }

            // Tell consumers which old file was removed after the new file imports.
            if (!string.IsNullOrEmpty(upgradedOldFilePath))
            {
                try
                {
                    await _notificationService.SendNotificationAsync(
                        manuallyReplaced ? NotificationTrigger.OnEventFileDelete : NotificationTrigger.OnEventFileDeleteForUpgrade,
                        $"{(manuallyReplaced ? "Replaced manually" : "Deleted for upgrade")}: {eventInfo.Title}",
                        $"Old file: {Path.GetFileName(upgradedOldFilePath)}",
                        new NotificationEventData
                        {
                            EventId = eventInfo.Id,
                            EventExternalId = eventInfo.ExternalId,
                            EventTitle = eventInfo.Title ?? "",
                            League = eventInfo.League?.Name,
                            Sport = eventInfo.Sport,
                            DeletedFiles = new List<NotificationFileData>
                            {
                                new() { Path = upgradedOldFilePath, Quality = upgradedFile?.Quality, Size = upgradedFile?.Size }
                            }
                        },
                        eventInfo.League?.Tags);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Import] Failed to send upgrade-delete notification: {Error}", ex.Message);
                }
            }

            // Local source cleanup is gated on the transfer plan: whenever the
            // plan preserved the source (seeding torrent, copy/hardlink/symlink
            // modes, legacy CopyFiles, read-only blackhole) nothing local is
            // deleted - the download client owns the source's lifecycle and the
            // existing RemoveDownloadAsync flow cleans up after seeding ends.
            if (plan.PreserveSource)
            {
                _logger.LogInformation("[Import] Source preserved ({Reason}): {File}", plan.Reason, sourceFile);
            }
            else if (shouldRemoveCompleted && packCoverageComplete)
            {
                await CleanupDownloadAsync(downloadPath, sourceFile, download.Title);
            }

            return history;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import download: {Title}", download.Title);

            // A failed SaveChanges leaves every entity we touched this import
            // (the new EventFile / ImportHistory in Added state, plus Modified
            // event/grab-history) tracked on this SCOPED context. A second
            // SaveChanges on the same context — here, and the monitor's saves
            // afterwards — would re-flush the same doomed commands, mask the real
            // error, and stop the download's Failed status / ImportRetryCount
            // from ever persisting, which loops the importer. Detach everything
            // except the download so only its Failed status is written.
            foreach (var entry in _db.ChangeTracker.Entries().ToList())
            {
                if (!ReferenceEquals(entry.Entity, download))
                    entry.State = EntityState.Detached;
            }
            if (download.Id != 0 && _db.Entry(download).State == EntityState.Detached)
                _db.Entry(download).State = EntityState.Unchanged;

            // Roll back the file we transferred this run. Without this, an import
            // that transfers the file and then fails leaves an untracked copy in
            // the library — the "multiple copies of the same event on disk" with
            // no history. Only delete it when the source still exists (a copy or
            // hardlink, or a move that didn't complete) so we never destroy the
            // only copy of a moved file; the next import attempt re-transfers it.
            if (!string.IsNullOrEmpty(transferredDestPath) && File.Exists(transferredDestPath) &&
                !string.IsNullOrEmpty(transferSourcePath) && File.Exists(transferSourcePath))
            {
                try
                {
                    File.Delete(transferredDestPath);
                    _logger.LogInformation("[Import] Rolled back transferred file after failed import: {Path}", transferredDestPath);
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogWarning(cleanupEx, "[Import] Could not roll back transferred file after failed import: {Path}", transferredDestPath);
                }
            }

            // Update status to failed
            download.Status = DownloadStatus.Failed;
            download.ErrorMessage = ex.Message;
            await _db.SaveChangesAsync();

            throw;
        }
    }

    /// <summary>
    /// <summary>
    /// Refuse to import any path whose final segment starts with a
    /// download-client "working folder" prefix (defaults to _UNPACK_ /
    /// _FAILED_, configurable via Config.DownloadClientWorkingFolders).
    /// Catches the SABnzbd post-processing-failure case where the
    /// history reports completed but the folder was renamed to
    /// _FAILED_<original> with nothing inside. Cheaper than waiting
    /// for the missing-video-files exception, and crucially throws the
    /// typed DownloadFailedException so the monitor's catch routes
    /// straight to Failed without burning the retry budget.
    /// </summary>
    private void CheckDownloadClientWorkingFolderPrefix(string downloadPath)
    {
        var basename = Path.GetFileName(downloadPath.TrimEnd(Path.DirectorySeparatorChar, '/'));
        if (string.IsNullOrEmpty(basename)) return;

        // Pull the configured prefix list; fall back to the default if
        // the user wiped the field. Comma-separated, whitespace-trimmed.
        var raw = _configService.GetConfigAsync().GetAwaiter().GetResult().DownloadClientWorkingFolders ?? "_UNPACK_,_FAILED_";
        var prefixes = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();

        foreach (var prefix in prefixes)
        {
            if (basename.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new DownloadFailedException(
                    $"Download client marked the folder as failed (prefix '{prefix}' on '{basename}'). " +
                    "Treating as a failed download — adding the release to the blocklist and triggering a replacement search.");
            }
        }
    }

    /// <summary>
    /// Scan the download folder for files whose extension matches a
    /// category the indexer's FailDownloads policy says should fail the
    /// download. Throws IndexerFailDownloadException on the first match
    /// (the import path catches it and routes straight to a failed
    /// download — see EnhancedDownloadMonitorService.HandleCompletedDownload).
    /// No-op when the indexer has no FailDownloads opinion, or the
    /// download lacks an IndexerId.
    /// </summary>
    private async Task CheckFailDownloadsAsync(DownloadQueueItem download, string downloadPath)
    {
        if (download.IndexerId == null) return;

        var indexer = await _db.Indexers.FindAsync(download.IndexerId.Value);
        if (indexer?.FailDownloads == null || indexer.FailDownloads.Count == 0) return;

        if (!Directory.Exists(downloadPath)) return;

        // Enumerate ALL files (recursively) in the download folder. This
        // is intentionally agnostic to "is this the main video?" — the
        // whole point of the policy is to catch fishy companion files
        // that the regular import would otherwise leave sitting in the
        // download client's staging area.
        var files = Directory.EnumerateFiles(downloadPath, "*.*", SearchOption.AllDirectories);

        var rejectedExtensions = indexer.FailDownloads.Contains((int)FailDownloads.UserDefinedExtensions)
            ? RejectedFileExtensions.ParseUserList((await GetMediaManagementSettingsAsync()).UserRejectedExtensions)
            : null;

        foreach (var file in files)
        {
            var ext = Path.GetExtension(file);
            if (string.IsNullOrEmpty(ext)) continue;

            if (indexer.FailDownloads.Contains((int)FailDownloads.Executables) &&
                RejectedFileExtensions.Executables.Contains(ext))
            {
                throw new IndexerFailDownloadException(FailDownloads.Executables,
                    $"Indexer FailDownloads policy: download contains an executable file ({Path.GetFileName(file)}). " +
                    "Failing the grab and adding the release to the blocklist.");
            }

            if (indexer.FailDownloads.Contains((int)FailDownloads.PotentiallyDangerous) &&
                RejectedFileExtensions.Dangerous.Contains(ext))
            {
                throw new IndexerFailDownloadException(FailDownloads.PotentiallyDangerous,
                    $"Indexer FailDownloads policy: download contains a potentially dangerous file ({Path.GetFileName(file)}). " +
                    "Failing the grab and adding the release to the blocklist.");
            }

            if (rejectedExtensions != null && rejectedExtensions.Contains(ext))
            {
                throw new IndexerFailDownloadException(FailDownloads.UserDefinedExtensions,
                    $"Indexer FailDownloads policy: download contains a user-rejected file extension ({Path.GetFileName(file)}). " +
                    "Failing the grab and adding the release to the blocklist.");
            }
        }
    }

    /// <summary>
    /// Find all video files in a directory (or return the file if it's a single file)
    /// </summary>
    private List<string> FindVideoFiles(string path)
    {
        var files = new List<string>();

        if (File.Exists(path))
        {
            // Single file: judge only the filename (the caller pointed at this
            // exact file, so a parent folder that happens to contain "sample"
            // must not exclude it).
            if (IsVideoFile(path) && !SampleFileFilter.IsSample(Path.GetFileName(path)))
            {
                files.Add(path);
            }
            else
            {
                // The recorded path is a non-video file - the typical case is a
                // download client reporting an archive as the content path,
                // which an extractor (Unpackerr and friends) has since unpacked
                // NEXT TO the archive. Scan the containing job folder so the
                // extracted video is found. This fallback scans the whole
                // job folder.
                var parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    files.AddRange(SampleFileFilter.FilterSamples(
                        Directory.GetFiles(parent, "*.*", SearchOption.AllDirectories)
                            .Where(IsVideoFile),
                        parent));
                }
            }
        }
        else if (Directory.Exists(path))
        {
            // Directory - search recursively. Exclude release sample clips so
            // the "largest file" pick below can't grab a tens-of-MB preview as
            // the event when the real file is missing or still in archives.
            files.AddRange(SampleFileFilter.FilterSamples(
                Directory.GetFiles(path, "*.*", SearchOption.AllDirectories)
                    .Where(IsVideoFile),
                path));
        }

        return files;
    }

    private async Task<ImportHistory> HoldPackMemberAsync(DownloadQueueItem download, string reason)
    {
        download.Status = DownloadStatus.ImportWarning;
        download.ErrorMessage = PackImportBoundary.WarningPrefix + reason;
        if (download.Id != 0) await _db.SaveChangesAsync();
        _logger.LogWarning("[Import] {Reason}", download.ErrorMessage);
        return null!;
    }

    /// <summary>
    /// Apply post-import category to download in download client.
    /// This moves the torrent to a different category after successful import, allowing
    /// users to implement automated management (e.g., move to different storage tier, apply different seeding rules)
    /// </summary>
    private async Task ApplyPostImportCategoryAsync(DownloadQueueItem download)
    {
        try
        {
            // Skip if no download client ID
            if (!download.DownloadClientId.HasValue)
            {
                _logger.LogDebug("[Post-Import Category] No download client ID for {Title}, skipping", download.Title);
                return;
            }

            // Get the download client configuration
            var downloadClient = await _db.DownloadClients
                .FirstOrDefaultAsync(dc => dc.Id == download.DownloadClientId.Value);

            if (downloadClient == null)
            {
                _logger.LogDebug("[Post-Import Category] Download client not found for ID {Id}, skipping", download.DownloadClientId);
                return;
            }

            // Check if post-import category is configured
            if (string.IsNullOrWhiteSpace(downloadClient.PostImportCategory))
            {
                _logger.LogDebug("[Post-Import Category] No post-import category configured for {ClientName}, skipping",
                    downloadClient.Name);
                return;
            }

            // Skip if post-import category is the same as the current category
            if (downloadClient.PostImportCategory == downloadClient.Category)
            {
                _logger.LogDebug("[Post-Import Category] Post-import category same as current category for {ClientName}, skipping",
                    downloadClient.Name);
                return;
            }

            // Apply the post-import category
            _logger.LogInformation("[Post-Import Category] Changing category for '{Title}' from '{OldCategory}' to '{NewCategory}' in {ClientName}",
                download.Title, downloadClient.Category, downloadClient.PostImportCategory, downloadClient.Name);

            var success = await _downloadClientService.ChangeCategoryAsync(
                downloadClient, download.DownloadId, downloadClient.PostImportCategory);

            if (success)
            {
                _logger.LogInformation("[Post-Import Category] Successfully changed category for '{Title}' to '{Category}'",
                    download.Title, downloadClient.PostImportCategory);
            }
            else
            {
                // Log warning but don't fail the import - category change is optional
                _logger.LogWarning("[Post-Import Category] Failed to change category for '{Title}' to '{Category}'. " +
                    "The category may not exist in {ClientType}. Create the category in your download client if needed.",
                    download.Title, downloadClient.PostImportCategory, downloadClient.Type);
            }
        }
        catch (Exception ex)
        {
            // Log but don't fail the import - post-import category is a nice-to-have feature
            _logger.LogWarning(ex, "[Post-Import Category] Error applying post-import category for '{Title}': {Error}",
                download.Title, ex.Message);
        }
    }

    /// <summary>How long a partial video file can stay unchanged and still count as transferring.</summary>
    internal static readonly TimeSpan StalledTransferWindow = TimeSpan.FromMinutes(30);

    internal static bool IsTransferStillActive(DateTime lastWriteUtc, DateTime nowUtc) =>
        nowUtc - lastWriteUtc < StalledTransferWindow;

    /// <summary>
    /// True for a partial file whose final name is a video, for example
    /// ".syncthing.Race.mkv.tmp" or "Race.mkv.part".
    /// </summary>
    internal static bool IsVideoStillTransferring(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return false;

        var marker = BlackholeDownloadClient.IncompleteExtensions
            .FirstOrDefault(ext => fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        if (marker == null)
            return false;

        var finalName = fileName[..^marker.Length];
        return VideoExtensions.Contains(Path.GetExtension(finalName).ToLowerInvariant());
    }

    /// <summary>
    /// Check if file is a video file
    /// </summary>
    private bool IsVideoFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return VideoExtensions.Contains(ext);
    }

    /// <summary>
    /// Build destination file path
    /// </summary>
    /// <param name="partInfo">The same resolved part used for the stored file and upgrade slot.</param>
    private async Task<string> BuildDestinationPath(
        MediaManagementSettings settings,
        Event eventInfo,
        ParsedFileInfo parsed,
        string extension,
        string rootFolder,
        string sourceFile,
        EventPartInfo? partInfo = null,
        string? downloadQuality = null,
        string? indexerFlags = null)
    {
        var destinationPath = rootFolder;

        if (eventInfo.SeasonNumber is null)
        {
            eventInfo.SeasonNumber = SeasonNumberParser.Parse(eventInfo.Season)
                ?? eventInfo.EventDate.Year;
            _logger.LogWarning(
                "[Import] Event {EventId} had no season number; derived {Season} so the imported file can be ordered",
                eventInfo.Id, eventInfo.SeasonNumber);
        }

        // IMPORTANT: Fetch episode number from API BEFORE building folder path
        // This ensures the {Episode} token in EventFolderFormat has the correct value
        // Episode number is the source of truth from sportarr.net API for Plex/Jellyfin/Emby metadata
        var episodeNumber = await _episodeNumberResolver.ResolveAsync(eventInfo);
        if (episodeNumber != eventInfo.EpisodeNumber)
        {
            eventInfo.EpisodeNumber = episodeNumber;
            _logger.LogDebug("[Import] Set episode number to E{EpisodeNumber} from API for event {EventTitle}",
                episodeNumber, eventInfo.Title);
        }

        // Build folder path using granular folder settings (league/season/event folders)
        // Now uses the correct episode number from API
        var folderPath = _namingService.BuildFolderPath(settings, eventInfo);
        if (!string.IsNullOrWhiteSpace(folderPath))
        {
            destinationPath = Path.Combine(destinationPath, folderPath);
        }

        // Build filename
        // Note: Use RenameEvents setting (same as FileRenameService) so user has single setting to control renaming
        // RenameFiles was a separate setting that caused confusion - imports should respect RenameEvents
        string filename;
        if (settings.RenameEvents)
        {
            var partSuffix = partInfo == null ? string.Empty : $" - {partInfo.PartSuffix}";
            var partNameSuffix = partInfo == null ? string.Empty : $" - {partInfo.SegmentName}";

            // Use download quality if provided (from original release title at grab time)
            // Fall back to parsed filename quality if not available
            var effectiveQuality = downloadQuality ?? parsed.Quality ?? "Unknown";
            var effectiveQualityFull = !string.IsNullOrEmpty(downloadQuality) ? downloadQuality : _parser.BuildQualityString(parsed);

            // Filename date tokens use the broadcaster's branding date
            // (BroadcastDate), not the UTC instant — see FileRenameService
            // for the rationale.
            var brandingDate = eventInfo.BroadcastDate ?? eventInfo.EventDate.Date;

            var tokens = new FileNamingTokens
            {
                EventTitle = eventInfo.Title ?? string.Empty,
                EventTitleThe = eventInfo.Title ?? string.Empty,
                SportarrId = eventInfo.ExternalId ?? string.Empty,
                AirDate = brandingDate,
                Quality = effectiveQuality,
                QualityFull = effectiveQualityFull,
                ReleaseGroup = parsed.ReleaseGroup ?? string.Empty,
                OriginalTitle = parsed.EventTitle,
                OriginalFilename = FileNamingService.GetOriginalFilenameToken(sourceFile),
                // Plex TV show structure
                Series = eventInfo.League?.Name ?? eventInfo.Sport ?? string.Empty,
                Season = eventInfo.SeasonNumber?.ToString("0000") ?? eventInfo.Season ?? brandingDate.Year.ToString(),
                Episode = episodeNumber.ToString("00"),
                EpisodeDigits = eventInfo.EpisodeDigits,
                Part = partSuffix,
                PartName = partNameSuffix
            };

            // {Custom Formats} token: match against the real source
            // filename, which carries the release's quality/format tags.
            // Size/IndexerFlags are threaded through so this agrees with the
            // grab-time evaluator instead of always seeing 0 bytes/no flags.
            tokens.CustomFormats = _customFormatService.BuildRenameToken(
                Path.GetFileName(sourceFile), await _db.CustomFormats.ToListAsync(),
                GetFileSizeResolvingSymlinks(sourceFile), indexerFlags);

            filename = _namingService.BuildFileName(settings.StandardFileFormat, tokens, extension, settings.ReplaceIllegalCharacters);
        }
        else
        {
            // RenameEvents=false: preserve the original downloaded filename exactly as-is.
            // "Don't rename" means keep the torrent's filename.
            var originalFilename = !string.IsNullOrEmpty(sourceFile) ? Path.GetFileName(sourceFile) : null;
            filename = !string.IsNullOrEmpty(originalFilename) ? originalFilename : (eventInfo.Title ?? parsed.EventTitle) + extension;
        }

        destinationPath = Path.Combine(destinationPath, filename);

        // Note: We don't check for same source/destination here because FileImportService
        // imports from download client folders, not from the library itself.
        // The same-path check is only needed in LibraryImportService for manual re-imports.

        // Deliberately no filesystem mutation here - this method only computes
        // a path. Clearing a pre-existing file at that path has to wait until
        // after the upgrade check decides the import is actually going ahead
        // (see ClearExistingDestinationFile), otherwise a rejected "not an
        // upgrade" import can still delete whatever file was already there.
        return destinationPath;
    }

    /// <summary>
    /// Points an event away from a file that another event has just imported
    /// over. The caller removed that event's EventFile row, so this recomputes
    /// its file pointers from whatever rows remain.
    /// </summary>
    private async Task ReleaseFilePointersFromOtherEventAsync(EventFile stale, string destinationPath, Config config)
    {
        var otherEvent = await _db.Events
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == stale.EventId);
        if (otherEvent == null)
        {
            return;
        }

        var remaining = await _db.EventFiles
            .Where(f => f.EventId == otherEvent.Id && f.Exists && !f.IsParked && f.Id != stale.Id)
            .ToListAsync();

        if (string.Equals(otherEvent.FilePath, destinationPath, StringComparison.OrdinalIgnoreCase))
        {
            var replacement = remaining.FirstOrDefault();
            otherEvent.FilePath = replacement?.FilePath;
            otherEvent.FileSize = replacement?.Size;
            otherEvent.Quality = replacement?.Quality;
        }

        otherEvent.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
            otherEvent.Sport,
            otherEvent.Title,
            otherEvent.League?.Name,
            otherEvent.MonitoredParts,
            otherEvent.League?.MonitoredParts,
            remaining.Select(f => f.PartNumber).ToList(),
            config.EnableMultiPartEpisodes);

        _logger.LogWarning("[Import] Event {EventId} lost '{Path}' to another import; HasFile is now {HasFile}",
            otherEvent.Id, destinationPath, otherEvent.HasFile);
    }


    /// <summary>
    /// Removes a stale file already sitting at the computed destination path so the transfer
    /// step doesn't fail with "file already exists". Never create numbered duplicates like (1), (2).
    /// Must only be called once the import is committed (after the upgrade check passes) - see
    /// the comment in BuildDestinationPath.
    /// </summary>
    private async Task ClearExistingDestinationFileAsync(string destinationPath, int eventId, int? replacedFileId)
    {
        if (!File.Exists(destinationPath))
            return;

        // A file this event tracks, such as a parked file, is never deleted
        // here. Only the upgrade path may replace it, through the recycle bin
        // when one is set. A stale row of another event keeps the old upsert.
        var lowerPath = destinationPath.ToLowerInvariant();
        if (await _db.EventFiles.AnyAsync(f => f.EventId == eventId && f.Exists && f.Id != replacedFileId
                && f.FilePath.ToLower() == lowerPath))
            throw new Exception($"Cannot import: a tracked file already holds the destination: {destinationPath}");

        _logger.LogWarning("[Import] Destination file already exists, deleting: {Path}", destinationPath);
        try
        {
            File.Delete(destinationPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Import] Failed to delete existing file at destination: {Path}", destinationPath);
            throw new Exception($"Cannot import: destination file exists and could not be deleted: {destinationPath}");
        }
    }

    /// <summary>
    /// Get unique file path (add number if file exists)
    /// </summary>
    private string GetUniqueFilePath(string path)
    {
        if (!File.Exists(path))
            return path;

        var directory = Path.GetDirectoryName(path)!;
        var filenameWithoutExt = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        var counter = 1;
        string newPath;

        do
        {
            newPath = Path.Combine(directory, $"{filenameWithoutExt} ({counter}){extension}");
            counter++;
        }
        while (File.Exists(newPath));

        return newPath;
    }

    /// <summary>
    /// Transfer file (move, copy, or hardlink)
    /// </summary>
    /// <summary>
    /// Copy sidecar files (subtitles, nfo, ...) that share the imported
    /// file's base name into the destination folder, renamed to the
    /// destination base name with any language/suffix tags preserved
    /// ("event.en.srt" follows as "New Name.en.srt"). Gated on the
    /// Import Extra Files setting; failures never fail the import.
    /// </summary>
    private void ImportExtraFiles(MediaManagementSettings settings, string sourceFilePath, string destinationFilePath)
    {
        if (!settings.ImportExtraFiles || string.IsNullOrWhiteSpace(settings.ExtraFileExtensions))
            return;

        try
        {
            var sourceDir = Path.GetDirectoryName(sourceFilePath);
            var destDir = Path.GetDirectoryName(destinationFilePath);
            if (string.IsNullOrEmpty(sourceDir) || string.IsNullOrEmpty(destDir) || !Directory.Exists(sourceDir))
                return;

            var sourceBase = Path.GetFileNameWithoutExtension(sourceFilePath);
            var destBase = Path.GetFileNameWithoutExtension(destinationFilePath);

            var wantedExtensions = settings.ExtraFileExtensions
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(e => e.TrimStart('.').ToLowerInvariant())
                .ToHashSet();

            foreach (var candidate in Directory.GetFiles(sourceDir))
            {
                var candidateName = Path.GetFileName(candidate);
                if (!candidateName.StartsWith(sourceBase, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(candidate, sourceFilePath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var extension = Path.GetExtension(candidate).TrimStart('.').ToLowerInvariant();
                if (!wantedExtensions.Contains(extension))
                    continue;

                // Preserve whatever sits between the base name and the
                // extension (".en", ".forced", ...).
                var suffix = candidateName.Substring(sourceBase.Length);
                var destFile = Path.Combine(destDir, destBase + suffix);

                File.Copy(candidate, destFile, overwrite: true);
                _logger.LogInformation("[Import] Imported extra file: {Source} -> {Dest}", candidateName, Path.GetFileName(destFile));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Import] Failed to import extra files for {Path}", destinationFilePath);
        }
    }

    /// <summary>
    /// Stamp the imported file's modification time with the event's air
    /// date per the Change File Date setting (None / LocalAirDate /
    /// UtcAirDate), so date-sorted library views follow the event date.
    /// </summary>
    private void ApplyChangeFileDate(MediaManagementSettings settings, string destinationPath, DateTime eventDateUtc)
    {
        if (string.IsNullOrWhiteSpace(settings.ChangeFileDate) ||
            settings.ChangeFileDate.Equals("None", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var utc = DateTime.SpecifyKind(eventDateUtc, DateTimeKind.Utc);
            if (settings.ChangeFileDate.Equals("LocalAirDate", StringComparison.OrdinalIgnoreCase))
            {
                File.SetLastWriteTime(destinationPath, utc.ToLocalTime());
            }
            else if (settings.ChangeFileDate.Equals("UtcAirDate", StringComparison.OrdinalIgnoreCase))
            {
                File.SetLastWriteTimeUtc(destinationPath, utc);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Import] Failed to set file date on {Path}", destinationPath);
        }
    }

    private async Task TransferFileAsync(string source, string destination, MediaManagementSettings settings, bool forceCopy = false, TransferPlan? plan = null)
    {
        // Log at Info level for visibility - helps debug copy vs move issues
        _logger.LogInformation("[Transfer] Transfer mode: UseHardlinks={UseHardlinks}, CopyFiles={CopyFiles}, ForceCopy={ForceCopy}, Plan={Plan}, IsWindows={IsWindows}",
            settings.UseHardlinks, settings.CopyFiles, forceCopy, plan?.Action.ToString() ?? "legacy", RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
        _logger.LogInformation("[Transfer] Transferring: {Source} -> {Destination}", source, destination);

        // Tell the watcher this transfer is ours so it doesn't treat the new file as an
        // externally-dropped import or re-process the source's disappearance.
        SelfMoveTracker.Register(source, destination);

        // Plan-driven symlink: point the library at the source (virtual/streaming
        // mounts) or recreate a symlink source. Falls through to copy on failure
        // so the import still lands.
        if (plan?.Action == TransferAction.Symlink)
        {
            try
            {
                if (IsSymbolicLink(source))
                {
                    await CopySymbolicLinkAsync(source, destination);
                }
                else
                {
                    File.CreateSymbolicLink(destination, source);
                    _logger.LogInformation("[Transfer] Symlink created: {Destination} -> {Source}", destination, source);
                }
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Transfer] Symlink failed - falling back to copy");
                await CopyFileAsync(source, destination);
                return;
            }
        }

        // Plan-driven copy: source must survive, and hardlinking wasn't chosen.
        if (plan?.Action == TransferAction.Copy)
        {
            if (IsSymbolicLink(source))
            {
                await CopySymbolicLinkAsync(source, destination);
            }
            else
            {
                await CopyFileAsync(source, destination);
                _logger.LogInformation("[Transfer] File copied: {Source} -> {Destination}", source, destination);
            }
            return;
        }

        // Track if we should fall back to copy when hardlinks are enabled but fail.
        // UseHardlinks implies "copy mode" even if hardlink fails.
        var useHardlinksCopyFallback = false;

        // Hardlink when the plan chose it, or (legacy path, no plan) when the
        // global setting is on.
        var wantHardlink = plan != null ? plan.Action == TransferAction.Hardlink : settings.UseHardlinks;
        if (wantHardlink)
        {
            // Try to create hardlink
            try
            {
                // Resolve source if it's a symlink - hardlinks need real files
                var actualSource = ResolveSymlinkTarget(source);

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    CreateHardLinkWindows(actualSource, destination);
                }
                else
                {
                    CreateHardLinkUnix(actualSource, destination);
                }
                _logger.LogInformation("[Transfer] File hardlinked successfully: {Source} -> {Destination}", actualSource, destination);
                return;
            }
            catch (Exception ex)
            {
                // Hardlink failed - will fall back to COPY (not move) to preserve source file.
                // UseHardlinks means "don't delete source".
                useHardlinksCopyFallback = true;

                // Check for cross-device/cross-volume errors
                var message = ex.Message.ToLowerInvariant();
                if (message.Contains("cross-device") ||
                    message.Contains("different file systems") ||
                    message.Contains("invalid cross-device link") ||
                    message.Contains("different volume") ||
                    message.Contains("not on the same disk"))
                {
                    _logger.LogWarning("[Transfer] Hardlink failed (cross-device/volume) - falling back to copy. " +
                        "Source dir '{SourceDir}' and destination dir '{DestDir}' are on different mounts. " +
                        "Hardlinks require both the download and library paths to live under a single shared volume/mount.",
                        Path.GetDirectoryName(source), Path.GetDirectoryName(destination));
                }
                else if (message.Contains("operation not permitted") ||
                         message.Contains("permission denied"))
                {
                    // "Operation not permitted" (EPERM) on an otherwise valid same-volume
                    // hardlink is almost always the kernel's fs.protected_hardlinks guard:
                    // a non-root process may only hardlink a file it OWNS or has write
                    // access to. The download file is typically owned by the download
                    // client's user, so Sportarr's user is refused. (Running `ln` via
                    // `docker exec` succeeds because that runs as root, which is exempt -
                    // it is not a sign the app should be able to link it.) Falls back to
                    // copy, which works but uses extra disk and isn't instant.
                    _logger.LogWarning("[Transfer] Hardlink failed (permission denied) - falling back to copy. " +
                        "The OS blocked the hardlink (fs.protected_hardlinks): Sportarr's user must OWN or have " +
                        "write access to the source file '{Source}'. Fix by aligning the download client and Sportarr " +
                        "to the same PUID/PGID and a group-writable umask (e.g. 002) so both share ownership of the " +
                        "downloads, or set 'sysctl fs.protected_hardlinks=0' on the host. Until then imports copy " +
                        "instead of hardlinking.", source);
                }
                else
                {
                    _logger.LogWarning(ex, "[Transfer] Hardlink failed - falling back to copy");
                }
                // Fall through to copy
            }
        }

        // Use copy if: the plan (or legacy CopyFiles) demands the source survives,
        // the caller does (read-only blackhole), OR hardlinks were chosen but failed.
        // This ensures a preserve-source decision never results in moving the file.
        var mustPreserveSource = plan?.PreserveSource ?? settings.CopyFiles;
        if (mustPreserveSource || forceCopy || useHardlinksCopyFallback)
        {
            // Copy file (handles symlinks specially to preserve debrid streaming)
            if (IsSymbolicLink(source))
            {
                await CopySymbolicLinkAsync(source, destination);
            }
            else
            {
                await CopyFileAsync(source, destination);
                _logger.LogInformation("[Transfer] File copied: {Source} -> {Destination}", source, destination);
            }
        }
        else
        {
            // Move file (handles symlinks specially to preserve debrid streaming)
            await MoveFileAsync(source, destination);
            _logger.LogInformation("[Transfer] File moved: {Source} -> {Destination}", source, destination);
        }
    }

    /// <summary>
    /// Check if a file is a symbolic link (cross-platform).
    /// </summary>
    private bool IsSymbolicLink(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);

            // Check for reparse point (Windows) or LinkTarget (.NET 6+)
            if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }

            // .NET 6+ has LinkTarget property
            if (fileInfo.LinkTarget != null)
            {
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Transfer] Could not check if symlink: {Path}", path);
            return false;
        }
    }

    /// <summary>
    /// Resolve symlink to its target path (for debrid service compatibility)
    /// Returns original path if not a symlink or if resolution fails
    /// Enhanced to handle Windows reparse points properly
    /// </summary>
    private string ResolveSymlinkTarget(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);

            // Check for Windows reparse point first
            if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // Use ResolveLinkTarget for .NET 6+
                var target = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (target != null)
                {
                    _logger.LogDebug("[Transfer] Resolved reparse point: {Source} -> {Target}", path, target.FullName);
                    return target.FullName;
                }
            }

            // Fall back to LinkTarget property
            if (fileInfo.LinkTarget != null)
            {
                _logger.LogDebug("[Transfer] Resolved symlink: {Source} -> {Target}", path, fileInfo.LinkTarget);
                return fileInfo.LinkTarget;
            }
        }
        catch (IOException ex)
        {
            // IOException can occur when target doesn't exist or is inaccessible
            _logger.LogDebug(ex, "[Transfer] Could not resolve symlink target (IOException): {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Transfer] Could not resolve symlink target for: {Path}", path);
        }
        return path;
    }

    /// <summary>
    /// Get file size, resolving symlinks to get actual target size
    /// Used for debrid service compatibility where symlinks point to mounted cloud storage
    /// Enhanced with reparse point detection for Windows
    /// </summary>
    public static long GetFileSizeResolvingSymlinks(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);

            // Check for reparse point (symlink on Windows)
            if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                try
                {
                    var target = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null && target.Exists)
                    {
                        return ((FileInfo)target).Length;
                    }
                }
                catch (IOException)
                {
                    // Target may not exist, fall through to LinkTarget check
                }
            }

            // If it's a symlink, try to get the target's size
            if (fileInfo.LinkTarget != null)
            {
                var targetInfo = new FileInfo(fileInfo.LinkTarget);
                if (targetInfo.Exists)
                {
                    return targetInfo.Length;
                }
            }

            // Regular file or symlink resolution failed
            return fileInfo.Length;
        }
        catch
        {
            // Fallback to basic FileInfo
            return new FileInfo(path).Length;
        }
    }

    /// <summary>
    /// Confirms the source file's size holds steady before import when the file
    /// was written to in the last minute. A file that changes size between two
    /// probes is still being filled (external mirror sync, slow copy) even
    /// though the download client already reports completed. Files with an
    /// older last-write time skip the probe entirely, so the common case (file
    /// finished long before the import fires) pays no delay.
    /// </summary>
    private async Task EnsureFileSizeStableAsync(string sourceFile, long initialSize)
    {
        try
        {
            var lastWriteUtc = File.GetLastWriteTimeUtc(sourceFile);
            if (DateTime.UtcNow - lastWriteUtc > TimeSpan.FromSeconds(60))
            {
                return;
            }
        }
        catch
        {
            // Unreadable timestamps (some FUSE/debrid mounts) shouldn't block
            // the import - fall through to the probe.
        }

        await Task.Delay(TimeSpan.FromSeconds(5));

        long probedSize;
        try
        {
            probedSize = GetFileSizeResolvingSymlinks(sourceFile);
        }
        catch (FileNotFoundException)
        {
            throw new FileNotReadyException(
                $"Video file disappeared while checking size stability: {sourceFile}.");
        }

        if (probedSize != initialSize)
        {
            throw new FileNotReadyException(
                $"Video file is still growing ({initialSize:N0} -> {probedSize:N0} bytes): {sourceFile}. The bytes are still transferring into this path.");
        }
    }

    /// <summary>
    /// Copy a symbolic link to a new location, preserving the symlink target.
    /// </summary>
    private async Task CopySymbolicLinkAsync(string source, string destination)
    {
        var fileInfo = new FileInfo(source);
        var linkTarget = fileInfo.LinkTarget ?? fileInfo.ResolveLinkTarget(returnFinalTarget: false)?.FullName;

        if (string.IsNullOrEmpty(linkTarget))
        {
            throw new IOException($"Could not resolve symlink target for: {source}");
        }

        _logger.LogDebug("[Transfer] Copying symlink: {Source} -> {Destination} (target: {Target})",
            source, destination, linkTarget);

        // Determine if we should use relative or absolute path
        // If the original link was relative, try to preserve that
        var isRelative = !Path.IsPathRooted(fileInfo.LinkTarget ?? "");

        if (isRelative)
        {
            // Calculate relative path from new destination to target
            var destDir = Path.GetDirectoryName(destination) ?? "";
            var relativePath = Path.GetRelativePath(destDir, linkTarget);
            await Task.Run(() => File.CreateSymbolicLink(destination, relativePath));
        }
        else
        {
            await Task.Run(() => File.CreateSymbolicLink(destination, linkTarget));
        }

        _logger.LogInformation("[Transfer] Symlink copied: {Source} -> {Destination}", source, destination);
    }

    /// <summary>
    /// Move a symbolic link to a new location (delete original, create new).
    /// Recreates the symlink at the new location with the same target.
    /// </summary>
    private async Task MoveSymbolicLinkAsync(string source, string destination)
    {
        var fileInfo = new FileInfo(source);
        var linkTarget = fileInfo.LinkTarget ?? fileInfo.ResolveLinkTarget(returnFinalTarget: false)?.FullName;

        if (string.IsNullOrEmpty(linkTarget))
        {
            throw new IOException($"Could not resolve symlink target for: {source}");
        }

        _logger.LogDebug("[Transfer] Moving symlink: {Source} -> {Destination} (target: {Target})",
            source, destination, linkTarget);

        // Create symlink at destination first (so we don't lose the link if something fails)
        var isRelative = !Path.IsPathRooted(fileInfo.LinkTarget ?? "");

        if (isRelative)
        {
            var destDir = Path.GetDirectoryName(destination) ?? "";
            var relativePath = Path.GetRelativePath(destDir, linkTarget);
            await Task.Run(() => File.CreateSymbolicLink(destination, relativePath));
        }
        else
        {
            await Task.Run(() => File.CreateSymbolicLink(destination, linkTarget));
        }

        // Verify new symlink was created before deleting original
        if (!File.Exists(destination))
        {
            throw new IOException($"Failed to create symlink at destination: {destination}");
        }

        // Delete original symlink
        File.Delete(source);

        _logger.LogInformation("[Transfer] Symlink moved: {Source} -> {Destination}", source, destination);
    }

    /// <summary>
    /// Move a file, handling symlinks specially to preserve debrid streaming compatibility
    /// </summary>
    private async Task MoveFileAsync(string source, string destination)
    {
        if (IsSymbolicLink(source))
        {
            await MoveSymbolicLinkAsync(source, destination);
            return;
        }

        try
        {
            File.Move(source, destination, overwrite: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // On cross-filesystem moves .NET implements Move as copy-then-delete.
            // SMB/NAS-backed download mounts (QNAP, Samba shares) deny unlink
            // while ANY handle is open on the file - including a stale handle in
            // our own process still awaiting finalization - so the delete step
            // can fail AFTER the destination copy fully landed. Failing the
            // import at that point left downloads stuck at Importing and
            // re-transferred multi-GB files on every retry (issue #192).
            // If the destination is verifiably complete, the move succeeded in
            // every way that matters: recover by retrying only the source delete.
            var sourceInfo = new FileInfo(source);
            var destInfo = new FileInfo(destination);
            if (!destInfo.Exists || !sourceInfo.Exists || destInfo.Length != sourceInfo.Length)
            {
                throw; // the copy itself did not complete - genuine move failure
            }

            _logger.LogWarning(
                "[Transfer] Move landed the destination but the source delete was denied (open handle on the source?); retrying delete: {Source}",
                source);
            await DeleteSourceWithRetryAsync(source);
        }
    }

    /// <summary>
    /// Delete a source file that a just-completed transfer could not remove.
    /// Transient holders (a stale FileStream awaiting finalization, an
    /// SMB lease that hasn't released) clear within seconds, so retry with
    /// backoff. If the file still can't be deleted, log and move on WITHOUT
    /// failing the import - the destination is complete, and the download
    /// client removal / folder cleanup deletes the source through the
    /// download client's own handle instead.
    /// </summary>
    private async Task DeleteSourceWithRetryAsync(string source)
    {
        const int maxAttempts = 5;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Delete(source);
                _logger.LogInformation("[Transfer] Source deleted on retry attempt {Attempt}: {Source}", attempt, source);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (attempt == 1)
                {
                    // The most common blocker is a handle in OUR OWN process
                    // whose owner forgot to dispose it - it only closes when
                    // its finalizer runs. Force that now so attempt 2 usually
                    // succeeds instead of waiting on a whole-GC coincidence.
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }

                if (attempt == maxAttempts)
                {
                    _logger.LogWarning(ex,
                        "[Transfer] Source still undeletable after {Attempts} attempts - leaving it for download client cleanup: {Source}",
                        maxAttempts, source);
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)));
            }
        }
    }

    /// <summary>
    /// Copy file asynchronously
    /// </summary>
    private async Task CopyFileAsync(string source, string destination)
    {
        const int bufferSize = 81920; // 80KB buffer

        using var sourceStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        using var destStream = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);

        await sourceStream.CopyToAsync(destStream);
    }

    /// <summary>
    /// Create hardlink on Unix/Linux/macOS using ln command
    /// </summary>
    private void CreateHardLinkUnix(string source, string destination)
    {
        var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ln",
                // "--" ends option parsing. A name that starts with a dash stays a path.
                ArgumentList = { "--", source, destination },
                UseShellExecute = false,
                RedirectStandardError = true
            }
        };

        process.Start();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            var error = process.StandardError.ReadToEnd();
            throw new Exception($"Failed to create hardlink: {error}");
        }
    }

    /// <summary>
    /// Create hardlink on Windows using kernel32.dll CreateHardLink
    /// Note: Hardlinks only work on the same volume (e.g., same drive letter)
    /// </summary>
    private void CreateHardLinkWindows(string source, string destination)
    {
        // Windows CreateHardLink API: CreateHardLink(newFileName, existingFileName, securityAttributes)
        // Returns true on success, false on failure
        if (!NativeMethods.CreateHardLink(destination, source, IntPtr.Zero))
        {
            var errorCode = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            var errorMessage = errorCode switch
            {
                1 => "Invalid function",
                5 => "Access denied - check permissions",
                17 => "Cannot create a file when that file already exists",
                32 => "The process cannot access the file because it is being used by another process",
                1142 => "An attempt was made to create more than the maximum number of links to a file",
                _ when errorCode >= 1 && errorCode <= 20 => $"Path/drive error (code {errorCode})",
                _ => $"Error code {errorCode}"
            };

            // Check if it's a cross-volume error
            if (errorCode == 1142 || !AreSameVolume(source, destination))
            {
                throw new Exception($"Hardlink failed - files are on different volumes or too many links");
            }

            throw new Exception($"Failed to create hardlink: {errorMessage}");
        }
    }

    /// <summary>
    /// Check if two paths are on the same volume (required for hardlinks on Windows)
    /// </summary>
    private static bool AreSameVolume(string path1, string path2)
    {
        try
        {
            var root1 = Path.GetPathRoot(path1)?.ToUpperInvariant();
            var root2 = Path.GetPathRoot(path2)?.ToUpperInvariant();
            return root1 == root2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Native Windows methods for hardlink creation
    /// </summary>
    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
    }

    /// <summary>
    /// Set file permissions (Linux/macOS only)
    /// </summary>
    private void SetFilePermissions(string path, MediaManagementSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.FileChmod))
        {
            var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "chmod",
                    ArgumentList = { "--", settings.FileChmod.Trim(), path },
                    UseShellExecute = false
                }
            };
            process.Start();
            process.WaitForExit();
        }

        if (!string.IsNullOrEmpty(settings.ChownUser))
        {
            var chown = settings.ChownUser;
            if (!string.IsNullOrEmpty(settings.ChownGroup))
                chown += ":" + settings.ChownGroup;

            var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "chown",
                    ArgumentList = { "--", chown.Trim(), path },
                    UseShellExecute = false
                }
            };
            process.Start();
            process.WaitForExit();
        }
    }

    /// <summary>
    /// Check if there's enough free space.
    /// Uses DiskSpaceService which correctly handles Docker volumes by checking mount points.
    /// reclaimableBytes is space the import itself gives back, such as the old
    /// file an upgrade deletes. The caller passes it when the check must run
    /// before that deletion.
    /// </summary>
    private void CheckFreeSpace(string path, long fileSize, long minimumFreeSpaceMB, long reclaimableBytes = 0)
    {
        // Get the directory path (destination folder) to check space on the correct mount
        var dirPath = Path.GetDirectoryName(path) ?? path;

        // Use DiskSpaceService which properly handles Docker volumes by reading /proc/mounts
        // This ensures we get the space of the mounted storage, not the container filesystem
        var availableSpace = _diskSpaceService.GetAvailableSpace(dirPath);

        if (availableSpace == null)
        {
            _logger.LogWarning("Could not determine available space for {Path}, skipping free space check", dirPath);
            return;
        }

        var availableSpaceMB = (availableSpace.Value + reclaimableBytes) / 1024 / 1024;
        var fileSizeMB = fileSize / 1024 / 1024;

        _logger.LogDebug("Free space check: Available={AvailableMB} MB, File={FileSizeMB} MB, Minimum={MinMB} MB, Path={Path}",
            availableSpaceMB, fileSizeMB, minimumFreeSpaceMB, dirPath);

        if (availableSpaceMB - fileSizeMB < minimumFreeSpaceMB)
        {
            throw new Exception($"Not enough free space. Available: {availableSpaceMB} MB, Required: {fileSizeMB + minimumFreeSpaceMB} MB");
        }
    }

    /// <summary>
    /// Get best root folder based on free space
    /// </summary>
    /// <summary>
    /// Resolve the root folder a league's media should be written into.
    /// Prefers the explicit binding stored on the league (set via the Add
    /// League modal), falling back to the legacy free-space heuristic for
    /// leagues that were added before the binding existed or whose bound
    /// root folder has since been removed / become inaccessible.
    /// </summary>
    private Task<string> GetRootFolderForLeagueAsync(MediaManagementSettings settings, List<RootFolder> rootFolders, League? league, long fileSize)
    {
        if (rootFolders == null || rootFolders.Count == 0)
        {
            throw new Exception("No root folders configured");
        }

        if (league?.RootFolderId is int boundId)
        {
            var bound = rootFolders.FirstOrDefault(rf => rf.Id == boundId);
            if (bound != null && bound.Accessible)
            {
                return Task.FromResult(bound.Path);
            }
            // Fall through to the heuristic but log a warning so the user
            // can spot a misconfigured league instead of having events
            // silently scatter across other roots.
            _logger.LogWarning(
                "[Root Folders] League {LeagueId} ({LeagueName}) is bound to RootFolderId={BoundId} but it's missing or inaccessible — falling back to free-space selection.",
                league.Id, league.Name, boundId);
        }

        return Task.FromResult(SelectRootFolderByFreeSpace(settings, rootFolders, fileSize));
    }

    /// <summary>
    /// Legacy "biggest disk wins" selection — kept as a fallback for leagues
    /// without a RootFolderId binding so existing setups keep importing.
    /// New code should prefer GetRootFolderForLeagueAsync.
    /// </summary>
    private string SelectRootFolderByFreeSpace(MediaManagementSettings settings, List<RootFolder> rootFolders, long fileSize)
    {
        var accessibleRoots = rootFolders
            .Where(rf => rf.Accessible)
            .OrderByDescending(rf => rf.FreeSpace)
            .ToList();

        if (accessibleRoots.Count == 0)
        {
            throw new Exception("No accessible root folders configured");
        }

        var fileSizeMB = fileSize / 1024 / 1024;
        var folder = accessibleRoots.FirstOrDefault(rf => rf.FreeSpace > fileSizeMB + settings.MinimumFreeSpace);

        if (folder == null)
        {
            folder = accessibleRoots.First();
            _logger.LogWarning("No root folder has enough free space, using folder with most space: {Path}", folder.Path);
        }

        return folder.Path;
    }

    /// <summary>
    /// Get download path from download client. The bool reports that the
    /// client called the download complete while articles were missing, so
    /// the caller decode-checks the video before it transfers it.
    /// </summary>
    private async Task<(string Path, bool VideoIntegrityUnverified)> GetDownloadPathAsync(DownloadQueueItem download, bool allowSavedPath)
    {
        // Load download client if not already loaded (defensive - some callers may not include it)
        var downloadClient = download.DownloadClient;
        if (downloadClient == null)
        {
            downloadClient = await _db.DownloadClients.FindAsync(download.DownloadClientId);
            if (downloadClient == null)
            {
                throw new Exception($"Download client with ID {download.DownloadClientId} not found. The download client may have been deleted.");
            }
        }

        // Query download client for status which includes save path
        var status = await _downloadClientService.GetDownloadStatusAsync(downloadClient, download.DownloadId, download.GrabCategory);

        // SAFETY CHECK: Verify download is actually complete before importing
        // This catches edge cases where a failed download (e.g., repair failure) somehow reaches import
        if (status != null && status.Status == "failed")
        {
            var errorMsg = status.ErrorMessage ?? "Download reported as failed by download client";
            _logger.LogError("[Import] BLOCKED: Download client reports status='failed' for '{Title}': {Error}. Cannot import failed downloads.",
                download.Title, errorMsg);
            throw new Exception($"Download failed: {errorMsg}. Cannot import incomplete/corrupted files.");
        }

        if (status?.SavePath != null)
        {
            _logger.LogInformation("[PathMapping] ========== PATH TRANSLATION START ==========");
            _logger.LogInformation("[PathMapping] Download: '{Title}' (DownloadId: {DownloadId})", download.Title, download.DownloadId);
            _logger.LogInformation("[PathMapping] Download client: '{ClientName}' (Host: {Host}, Type: {Type})",
                downloadClient.Name, downloadClient.Host, downloadClient.Type);
            _logger.LogInformation("[PathMapping] Path reported by download client (SABnzbd/NZBGet/etc): '{RemotePath}'", status.SavePath);

            // Translate remote path to local path using Remote Path Mappings
            // This handles Docker volume mapping differences (e.g., /data/usenet → /downloads)
            var localPath = await _pathMappingService.RemapRemoteToLocalAsync(downloadClient.Host, status.SavePath);

            _logger.LogInformation("[PathMapping] Final path for import: '{LocalPath}'", localPath);
            _logger.LogInformation("[PathMapping] ========== PATH TRANSLATION END ==========");
            return (localPath, status.VideoIntegrityUnverified);
        }

        if (allowSavedPath && !string.IsNullOrWhiteSpace(download.OutputPath))
        {
            return (await _pathMappingService.RemapRemoteToLocalAsync(downloadClient.Host, download.OutputPath),
                status?.VideoIntegrityUnverified ?? false);
        }

        // Fallback to default path if status doesn't include it
        _logger.LogWarning("[PathMapping] Could not get save path from download client status, using fallback path");
        return (Path.Combine(Path.GetTempPath(), "downloads", download.DownloadId), status?.VideoIntegrityUnverified ?? false);
    }

    /// <summary>
    /// Clean up download folder after successful import: delete the source file
    /// and its containing folder (the release-specific subfolder inside the category folder).
    /// </summary>
    private async Task CleanupDownloadAsync(string downloadPath, string importedFile, string? downloadTitle = null)
    {
        // The download client removes its own data via RemoveDownloadAsync
        // (see EnhancedDownloadMonitorService), but that delegation has gaps:
        // SABnzbd keeps a completed job's files, and a client the user
        // already removed the download from cleans nothing. A move-mode
        // import relocates the video, so whatever remains here is the job's
        // own leftovers (nfo, samples, archives) and the folder goes with
        // them.
        //
        // Directory deletion from here caused real data loss once - a
        // single-file torrent's path resolved to the shared save root and a
        // recursive delete wiped every other download in it - so the delete
        // stays guarded. The folder must be the job's own by resolution, and
        // never a configured path or one that contains a configured path.
        try
        {
            // If a move-mode import left the original source file behind (e.g. an import
            // that hardlinked rather than moved), delete that single, explicitly-named file.
            if (File.Exists(importedFile))
            {
                File.Delete(importedFile);
                _logger.LogDebug("[Cleanup] Deleted leftover source file: {File}", importedFile);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Cleanup] Failed to delete leftover source file: {File}", importedFile);
        }

        try
        {
            var rootFolders = await _db.RootFolders.Select(r => r.Path).ToListAsync();
            var clients = await _db.DownloadClients
                .Select(c => new { c.Directory, c.BlackholeFolder, c.WatchFolder, c.Category, c.PostImportCategory })
                .ToListAsync();

            var clientFolders = new List<string>();
            var categoryNames = new List<string>();
            foreach (var client in clients)
            {
                clientFolders.Add(client.Directory ?? "");
                clientFolders.Add(client.BlackholeFolder ?? "");
                clientFolders.Add(client.WatchFolder ?? "");
                categoryNames.Add(client.Category ?? "");
                categoryNames.Add(client.PostImportCategory ?? "");
                if (!string.IsNullOrWhiteSpace(client.Directory))
                {
                    if (!string.IsNullOrWhiteSpace(client.Category))
                        clientFolders.Add(Path.Combine(client.Directory, client.Category));
                    if (!string.IsNullOrWhiteSpace(client.PostImportCategory))
                        clientFolders.Add(Path.Combine(client.Directory, client.PostImportCategory));
                }
            }

            // A single-file job resolves to the file itself, which the move
            // has already taken away. Step up to the folder that owns it,
            // and only to a folder named after this download's own release.
            var target = LeftoverFolderPolicy.ResolveOwnedFolder(downloadPath, downloadTitle);
            if (target == null
                || !LeftoverFolderPolicy.IsSafeTarget(target, rootFolders, clientFolders, categoryNames, out var full)
                || full == null)
            {
                _logger.LogDebug("[Cleanup] Leaving the download folder alone: {Path}", downloadPath);
                return;
            }

            Directory.Delete(full, recursive: true);
            _logger.LogInformation("[Cleanup] Removed the download folder after import: {Path}", full);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Cleanup] Leftover folder removal failed for: {Path}", downloadPath);
        }
    }

    /// <summary>
    /// Get media management settings
    /// </summary>
    private async Task<MediaManagementSettings> GetMediaManagementSettingsAsync()
    {
        // Note: RootFolders is stored as JSON in the database and automatically deserialized
        var settings = await _db.MediaManagementSettings.FirstOrDefaultAsync();

        if (settings == null)
        {
            // Create default settings with granular folder options
            settings = new MediaManagementSettings
            {
                RenameFiles = true,
                StandardFileFormat = "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full} - {Sportarr Id}",
                // Granular folder settings - default: league/season folders enabled, event folders disabled
                CreateLeagueFolders = true,
                CreateSeasonFolders = true,
                CreateEventFolders = false,
                LeagueFolderFormat = "{Series}",
                SeasonFolderFormat = "Season {Season}",
                EventFolderFormat = "{Event Title} ({Year}-{Month}-{Day}) E{Episode}",
                CopyFiles = false,
                MinimumFreeSpace = 100
                // Note: RemoveCompletedDownloads is now a per-client setting
            };

            _db.MediaManagementSettings.Add(settings);
            await _db.SaveChangesAsync();
        }

        // Merge settings from config.xml (these take precedence as they're the source of truth)
        var config = await _configService.GetConfigAsync();
        settings.UseHardlinks = config.UseHardlinks;
        settings.SkipFreeSpaceCheck = config.SkipFreeSpaceCheck;
        settings.MinimumFreeSpace = config.MinimumFreeSpace;

        // Root folders are NOT part of these settings — they live in the
        // RootFolders table and are loaded via RootFolderLoader where needed.
        return settings;
    }

}

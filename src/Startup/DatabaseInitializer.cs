using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Startup;

public static class DatabaseInitializer
{
    private const string SpecialEventTeamModesMigrationId = "20261015034322_AddSpecialEventTeamModes";

    public static async Task InitializeAsync(IServiceProvider services)
    {
        try
        {
            Console.WriteLine("[Sportarr] Applying database migrations...");
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        // Everything in this if-block detects and repairs schema drift specific to
        // legacy SQLite installs that predate EF migrations (bootstrapped via
        // EnsureCreated() on an old version). A fresh Postgres install never went
        // through that history, so none of it applies - skip straight to Migrate().
        if (!db.Database.IsNpgsql())
        {
        // Check if database exists and has tables but no migration history
        // This happens when database was created with EnsureCreated() instead of Migrate()

        // Write-lock preflight: take (and immediately release) a write lock
        // so a database held by another process fails FAST with an
        // actionable message instead of every later step fighting busy
        // timeouts. The classic Windows case: a leftover Sportarr service
        // still running while a second copy launches from the Start Menu.
        for (var lockAttempt = 1; ; lockAttempt++)
        {
            try
            {
                db.Database.ExecuteSqlRaw("BEGIN IMMEDIATE; ROLLBACK;");
                break;
            }
            catch (Exception ex) when (ex.Message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
                                       ex.Message.Contains("busy", StringComparison.OrdinalIgnoreCase))
            {
                if (lockAttempt >= 3)
                {
                    Console.WriteLine("[Sportarr] ERROR: The database is locked by another process after 3 attempts.");
                    Console.WriteLine("[Sportarr] Another Sportarr instance (Windows service, tray icon, or second console) is most likely running against the same data directory. Stop it and launch again.");
                    throw;
                }
                Console.WriteLine($"[Sportarr] Database is locked by another process; retrying in 10s (attempt {lockAttempt}/3)...");
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
        }
        Console.WriteLine("[Sportarr] Database lock check passed");

        // WAL journal mode (persistent - stored in the database file, so this
        // is a one-time switch per install). The default rollback journal
        // serializes every reader behind the writer, so one long write
        // transaction (a full-history league sync inserts thousands of events
        // in a single SaveChanges) starves concurrent connections into
        // 'database is locked' failures - including the task queue's own
        // status writes, which is how a finished sync could stay pinned at
        // 92% "Running" and wedge the queue until a restart. Under WAL,
        // readers proceed during writes and writers queue briefly instead of
        // erroring. Safe to run here: the lock preflight above just proved we
        // are the only process on the file.
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        Console.WriteLine("[Sportarr] SQLite journal mode set to WAL");

        var canConnect = await db.Database.CanConnectAsync();
        var hasMigrationHistory = canConnect && (await db.Database.GetAppliedMigrationsAsync()).Any();

        // Check if AppSettings table exists (core table that should always
        // be present). Queried via EF rather than GetDbConnection() -
        // wrapping the context's OWN connection in a using block disposed
        // it out from under the context.
        bool hasTables = false;
        if (canConnect)
        {
            hasTables = db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type='table' AND name='AppSettings'")
                .AsEnumerable().FirstOrDefault() > 0;
        }

        if (canConnect && hasTables && !hasMigrationHistory)
        {
            // Database was created with EnsureCreated() - we need to seed the migration history
            // to prevent migrations from trying to recreate existing tables
            Console.WriteLine("[Sportarr] Detected database created without migrations. Seeding migration history...");

            // Get all migrations that exist in the codebase
            var allMigrations = db.Database.GetMigrations().ToList();

            // Mark all existing migrations as applied (since tables already exist)
            // We'll use a raw SQL approach since the history table doesn't exist yet
            db.Database.ExecuteSqlRaw(@"
                CREATE TABLE IF NOT EXISTS ""__EFMigrationsHistory"" (
                    ""MigrationId"" TEXT NOT NULL,
                    ""ProductVersion"" TEXT NOT NULL,
                    CONSTRAINT ""PK___EFMigrationsHistory"" PRIMARY KEY (""MigrationId"")
                )");

            // Insert all migrations as applied (using parameterized query to prevent SQL injection)
            foreach (var migration in allMigrations)
            {
                try
                {
                    db.Database.ExecuteSqlInterpolated(
                        $"INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({migration}, '8.0.0')");
                    Console.WriteLine($"[Sportarr] Marked migration as applied: {migration}");
                }
                catch
                {
                    // Migration might already be in history, skip
                }
            }

            Console.WriteLine("[Sportarr] Migration history seeded successfully");
        }
        } // end: if (!db.Database.IsNpgsql()) - legacy EnsureCreated() detection/seeding

        if (!db.Database.IsNpgsql())
            ReconcileExistingColumnMigrations(db);

        // Now apply any new migrations. Breadcrumbs before and after so a
        // report of "stuck at Applying database migrations" pinpoints the
        // phase - this whole initializer speaks through the console, not
        // the (buffered, later-started) log files.
        var pendingMigrations = (await db.Database.GetPendingMigrationsAsync()).ToList();
        Console.WriteLine(pendingMigrations.Count > 0
            ? $"[Sportarr] Applying {pendingMigrations.Count} pending migration(s): {string.Join(", ", pendingMigrations)}"
            : "[Sportarr] No pending migrations");

        // EF Core 9 takes an exclusive migration lock - a row in
        // __EFMigrationsLock - while applying migrations and deletes it on
        // completion. If a previous run was killed mid-migration (exactly
        // what users do when startup looks hung), the row is orphaned and
        // every later Migrate() waits on it forever: silently, with no
        // timeout and no log output. We are guaranteed to be the only
        // process at this point (single-instance mutex on Windows plus the
        // write-lock preflight above), so any lock row present now is a
        // corpse from a killed run - clear it and say so. Postgres is
        // unaffected: its advisory lock dies with the crashed connection.
        if (!db.Database.IsNpgsql())
        {
            var hasLockTable = db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type='table' AND name='__EFMigrationsLock'")
                .AsEnumerable().FirstOrDefault() > 0;
            if (hasLockTable)
            {
                var cleared = db.Database.ExecuteSqlRaw("DELETE FROM \"__EFMigrationsLock\"");
                if (cleared > 0)
                {
                    Console.WriteLine($"[Sportarr] Cleared {cleared} stale migration lock row(s) left behind by a previously killed startup; migrations would otherwise wait on it forever");
                }
            }
        }

        // The SQLite AddSpecialEventTeamModes migration leaves its backfill to the
        // safety net below, because the columns it reads from may not exist
        // until then. Note whether this startup applies it so the backfill runs
        // once, just as it would have inside the migration.
        var specialEventTeamModesPending = !db.Database.IsNpgsql() &&
            pendingMigrations.Contains(SpecialEventTeamModesMigrationId);

        // An update helper that waits for this start must know that the
        // database changes now. A rollback then restores the database too.
        if (pendingMigrations.Count > 0)
        {
            var dataPath = scope.ServiceProvider.GetService<IConfiguration>()?["Sportarr:DataPath"];
            if (!string.IsNullOrEmpty(dataPath))
                UpdateStartupMarkers.WriteMigrating(dataPath);
        }

        db.Database.Migrate();

        Console.WriteLine("[Sportarr] Core migrations applied; running schema safety nets...");

        // Everything below repairs/backfills schema drift accumulated across the SQLite
        // migration history (added columns, dedup passes, renamed enum values, etc.). A
        // fresh Postgres install starts from the InitialPostgres baseline with none of
        // that drift, so none of it applies there.
        if (!db.Database.IsNpgsql())
        {
        // -----------------------------------------------------------------
        // Critical schema repairs — run BEFORE any safety net that reads
        // rows from these tables. The migration-history seeder above can
        // mark every migration as "applied" against a legacy
        // EnsureCreated()-built DB whose actual column layout predates
        // half of those migrations. Without these early ADD COLUMN
        // calls, subsequent safety nets that issue full-row SELECTs
        // (e.g. the EventFiles.ReleaseGroup backfill that loads every
        // file row including IndexerFlags) crash with "no such column"
        // and silently abort, leaving the schema partially broken.
        // The dedicated per-column safety nets later in this file still
        // run; they're now idempotent no-ops because the columns exist.
        EnsureCriticalColumns(db);

        // Reunite orphaned legacy-TSDB-id league rows with their hub-
        // short_id sibling. Pre-flip leagues kept their numeric ExternalId
        // (e.g. NBA = "4387") but never had their team rosters re-imported
        // under the new short_id-based identity, so users see the active
        // league's monitored teams filter out almost every historical
        // event. Runs once per install; subsequent boots find zero
        // candidates and exit instantly.
        MergeOrphanLegacyLeagues(db);

        // Collapse duplicate Team rows where the hub returned two canonical
        // teams for the same real-world team (TheSportsDB-sourced + ESPN-
        // sourced split because the hub resolver's team dedup_key inputs
        // diverged across sources). Sportarr's per-league team picker shows
        // a row per ExternalId, so users see "Atlanta Hawks" twice; the
        // monitored-team filter then drops events tied to whichever row
        // they didn't tick. The hub-side merge collapsed those at the
        // canonical level; this safety net brings sportarr's local mirror
        // into line by deduping locally too.
        PurgeDuplicateTeams(db);

        // Ensure MonitoredParts column exists in Leagues table (backwards compatibility fix)
        // This handles cases where migrations were applied but column wasn't created
        try
        {
            var checkColumnSql = "SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='MonitoredParts'";
            var columnExists = db.Database.SqlQueryRaw<int>(checkColumnSql).AsEnumerable().FirstOrDefault();

            if (columnExists == 0)
            {
                Console.WriteLine("[Sportarr] Leagues.MonitoredParts column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Leagues ADD COLUMN MonitoredParts TEXT");
                Console.WriteLine("[Sportarr] Leagues.MonitoredParts column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Leagues.MonitoredParts column: {ex.Message}");
        }

        // Ensure AlternateName column exists in Leagues table (added with
        // the league-alternate-names matcher fix). For legacy databases
        // created with EnsureCreated() the migration history was seeded
        // upfront so EF skips the AddColumn migration; without this
        // safety net the column never lands and every Leagues SELECT
        // throws "no such column: AlternateName".
        try
        {
            var checkLeagueAltSql = "SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='AlternateName'";
            var leagueAltExists = db.Database.SqlQueryRaw<int>(checkLeagueAltSql).AsEnumerable().FirstOrDefault();
            if (leagueAltExists == 0)
            {
                Console.WriteLine("[Sportarr] Leagues.AlternateName column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Leagues ADD COLUMN AlternateName TEXT");
                Console.WriteLine("[Sportarr] Leagues.AlternateName column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Leagues.AlternateName column: {ex.Message}");
        }

        // Ensure MetadataLastSyncedAt column exists in Leagues table.
        // The auto-sync pipeline reads this to decide whether to
        // re-pull league metadata from upstream; without the column
        // every event sync would throw "no such column" on legacy DBs
        // and event sync would be broken entirely.
        try
        {
            var checkLeagueMetaSyncSql = "SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='MetadataLastSyncedAt'";
            var leagueMetaSyncExists = db.Database.SqlQueryRaw<int>(checkLeagueMetaSyncSql).AsEnumerable().FirstOrDefault();
            if (leagueMetaSyncExists == 0)
            {
                Console.WriteLine("[Sportarr] Leagues.MetadataLastSyncedAt column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Leagues ADD COLUMN MetadataLastSyncedAt TEXT");
                Console.WriteLine("[Sportarr] Leagues.MetadataLastSyncedAt column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Leagues.MetadataLastSyncedAt column: {ex.Message}");
        }

        // Ensure MonitoredParts column exists in Events table (backwards compatibility fix)
        try
        {
            var checkEventColumnSql = "SELECT COUNT(*) FROM pragma_table_info('Events') WHERE name='MonitoredParts'";
            var eventColumnExists = db.Database.SqlQueryRaw<int>(checkEventColumnSql).AsEnumerable().FirstOrDefault();

            if (eventColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] Events.MonitoredParts column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Events ADD COLUMN MonitoredParts TEXT");
                Console.WriteLine("[Sportarr] Events.MonitoredParts column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Events.MonitoredParts column: {ex.Message}");
        }

        // Ensure FilePath column exists in Blocklist table (added when manual rejections
        // were routed through the existing Blocklist table instead of tombstoning
        // PendingImports). Disk-discovered rejections are keyed by file path; without
        // this column the new BlocklistService writes would fail on legacy DBs that
        // were created before the column was introduced.
        try
        {
            var checkBlocklistFilePathSql = "SELECT COUNT(*) FROM pragma_table_info('Blocklist') WHERE name='FilePath'";
            var blocklistFilePathExists = db.Database.SqlQueryRaw<int>(checkBlocklistFilePathSql).AsEnumerable().FirstOrDefault();

            if (blocklistFilePathExists == 0)
            {
                Console.WriteLine("[Sportarr] Blocklist.FilePath column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Blocklist ADD COLUMN FilePath TEXT");
                Console.WriteLine("[Sportarr] Blocklist.FilePath column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Blocklist.FilePath column: {ex.Message}");
        }

        // Events.ManuallyMonitored records that a person, not the sync,
        // monitored an event. The sync's out-of-filter cleanup reads it before
        // it removes anything, so a legacy database without the column would
        // lose hand-picked games.
        try
        {
            var checkManualMonitorSql = "SELECT COUNT(*) FROM pragma_table_info('Events') WHERE name='ManuallyMonitored'";
            var manualMonitorExists = db.Database.SqlQueryRaw<int>(checkManualMonitorSql).AsEnumerable().FirstOrDefault();
            if (manualMonitorExists == 0)
            {
                Console.WriteLine("[Sportarr] Events.ManuallyMonitored column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Events ADD COLUMN ManuallyMonitored INTEGER NOT NULL DEFAULT 0");
                // Same reason as the migration. Before this column there was
                // no record of who monitored an event, so every monitored one
                // counts as a person's choice.
                db.Database.ExecuteSqlRaw("UPDATE Events SET ManuallyMonitored = Monitored");
                Console.WriteLine("[Sportarr] Events.ManuallyMonitored column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Events.ManuallyMonitored column: {ex.Message}");
        }

        // Ensure the IPTV-org canonical-channel columns exist on
        // IptvChannels. Added when the iptv-org sync service started
        // assigning canonical "ESPN.us"-style ids to user channels;
        // every IPTV channel query EF runs projects these columns,
        // so legacy databases without them break the entire IPTV
        // sources page on first sync.
        try
        {
            var checkIptvOrgIdSql = "SELECT COUNT(*) FROM pragma_table_info('IptvChannels') WHERE name='IptvOrgId'";
            var iptvOrgIdExists = db.Database.SqlQueryRaw<int>(checkIptvOrgIdSql).AsEnumerable().FirstOrDefault();
            if (iptvOrgIdExists == 0)
            {
                Console.WriteLine("[Sportarr] IptvChannels.IptvOrgId column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE IptvChannels ADD COLUMN IptvOrgId TEXT");
                db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_IptvChannels_IptvOrgId ON IptvChannels(IptvOrgId)");
                Console.WriteLine("[Sportarr] IptvChannels.IptvOrgId column added successfully");
            }

            var checkTvgManualSql = "SELECT COUNT(*) FROM pragma_table_info('IptvChannels') WHERE name='TvgIdIsManual'";
            var tvgManualExists = db.Database.SqlQueryRaw<int>(checkTvgManualSql).AsEnumerable().FirstOrDefault();
            if (tvgManualExists == 0)
            {
                Console.WriteLine("[Sportarr] IptvChannels.TvgIdIsManual column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE IptvChannels ADD COLUMN TvgIdIsManual INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] IptvChannels.TvgIdIsManual column added successfully");
            }

            var checkIptvOrgConfSql = "SELECT COUNT(*) FROM pragma_table_info('IptvChannels') WHERE name='IptvOrgConfidence'";
            var iptvOrgConfExists = db.Database.SqlQueryRaw<int>(checkIptvOrgConfSql).AsEnumerable().FirstOrDefault();
            if (iptvOrgConfExists == 0)
            {
                Console.WriteLine("[Sportarr] IptvChannels.IptvOrgConfidence column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE IptvChannels ADD COLUMN IptvOrgConfidence INTEGER");
                Console.WriteLine("[Sportarr] IptvChannels.IptvOrgConfidence column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify IptvChannels iptv-org columns: {ex.Message}");
        }

        // Channel quality override and last measured quality. EF projects
        // these on every channel query, so a legacy database without them
        // breaks the IPTV pages. The AddChannelQualityOverride migration
        // adds the same five columns.
        try
        {
            var qualityCols = new[]
            {
                ("QualityScoreIsManual", "INTEGER NOT NULL DEFAULT 0"),
                ("MeasuredHeight", "INTEGER"),
                ("MeasuredFrameRate", "REAL"),
                ("MeasuredBitRate", "INTEGER"),
                ("MeasuredAt", "TEXT"),
            };
            foreach (var (col, type) in qualityCols)
            {
                var checkSql = $"SELECT COUNT(*) FROM pragma_table_info('IptvChannels') WHERE name='{col}'";
                var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
                if (exists == 0)
                {
                    Console.WriteLine($"[Sportarr] IptvChannels.{col} column missing - adding it now...");
                    db.Database.ExecuteSqlRaw($"ALTER TABLE IptvChannels ADD COLUMN {col} {type}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify IptvChannels quality columns: {ex.Message}");
        }

        // Ensure the per-league DVR padding overrides exist on
        // Leagues. Same rationale as above - EF projects these on
        // every league query so a legacy DB without them breaks the
        // league list, the auto-scheduler, and EventDvrService.
        try
        {
            var checkPrePadSql = "SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='DvrPrePadMinutes'";
            var prePadExists = db.Database.SqlQueryRaw<int>(checkPrePadSql).AsEnumerable().FirstOrDefault();
            if (prePadExists == 0)
            {
                Console.WriteLine("[Sportarr] Leagues.DvrPrePadMinutes column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Leagues ADD COLUMN DvrPrePadMinutes INTEGER");
                Console.WriteLine("[Sportarr] Leagues.DvrPrePadMinutes column added successfully");
            }

            var checkPostRollSql = "SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='DvrPostRollMinutes'";
            var postRollExists = db.Database.SqlQueryRaw<int>(checkPostRollSql).AsEnumerable().FirstOrDefault();
            if (postRollExists == 0)
            {
                Console.WriteLine("[Sportarr] Leagues.DvrPostRollMinutes column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Leagues ADD COLUMN DvrPostRollMinutes INTEGER");
                Console.WriteLine("[Sportarr] Leagues.DvrPostRollMinutes column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify League DVR padding columns: {ex.Message}");
        }

        // Ensure the per-league preferred-channel uniqueness index
        // exists on ChannelLeagueMappings. Filtered unique on
        // (LeagueId) WHERE IsPreferred = 1 - prevents two preferred
        // rows for the same league. Idempotent via IF NOT EXISTS.
        try
        {
            db.Database.ExecuteSqlRaw(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"UX_ChannelLeagueMappings_PreferredPerLeague\" " +
                "ON \"ChannelLeagueMappings\" (\"LeagueId\") WHERE \"IsPreferred\" = 1");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not create UX_ChannelLeagueMappings_PreferredPerLeague index: {ex.Message}");
        }

        // De-duplicate EventFiles that point at the same physical path, then enforce one
        // EventFile row per path. Renumber/rename races and the (now fixed) recycle-bin
        // re-pointing could leave two rows for the same file, or two events both claiming the
        // same race. Keep the lowest Id per path; the next disk scan reconciles HasFile flags.
        // Dedupe MUST run before the unique index is created or creation fails.
        try
        {
            var removed = db.Database.ExecuteSqlRaw(
                "DELETE FROM \"EventFiles\" WHERE \"Id\" NOT IN (" +
                "  SELECT MIN(\"Id\") FROM \"EventFiles\" " +
                "  WHERE \"FilePath\" IS NOT NULL AND \"FilePath\" != '' " +
                "  GROUP BY \"FilePath\"" +
                ") AND \"FilePath\" IS NOT NULL AND \"FilePath\" != ''");
            if (removed > 0)
            {
                Console.WriteLine($"[Sportarr] Removed {removed} duplicate EventFile row(s) sharing a file path");
            }

            db.Database.ExecuteSqlRaw(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"UX_EventFiles_FilePath\" " +
                "ON \"EventFiles\" (\"FilePath\") WHERE \"FilePath\" IS NOT NULL AND \"FilePath\" != ''");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not dedupe/enforce EventFiles.FilePath uniqueness: {ex.Message}");
        }

        // Phase 1 scored-mapping columns. Same legacy-DB safety-net pattern
        // — EF projects these in every channel-mapping query so a legacy
        // database without them crashes the IPTV settings page on load.
        try
        {
            var phase1Cols = new[]
            {
                ("Confidence", "INTEGER NOT NULL DEFAULT 0"),
                ("IsManual", "INTEGER NOT NULL DEFAULT 0"),
                ("MappingSignals", "TEXT"),
                ("LastAutoMapped", "TEXT"),
            };
            foreach (var (col, type) in phase1Cols)
            {
                var checkSql = $"SELECT COUNT(*) FROM pragma_table_info('ChannelLeagueMappings') WHERE name='{col}'";
                var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
                if (exists == 0)
                {
                    Console.WriteLine($"[Sportarr] ChannelLeagueMappings.{col} column missing - adding it now...");
                    db.Database.ExecuteSqlRaw($"ALTER TABLE ChannelLeagueMappings ADD COLUMN {col} {type}");
                }
            }
            db.Database.ExecuteSqlRaw(
                "CREATE INDEX IF NOT EXISTS IX_ChannelLeagueMappings_Confidence ON ChannelLeagueMappings(Confidence)");
            db.Database.ExecuteSqlRaw(
                "CREATE INDEX IF NOT EXISTS IX_ChannelLeagueMappings_IsManual ON ChannelLeagueMappings(IsManual)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify scored-mapping columns: {ex.Message}");
        }

        // Phase 3 DVR fallback + retry counter. Without these, the DVR
        // service's writes to FallbackChannelIds / AutoRetryCount crash
        // EF translation on a legacy DB.
        try
        {
            var dvrCols = new[]
            {
                ("FallbackChannelIds", "TEXT"),
                ("AutoRetryCount", "INTEGER NOT NULL DEFAULT 0"),
            };
            foreach (var (col, type) in dvrCols)
            {
                var checkSql = $"SELECT COUNT(*) FROM pragma_table_info('DvrRecordings') WHERE name='{col}'";
                var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
                if (exists == 0)
                {
                    Console.WriteLine($"[Sportarr] DvrRecordings.{col} column missing - adding it now...");
                    db.Database.ExecuteSqlRaw($"ALTER TABLE DvrRecordings ADD COLUMN {col} {type}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DVR fallback columns: {ex.Message}");
        }

        // Ensure RootFolderId column exists in Leagues table. Added so each
        // league can be bound to a specific root folder at add time, instead
        // of the importer reselecting one from the free-space heuristic on
        // every import (which scattered a single league's events across
        // multiple roots). Nullable so legacy leagues stay valid until the
        // user picks a root for them.
        try
        {
            var checkRootFolderIdSql = "SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='RootFolderId'";
            var rootFolderIdExists = db.Database.SqlQueryRaw<int>(checkRootFolderIdSql).AsEnumerable().FirstOrDefault();

            if (rootFolderIdExists == 0)
            {
                Console.WriteLine("[Sportarr] Leagues.RootFolderId column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Leagues ADD COLUMN RootFolderId INTEGER");
                db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_Leagues_RootFolderId ON Leagues(RootFolderId)");
                Console.WriteLine("[Sportarr] Leagues.RootFolderId column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Leagues.RootFolderId column: {ex.Message}");
        }

        // Backfill Events.BroadcastDate for legacy rows that were
        // synced via lookup/search/team-schedule/livescore code paths
        // before BroadcastDate was populated everywhere. Without a
        // BroadcastDate, EventQueryService falls back to the UTC
        // EventDate.Date, which produces a wrong-month query for
        // late-Eastern games whose UTC instant rolls over to the
        // next day (the user's NHL Ducks/Oilers Game 6 case:
        // 2am BST event was titled with 30.04 in the release file
        // but Sportarr queried 05 because EventDate is 2026-05-01Z).
        // Use UTC EventDate.Date as the backfill - the next normal
        // sync will replace it with the correct venue-local date if
        // the API supplies one. Idempotent.
        try
        {
            var rows = db.Database.ExecuteSqlRaw(
                "UPDATE Events SET BroadcastDate = date(EventDate) " +
                "WHERE BroadcastDate IS NULL AND EventDate IS NOT NULL");
            if (rows > 0)
            {
                Console.WriteLine($"[Sportarr] Backfilled BroadcastDate on {rows} legacy event row(s)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not backfill Events.BroadcastDate: {ex.Message}");
        }

        // Normalize Leagues.Sport casing. The upstream metadata API
        // is inconsistent on this column - some leagues ship as
        // "Motorsport" and a handful as "MotorSport", which renders
        // as two separate sport chips on the Add League page (the
        // filter dedups by string equality, not case-insensitively).
        // Canonicalize known case-variants once at startup so the
        // chip list stays single-entry without code paths having to
        // handle both shapes downstream. Idempotent - the COLLATE
        // NOCASE comparison only matches rows whose case differs
        // from the canonical form.
        try
        {
            var sportCanonicals = new[]
            {
                "Motorsport",
                "Soccer",
                "American Football",
                "Basketball",
                "Baseball",
                "Ice Hockey",
                "Fighting",
                "Rugby",
                "Cricket",
                "Tennis",
                "Golf",
            };
            foreach (var canonical in sportCanonicals)
            {
                var rowsAffected = db.Database.ExecuteSqlRaw(
                    $"UPDATE Leagues SET Sport = '{canonical}' WHERE Sport = '{canonical}' COLLATE NOCASE AND Sport != '{canonical}'");
                if (rowsAffected > 0)
                {
                    Console.WriteLine($"[Sportarr] Normalized {rowsAffected} Leagues.Sport row(s) to '{canonical}'");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not normalize Leagues.Sport casing: {ex.Message}");
        }

        // Heal the sport name for installs that added motorsport leagues
        // while the metadata API still labelled the sport "Racing". The hub
        // now ships TheSportsDB's "Motorsport" spelling (the canonical sport
        // was renamed Racing -> Motorsport); a fresh sync would update these
        // rows eventually, but rewriting them at startup makes the chip and
        // detail pages read "Motorsport" immediately instead of showing a
        // stale "Racing" until the next refresh. Runtime classification
        // already treats both spellings as motorsport (LeagueSportRules.
        // IsMotorsport), so this is purely a display/normalization pass.
        // Idempotent: the COLLATE NOCASE match only touches rows that differ.
        try
        {
            foreach (var table in new[] { "Leagues", "Events", "Teams" })
            {
                var rowsAffected = db.Database.ExecuteSqlRaw(
                    $"UPDATE {table} SET Sport = 'Motorsport' WHERE Sport = 'Racing' COLLATE NOCASE");
                if (rowsAffected > 0)
                {
                    Console.WriteLine($"[Sportarr] Renamed {rowsAffected} {table}.Sport row(s) from 'Racing' to 'Motorsport'");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not normalize Racing -> Motorsport sport name: {ex.Message}");
        }

        // Ensure the plain-RSS indexer columns exist on Indexers. Added so
        // the Generic Torrent RSS Feed indexer type can persist its
        // auto-detected parser config (size source, ezRSS format flag,
        // enclosure-URL preference, etc.) and an optional cookie. Eight
        // columns; we add them in one block per pragma_table_info pattern
        // so legacy EnsureCreated databases pick them up at the next start.
        try
        {
            var rssCols = new (string Name, string Type, string Default)[]
            {
                ("Cookie",                          "TEXT",    ""),
                ("RssAllowZeroSize",                "INTEGER", "0"),
                ("RssUseEzrssFormat",               "INTEGER", "0"),
                ("RssUseEnclosureUrl",              "INTEGER", "1"),
                ("RssUseEnclosureLength",           "INTEGER", "1"),
                ("RssParseSizeInDescription",       "INTEGER", "0"),
                ("RssParseSeedersInDescription",    "INTEGER", "0"),
                ("RssSizeElementName",              "TEXT",    ""),
            };
            foreach (var col in rssCols)
            {
                var checkSql = $"SELECT COUNT(*) FROM pragma_table_info('Indexers') WHERE name='{col.Name}'";
                var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
                if (exists == 0)
                {
                    var defaultClause = col.Type == "TEXT" ? "" : $" NOT NULL DEFAULT {col.Default}";
                    Console.WriteLine($"[Sportarr] Indexers.{col.Name} column missing - adding it now...");
                    db.Database.ExecuteSqlRaw($"ALTER TABLE Indexers ADD COLUMN {col.Name} {col.Type}{defaultClause}");
                    Console.WriteLine($"[Sportarr] Indexers.{col.Name} column added successfully");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Indexers RSS columns: {ex.Message}");
        }

        // FailDownloads policy on Indexers (per-indexer JSON list of int
        // enum values) and the matching UserRejectedExtensions free-form
        // list on MediaManagementSettings. Both default to "no opinion" —
        // FailDownloads = "[]" means warn-only behavior, and a null
        // UserRejectedExtensions means the UserDefinedExtensions
        // category is effectively unused even when checked on an indexer.
        try
        {
            var checkFailDownloads = "SELECT COUNT(*) FROM pragma_table_info('Indexers') WHERE name='FailDownloads'";
            if (db.Database.SqlQueryRaw<int>(checkFailDownloads).AsEnumerable().FirstOrDefault() == 0)
            {
                Console.WriteLine("[Sportarr] Indexers.FailDownloads column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE Indexers ADD COLUMN FailDownloads TEXT NOT NULL DEFAULT '[]'");
                Console.WriteLine("[Sportarr] Indexers.FailDownloads column added successfully");
            }

            var checkUserRejected = "SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='UserRejectedExtensions'";
            if (db.Database.SqlQueryRaw<int>(checkUserRejected).AsEnumerable().FirstOrDefault() == 0)
            {
                Console.WriteLine("[Sportarr] MediaManagementSettings.UserRejectedExtensions column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE MediaManagementSettings ADD COLUMN UserRejectedExtensions TEXT");
                Console.WriteLine("[Sportarr] MediaManagementSettings.UserRejectedExtensions column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify FailDownloads columns: {ex.Message}");
        }

        // The legacy persisted live-state columns on RootFolders
        // (Accessible / FreeSpace / TotalSpace / LastChecked) are now
        // [NotMapped] live-only fields. The drop is owned by the
        // DropPersistedRootFolderState migration alone — it runs once on the
        // upgrade boot that introduces it. A previous safety-net here also
        // dropped the columns on every subsequent boot if it found them, but
        // that turned out to cause more harm than good: when a user landed
        // briefly on an older binary (Docker tag cache, partial Windows
        // installer rollover, etc.), the safety net had already dropped the
        // column on a prior boot, and the older binary's EF model still
        // mapped Accessible to a real column — every GET /api/rootfolder
        // crashed with "no such column: r.Accessible".
        //
        // Letting legacy columns sit in the schema costs nothing — the model
        // has [NotMapped] so EF ignores them on read/write — and means a
        // stale binary that still references them keeps working. A drop is
        // a one-shot migration, never a recurring startup chore.

        // Ensure RootFolders has the per-root default columns. Added so a
        // user can pin a Quality Profile and a Download Client category to
        // each root (e.g. fast SSD with 2160p profile + "live" category;
        // archive HDD with 1080p profile + "archive" category). Both
        // nullable: empty means "use global default", so existing setups
        // continue to work unchanged.
        try
        {
            var checkDefaultProfileSql = "SELECT COUNT(*) FROM pragma_table_info('RootFolders') WHERE name='DefaultQualityProfileId'";
            var defaultProfileExists = db.Database.SqlQueryRaw<int>(checkDefaultProfileSql).AsEnumerable().FirstOrDefault();

            if (defaultProfileExists == 0)
            {
                Console.WriteLine("[Sportarr] RootFolders.DefaultQualityProfileId column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE RootFolders ADD COLUMN DefaultQualityProfileId INTEGER");
                Console.WriteLine("[Sportarr] RootFolders.DefaultQualityProfileId column added successfully");
            }

            var checkDefaultCategorySql = "SELECT COUNT(*) FROM pragma_table_info('RootFolders') WHERE name='DefaultDownloadClientCategory'";
            var defaultCategoryExists = db.Database.SqlQueryRaw<int>(checkDefaultCategorySql).AsEnumerable().FirstOrDefault();

            if (defaultCategoryExists == 0)
            {
                Console.WriteLine("[Sportarr] RootFolders.DefaultDownloadClientCategory column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE RootFolders ADD COLUMN DefaultDownloadClientCategory TEXT");
                Console.WriteLine("[Sportarr] RootFolders.DefaultDownloadClientCategory column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify RootFolders default columns: {ex.Message}");
        }

        // Ensure DisableSslCertificateValidation column exists in DownloadClients table (backwards compatibility fix)
        try
        {
            var checkSslColumnSql = "SELECT COUNT(*) FROM pragma_table_info('DownloadClients') WHERE name='DisableSslCertificateValidation'";
            var sslColumnExists = db.Database.SqlQueryRaw<int>(checkSslColumnSql).AsEnumerable().FirstOrDefault();

            if (sslColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadClients.DisableSslCertificateValidation column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadClients ADD COLUMN DisableSslCertificateValidation INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] DownloadClients.DisableSslCertificateValidation column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DownloadClients.DisableSslCertificateValidation column: {ex.Message}");
        }

        // Ensure SequentialDownload and FirstAndLastFirst columns exist in DownloadClients table (debrid service support)
        try
        {
            var checkSeqColumnSql = "SELECT COUNT(*) FROM pragma_table_info('DownloadClients') WHERE name='SequentialDownload'";
            var seqColumnExists = db.Database.SqlQueryRaw<int>(checkSeqColumnSql).AsEnumerable().FirstOrDefault();

            if (seqColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadClients.SequentialDownload column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadClients ADD COLUMN SequentialDownload INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] DownloadClients.SequentialDownload column added successfully");
            }

            var checkFirstLastColumnSql = "SELECT COUNT(*) FROM pragma_table_info('DownloadClients') WHERE name='FirstAndLastFirst'";
            var firstLastColumnExists = db.Database.SqlQueryRaw<int>(checkFirstLastColumnSql).AsEnumerable().FirstOrDefault();

            if (firstLastColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadClients.FirstAndLastFirst column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadClients ADD COLUMN FirstAndLastFirst INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] DownloadClients.FirstAndLastFirst column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DownloadClients sequential download columns: {ex.Message}");
        }

        // Ensure Directory column exists in DownloadClients table (download directory override feature)
        try
        {
            var checkDirColumnSql = "SELECT COUNT(*) FROM pragma_table_info('DownloadClients') WHERE name='Directory'";
            var dirColumnExists = db.Database.SqlQueryRaw<int>(checkDirColumnSql).AsEnumerable().FirstOrDefault();

            if (dirColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadClients.Directory column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadClients ADD COLUMN Directory TEXT NULL");
                Console.WriteLine("[Sportarr] DownloadClients.Directory column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DownloadClients.Directory column: {ex.Message}");
        }

        // Ensure ImportRetryCount column exists in DownloadQueue table (backwards compatibility fix)
        // This column was added but EF Core migrations may not have run properly on some databases
        try
        {
            var checkImportRetryColumnSql = "SELECT COUNT(*) FROM pragma_table_info('DownloadQueue') WHERE name='ImportRetryCount'";
            var importRetryColumnExists = db.Database.SqlQueryRaw<int>(checkImportRetryColumnSql).AsEnumerable().FirstOrDefault();

            if (importRetryColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadQueue.ImportRetryCount column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadQueue ADD COLUMN ImportRetryCount INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] DownloadQueue.ImportRetryCount column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DownloadQueue.ImportRetryCount column: {ex.Message}");
        }

        // Ensure IndexerId column exists in DownloadQueue table (backwards compatibility fix)
        // This column was added for seed config lookup but may be missing on older databases
        try
        {
            var checkIndexerIdColumnSql = "SELECT COUNT(*) FROM pragma_table_info('DownloadQueue') WHERE name='IndexerId'";
            var indexerIdColumnExists = db.Database.SqlQueryRaw<int>(checkIndexerIdColumnSql).AsEnumerable().FirstOrDefault();

            if (indexerIdColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadQueue.IndexerId column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadQueue ADD COLUMN IndexerId INTEGER NULL");
                Console.WriteLine("[Sportarr] DownloadQueue.IndexerId column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DownloadQueue.IndexerId column: {ex.Message}");
        }

        // Ensure GrabCategory column exists in DownloadQueue table (backwards compatibility fix)
        // This column was added so download-client status polling compares against the
        // category actually used at grab time, not just the client's current default
        try
        {
            var checkGrabCategoryColumnSql = "SELECT COUNT(*) FROM pragma_table_info('DownloadQueue') WHERE name='GrabCategory'";
            var grabCategoryColumnExists = db.Database.SqlQueryRaw<int>(checkGrabCategoryColumnSql).AsEnumerable().FirstOrDefault();

            if (grabCategoryColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadQueue.GrabCategory column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadQueue ADD COLUMN GrabCategory TEXT NULL");
                Console.WriteLine("[Sportarr] DownloadQueue.GrabCategory column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DownloadQueue.GrabCategory column: {ex.Message}");
        }

        // Remove deprecated UseSymlinks column from MediaManagementSettings if it exists
        // (Decypharr handles symlinks itself, Sportarr doesn't need this setting)
        try
        {
            var checkSymlinkColumnSql = "SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='UseSymlinks'";
            var symlinkColumnExists = db.Database.SqlQueryRaw<int>(checkSymlinkColumnSql).AsEnumerable().FirstOrDefault();

            if (symlinkColumnExists > 0)
            {
                Console.WriteLine("[Sportarr] Removing deprecated UseSymlinks column from MediaManagementSettings...");
                // SQLite doesn't support DROP COLUMN directly before 3.35.0, so we need to recreate the table
                // However, EF Core will simply ignore the extra column, so we can leave it for now
                // The column won't be used and will be cleaned up on next migration
                Console.WriteLine("[Sportarr] UseSymlinks column will be ignored (deprecated setting removed)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not check for deprecated UseSymlinks column: {ex.Message}");
        }

        // Ensure EventFiles table exists (backwards compatibility fix for file tracking)
        // This handles cases where migration history was seeded before EventFiles migration existed
        try
        {
            var checkTableSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='EventFiles'";
            var tableExists = db.Database.SqlQueryRaw<int>(checkTableSql).AsEnumerable().FirstOrDefault();

            if (tableExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFiles table missing - creating it now...");

                // Create EventFiles table with all columns and indexes
                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""EventFiles"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""EventId"" INTEGER NOT NULL,
                        ""FilePath"" TEXT NOT NULL,
                        ""Size"" INTEGER NOT NULL,
                        ""Quality"" TEXT NULL,
                        ""PartName"" TEXT NULL,
                        ""PartNumber"" INTEGER NULL,
                        ""Added"" TEXT NOT NULL,
                        ""LastVerified"" TEXT NULL,
                        ""Exists"" INTEGER NOT NULL DEFAULT 1,
                        CONSTRAINT ""FK_EventFiles_Events_EventId"" FOREIGN KEY (""EventId"") REFERENCES ""Events"" (""Id"") ON DELETE CASCADE
                    )");

                // Create indexes
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_EventFiles_EventId"" ON ""EventFiles"" (""EventId"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_EventFiles_PartNumber"" ON ""EventFiles"" (""PartNumber"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_EventFiles_Exists"" ON ""EventFiles"" (""Exists"")");

                Console.WriteLine("[Sportarr] EventFiles table created successfully");
                Console.WriteLine("[Sportarr] File tracking is now enabled for all sports");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFiles table: {ex.Message}");
        }

        // Ensure EventFileHistory table exists (per-event timeline: file removals).
        // Recent schema changes are applied here rather than via EF migrations.
        try
        {
            var checkTableSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='EventFileHistory'";
            var tableExists = db.Database.SqlQueryRaw<int>(checkTableSql).AsEnumerable().FirstOrDefault();

            if (tableExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFileHistory table missing - creating it now...");
                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""EventFileHistory"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""EventId"" INTEGER NULL,
                        ""Type"" INTEGER NOT NULL,
                        ""SourceTitle"" TEXT NULL,
                        ""Quality"" TEXT NULL,
                        ""Reason"" TEXT NULL,
                        ""Part"" TEXT NULL,
                        ""Date"" TEXT NOT NULL,
                        CONSTRAINT ""FK_EventFileHistory_Events_EventId"" FOREIGN KEY (""EventId"") REFERENCES ""Events"" (""Id"") ON DELETE SET NULL
                    )");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_EventFileHistory_EventId"" ON ""EventFileHistory"" (""EventId"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_EventFileHistory_Date"" ON ""EventFileHistory"" (""Date"")");
                Console.WriteLine("[Sportarr] EventFileHistory table created successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFileHistory table: {ex.Message}");
        }

        // Ensure RestoreReports table exists. Its migration carries no
        // designer file, so EF never discovered it and never created the
        // table on SQLite. Every restore therefore ended in an error while
        // writing its report row, although the restore itself had worked.
        // The Postgres baseline builds the table from the model and was
        // never affected.
        try
        {
            var restoreReportsExists = db.Database
                .SqlQueryRaw<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='RestoreReports'")
                .AsEnumerable().FirstOrDefault();

            if (restoreReportsExists == 0)
            {
                Console.WriteLine("[Sportarr] RestoreReports table missing - creating it now...");
                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""RestoreReports"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""BackupFileName"" TEXT NOT NULL,
                        ""StartedAt"" TEXT NOT NULL,
                        ""CompletedAt"" TEXT NULL,
                        ""TotalEventFiles"" INTEGER NOT NULL DEFAULT 0,
                        ""FilesFound"" INTEGER NOT NULL DEFAULT 0,
                        ""FilesMissing"" INTEGER NOT NULL DEFAULT 0,
                        ""FilesSkippedUnreachableRoot"" INTEGER NOT NULL DEFAULT 0,
                        ""ManifestJson"" TEXT NULL,
                        ""PathRemapsJson"" TEXT NULL,
                        ""Notes"" TEXT NULL,
                        ""SourceHost"" TEXT NULL,
                        ""SourceSportarrVersion"" TEXT NULL,
                        ""Status"" TEXT NOT NULL DEFAULT 'pending'
                    )");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_RestoreReports_StartedAt"" ON ""RestoreReports"" (""StartedAt"")");
                Console.WriteLine("[Sportarr] RestoreReports table created successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify RestoreReports table: {ex.Message}");
        }

        // Ensure PendingImports table exists (for external download detection feature)
        try
        {
            var checkTableSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PendingImports'";
            var tableExists = db.Database.SqlQueryRaw<int>(checkTableSql).AsEnumerable().FirstOrDefault();

            if (tableExists == 0)
            {
                Console.WriteLine("[Sportarr] PendingImports table missing - creating it now...");

                // Create PendingImports table with all columns
                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""PendingImports"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""DownloadClientId"" INTEGER NULL,
                        ""DownloadId"" TEXT NOT NULL,
                        ""Title"" TEXT NOT NULL,
                        ""FilePath"" TEXT NOT NULL,
                        ""Size"" INTEGER NOT NULL DEFAULT 0,
                        ""Quality"" TEXT NULL,
                        ""QualityScore"" INTEGER NOT NULL DEFAULT 0,
                        ""Status"" INTEGER NOT NULL DEFAULT 0,
                        ""ErrorMessage"" TEXT NULL,
                        ""SuggestedEventId"" INTEGER NULL,
                        ""SuggestedPart"" TEXT NULL,
                        ""SuggestionConfidence"" INTEGER NOT NULL DEFAULT 0,
                        ""Detected"" TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        ""ResolvedAt"" TEXT NULL,
                        ""Protocol"" TEXT NULL,
                        ""TorrentInfoHash"" TEXT NULL,
                        CONSTRAINT ""FK_PendingImports_DownloadClients_DownloadClientId"" FOREIGN KEY (""DownloadClientId"") REFERENCES ""DownloadClients"" (""Id"") ON DELETE SET NULL,
                        CONSTRAINT ""FK_PendingImports_Events_SuggestedEventId"" FOREIGN KEY (""SuggestedEventId"") REFERENCES ""Events"" (""Id"") ON DELETE SET NULL
                    )");

                // Create indexes
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingImports_DownloadClientId"" ON ""PendingImports"" (""DownloadClientId"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingImports_SuggestedEventId"" ON ""PendingImports"" (""SuggestedEventId"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingImports_Status"" ON ""PendingImports"" (""Status"")");

                Console.WriteLine("[Sportarr] PendingImports table created successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify PendingImports table: {ex.Message}");
        }

        // Ensure PendingImports has IsPack, FileCount, MatchedEventsCount columns (added for pack import support)
        try
        {
            var checkTableSql2 = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PendingImports'";
            var table2Exists = db.Database.SqlQueryRaw<int>(checkTableSql2).AsEnumerable().FirstOrDefault();

            if (table2Exists > 0)
            {
                var checkIsPack = "SELECT COUNT(*) FROM pragma_table_info('PendingImports') WHERE name='IsPack'";
                var isPackExists = db.Database.SqlQueryRaw<int>(checkIsPack).AsEnumerable().FirstOrDefault();

                if (isPackExists == 0)
                {
                    Console.WriteLine("[Sportarr] Adding IsPack/FileCount/MatchedEventsCount columns to PendingImports...");
                    db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PendingImports"" ADD COLUMN ""IsPack"" INTEGER NOT NULL DEFAULT 0");
                    db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PendingImports"" ADD COLUMN ""FileCount"" INTEGER NOT NULL DEFAULT 0");
                    db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PendingImports"" ADD COLUMN ""MatchedEventsCount"" INTEGER NOT NULL DEFAULT 0");
                    Console.WriteLine("[Sportarr] PendingImports columns added successfully");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not add PendingImports columns: {ex.Message}");
        }

        // Ensure PendingImports.DownloadClientId is nullable (for disk-discovered files with no download client)
        // SQLite doesn't support ALTER COLUMN, so we rebuild the table if needed
        try
        {
            var checkNullableSql = "SELECT COUNT(*) FROM pragma_table_info('PendingImports') WHERE name='DownloadClientId' AND \"notnull\" = 1";
            var isNotNull = db.Database.SqlQueryRaw<int>(checkNullableSql).AsEnumerable().FirstOrDefault();

            if (isNotNull > 0) // Column is NOT NULL, needs to be nullable
            {
                Console.WriteLine("[Sportarr] Rebuilding PendingImports table to make DownloadClientId nullable...");

                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""PendingImports_new"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""DownloadClientId"" INTEGER NULL,
                        ""DownloadId"" TEXT NOT NULL,
                        ""Title"" TEXT NOT NULL,
                        ""FilePath"" TEXT NOT NULL,
                        ""Size"" INTEGER NOT NULL DEFAULT 0,
                        ""Quality"" TEXT NULL,
                        ""QualityScore"" INTEGER NOT NULL DEFAULT 0,
                        ""Status"" INTEGER NOT NULL DEFAULT 0,
                        ""ErrorMessage"" TEXT NULL,
                        ""SuggestedEventId"" INTEGER NULL,
                        ""SuggestedPart"" TEXT NULL,
                        ""SuggestionConfidence"" INTEGER NOT NULL DEFAULT 0,
                        ""Detected"" TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        ""ResolvedAt"" TEXT NULL,
                        ""Protocol"" TEXT NULL,
                        ""TorrentInfoHash"" TEXT NULL,
                        ""IsPack"" INTEGER NOT NULL DEFAULT 0,
                        ""FileCount"" INTEGER NOT NULL DEFAULT 0,
                        ""MatchedEventsCount"" INTEGER NOT NULL DEFAULT 0,
                        CONSTRAINT ""FK_PendingImports_DownloadClients_DownloadClientId"" FOREIGN KEY (""DownloadClientId"") REFERENCES ""DownloadClients"" (""Id"") ON DELETE SET NULL,
                        CONSTRAINT ""FK_PendingImports_Events_SuggestedEventId"" FOREIGN KEY (""SuggestedEventId"") REFERENCES ""Events"" (""Id"") ON DELETE SET NULL
                    )");

                db.Database.ExecuteSqlRaw(@"
                    INSERT INTO ""PendingImports_new"" (""Id"", ""DownloadClientId"", ""DownloadId"", ""Title"", ""FilePath"", ""Size"", ""Quality"", ""QualityScore"", ""Status"", ""ErrorMessage"", ""SuggestedEventId"", ""SuggestedPart"", ""SuggestionConfidence"", ""Detected"", ""ResolvedAt"", ""Protocol"", ""TorrentInfoHash"", ""IsPack"", ""FileCount"", ""MatchedEventsCount"")
                    SELECT ""Id"", CASE WHEN ""DownloadClientId"" = 0 THEN NULL ELSE ""DownloadClientId"" END, ""DownloadId"", ""Title"", ""FilePath"", ""Size"", ""Quality"", ""QualityScore"", ""Status"", ""ErrorMessage"", ""SuggestedEventId"", ""SuggestedPart"", ""SuggestionConfidence"", ""Detected"", ""ResolvedAt"", ""Protocol"", ""TorrentInfoHash"", ""IsPack"", ""FileCount"", ""MatchedEventsCount""
                    FROM ""PendingImports""");

                db.Database.ExecuteSqlRaw(@"DROP TABLE ""PendingImports""");
                db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PendingImports_new"" RENAME TO ""PendingImports""");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingImports_DownloadClientId"" ON ""PendingImports"" (""DownloadClientId"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingImports_SuggestedEventId"" ON ""PendingImports"" (""SuggestedEventId"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingImports_Status"" ON ""PendingImports"" (""Status"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingImports_DownloadId"" ON ""PendingImports"" (""DownloadId"")");

                Console.WriteLine("[Sportarr] PendingImports table rebuilt successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify PendingImports.DownloadClientId nullability: {ex.Message}");
        }

        // Ensure EnableMultiPartEpisodes column exists in MediaManagementSettings (backwards compatibility fix)
        // This handles cases where migration history was seeded before the column was added
        try
        {
            var checkColumnSql = "SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='EnableMultiPartEpisodes'";
            var columnExists = db.Database.SqlQueryRaw<int>(checkColumnSql).AsEnumerable().FirstOrDefault();

            if (columnExists == 0)
            {
                Console.WriteLine("[Sportarr] EnableMultiPartEpisodes column missing - adding it now...");
                db.Database.ExecuteSqlRaw(@"ALTER TABLE ""MediaManagementSettings"" ADD COLUMN ""EnableMultiPartEpisodes"" INTEGER NOT NULL DEFAULT 1");
                Console.WriteLine("[Sportarr] EnableMultiPartEpisodes column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EnableMultiPartEpisodes column: {ex.Message}");
        }

        // Drop the legacy MediaManagementSettings.RootFolders JSON column.
        // Root folders now live solely in the RootFolders table (the source of
        // truth the UI writes to). The JSON copy was a denormalized cache that
        // only synced as a side effect of an import, so it went stale right
        // after a folder was added and produced false "No root folders
        // configured" errors. Requires SQLite 3.35+ (DROP COLUMN); the bundled
        // Microsoft.Data.Sqlite engine satisfies that.
        try
        {
            var checkRootFoldersCol = "SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='RootFolders'";
            var rootFoldersColExists = db.Database.SqlQueryRaw<int>(checkRootFoldersCol).AsEnumerable().FirstOrDefault();

            if (rootFoldersColExists > 0)
            {
                Console.WriteLine("[Sportarr] Removing legacy MediaManagementSettings.RootFolders column (root folders now live in the RootFolders table)...");
                db.Database.ExecuteSqlRaw(@"ALTER TABLE ""MediaManagementSettings"" DROP COLUMN ""RootFolders""");
                Console.WriteLine("[Sportarr] MediaManagementSettings.RootFolders column removed");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not remove legacy MediaManagementSettings.RootFolders column: {ex.Message}");
        }

        // Ensure Events.BroadcastDate column exists.
        // The seeding code above marks every migration in the assembly as
        // applied for legacy EnsureCreated() databases - including newer
        // migrations whose columns don't actually exist yet. This safety net
        // catches that case by checking the column directly.
        try
        {
            var checkSql = "SELECT COUNT(*) FROM pragma_table_info('Events') WHERE name='BroadcastDate'";
            var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
            if (exists == 0)
            {
                Console.WriteLine("[Sportarr] Events.BroadcastDate column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE \"Events\" ADD COLUMN \"BroadcastDate\" TEXT NULL");
                Console.WriteLine("[Sportarr] Events.BroadcastDate column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Events.BroadcastDate column: {ex.Message}");
        }

        // Ensure AppSettings.IndexerMinimumAgeMinutes column exists.
        // Same EnsureCreated() seeding edge case as above.
        try
        {
            var checkSql = "SELECT COUNT(*) FROM pragma_table_info('AppSettings') WHERE name='IndexerMinimumAgeMinutes'";
            var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
            if (exists == 0)
            {
                Console.WriteLine("[Sportarr] AppSettings.IndexerMinimumAgeMinutes column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE \"AppSettings\" ADD COLUMN \"IndexerMinimumAgeMinutes\" INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] AppSettings.IndexerMinimumAgeMinutes column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify AppSettings.IndexerMinimumAgeMinutes column: {ex.Message}");
        }

        // Ensure MonitorFinals / MonitorPlayoffs columns exist in Leagues
        // (special-event monitoring: finals and playoff rounds opt-in past
        // the team filter).
        // SpecialEventsMonitorType joins them: 0 is All, which is the reach
        // those toggles had before the setting existed, so an install coming
        // through this path keeps doing what it was doing.
        foreach (var specialCol in new[] { "MonitorFinals", "MonitorPlayoffs", "MonitorPreseason", "KeepAllEvents", "SpecialEventsMonitorType" })
        {
            try
            {
                var checkSpecialSql = $"SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='{specialCol}'";
                var specialExists = db.Database.SqlQueryRaw<int>(checkSpecialSql).AsEnumerable().FirstOrDefault();
                if (specialExists == 0)
                {
                    Console.WriteLine($"[Sportarr] Leagues.{specialCol} column missing - adding it now...");
                    db.Database.ExecuteSqlRaw($"ALTER TABLE \"Leagues\" ADD COLUMN \"{specialCol}\" INTEGER NOT NULL DEFAULT 0");
                    Console.WriteLine($"[Sportarr] Leagues.{specialCol} column added successfully");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sportarr] Warning: Could not verify Leagues.{specialCol} column: {ex.Message}");
            }
        }

        if (specialEventTeamModesPending)
        {
            try
            {
                BackfillSpecialEventTeamModes(db);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sportarr] Warning: Could not carry special event toggles over to team modes: {ex.Message}");
            }
        }

        foreach (var (modeColumn, oldColumn) in new[]
        {
            ("FinalTeamMode", "MonitorFinals"),
            ("PlayoffTeamMode", "MonitorPlayoffs"),
            ("PreseasonTeamMode", "MonitorPreseason")
        })
        {
            try
            {
                var exists = db.Database.SqlQueryRaw<int>(
                    $"SELECT COUNT(*) FROM pragma_table_info('Leagues') WHERE name='{modeColumn}'")
                    .AsEnumerable().FirstOrDefault();
                if (exists != 0) continue;
                db.Database.ExecuteSqlRaw($"ALTER TABLE \"Leagues\" ADD COLUMN \"{modeColumn}\" INTEGER NOT NULL DEFAULT 0");
                db.Database.ExecuteSqlRaw($"UPDATE \"Leagues\" SET \"{modeColumn}\" = 2 WHERE \"{oldColumn}\" = 1");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sportarr] Warning: Could not verify Leagues.{modeColumn} column: {ex.Message}");
            }
        }

        // Ensure HubChangesCursor column exists in AppSettings (hub changes
        // feed poller). Stores the last consumed feed sequence so polling
        // resumes across restarts.
        try
        {
            var checkHubCursorSql = "SELECT COUNT(*) FROM pragma_table_info('AppSettings') WHERE name='HubChangesCursor'";
            var hubCursorExists = db.Database.SqlQueryRaw<int>(checkHubCursorSql).AsEnumerable().FirstOrDefault();
            if (hubCursorExists == 0)
            {
                Console.WriteLine("[Sportarr] AppSettings.HubChangesCursor column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE \"AppSettings\" ADD COLUMN \"HubChangesCursor\" INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] AppSettings.HubChangesCursor column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify AppSettings.HubChangesCursor column: {ex.Message}");
        }

        // Ensure EnableEventRetention / EventRetentionDays columns exist in
        // MediaManagementSettings (auto-unmonitor + delete old events).
        foreach (var (retentionCol, retentionType, retentionDefault) in new[]
        {
            ("EnableEventRetention", "INTEGER", "0"),
            ("EventRetentionDays", "INTEGER", "30"),
        })
        {
            try
            {
                var checkRetentionSql = $"SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='{retentionCol}'";
                var retentionColExists = db.Database.SqlQueryRaw<int>(checkRetentionSql).AsEnumerable().FirstOrDefault();
                if (retentionColExists == 0)
                {
                    Console.WriteLine($"[Sportarr] MediaManagementSettings.{retentionCol} column missing - adding it now...");
                    db.Database.ExecuteSqlRaw($"ALTER TABLE \"MediaManagementSettings\" ADD COLUMN \"{retentionCol}\" {retentionType} NOT NULL DEFAULT {retentionDefault}");
                    Console.WriteLine($"[Sportarr] MediaManagementSettings.{retentionCol} column added successfully");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sportarr] Warning: Could not verify MediaManagementSettings.{retentionCol} column: {ex.Message}");
            }
        }

        // Ensure PendingReleases table exists (delay-profile feature).
        // Required by RssSyncService and PendingReleaseReaperService - without
        // this table both services would crash on first run for legacy DBs.
        try
        {
            var checkTableSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PendingReleases'";
            var tableExists = db.Database.SqlQueryRaw<int>(checkTableSql).AsEnumerable().FirstOrDefault();

            if (tableExists == 0)
            {
                Console.WriteLine("[Sportarr] PendingReleases table missing - creating it now...");

                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""PendingReleases"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""EventId"" INTEGER NOT NULL,
                        ""Title"" TEXT NOT NULL,
                        ""Guid"" TEXT NOT NULL,
                        ""DownloadUrl"" TEXT NOT NULL,
                        ""InfoUrl"" TEXT NULL,
                        ""Indexer"" TEXT NOT NULL,
                        ""IndexerId"" INTEGER NULL,
                        ""TorrentInfoHash"" TEXT NULL,
                        ""Protocol"" TEXT NOT NULL,
                        ""Size"" INTEGER NOT NULL,
                        ""Quality"" TEXT NULL,
                        ""Source"" TEXT NULL,
                        ""Codec"" TEXT NULL,
                        ""Language"" TEXT NULL,
                        ""ReleaseGroup"" TEXT NULL,
                        ""QualityScore"" INTEGER NOT NULL,
                        ""CustomFormatScore"" INTEGER NOT NULL,
                        ""Score"" INTEGER NOT NULL,
                        ""MatchScore"" INTEGER NOT NULL,
                        ""Part"" TEXT NULL,
                        ""Seeders"" INTEGER NULL,
                        ""Leechers"" INTEGER NULL,
                        ""PublishDate"" TEXT NOT NULL,
                        ""AddedToPendingAt"" TEXT NOT NULL,
                        ""ReleasableAt"" TEXT NOT NULL,
                        ""Reason"" TEXT NOT NULL,
                        ""Status"" INTEGER NOT NULL,
                        CONSTRAINT ""FK_PendingReleases_Events_EventId"" FOREIGN KEY (""EventId"") REFERENCES ""Events"" (""Id"") ON DELETE CASCADE
                    )");

                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingReleases_EventId"" ON ""PendingReleases"" (""EventId"")");
                db.Database.ExecuteSqlRaw(@"CREATE INDEX ""IX_PendingReleases_Status_ReleasableAt"" ON ""PendingReleases"" (""Status"", ""ReleasableAt"")");

                Console.WriteLine("[Sportarr] PendingReleases table created successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify PendingReleases table: {ex.Message}");
        }

        EnsureColumn(db, "PendingReleases", "IsPack", "INTEGER NULL");

        // Ensure SeasonPosters table exists (per-season poster artwork).
        // Populated by LeagueEventSyncService from TheSportsDB's season art
        // archive and read by the metadata agent endpoints.
        try
        {
            var checkSeasonPostersSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SeasonPosters'";
            var seasonPostersExists = db.Database.SqlQueryRaw<int>(checkSeasonPostersSql).AsEnumerable().FirstOrDefault();

            if (seasonPostersExists == 0)
            {
                Console.WriteLine("[Sportarr] SeasonPosters table missing - creating it now...");

                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""SeasonPosters"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""LeagueId"" INTEGER NOT NULL,
                        ""Season"" TEXT NOT NULL,
                        ""PosterUrl"" TEXT NOT NULL,
                        ""LastSyncedAt"" TEXT NOT NULL,
                        CONSTRAINT ""FK_SeasonPosters_Leagues_LeagueId"" FOREIGN KEY (""LeagueId"") REFERENCES ""Leagues"" (""Id"") ON DELETE CASCADE
                    )");

                db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX ""IX_SeasonPosters_LeagueId_Season"" ON ""SeasonPosters"" (""LeagueId"", ""Season"")");

                Console.WriteLine("[Sportarr] SeasonPosters table created successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify SeasonPosters table: {ex.Message}");
        }

        // Ensure FollowedAthletes table exists (per-user athlete follows,
        // resolved to a TSDB team for event discovery). Same shape as the
        // SeasonPosters/ChannelTeamMappings safety nets above - a legacy
        // EnsureCreated()-era SQLite install that goes through the migration
        // seed-catch-up path would otherwise mark AddFollowedAthletes as
        // "applied" with the table never actually created.
        try
        {
            var checkFollowedAthletesSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='FollowedAthletes'";
            var followedAthletesExists = db.Database.SqlQueryRaw<int>(checkFollowedAthletesSql).AsEnumerable().FirstOrDefault();

            if (followedAthletesExists == 0)
            {
                Console.WriteLine("[Sportarr] FollowedAthletes table missing - creating it now...");

                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""FollowedAthletes"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""ExternalId"" TEXT NOT NULL,
                        ""Name"" TEXT NOT NULL,
                        ""Sport"" TEXT NOT NULL,
                        ""ThumbUrl"" TEXT NULL,
                        ""Added"" TEXT NOT NULL,
                        ""LastEventDiscovery"" TEXT NULL,
                        ""ResolvedTeamExternalId"" TEXT NULL,
                        ""ResolvedTeamName"" TEXT NULL
                    )");

                Console.WriteLine("[Sportarr] FollowedAthletes table created successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify FollowedAthletes table: {ex.Message}");
        }

        // Ensure SearchHistory exists. A legacy EnsureCreated()-era install
        // can mark AddSearchHistory as applied without creating the table.
        try
        {
            db.Database.ExecuteSqlRaw(@"
                CREATE TABLE IF NOT EXISTS ""SearchHistory"" (
                    ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    ""EventId"" INTEGER NOT NULL,
                    ""Part"" TEXT NULL,
                    ""SearchedAt"" TEXT NOT NULL,
                    ""IsManual"" INTEGER NOT NULL,
                    ""Outcome"" TEXT NOT NULL,
                    ""Message"" TEXT NOT NULL,
                    ""ReleasesFound"" INTEGER NOT NULL,
                    ""ReleasesPassed"" INTEGER NOT NULL,
                    ""SelectedRelease"" TEXT NULL,
                    ""QualityProfile"" TEXT NULL,
                    ""ReasonsJson"" TEXT NOT NULL,
                    ""ReleasesJson"" TEXT NULL,
                    ""IndexersJson"" TEXT NOT NULL,
                    CONSTRAINT ""FK_SearchHistory_Events_EventId"" FOREIGN KEY (""EventId"") REFERENCES ""Events"" (""Id"") ON DELETE CASCADE
                )");
            db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_SearchHistory_EventId_SearchedAt"" ON ""SearchHistory"" (""EventId"", ""SearchedAt"")");
            db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_SearchHistory_SearchedAt"" ON ""SearchHistory"" (""SearchedAt"")");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify SearchHistory table: {ex.Message}");
        }

        // Ensure ChannelTeamMappings table exists (per-team DVR channel
        // preference, checked by the resolver before the league mapping).
        try
        {
            var checkTeamMappingsSql = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ChannelTeamMappings'";
            var teamMappingsExists = db.Database.SqlQueryRaw<int>(checkTeamMappingsSql).AsEnumerable().FirstOrDefault();

            if (teamMappingsExists == 0)
            {
                Console.WriteLine("[Sportarr] ChannelTeamMappings table missing - creating it now...");

                db.Database.ExecuteSqlRaw(@"
                    CREATE TABLE ""ChannelTeamMappings"" (
                        ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        ""ChannelId"" INTEGER NOT NULL,
                        ""TeamId"" INTEGER NOT NULL,
                        ""IsPreferred"" INTEGER NOT NULL DEFAULT 1,
                        ""Priority"" INTEGER NOT NULL DEFAULT 1,
                        ""Created"" TEXT NOT NULL,
                        CONSTRAINT ""FK_ChannelTeamMappings_IptvChannels_ChannelId"" FOREIGN KEY (""ChannelId"") REFERENCES ""IptvChannels"" (""Id"") ON DELETE CASCADE,
                        CONSTRAINT ""FK_ChannelTeamMappings_Teams_TeamId"" FOREIGN KEY (""TeamId"") REFERENCES ""Teams"" (""Id"") ON DELETE CASCADE
                    )");

                db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX ""IX_ChannelTeamMappings_ChannelId_TeamId"" ON ""ChannelTeamMappings"" (""ChannelId"", ""TeamId"")");
                db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX ""UX_ChannelTeamMappings_PreferredPerTeam"" ON ""ChannelTeamMappings"" (""TeamId"") WHERE ""IsPreferred"" = 1");

                Console.WriteLine("[Sportarr] ChannelTeamMappings table created successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify ChannelTeamMappings table: {ex.Message}");
        }

        // Ensure granular folder format/creation columns exist in MediaManagementSettings
        // These were added after some installs and may be missing from older databases
        try
        {
            var columnsToAdd = new[]
            {
                ("LeagueFolderFormat", "TEXT NOT NULL DEFAULT '{Series}'"),
                ("SeasonFolderFormat", "TEXT NOT NULL DEFAULT 'Season {Season}'"),
                ("CreateLeagueFolders", "INTEGER NOT NULL DEFAULT 1"),
                ("CreateSeasonFolders", "INTEGER NOT NULL DEFAULT 1"),
                ("ReorganizeFolders", "INTEGER NOT NULL DEFAULT 0"),
            };

            foreach (var (columnName, columnDef) in columnsToAdd)
            {
                var checkSql = $"SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='{columnName}'";
                var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
                if (exists == 0)
                {
                    Console.WriteLine($"[Sportarr] Adding missing column {columnName} to MediaManagementSettings...");
                    db.Database.ExecuteSqlRaw("ALTER TABLE \"MediaManagementSettings\" ADD COLUMN \"" + columnName + "\" " + columnDef);
                    Console.WriteLine($"[Sportarr] Column {columnName} added successfully");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not add missing MediaManagementSettings columns: {ex.Message}");
        }

        // Remove deprecated StandardEventFormat column if it exists (backwards compatibility fix)
        // This column was removed but migration may not have run properly on some databases
        try
        {
            var checkColumnSql = "SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='StandardEventFormat'";
            var columnExists = db.Database.SqlQueryRaw<int>(checkColumnSql).AsEnumerable().FirstOrDefault();

            if (columnExists > 0)
            {
                Console.WriteLine("[Sportarr] Removing deprecated StandardEventFormat column from MediaManagementSettings...");
                // SQLite doesn't support DROP COLUMN directly, so we need to recreate the table
                // Note: Using single quotes for SQL string literals (not C# interpolation)
                var createTableSql = @"
                    CREATE TABLE IF NOT EXISTS MediaManagementSettings_new (
                        Id INTEGER PRIMARY KEY,
                        RenameFiles INTEGER NOT NULL DEFAULT 1,
                        StandardFileFormat TEXT NOT NULL DEFAULT '{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full} - {Sportarr Id}',
                        EventFolderFormat TEXT NOT NULL DEFAULT '{Event Title}',
                        LeagueFolderFormat TEXT NOT NULL DEFAULT '{Series}',
                        SeasonFolderFormat TEXT NOT NULL DEFAULT 'Season {Season}',
                        CreateEventFolder INTEGER NOT NULL DEFAULT 1,
                        RenameEvents INTEGER NOT NULL DEFAULT 0,
                        ReplaceIllegalCharacters INTEGER NOT NULL DEFAULT 1,
                        CreateLeagueFolders INTEGER NOT NULL DEFAULT 1,
                        CreateSeasonFolders INTEGER NOT NULL DEFAULT 1,
                        CreateEventFolders INTEGER NOT NULL DEFAULT 1,
                        ReorganizeFolders INTEGER NOT NULL DEFAULT 0,
                        DeleteEmptyFolders INTEGER NOT NULL DEFAULT 0,
                        SkipFreeSpaceCheck INTEGER NOT NULL DEFAULT 0,
                        MinimumFreeSpace INTEGER NOT NULL DEFAULT 100,
                        UseHardlinks INTEGER NOT NULL DEFAULT 1,
                        ImportExtraFiles INTEGER NOT NULL DEFAULT 0,
                        ExtraFileExtensions TEXT NOT NULL DEFAULT 'srt,nfo',
                        ChangeFileDate TEXT NOT NULL DEFAULT 'None',
                        RecycleBin TEXT NOT NULL DEFAULT '',
                        RecycleBinCleanup INTEGER NOT NULL DEFAULT 7,
                        SetPermissions INTEGER NOT NULL DEFAULT 0,
                        FileChmod TEXT NOT NULL DEFAULT '644',
                        ChmodFolder TEXT NOT NULL DEFAULT '755',
                        ChownUser TEXT NOT NULL DEFAULT '',
                        ChownGroup TEXT NOT NULL DEFAULT '',
                        CopyFiles INTEGER NOT NULL DEFAULT 0,
                        Created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        LastModified TEXT,
                        EnableMultiPartEpisodes INTEGER NOT NULL DEFAULT 1,
                        RootFolders TEXT NOT NULL DEFAULT '[]'
                    )";

                using var connection = db.Database.GetDbConnection();
                if (connection.State != System.Data.ConnectionState.Open)
                    await connection.OpenAsync();

                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = createTableSql;
                    await cmd.ExecuteNonQueryAsync();
                }

                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        INSERT OR REPLACE INTO MediaManagementSettings_new (
                            Id, RenameFiles, StandardFileFormat, EventFolderFormat,
                            LeagueFolderFormat, SeasonFolderFormat,
                            CreateEventFolder, RenameEvents, ReplaceIllegalCharacters,
                            CreateLeagueFolders, CreateSeasonFolders, CreateEventFolders, ReorganizeFolders,
                            DeleteEmptyFolders, SkipFreeSpaceCheck, MinimumFreeSpace, UseHardlinks,
                            ImportExtraFiles, ExtraFileExtensions, ChangeFileDate, RecycleBin, RecycleBinCleanup,
                            SetPermissions, FileChmod, ChmodFolder, ChownUser, ChownGroup,
                            CopyFiles, Created, LastModified,
                            EnableMultiPartEpisodes, RootFolders
                        )
                        SELECT
                            Id, RenameFiles, StandardFileFormat, EventFolderFormat,
                            COALESCE(LeagueFolderFormat, '{Series}'), COALESCE(SeasonFolderFormat, 'Season {Season}'),
                            CreateEventFolder, RenameEvents, ReplaceIllegalCharacters,
                            COALESCE(CreateLeagueFolders, 1), COALESCE(CreateSeasonFolders, 1), CreateEventFolders, COALESCE(ReorganizeFolders, 0),
                            DeleteEmptyFolders, SkipFreeSpaceCheck, MinimumFreeSpace, UseHardlinks,
                            ImportExtraFiles, ExtraFileExtensions, ChangeFileDate, RecycleBin, RecycleBinCleanup,
                            SetPermissions, FileChmod, ChmodFolder, ChownUser, ChownGroup,
                            CopyFiles, Created, LastModified,
                            COALESCE(EnableMultiPartEpisodes, 1), COALESCE(RootFolders, '[]')
                        FROM MediaManagementSettings";
                    await cmd.ExecuteNonQueryAsync();
                }

                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "DROP TABLE MediaManagementSettings";
                    await cmd.ExecuteNonQueryAsync();
                }

                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "ALTER TABLE MediaManagementSettings_new RENAME TO MediaManagementSettings";
                    await cmd.ExecuteNonQueryAsync();
                }

                Console.WriteLine("[Sportarr] StandardEventFormat column removed successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not remove StandardEventFormat column: {ex.Message}");
        }

        // Remove deprecated RemoveCompletedDownloads/RemoveFailedDownloads from MediaManagementSettings
        // These were moved to per-client settings but initial migration created them as NOT NULL without DEFAULT
        // The StandardEventFormat migration above handles this for fresh installs, but users who updated
        // through intermediate versions may have had StandardEventFormat removed while these columns remained
        try
        {
            var checkRemoveCol = "SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='RemoveCompletedDownloads'";
            var removeColExists = db.Database.SqlQueryRaw<int>(checkRemoveCol).AsEnumerable().FirstOrDefault();

            if (removeColExists > 0)
            {
                Console.WriteLine("[Sportarr] Removing deprecated RemoveCompletedDownloads/RemoveFailedDownloads columns from MediaManagementSettings...");

                // SQLite 3.35+ (bundled with Microsoft.Data.Sqlite) supports DROP
                // COLUMN, so drop the two deprecated columns directly by name. The
                // previous approach rebuilt the whole table from a hardcoded schema
                // and a fixed SELECT column list; that threw "no such column" on any
                // database whose MediaManagementSettings columns differed from the
                // list, the rebuild was abandoned, and the deprecated columns stayed.
                // Because they were created NOT NULL without a default and the model
                // no longer maps them, the very first settings save then failed with
                // "NOT NULL constraint failed: MediaManagementSettings.RemoveCompletedDownloads".
                // Dropping by name references nothing else, so it works regardless of
                // the rest of the table's shape.
                db.Database.ExecuteSqlRaw("ALTER TABLE MediaManagementSettings DROP COLUMN RemoveCompletedDownloads");

                var checkFailedCol = "SELECT COUNT(*) FROM pragma_table_info('MediaManagementSettings') WHERE name='RemoveFailedDownloads'";
                var failedColExists = db.Database.SqlQueryRaw<int>(checkFailedCol).AsEnumerable().FirstOrDefault();
                if (failedColExists > 0)
                {
                    db.Database.ExecuteSqlRaw("ALTER TABLE MediaManagementSettings DROP COLUMN RemoveFailedDownloads");
                }

                Console.WriteLine("[Sportarr] Deprecated download columns removed successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not remove deprecated download columns: {ex.Message}");
        }

        // Ensure RedownloadFailedFromInteractiveSearch column exists in AppSettings (added in download settings rework)
        try
        {
            var checkRedownloadInteractiveCol = "SELECT COUNT(*) FROM pragma_table_info('AppSettings') WHERE name='RedownloadFailedFromInteractiveSearch'";
            var redownloadInteractiveExists = db.Database.SqlQueryRaw<int>(checkRedownloadInteractiveCol).AsEnumerable().FirstOrDefault();

            if (redownloadInteractiveExists == 0)
            {
                Console.WriteLine("[Sportarr] AppSettings.RedownloadFailedFromInteractiveSearch column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE AppSettings ADD COLUMN RedownloadFailedFromInteractiveSearch INTEGER NOT NULL DEFAULT 1");
                Console.WriteLine("[Sportarr] AppSettings.RedownloadFailedFromInteractiveSearch column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify AppSettings.RedownloadFailedFromInteractiveSearch column: {ex.Message}");
        }

        // Ensure IsManualSearch column exists in DownloadQueue (added in download settings rework)
        try
        {
            var checkIsManualSearchCol = "SELECT COUNT(*) FROM pragma_table_info('DownloadQueue') WHERE name='IsManualSearch'";
            var isManualSearchExists = db.Database.SqlQueryRaw<int>(checkIsManualSearchCol).AsEnumerable().FirstOrDefault();

            if (isManualSearchExists == 0)
            {
                Console.WriteLine("[Sportarr] DownloadQueue.IsManualSearch column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE DownloadQueue ADD COLUMN IsManualSearch INTEGER NOT NULL DEFAULT 0");
                Console.WriteLine("[Sportarr] DownloadQueue.IsManualSearch column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify DownloadQueue.IsManualSearch column: {ex.Message}");
        }

        // Ensure ReleaseGroup column exists in EventFiles table (for file renaming with {Release Group} token)
        try
        {
            var checkRgColumnSql = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='ReleaseGroup'";
            var rgColumnExists = db.Database.SqlQueryRaw<int>(checkRgColumnSql).AsEnumerable().FirstOrDefault();

            if (rgColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFiles.ReleaseGroup column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE EventFiles ADD COLUMN ReleaseGroup TEXT");
                Console.WriteLine("[Sportarr] EventFiles.ReleaseGroup column added successfully");

                // Backfill release groups from existing OriginalTitle values
                var filesWithOriginalTitle = await db.EventFiles
                    .Where(ef => ef.OriginalTitle != null && ef.OriginalTitle != "")
                    .ToListAsync();

                int backfilled = 0;
                foreach (var ef in filesWithOriginalTitle)
                {
                    var rgMatch = System.Text.RegularExpressions.Regex.Match(
                        ef.OriginalTitle!, @"-([A-Za-z0-9]+)(?:\.[a-z]{2,4})?$");
                    if (rgMatch.Success)
                    {
                        var group = rgMatch.Groups[1].Value;
                        var excluded = new[] { "DL", "WEB", "HD", "SD", "UHD" };
                        if (!excluded.Contains(group.ToUpper()))
                        {
                            ef.ReleaseGroup = group;
                            backfilled++;
                        }
                    }
                }

                if (backfilled > 0)
                {
                    await db.SaveChangesAsync();
                    Console.WriteLine($"[Sportarr] Backfilled ReleaseGroup for {backfilled} existing files");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFiles.ReleaseGroup column: {ex.Message}");
        }

        // Ensure Languages column exists in EventFiles table (audio/subtitle languages, JSON list).
        // Defaults to "[]" so existing rows materialize as empty lists.
        try
        {
            var checkLangColumnSql = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='Languages'";
            var langColumnExists = db.Database.SqlQueryRaw<int>(checkLangColumnSql).AsEnumerable().FirstOrDefault();

            if (langColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFiles.Languages column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE EventFiles ADD COLUMN Languages TEXT NOT NULL DEFAULT '[]'");
                Console.WriteLine("[Sportarr] EventFiles.Languages column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFiles.Languages column: {ex.Message}");
        }

        // Ensure IndexerFlags column exists in EventFiles table (Freeleech/Internal/Scene/Nuked tokens).
        try
        {
            var checkIfColumnSql = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='IndexerFlags'";
            var ifColumnExists = db.Database.SqlQueryRaw<int>(checkIfColumnSql).AsEnumerable().FirstOrDefault();

            if (ifColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFiles.IndexerFlags column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE EventFiles ADD COLUMN IndexerFlags TEXT");
                Console.WriteLine("[Sportarr] EventFiles.IndexerFlags column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFiles.IndexerFlags column: {ex.Message}");
        }

        // Ensure MissingSince column exists in EventFiles table (grace-period
        // tracking for files that go transiently unreachable; disk scanner
        // uses this with Config.EventFileMissingDeleteAfterDays before doing
        // any hard-delete).
        try
        {
            var checkMsColumnSql = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='MissingSince'";
            var msColumnExists = db.Database.SqlQueryRaw<int>(checkMsColumnSql).AsEnumerable().FirstOrDefault();

            if (msColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFiles.MissingSince column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE EventFiles ADD COLUMN MissingSince TEXT");
                Console.WriteLine("[Sportarr] EventFiles.MissingSince column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFiles.MissingSince column: {ex.Message}");
        }

        // Ensure DownloadId column exists in GrabHistory table (for external download detection)
        try
        {
            var checkGhColumnSql = "SELECT COUNT(*) FROM pragma_table_info('GrabHistory') WHERE name='DownloadId'";
            var ghColumnExists = db.Database.SqlQueryRaw<int>(checkGhColumnSql).AsEnumerable().FirstOrDefault();

            if (ghColumnExists == 0)
            {
                Console.WriteLine("[Sportarr] GrabHistory.DownloadId column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE GrabHistory ADD COLUMN DownloadId TEXT");

                // Backfill for torrents: qBittorrent uses TorrentInfoHash as DownloadId
                db.Database.ExecuteSqlRaw(
                    "UPDATE GrabHistory SET DownloadId = TorrentInfoHash WHERE TorrentInfoHash IS NOT NULL AND DownloadId IS NULL");

                var backfilledCount = db.Database.SqlQueryRaw<int>(
                    "SELECT COUNT(*) FROM GrabHistory WHERE DownloadId IS NOT NULL").AsEnumerable().FirstOrDefault();
                Console.WriteLine($"[Sportarr] GrabHistory.DownloadId column added (backfilled {backfilledCount} torrent grabs)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify GrabHistory.DownloadId column: {ex.Message}");
        }

        // Ensure AudioCodec exists in EventFiles. Codec holds the video codec,
        // and a consumer scoring a subtitle against a release compares both.
        try
        {
            var checkEfAudioSql = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='AudioCodec'";
            var efAudioExists = db.Database.SqlQueryRaw<int>(checkEfAudioSql).AsEnumerable().FirstOrDefault();

            if (efAudioExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFiles.AudioCodec column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE EventFiles ADD COLUMN AudioCodec TEXT");
                Console.WriteLine("[Sportarr] EventFiles.AudioCodec column added");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFiles.AudioCodec column: {ex.Message}");
        }

        // Ensure ReleaseTitle exists in EventFiles. It holds the scene release
        // name, and only when a real grab produced the file.
        // Deliberately NOT backfilled from OriginalTitle. That column holds a
        // filename or an event title on most import paths, and a subtitle
        // provider given one of those searches for a release that never
        // existed. Null is the useful answer.
        try
        {
            var checkEfReleaseSql = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='ReleaseTitle'";
            var efReleaseExists = db.Database.SqlQueryRaw<int>(checkEfReleaseSql).AsEnumerable().FirstOrDefault();

            if (efReleaseExists == 0)
            {
                Console.WriteLine("[Sportarr] EventFiles.ReleaseTitle column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE EventFiles ADD COLUMN ReleaseTitle TEXT");
                Console.WriteLine("[Sportarr] EventFiles.ReleaseTitle column added");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify EventFiles.ReleaseTitle column: {ex.Message}");
        }

        // Ensure DestinationPath exists in GrabHistory. It records which file a
        // grab produced, so a history row deletes only its own file.
        // Deliberately NOT backfilled. A guessed path here would delete the
        // wrong file, which is the very bug this column fixes. Rows from before
        // this column simply offer no delete.
        try
        {
            var checkGhDestSql = "SELECT COUNT(*) FROM pragma_table_info('GrabHistory') WHERE name='DestinationPath'";
            var ghDestExists = db.Database.SqlQueryRaw<int>(checkGhDestSql).AsEnumerable().FirstOrDefault();

            if (ghDestExists == 0)
            {
                Console.WriteLine("[Sportarr] GrabHistory.DestinationPath column missing - adding it now...");
                db.Database.ExecuteSqlRaw("ALTER TABLE GrabHistory ADD COLUMN DestinationPath TEXT");
                Console.WriteLine("[Sportarr] GrabHistory.DestinationPath column added");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify GrabHistory.DestinationPath column: {ex.Message}");
        }

        // Recalculate QualityScore for all EventFiles and DownloadQueueItems
        // Previous scoring used inverted profile-index logic (SDTV scored higher than 1080p)
        // Now uses deterministic resolution + source scoring
        try
        {
            var filesToFix = await db.EventFiles.Where(f => f.Quality != null).ToListAsync();
            var fixedFiles = 0;
            foreach (var file in filesToFix)
            {
                var correctScore = ReleaseEvaluator.CalculateQualityScoreFromName(file.Quality);
                if (file.QualityScore != correctScore)
                {
                    file.QualityScore = correctScore;
                    fixedFiles++;
                }
            }

            var queueToFix = await db.DownloadQueue.Where(d => d.Quality != null).ToListAsync();
            var fixedQueue = 0;
            foreach (var item in queueToFix)
            {
                var correctScore = ReleaseEvaluator.CalculateQualityScoreFromName(item.Quality);
                if (item.QualityScore != correctScore)
                {
                    item.QualityScore = correctScore;
                    fixedQueue++;
                }
            }

            if (fixedFiles > 0 || fixedQueue > 0)
            {
                await db.SaveChangesAsync();
                Console.WriteLine($"[Sportarr] Recalculated QualityScore: {fixedFiles} files, {fixedQueue} queue items updated");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not recalculate QualityScore: {ex.Message}");
        }

        // Ensure Tags columns exist for tag-based filtering support
        try
        {
            var tagsTables = new[] { ("Leagues", "Tags"), ("DownloadClients", "Tags"), ("Notifications", "Tags"), ("Indexers", "Tags") };
            foreach (var (table, column) in tagsTables)
            {
                var checkSql = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'";
                var exists = db.Database.SqlQueryRaw<int>(checkSql).AsEnumerable().FirstOrDefault();
                if (exists == 0)
                {
                    Console.WriteLine($"[Sportarr] {table}.{column} column missing - adding it now...");
                    db.Database.ExecuteSqlRaw($"ALTER TABLE {table} ADD COLUMN {column} TEXT NOT NULL DEFAULT '[]'");
                    Console.WriteLine($"[Sportarr] {table}.{column} column added successfully");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not verify Tags columns: {ex.Message}");
        }

        // Backfill: rewrite legacy www.thesportsdb.com image URLs to the
        // r2.thesportsdb.com mirror. The legacy host returns 404 for
        // image requests after TheSportsDB's CDN migration; existing
        // rows that were written before ImageUrlNormalizer was wired
        // into the model setters keep the dead URL until something
        // resaves them. One-time UPDATE per startup, idempotent
        // (rows already on r2 don't match the LIKE filter), safe to
        // re-run.
        try
        {
            var imageUrlBackfills = new[]
            {
                ("Leagues",      new[] { "LogoUrl", "BannerUrl", "PosterUrl" }),
                ("Teams",        new[] { "BadgeUrl", "JerseyUrl", "BannerUrl" }),
                ("Events",       new[] { "PosterUrl", "ThumbUrl", "BannerUrl", "FanartUrl" }),
            };
            int totalRowsRewritten = 0;
            foreach (var (table, columns) in imageUrlBackfills)
            {
                foreach (var col in columns)
                {
                    // Skip silently when the column doesn't exist on a
                    // legacy DB — Tags / etc. follow the same pattern.
                    var colExistsSql = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{col}'";
                    var colExists = db.Database.SqlQueryRaw<int>(colExistsSql).AsEnumerable().FirstOrDefault();
                    if (colExists == 0) continue;

                    var sql = $"UPDATE \"{table}\" SET \"{col}\" = REPLACE(\"{col}\", 'www.thesportsdb.com/images/', 'r2.thesportsdb.com/images/') WHERE \"{col}\" LIKE '%www.thesportsdb.com/images/%'";
                    var rows = db.Database.ExecuteSqlRaw(sql);
                    if (rows > 0)
                    {
                        Console.WriteLine($"[Sportarr] Backfilled {rows} {table}.{col} URLs to r2.thesportsdb.com mirror");
                        totalRowsRewritten += rows;
                    }
                }
            }
            if (totalRowsRewritten > 0)
            {
                Console.WriteLine($"[Sportarr] Image-URL backfill complete: {totalRowsRewritten} rows updated total");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not backfill legacy image URLs: {ex.Message}");
        }

        // Clean up orphaned events (events whose leagues no longer exist)
        try
        {
            var orphanedEvents = await db.Events
                .Where(e => e.LeagueId == null || !db.Leagues.Any(l => l.Id == e.LeagueId))
                .ToListAsync();

            if (orphanedEvents.Count > 0)
            {
                Console.WriteLine($"[Sportarr] Found {orphanedEvents.Count} orphaned events (no league) - cleaning up...");
                db.Events.RemoveRange(orphanedEvents);
                await db.SaveChangesAsync();
                Console.WriteLine($"[Sportarr] Successfully removed {orphanedEvents.Count} orphaned events");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not clean up orphaned events: {ex.Message}");
        }

        // Clean up incomplete tasks on startup.
        // Tasks that were Queued or Running when the app shut down should be cleared
        // so old queued searches don't unexpectedly execute after restart.
        try
        {
            var incompleteTasks = await db.Tasks
                .Where(t => t.Status == Sportarr.Api.Models.TaskStatus.Queued ||
                           t.Status == Sportarr.Api.Models.TaskStatus.Running ||
                           t.Status == Sportarr.Api.Models.TaskStatus.Aborting)
                .ToListAsync();

            if (incompleteTasks.Count > 0)
            {
                Console.WriteLine($"[Sportarr] Found {incompleteTasks.Count} incomplete tasks from previous session - cleaning up...");
                foreach (var task in incompleteTasks)
                {
                    task.Status = Sportarr.Api.Models.TaskStatus.Cancelled;
                    task.Ended = DateTime.UtcNow;
                    task.Message = "Cancelled: Application was restarted";
                }
                await db.SaveChangesAsync();
                Console.WriteLine($"[Sportarr] Marked {incompleteTasks.Count} tasks as cancelled");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not clean up incomplete tasks: {ex.Message}");
        }

        // Drop the retired Event Mapping tables. The feature (Sportarr-API powered
        // release-name matching) was removed; these tables are no longer referenced
        // by any model, service, or endpoint. SQLite DROP TABLE IF EXISTS is a no-op
        // on databases that never had them.
        try
        {
            db.Database.ExecuteSqlRaw(@"DROP TABLE IF EXISTS ""EventMappings""");
            db.Database.ExecuteSqlRaw(@"DROP TABLE IF EXISTS ""SubmittedMappingRequests""");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not drop retired Event Mapping tables: {ex.Message}");
        }
        } // end: if (!db.Database.IsNpgsql()) - SQLite schema drift repairs/backfills

        // Recover imports on both database providers. A file from an older
        // download does not prove that this import finished.
        try
        {
            var stuckImports = await db.DownloadQueue
                .Where(item => item.Status == DownloadStatus.Importing)
                .ToListAsync();
            foreach (var item in stuckImports)
            {
                var files = await db.EventFiles
                    .Where(file => file.EventId == item.EventId && file.Exists)
                    .ToListAsync();
                var histories = await db.ImportHistories
                    .Where(history => history.DownloadQueueItemId == item.Id)
                    .ToListAsync();
                if (InterruptedImportRecovery.HasCompletedImport(item, files, histories))
                {
                    item.Status = DownloadStatus.Imported;
                    item.ImportedAt ??= DateTime.UtcNow;
                }
                else
                {
                    item.Status = DownloadStatus.Completed;
                }
            }
            if (stuckImports.Count > 0)
            {
                await db.SaveChangesAsync();
                Console.WriteLine($"[Sportarr] Recovered {stuckImports.Count} interrupted import(s)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not recover interrupted imports: {ex.Message}");
        }

        // Bring league sports onto the hub's canonical names first, so the
        // event alignment below inherits them. The hub treats Combat as the
        // umbrella sport and spells the others "American Football", "Ice
        // Hockey" and "Motorsport". Sportarr held the TheSportsDB spellings, so
        // the two apps disagreed about the same league. Idempotent.
        try
        {
            var renames = new (string From, string To)[]
            {
                ("Football", "American Football"),
                ("Gridiron", "American Football"),
                ("Hockey", "Ice Hockey"),
                ("Racing", "Motorsport"),
                ("Motorsports", "Motorsport"),
                ("MMA", "Combat"),
                ("Mixed Martial Arts", "Combat"),
                ("Fighting", "Combat"),
                ("Boxing", "Combat"),
                ("Wrestling", "Combat"),
                ("Association Football", "Soccer"),
            };
            var renamed = 0;
            foreach (var (from, to) in renames)
            {
                renamed += db.Database.ExecuteSqlRaw(
                    "UPDATE \"Leagues\" SET \"Sport\" = {0} WHERE \"Sport\" = {1}", to, from);
            }
            if (renamed > 0)
            {
                Console.WriteLine($"[Sportarr] Renamed {renamed} league sport(s) to the hub's canonical names");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not canonicalise League.Sport: {ex.Message}");
        }

        // Align every event's sport with its league. This is a DATA repair, not
        // a legacy-schema one, so it runs on both providers. Identifiers are
        // quoted because Postgres folds unquoted names to lower case; SQLite
        // accepts the same quoting. The API supplies a per-event sport that
        // drifts from the league it belongs to, so a library held NFL events
        // reading "Football" under a league reading "American Football", and
        // UFC events reading "Combat" under "Fighting". Import matching
        // compares a parsed sport against this field, so a correctly named
        // release was penalised against its own event. The league row is
        // curated, so it wins. Idempotent: once aligned, nothing matches again.
        try
        {
            var rows = db.Database.ExecuteSqlRaw(
                "UPDATE \"Events\" SET \"Sport\" = " +
                "  (SELECT L.\"Sport\" FROM \"Leagues\" L WHERE L.\"Id\" = \"Events\".\"LeagueId\") " +
                "WHERE \"LeagueId\" IS NOT NULL AND EXISTS (" +
                "  SELECT 1 FROM \"Leagues\" L WHERE L.\"Id\" = \"Events\".\"LeagueId\" " +
                "    AND L.\"Sport\" IS NOT NULL AND L.\"Sport\" <> '' " +
                "    AND (\"Events\".\"Sport\" IS NULL OR \"Events\".\"Sport\" <> L.\"Sport\"))");
            if (rows > 0)
            {
                Console.WriteLine($"[Sportarr] Aligned Sport with the owning league on {rows} event row(s)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not align Events.Sport with League.Sport: {ex.Message}");
        }
    }
    Console.WriteLine("[Sportarr] Database migrations applied successfully");

    // Ensure StandardFileFormat is updated to new default format (backwards compatibility fix)
    // This runs AFTER migrations so EnableMultiPartEpisodes column exists
    using (var scope = services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var normalizedProfileCount = await QualityProfileOrderNormalizer.NormalizeAsync(db);
        if (normalizedProfileCount > 0)
        {
            Console.WriteLine($"[Sportarr] Corrected quality order for {normalizedProfileCount} imported profile(s)");
        }

        try
        {
            var mediaSettings = await db.MediaManagementSettings.FirstOrDefaultAsync();
            if (mediaSettings != null && mediaSettings.FileFormatTokenUpgradeApplied)
            {
                Console.WriteLine("[Sportarr] StandardFileFormat upgrade already applied - leaving the configured format alone");
            }
            else if (mediaSettings != null)
            {
                const string correctFormat = "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full} - {Sportarr Id}";
                const string correctFormatNoPart = "{Series} - {Season}{Episode} - {Event Title} - {Quality Full} - {Sportarr Id}";
                // Previous stock defaults (pre {Sportarr Id}); these upgrade
                // in place, keeping the user's part/no-part choice.
                const string priorFormat = "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full}";
                const string priorFormatNoPart = "{Series} - {Season}{Episode} - {Event Title} - {Quality Full}";
                // The first {Sportarr Id} rollout shipped without a separator
                // before the token; installs that picked that default up are
                // still stock and upgrade to the dashed form in place.
                const string priorTokenFormat = "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full} {Sportarr Id}";
                const string priorTokenFormatNoPart = "{Series} - {Season}{Episode} - {Event Title} - {Quality Full} {Sportarr Id}";

                // Check if StandardFileFormat needs to be updated
                var currentFormat = mediaSettings.StandardFileFormat ?? "";

                // Only update if it's NOT already in the correct format
                if (!currentFormat.Equals(correctFormat, StringComparison.OrdinalIgnoreCase) &&
                    !currentFormat.Equals(correctFormatNoPart, StringComparison.OrdinalIgnoreCase))
                {
                    // Check if this is an old format that should be replaced
                    var oldFormats = new[]
                    {
                        "{Event Title} - {Event Date} - {League}",
                        "{Event Title} - {Air Date} - {Quality Full}",
                        "{League}/{Event Title}",
                        "{Event Title}",
                        ""
                    };

                    if (currentFormat.Equals(priorFormat, StringComparison.OrdinalIgnoreCase) ||
                        currentFormat.Equals(priorTokenFormat, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("[Sportarr] Adding {Sportarr Id} token to stock StandardFileFormat...");
                        mediaSettings.StandardFileFormat = correctFormat;
                        await db.SaveChangesAsync();
                        Console.WriteLine("[Sportarr] StandardFileFormat updated successfully");
                    }
                    else if (currentFormat.Equals(priorFormatNoPart, StringComparison.OrdinalIgnoreCase) ||
                        currentFormat.Equals(priorTokenFormatNoPart, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("[Sportarr] Adding {Sportarr Id} token to stock StandardFileFormat (no-part variant)...");
                        mediaSettings.StandardFileFormat = correctFormatNoPart;
                        await db.SaveChangesAsync();
                        Console.WriteLine("[Sportarr] StandardFileFormat updated successfully");
                    }
                    else if (oldFormats.Any(f => f.Equals(currentFormat, StringComparison.OrdinalIgnoreCase)) ||
                        string.IsNullOrWhiteSpace(currentFormat))
                    {
                        Console.WriteLine($"[Sportarr] Updating StandardFileFormat from '{currentFormat}' to new Plex-style format...");
                        mediaSettings.StandardFileFormat = correctFormat;
                        await db.SaveChangesAsync();
                        Console.WriteLine("[Sportarr] StandardFileFormat updated successfully");
                    }
                    else
                    {
                        // User has a custom format - log but don't update
                        Console.WriteLine($"[Sportarr] StandardFileFormat is custom: '{currentFormat}' - not updating automatically");
                    }
                }
                else
                {
                    Console.WriteLine($"[Sportarr] StandardFileFormat is already correct: '{currentFormat}'");
                }

                // One shot. Whatever branch ran above, the upgrade has now had
                // its chance, so a later edit back to an older stock format is
                // the user's choice and must survive the next restart.
                mediaSettings.FileFormatTokenUpgradeApplied = true;
                await db.SaveChangesAsync();
            }
            else
            {
                Console.WriteLine("[Sportarr] Warning: MediaManagementSettings not found - will be created on first use");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not update StandardFileFormat: {ex.Message}");
        }
    }

    // One-time retirement of the "Copy Files" setting. Imports are seeding-aware
    // and per-client Post-Import Behavior covers the always-preserve use case, so
    // the global toggle left the UI. Installs that had it enabled keep their exact
    // behavior: every existing Auto client is pinned to the preserve mode the old
    // setting produced (Hardlink when Use Hardlinks is on, otherwise Copy), then
    // the flag is cleared so it never influences a decision again. Pure EF, runs
    // on both providers; no-op once the flag is false.
    using (var scope = services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        try
        {
            var mediaSettings = await db.MediaManagementSettings.FirstOrDefaultAsync();
            if (mediaSettings is { CopyFiles: true })
            {
                var preserveMode = mediaSettings.UseHardlinks ? PostImportMode.Hardlink : PostImportMode.Copy;
                var autoClients = await db.DownloadClients
                    .Where(c => c.PostImportMode == PostImportMode.Auto)
                    .ToListAsync();
                foreach (var client in autoClients)
                {
                    client.PostImportMode = preserveMode;
                }
                mediaSettings.CopyFiles = false;
                await db.SaveChangesAsync();
                Console.WriteLine($"[Sportarr] Copy Files retired: {autoClients.Count} download client(s) pinned to {preserveMode} to preserve the previous always-preserve behavior");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not migrate retired Copy Files setting: {ex.Message}");
        }
    }

    // Ensure file format matches EnableMultiPartEpisodes setting
    using (var scope = services.CreateScope())
    {
        var fileFormatManager = scope.ServiceProvider.GetRequiredService<Sportarr.Api.Services.FileFormatManager>();
        var configService = scope.ServiceProvider.GetRequiredService<Sportarr.Api.Services.ConfigService>();
        var config = await configService.GetConfigAsync();
        await fileFormatManager.EnsureFileFormatMatchesMultiPartSetting(config.EnableMultiPartEpisodes);
        Console.WriteLine($"[Sportarr] File format verified (EnableMultiPartEpisodes={config.EnableMultiPartEpisodes})");
    }

    // CRITICAL: Sync SecuritySettings from config.xml to database on startup
    // This ensures the DynamicAuthenticationMiddleware has the correct auth settings
    // Previously, settings were only saved to config.xml but middleware reads from database
    using (var scope = services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var configService = scope.ServiceProvider.GetRequiredService<Sportarr.Api.Services.ConfigService>();
        var config = await configService.GetConfigAsync();

        Console.WriteLine($"[Sportarr] Syncing SecuritySettings to database (AuthMethod={config.AuthenticationMethod}, AuthRequired={config.AuthenticationRequired})");

        var appSettings = await db.AppSettings.FirstOrDefaultAsync();
        if (appSettings == null)
        {
            appSettings = new AppSettings { Id = 1 };
            appSettings.TrashSyncSettings = System.Text.Json.JsonSerializer.Serialize(
                new TrashSyncSettings { UseRecommendedReleaseSettings = false });
            db.AppSettings.Add(appSettings);
        }

        // Check if we have a plaintext password but no hash - need to hash it
        var passwordHash = config.PasswordHash ?? "";
        var passwordSalt = config.PasswordSalt ?? "";
        var passwordIterations = config.PasswordIterations > 0 ? config.PasswordIterations : 10000;

        if (!string.IsNullOrWhiteSpace(config.Password) && string.IsNullOrWhiteSpace(passwordHash))
        {
            Console.WriteLine("[Sportarr] Found plaintext password without hash - hashing now...");

            // Generate salt and hash the password
            var salt = new byte[128 / 8];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(salt);
            }

            var hashedBytes = Microsoft.AspNetCore.Cryptography.KeyDerivation.KeyDerivation.Pbkdf2(
                password: config.Password,
                salt: salt,
                prf: Microsoft.AspNetCore.Cryptography.KeyDerivation.KeyDerivationPrf.HMACSHA512,
                iterationCount: passwordIterations,
                numBytesRequested: 256 / 8);

            passwordHash = Convert.ToBase64String(hashedBytes);
            passwordSalt = Convert.ToBase64String(salt);

            // Save hashed credentials back to config.xml (clear plaintext)
            await configService.UpdateConfigAsync(c =>
            {
                c.Password = ""; // Clear plaintext
                c.PasswordHash = passwordHash;
                c.PasswordSalt = passwordSalt;
                c.PasswordIterations = passwordIterations;
            });

            Console.WriteLine("[Sportarr] Password hashed and saved to config.xml");
        }

        // Create SecuritySettings JSON for database
        var dbSecuritySettings = new SecuritySettings
        {
            AuthenticationMethod = config.AuthenticationMethod?.ToLower() ?? "none",
            AuthenticationRequired = config.AuthenticationRequired?.ToLower() ?? "disabledforlocaladdresses",
            Username = config.Username ?? "",
            Password = "", // Never store plaintext
            ApiKey = config.ApiKey ?? "",
            CertificateValidation = config.CertificateValidation?.ToLower() ?? "enabled",
            TrustedProxies = config.TrustedProxies ?? "",
            LegacyProxyTrust = config.ExternalAuthLegacyProxyTrust,
            PasswordHash = passwordHash,
            PasswordSalt = passwordSalt,
            PasswordIterations = passwordIterations
        };

        appSettings.SecuritySettings = System.Text.Json.JsonSerializer.Serialize(dbSecuritySettings);
        await db.SaveChangesAsync();

        Console.WriteLine("[Sportarr] SecuritySettings synced to database successfully");
    }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] ERROR: Database migration failed: {ex.Message}");
            Console.WriteLine($"[Sportarr] Stack trace: {ex.StackTrace}");
            throw;
        }
    }

    /// <summary>
    /// Repair every schema gap the rest of InitializeAsync depends on before
    /// it issues its first SELECT against the affected tables. A legacy
    /// EnsureCreated() database whose migration history was seeded as
    /// "all-applied" above can still be missing columns that newer code
    /// references — and any safety net that does a full-row read in EF
    /// (Where(...).ToListAsync(), single-row LIMIT 1, etc.) will then
    /// crash with "no such column" before reaching its own ADD COLUMN
    /// step further down the file. Centralising the ADD COLUMNs here
    /// also rebuilds the legacy RootFolders table so its retired NOT
    /// NULL columns (Accessible / FreeSpace / TotalSpace / LastChecked)
    /// accept inserts that don't supply them — the model marks those
    /// fields [NotMapped] so EF no longer writes them, and without the
    /// rebuild every POST /api/rootfolder rejects with NOT NULL
    /// constraint failed.
    /// </summary>
    /// <summary>
    /// Merge orphan legacy-TheSportsDB-id leagues into their hub-short_id
    /// sibling. When sportarr-hub flipped league + team identifiers from
    /// numeric TheSportsDB ids to hub short_ids (lg-XXXXXX, tm-XXXXXX),
    /// any league that had been added before the flip kept its numeric
    /// ExternalId (e.g. NBA = "4387") and most of its historical events
    /// were tied to it. After the flip the user (or a sync) re-added the
    /// same league with the new hub short_id ExternalId; sportarr now
    /// holds two rows: the pre-flip row carrying 60k+ historical events
    /// with no teams attached, and the post-flip row with the current
    /// team roster but almost no event history.
    ///
    /// Visible symptom: a season list that shows 1-5 events per old
    /// season under the active league because the monitored-team filter
    /// in LeagueEventSyncService rejects most events (the orphan's
    /// teams were never imported under the new identity), and many
    /// seasons disappear from the UI entirely.
    ///
    /// Only numeric leagues without teams or team links are candidates.
    /// A same-name league with a hub ID must also exist.
    /// Move event links before deleting the orphan.
    ///
    /// Idempotent: re-running on a clean DB finds zero candidates and
    /// exits without modifying anything.
    ///
    /// The historical events' HomeTeamExternalId / AwayTeamExternalId
    /// fields were already migrated to hub short_ids during prior sync
    /// passes, so they line up with the canonical league's monitored
    /// teams as soon as the LeagueId is rewired -- no per-event team-id
    /// translation needed.
    /// </summary>
    private static void MergeOrphanLegacyLeagues(SportarrDbContext db)
    {
        try
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
            {
                conn.Open();
            }

            var orphans = new List<(int OrphanId, int CanonicalId, string Name, string Sport, string OrphanExternalId, int EventCount)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT
                        l_orphan.Id          AS orphan_id,
                        l_canonical.Id       AS canonical_id,
                        l_orphan.Name        AS name,
                        l_orphan.Sport       AS sport,
                        l_orphan.ExternalId  AS orphan_external_id,
                        (SELECT count(*) FROM Events WHERE LeagueId = l_orphan.Id) AS event_count
                    FROM Leagues l_orphan
                    JOIN Leagues l_canonical
                      ON l_canonical.Id <> l_orphan.Id
                     AND l_canonical.Name = l_orphan.Name
                     AND l_canonical.Sport = l_orphan.Sport
                     AND l_canonical.ExternalId LIKE 'lg-%'
                    WHERE l_orphan.ExternalId IS NOT NULL
                      AND l_orphan.ExternalId NOT LIKE 'lg-%'
                      AND l_orphan.ExternalId GLOB '[0-9]*'
                      AND NOT EXISTS (SELECT 1 FROM Teams WHERE LeagueId = l_orphan.Id)
                      AND NOT EXISTS (SELECT 1 FROM LeagueTeams WHERE LeagueId = l_orphan.Id)
                      AND EXISTS (SELECT 1 FROM Teams WHERE LeagueId = l_canonical.Id)";

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    orphans.Add((
                        reader.GetInt32(0),
                        reader.GetInt32(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetInt32(5)));
                }
            }

            if (orphans.Count == 0)
            {
                return;
            }

            Console.WriteLine($"[Sportarr] Found {orphans.Count} orphan legacy-TSDB-id league(s) to merge into hub-short_id sibling");

            foreach (var (orphanId, canonicalId, name, sport, orphanExternalId, eventCount) in orphans)
            {
                if (orphanId == canonicalId)
                {
                    continue;
                }

                // Reassign every event from orphan → canonical. SQLite has
                // no UNIQUE constraint on Events.ExternalId in this schema,
                // so any duplicate (the same event re-imported under the
                // new ExternalId scheme post-flip) survives the UPDATE; the
                // next sync upserts by ExternalId and resolves it then.
                db.Database.ExecuteSqlInterpolated(
                    $"UPDATE Events SET LeagueId = {canonicalId} WHERE LeagueId = {orphanId}");

                // Drop the orphan league row. Teams are zero by definition;
                // events were rewired one statement up.
                db.Database.ExecuteSqlInterpolated(
                    $"DELETE FROM Leagues WHERE Id = {orphanId}");

                Console.WriteLine(
                    $"[Sportarr] Merged orphan league {orphanId} '{name}' ({sport}, ExternalId='{orphanExternalId}') " +
                    $"into canonical {canonicalId}: {eventCount} events reassigned, orphan deleted");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: orphan-league merge failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Collapse duplicate Team rows in sportarr's local mirror. The hub's
    /// canonical-team dedup_key formula
    ///     hash(sport_id, name_normalized, country_code, home_city)
    /// can split the same real-world team across two canonical rows when
    /// the source feeding ingestion (TheSportsDB vs ESPN) disagrees on
    /// country_code or city. The hub keeps both rows, returns both via
    /// /list/teams/{league}, and sportarr's roster sync faithfully stores
    /// both. Users then see every NBA team twice in the monitored-team
    /// picker, and the monitored-team filter in LeagueEventSyncService
    /// drops events tied to whichever row they didn't tick.
    ///
    /// The hub-side one-off merges those duplicate canonical rows at
    /// the source so /list/teams returns one team per real-world team
    /// going forward. This local safety net brings already-imported
    /// sportarr installs into line by deduping locally: walk every
    /// (Name, Sport) bucket with more than one Team row that shares at
    /// least one league via LeagueTeams, pick the most-used row as the
    /// keeper, rewire Events.HomeTeamId / Events.AwayTeamId and
    /// LeagueTeams.TeamId to the keeper, delete the duplicates.
    ///
    /// Keeper selection:
    ///   1. Most Events references (HomeTeamId + AwayTeamId).
    ///   2. Tie -> most LeagueTeams entries.
    ///   3. Tie -> lowest Id (oldest row, most likely the original).
    /// Monitored is per-league (LeagueTeams.Monitored): victim links the
    /// keeper doesn't already have are re-pointed and keep their flag;
    /// where both copies link the same league, the victim's Monitored is
    /// OR'd into the keeper's link before the duplicate row is dropped,
    /// so a user who ticked either copy stays monitored.
    ///
    /// Idempotent: subsequent boots find zero candidate groups and exit
    /// without touching the DB.
    /// </summary>
    private static void PurgeDuplicateTeams(SportarrDbContext db)
    {
        try
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
            {
                conn.Open();
            }

            // Find duplicate-name groups that share at least one league.
            // Same-name teams that live in totally different leagues stay
            // separate -- two "Manchester United" rows in unrelated
            // competitions could conceivably be the same team for one
            // user and different rows for another; we don't second-guess.
            var groups = new List<(string NameNorm, string Sport, List<(int Id, string ExternalId, int EventRefs, int LeagueLinks, int Monitored)> Members)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    WITH dup_buckets AS (
                        SELECT lower(trim(Name)) AS name_norm, Sport, count(*) AS cnt
                        FROM Teams
                        GROUP BY lower(trim(Name)), Sport
                        HAVING count(*) > 1
                    ),
                    shared_league AS (
                        SELECT DISTINCT lower(trim(t.Name)) AS name_norm, t.Sport
                        FROM Teams t
                        JOIN LeagueTeams lt ON lt.TeamId = t.Id
                        JOIN dup_buckets b
                          ON lower(trim(t.Name)) = b.name_norm
                         AND t.Sport = b.Sport
                        GROUP BY lower(trim(t.Name)), t.Sport, lt.LeagueId
                        HAVING count(DISTINCT t.Id) > 1
                    )
                    SELECT
                        lower(trim(t.Name))                                                   AS name_norm,
                        t.Sport                                                               AS sport,
                        t.Id                                                                  AS team_id,
                        COALESCE(t.ExternalId, '')                                            AS external_id,
                        (SELECT count(*) FROM Events e WHERE e.HomeTeamId = t.Id OR e.AwayTeamId = t.Id) AS event_refs,
                        (SELECT count(*) FROM LeagueTeams lt WHERE lt.TeamId = t.Id)          AS league_links,
                        COALESCE((SELECT max(lt.Monitored) FROM LeagueTeams lt WHERE lt.TeamId = t.Id), 0) AS monitored
                    FROM Teams t
                    JOIN shared_league s
                      ON lower(trim(t.Name)) = s.name_norm
                     AND t.Sport = s.Sport
                    ORDER BY lower(trim(t.Name)), t.Sport, t.Id";

                using var reader = cmd.ExecuteReader();
                string? currentKey = null;
                List<(int, string, int, int, int)>? currentMembers = null;
                while (reader.Read())
                {
                    var nameNorm = reader.GetString(0);
                    var sport = reader.GetString(1);
                    var key = $"{nameNorm}|{sport}";
                    if (key != currentKey)
                    {
                        if (currentMembers != null && currentMembers.Count > 1)
                        {
                            var parts = currentKey!.Split('|');
                            groups.Add((parts[0], parts[1], currentMembers));
                        }
                        currentKey = key;
                        currentMembers = new List<(int, string, int, int, int)>();
                    }
                    currentMembers!.Add((
                        reader.GetInt32(2),
                        reader.GetString(3),
                        reader.GetInt32(4),
                        reader.GetInt32(5),
                        reader.GetInt32(6)));
                }
                if (currentMembers != null && currentMembers.Count > 1 && currentKey != null)
                {
                    var parts = currentKey.Split('|');
                    groups.Add((parts[0], parts[1], currentMembers));
                }
            }

            if (groups.Count == 0)
            {
                return;
            }

            Console.WriteLine($"[Sportarr] Found {groups.Count} duplicate-name team group(s) to collapse locally");

            int totalMerged = 0;
            foreach (var (nameNorm, sport, members) in groups)
            {
                // Keeper rule: most event refs, then most league links, then lowest Id.
                var ordered = members
                    .OrderByDescending(m => m.EventRefs)
                    .ThenByDescending(m => m.LeagueLinks)
                    .ThenBy(m => m.Id)
                    .ToList();
                var keeper = ordered[0];
                var victims = ordered.Skip(1).ToList();

                foreach (var v in victims)
                {
                    // Rewire Events.HomeTeamId / AwayTeamId FKs to the keeper.
                    db.Database.ExecuteSqlInterpolated(
                        $"UPDATE Events SET HomeTeamId = {keeper.Id} WHERE HomeTeamId = {v.Id}");
                    db.Database.ExecuteSqlInterpolated(
                        $"UPDATE Events SET AwayTeamId = {keeper.Id} WHERE AwayTeamId = {v.Id}");

                    // Monitored lives on LeagueTeams (per-league), not Teams.
                    // Where the keeper already covers a league, the victim's
                    // row there is about to be dropped — OR its Monitored
                    // flag into the keeper's row first so a user who ticked
                    // either copy stays monitored in that league. Victim rows
                    // for leagues the keeper doesn't cover are re-pointed
                    // below and carry their own Monitored flag with them.
                    db.Database.ExecuteSqlInterpolated($@"
                        UPDATE LeagueTeams SET Monitored = 1
                        WHERE TeamId = {keeper.Id}
                          AND Monitored = 0
                          AND LeagueId IN (SELECT LeagueId FROM LeagueTeams WHERE TeamId = {v.Id} AND Monitored = 1)");

                    // LeagueTeams has a UNIQUE INDEX on (LeagueId, TeamId), so
                    // we have to first drop victim rows for leagues the keeper
                    // already covers, then re-point the rest at the keeper.
                    db.Database.ExecuteSqlInterpolated($@"
                        DELETE FROM LeagueTeams
                        WHERE TeamId = {v.Id}
                          AND LeagueId IN (SELECT LeagueId FROM LeagueTeams WHERE TeamId = {keeper.Id})");
                    db.Database.ExecuteSqlInterpolated(
                        $"UPDATE LeagueTeams SET TeamId = {keeper.Id} WHERE TeamId = {v.Id}");

                    // Drop the victim Team row. Events / LeagueTeams now
                    // point at the keeper, so nothing dangling.
                    db.Database.ExecuteSqlInterpolated(
                        $"DELETE FROM Teams WHERE Id = {v.Id}");

                    totalMerged++;
                    Console.WriteLine(
                        $"[Sportarr] Merged duplicate team '{nameNorm}' ({sport}): " +
                        $"victim Id={v.Id} ExternalId='{v.ExternalId}' ({v.EventRefs} event refs) -> " +
                        $"keeper Id={keeper.Id} ExternalId='{keeper.ExternalId}' ({keeper.EventRefs} event refs)");
                }
            }

            Console.WriteLine($"[Sportarr] Team duplicate purge complete: {totalMerged} duplicate row(s) merged into keeper(s) across {groups.Count} group(s)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: duplicate-team purge failed: {ex.Message}");
        }
    }

    internal static void EnsureCriticalColumns(SportarrDbContext db)
    {
        EnsureColumn(db, "Events", "BroadcastDate", "TEXT NULL");
        EnsureColumn(db, "Events", "BroadcastDateVerified", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Events", "HasLaterSeasonFinal", "INTEGER NULL");
        EnsureColumn(db, "EventFiles", "IndexerFlags", "TEXT");
        EnsureColumn(db, "EventFiles", "Languages", "TEXT NOT NULL DEFAULT '[]'");
        EnsureColumn(db, "EventFiles", "ReleaseGroup", "TEXT");
        EnsureColumn(db, "AppSettings", "LibraryFormatScoresBackfilled", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "AppSettings", "HubChangesPendingRefresh", "TEXT NULL");
        EnsureColumn(db, "MediaManagementSettings", "UserRejectedExtensions", "TEXT");
        EnsureColumn(db, "MediaManagementSettings", "FileFormatTokenUpgradeApplied", "INTEGER NOT NULL DEFAULT 0");
        EnsureEventTypeFolderColumn(db);
        EnsureColumn(db, "Events", "Description", "TEXT");
        EnsureColumn(db, "IptvChannels", "HasArchive", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "IptvChannels", "ArchiveDays", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DvrRecordings", "Method", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DvrRecordings", "ChannelPinned", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DvrRecordings", "TimesPinned", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DvrRecordings", "OriginalScheduledEnd", "TEXT NULL");
        EnsureColumn(db, "Leagues", "PartsBeforeFullEvent", "TEXT NULL");
        EnsureColumn(db, "Events", "PartsBeforeFullEvent", "TEXT NULL");
        EnsureColumn(db, "EventFiles", "IsParked", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "EventFiles", "PartUnmonitoredByScan", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "IptvSources", "DetectedCatchupMode", "TEXT");
        EnsureColumn(db, "IptvSources", "FfmpegInputArgs", "TEXT");
        EnsureColumn(db, "EpgSources", "Priority", "INTEGER NOT NULL DEFAULT 25");
        EnsureColumn(db, "EpgSources", "IptvSourceId", "INTEGER");
        EnsureColumn(db, "Leagues", "SportFormat", "TEXT NULL");
        EnsureColumn(db, "Leagues", "RetentionDays", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Leagues", "AllowHighlights", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Leagues", "EnableDvr", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(db, "Leagues", "SessionTypeQualityProfiles", "TEXT NULL");
        EnsureColumn(db, "Leagues", "SessionTypeRetentionDays", "TEXT NULL");
        EnsureColumn(db, "Leagues", "MonitoredFacets", "TEXT NULL");
        EnsureColumn(db, "Leagues", "AutomaticMissingEnabled", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(db, "Leagues", "AutomaticMissingMaxAgeDays", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Leagues", "AutomaticUpgradeEnabled", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(db, "Leagues", "AutomaticUpgradeMaxAgeDays", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DvrRecordings", "IsAutomatic", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "ChannelLeagueMappings", "PreferredSetByUser", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "MediaManagementSettings", "UnmonitorDeletedEvents", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Teams", "UserAliases", "TEXT");
        EnsureColumn(db, "Teams", "Priority", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Leagues", "Priority", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Events", "PreemptedSearchPending", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "Indexers", "DisableSslCertificateValidation", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DownloadClients", "BlackholeFolder", "TEXT");
        EnsureColumn(db, "DownloadClients", "WatchFolder", "TEXT");
        EnsureColumn(db, "DownloadClients", "SaveMagnetFiles", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DownloadClients", "ReadOnly", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DownloadClients", "PostImportMode", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DownloadClients", "PreserveOnReplacement", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DownloadClients", "RecentPriority", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "DownloadClients", "OlderPriority", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "MetadataProviders", "ShowNfo", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(db, "Tasks", "Result", "TEXT NULL");
        EnsureColumn(db, "DownloadQueue", "IndexerFlags", "TEXT");
        EnsureColumn(db, "DownloadQueue", "ClientCleanupCompleted", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(db, "DownloadQueue", "ClientCleanupCheckedAt", "TEXT");
        EnsureColumn(db, "Notifications", "LastNotificationSucceeded", "INTEGER NULL");
        EnsureColumn(db, "Notifications", "LastNotificationError", "TEXT NULL");
        EnsureColumn(db, "Notifications", "LastNotificationAt", "TEXT NULL");
        EnsureColumn(db, "Events", "TsdbId", "TEXT NULL");
        EnsureColumn(db, "DownloadQueue", "OutputPath", "TEXT NULL");
        EnsureColumn(db, "DownloadQueue", "FailedAt", "TEXT NULL");
        EnsureColumn(db, "DownloadQueue", "LastProgressAt", "TEXT NULL");
        EnsureColumn(db, "EventFiles", "IsIptvRecording", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "GrabHistory", "GrabSource", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "GrabHistory", "MatchScoreAtGrab", "INTEGER NULL");
        EnsureColumn(db, "GrabHistory", "IdentityRejectedAtGrab", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "GrabHistory", "CrowdHintShown", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "EventFiles", "MediaProbedAt", "TEXT NULL");

        RelaxLegacyRootFolderColumns(db);
    }

    private static void EnsureColumn(SportarrDbContext db, string table, string column, string definition)
    {
        try
        {
            if (!HasColumn(db, table, column))
            {
                Console.WriteLine($"[Sportarr] {table}.{column} column missing - adding it now...");
                db.Database.ExecuteSqlRaw($"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition}");
                Console.WriteLine($"[Sportarr] {table}.{column} column added successfully");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not ensure {table}.{column} column: {ex.Message}");
        }
    }

    internal static void EnsureEventTypeFolderColumn(SportarrDbContext db)
    {
        EnsureColumn(db, "MediaManagementSettings", "CreateEventTypeFolders", "INTEGER NOT NULL DEFAULT 0");
    }

    /// <summary>
    /// Carries the old MonitorFinals / MonitorPlayoffs / MonitorPreseason
    /// toggles over to the team modes that replaced them (2 is AllTeams). This
    /// belongs to the SQLite AddSpecialEventTeamModes migration, but runs here
    /// because the toggle columns may not exist until the safety nets add them.
    /// </summary>
    internal static void BackfillSpecialEventTeamModes(SportarrDbContext db)
    {
        db.Database.ExecuteSqlRaw("UPDATE \"Leagues\" SET \"FinalTeamMode\" = 2 WHERE \"MonitorFinals\" = 1");
        db.Database.ExecuteSqlRaw("UPDATE \"Leagues\" SET \"PlayoffTeamMode\" = 2 WHERE \"MonitorPlayoffs\" = 1");
        db.Database.ExecuteSqlRaw("UPDATE \"Leagues\" SET \"PreseasonTeamMode\" = 2 WHERE \"MonitorPreseason\" = 1");
    }

    internal static void ReconcileExistingColumnMigrations(SportarrDbContext db)
    {
        if (!HasColumn(db, "__EFMigrationsHistory", "MigrationId"))
            return;

        ReconcileExistingColumnMigration(db, "20260908224021_PreservePendingPackIntent", "PendingReleases", "IsPack");
        ReconcileExistingColumnMigration(db, "20260926044143_AddDownloadFailureTime", "DownloadQueue", "FailedAt");
        ReconcileExistingColumnMigration(db, "20260927070006_AddEventTypeFolders", "MediaManagementSettings", "CreateEventTypeFolders");
        ReconcileExistingColumnMigration(db, "20261125031101_AddEventFileMediaProbedAt", "EventFiles", "MediaProbedAt");
    }

    private static void ReconcileExistingColumnMigration(
        SportarrDbContext db, string migrationId, string table, string column)
    {
        if (!HasColumn(db, table, column) || db.Database.GetAppliedMigrations().Contains(migrationId))
            return;

        if (migrationId == "20260908224021_PreservePendingPackIntent")
        {
            db.Database.ExecuteSqlRaw("""
                CREATE INDEX IF NOT EXISTS "IX_PendingReleases_EventId" ON "PendingReleases" ("EventId");
                CREATE INDEX IF NOT EXISTS "IX_PendingReleases_Status_ReleasableAt" ON "PendingReleases" ("Status", "ReleasableAt");
                """);
        }

        // Older SQLite releases added this column before its migration existed.
        db.Database.ExecuteSqlInterpolated(
            $"INSERT OR IGNORE INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({migrationId}, '9.0.0')");
    }

    private static bool HasColumn(SportarrDbContext db, string table, string column)
    {
        try
        {
            var count = db.Database
                .SqlQueryRaw<int>($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'")
                .AsEnumerable()
                .FirstOrDefault();
            return count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Rebuild the legacy RootFolders table so retired NOT NULL columns
    /// (Accessible / FreeSpace / TotalSpace / LastChecked) accept inserts
    /// that don't supply them.
    ///
    /// The current EF model marks those properties [NotMapped] — they're
    /// computed at request time and never persisted. The
    /// DropPersistedRootFolderState migration removes the columns on
    /// installs that run the migration chain in order, but installs that
    /// landed via the migration-history seeder (line 36 above) keep the
    /// pre-drop schema and the legacy NOT NULL constraints reject every
    /// new INSERT issued by the current binary.
    ///
    /// We deliberately don't DROP the columns even though SQLite 3.35+
    /// supports it: an earlier safety net used to do exactly that and
    /// broke downgrade scenarios where a user briefly booted an older
    /// binary that still mapped the columns. Instead we rebuild the
    /// table preserving the column names but stripping their NOT NULL
    /// constraints and giving them harmless defaults. Old binaries that
    /// still read them see the defaults; new binaries (the [NotMapped]
    /// model) ignore them entirely.
    ///
    /// Idempotent: skips the rebuild when none of the legacy columns
    /// are present (already-clean schema) or when they're all already
    /// nullable (we've rebuilt before).
    /// </summary>
    private static void RelaxLegacyRootFolderColumns(SportarrDbContext db)
    {
        try
        {
            // Detect the broken legacy state: NOT NULL constraint AND no
            // default value (= every INSERT must supply this column).
            // Our rebuild keeps NOT NULL but adds a DEFAULT — that state
            // is fine and must NOT trigger another rebuild on the next
            // boot, so the predicate must include dflt_value IS NULL.
            var legacyColumns = new[] { "Accessible", "FreeSpace", "TotalSpace", "LastChecked" };
            var notNullCols = new List<string>();
            foreach (var col in legacyColumns)
            {
                var brokenCount = db.Database
                    .SqlQueryRaw<int>(
                        $"SELECT COUNT(*) FROM pragma_table_info('RootFolders') WHERE name='{col}' AND \"notnull\"=1 AND dflt_value IS NULL")
                    .AsEnumerable()
                    .FirstOrDefault();
                if (brokenCount > 0)
                {
                    notNullCols.Add(col);
                }
            }

            if (notNullCols.Count == 0)
            {
                return; // Already clean (or never had the broken columns).
            }

            Console.WriteLine(
                $"[Sportarr] Legacy RootFolders columns [{string.Join(", ", notNullCols)}] have NOT NULL constraints; rebuilding table to relax them (kept as nullable with defaults so downgrades stay compatible)...");

            // Defensively check which "newer" columns actually exist on the
            // source table. A legacy install missing
            // DefaultQualityProfileId / DefaultDownloadClientCategory would
            // crash the SELECT if we tried to read them — substitute NULL
            // for any column the source doesn't have.
            var qpExpr = HasColumn(db, "RootFolders", "DefaultQualityProfileId")
                ? "\"DefaultQualityProfileId\""
                : "NULL";
            var dccExpr = HasColumn(db, "RootFolders", "DefaultDownloadClientCategory")
                ? "\"DefaultDownloadClientCategory\""
                : "NULL";

            // Single-statement rebuild — EF wraps ExecuteSqlRaw in its
            // own transaction automatically, so BEGIN/COMMIT here would
            // conflict. The Accessible / FreeSpace / TotalSpace columns
            // remain in the schema (preserves downgrade compat with old
            // binaries that still mapped them) but now carry sane
            // DEFAULTs so INSERTs from the current [NotMapped] model
            // succeed.
            db.Database.ExecuteSqlRaw($@"
                CREATE TABLE ""RootFolders_new"" (
                    ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_RootFolders_new"" PRIMARY KEY AUTOINCREMENT,
                    ""Path"" TEXT NOT NULL,
                    ""Created"" TEXT NOT NULL,
                    ""DefaultQualityProfileId"" INTEGER NULL,
                    ""DefaultDownloadClientCategory"" TEXT NULL,
                    ""Accessible"" INTEGER NOT NULL DEFAULT 1,
                    ""FreeSpace"" INTEGER NOT NULL DEFAULT 0,
                    ""TotalSpace"" INTEGER NOT NULL DEFAULT 0,
                    ""LastChecked"" TEXT NULL
                );
                INSERT INTO ""RootFolders_new"" (
                    ""Id"", ""Path"", ""Created"",
                    ""DefaultQualityProfileId"", ""DefaultDownloadClientCategory""
                )
                SELECT
                    ""Id"", ""Path"", ""Created"",
                    {qpExpr}, {dccExpr}
                FROM ""RootFolders"";
                DROP TABLE ""RootFolders"";
                ALTER TABLE ""RootFolders_new"" RENAME TO ""RootFolders"";
            ");

            Console.WriteLine("[Sportarr] RootFolders table rebuilt; NOT NULL constraints on legacy columns now have defaults so EF inserts succeed");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sportarr] Warning: Could not relax legacy RootFolders columns: {ex.Message}");
        }
    }
}

using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Sportarr.Api.Data;

namespace Sportarr.Api.Tests.Migrations;

public class MotoGpPracticeFilterMigrationTests
{
    private readonly ITestOutputHelper _output;

    public MotoGpPracticeFilterMigrationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task SqliteMigrationAddsPracticeToMotoGpFilter()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261120102236_AddGrabHistoryReleaseChoice");

        // Some table columns come from startup safety nets rather than
        // migrations, so the rows are seeded with raw SQL.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "Leagues" ("Id", "Name", "Sport", "Added", "Monitored", "MonitoredSessionTypes") VALUES
            (1, 'MotoGP', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'Race,Practice 1'),
            (2, 'MotoGP', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'Practice 1,Practice'),
            (3, 'MotoGP', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'Race'),
            (4, 'MotoGP', 'Motorsport', '2026-01-01T00:00:00Z', 1, NULL),
            (5, 'MotoGP', 'Motorsport', '2026-01-01T00:00:00Z', 1, ''),
            (6, 'Formula 1', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'Race,Practice 1'),
            (7, 'MotoGP', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'race,practice 1'),
            (8, 'Moto2', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'Race,Practice 1'),
            (9, 'Moto3', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'Race,Practice 1'),
            (10, 'Moto2', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'race,practice 1'),
            (11, 'Moto2 World Championship', 'Motorsport', '2026-01-01T00:00:00Z', 1, 'Race,Practice 1')
            """);

        await migrator.MigrateAsync();

        var leagues = new Dictionary<int, string?>();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT \"Id\", \"MonitoredSessionTypes\" FROM \"Leagues\" ORDER BY \"Id\"";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            leagues[reader.GetInt32(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);

        leagues[1].Should().Be("Race,Practice 1,Practice");
        leagues[2].Should().Be("Practice 1,Practice");
        leagues[3].Should().Be("Race");
        leagues[4].Should().BeNull();
        leagues[5].Should().Be("");
        leagues[6].Should().Be("Race,Practice 1");
        leagues[7].Should().Be("race,practice 1,Practice");
        leagues[8].Should().Be("Race,Practice 1,Practice");
        leagues[9].Should().Be("Race,Practice 1,Practice");
        leagues[10].Should().Be("race,practice 1,Practice");
        leagues[11].Should().Be("Race,Practice 1,Practice");
    }

    [Fact]
    public async Task PostgresMigrationAddsPracticeToMotoGpFilter()
    {
        // The ILIKE filter checks are pinned to the migration's SQL so the
        // case-insensitive filter check is verified even without a database.
        var migration = new Sportarr.Api.Migrations.Postgres.Migrations.AddMotoGpPracticeToSessionFilters();
        var sql = migration.UpOperations.OfType<SqlOperation>().Single().Sql;
        sql.Should().Contain("ILIKE '%,Practice 1,%'");
        sql.Should().Contain("NOT ILIKE '%,Practice,%'");

        var connectionString = Environment.GetEnvironmentVariable("SPORTARR_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            _output.WriteLine("Skipped: SPORTARR_TEST_POSTGRES is not set");
            return;
        }

        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseNpgsql(connectionString).Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE "Leagues" ("Id" integer PRIMARY KEY, "Name" text, "MonitoredSessionTypes" text)
            """);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "Leagues" ("Id", "Name", "MonitoredSessionTypes") VALUES
            (1, 'MotoGP', 'Race,Practice 1'),
            (2, 'MotoGP', 'Practice 1,Practice'),
            (3, 'MotoGP', 'Race'),
            (4, 'MotoGP', NULL),
            (5, 'Formula 1', 'Race,Practice 1'),
            (6, 'MotoGP', 'race,practice 1'),
            (7, 'Moto2', 'Race,Practice 1'),
            (8, 'Moto3', 'Race,Practice 1'),
            (9, 'Moto2', 'race,practice 1'),
            (10, 'Moto2 World Championship', 'Race,Practice 1')
            """);

        await db.Database.ExecuteSqlRawAsync(sql);

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT \"Id\", \"MonitoredSessionTypes\" FROM \"Leagues\" ORDER BY \"Id\"";
        var rows = new Dictionary<int, string?>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows[reader.GetInt32(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);

        rows[1].Should().Be("Race,Practice 1,Practice");
        rows[2].Should().Be("Practice 1,Practice");
        rows[3].Should().Be("Race");
        rows[4].Should().BeNull();
        rows[5].Should().Be("Race,Practice 1");
        rows[6].Should().Be("race,practice 1,Practice");
        rows[7].Should().Be("Race,Practice 1,Practice");
        rows[8].Should().Be("Race,Practice 1,Practice");
        rows[9].Should().Be("race,practice 1,Practice");
        rows[10].Should().Be("Race,Practice 1,Practice");
    }
}

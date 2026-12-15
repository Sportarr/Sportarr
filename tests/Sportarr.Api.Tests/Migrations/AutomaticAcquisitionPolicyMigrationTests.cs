using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Models;

namespace Sportarr.Api.Tests.Migrations;

/// <summary>
/// The per-league acquisition window columns and DvrRecordings.IsAutomatic
/// come from one migration per provider, dated after the latest migration on
/// dev. PendingReleases.IsPack stays in PreservePendingPackIntent, so the
/// new migration holds only its own five columns. The snapshots match the
/// model, so the next scaffolded migration holds only its own change.
/// </summary>
public class AutomaticAcquisitionPolicyMigrationTests
{
    private static readonly (string Table, string Column)[] NewColumns =
    {
        ("Leagues", "AutomaticMissingEnabled"),
        ("Leagues", "AutomaticMissingMaxAgeDays"),
        ("Leagues", "AutomaticUpgradeEnabled"),
        ("Leagues", "AutomaticUpgradeMaxAgeDays"),
        ("DvrRecordings", "IsAutomatic"),
    };

    [Fact]
    public async Task AFreshSqliteDatabase_GetsTheColumnsFromTheMigrations()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);

        await db.Database.MigrateAsync();

        foreach (var (table, column) in NewColumns)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'";
            (await command.ExecuteScalarAsync()).Should().Be(1L, $"{table}.{column}");
        }
        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(m => m.EndsWith("_AddAutomaticAcquisitionPolicy"));
    }

    [Fact]
    public async Task ALegacySqliteDatabase_GetsTheColumnsFromTheSafetyNet()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        foreach (var (table, column) in NewColumns)
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE {table} DROP COLUMN {column}");

        Sportarr.Api.Startup.DatabaseInitializer.EnsureCriticalColumns(db);

        foreach (var (table, column) in NewColumns)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'";
            (await command.ExecuteScalarAsync()).Should().Be(1L, $"{table}.{column}");
        }
    }

    [Fact]
    public async Task TheColumnsCarryTheDefaultsThatPreserveExistingBehavior()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.MigrateAsync();

        // Enabled and unlimited: a league that never heard of the windows
        // keeps exactly the behavior it had before them.
        (await ColumnDefaultAsync(connection, "Leagues", "AutomaticMissingEnabled")).Should().Be("1");
        (await ColumnDefaultAsync(connection, "Leagues", "AutomaticMissingMaxAgeDays")).Should().Be("0");
        (await ColumnDefaultAsync(connection, "Leagues", "AutomaticUpgradeEnabled")).Should().Be("1");
        (await ColumnDefaultAsync(connection, "Leagues", "AutomaticUpgradeMaxAgeDays")).Should().Be("0");
        (await ColumnDefaultAsync(connection, "DvrRecordings", "IsAutomatic")).Should().Be("0");

        // A new league round-trips the same defaults through the model. The
        // bare migration chain leaves the legacy Leagues columns (AlternateName,
        // RootFolderId, Tags and the rest) to the startup safety nets, so the
        // round-trip runs on a model-built database instead.
        await using var roundTripConnection = new SqliteConnection("Data Source=:memory:");
        await roundTripConnection.OpenAsync();
        await using var roundTripDb = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(roundTripConnection).Options);
        await roundTripDb.Database.EnsureCreatedAsync();

        roundTripDb.Leagues.Add(new League { Name = "Defaults", Sport = "Fighting" });
        await roundTripDb.SaveChangesAsync();
        roundTripDb.ChangeTracker.Clear();
        var league = await roundTripDb.Leagues.SingleAsync();
        league.AutomaticMissingEnabled.Should().BeTrue();
        league.AutomaticMissingMaxAgeDays.Should().Be(0);
        league.AutomaticUpgradeEnabled.Should().BeTrue();
        league.AutomaticUpgradeMaxAgeDays.Should().Be(0);
    }

    [Fact]
    public void TheSqliteSnapshot_MatchesTheModel()
    {
        using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);

        db.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void ThePostgresSnapshot_MatchesTheModel()
    {
        using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=x;Password=x",
                npgsql => npgsql.MigrationsAssembly("Sportarr.Migrations.Postgres")).Options);

        db.Database.GetMigrations().Should().Contain(m => m.EndsWith("_AddAutomaticAcquisitionPolicy"));
        db.Database.GetMigrations().Should().Contain(m => m.EndsWith("_PreservePendingPackIntent"));
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }

    private static async Task<string?> ColumnDefaultAsync(SqliteConnection connection, string table, string column)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT dflt_value FROM pragma_table_info('{table}') WHERE name='{column}'";
        var value = await command.ExecuteScalarAsync();
        return value?.ToString();
    }
}

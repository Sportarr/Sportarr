using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;

namespace Sportarr.Api.Tests.Migrations;

/// <summary>
/// EventFiles.MediaProbedAt comes from a migration on both providers. The
/// snapshots must match the model, so the next scaffolded migration holds
/// only its own change.
/// </summary>
public class MediaProbedAtMigrationTests
{
    [Fact]
    public async Task AFreshSqliteDatabase_GetsTheColumnFromTheMigrations()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);

        await db.Database.MigrateAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='MediaProbedAt'";
        (await command.ExecuteScalarAsync()).Should().Be(1L);
        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(m => m.EndsWith("_AddEventFileMediaProbedAt"));
    }

    [Fact]
    public async Task ALegacySqliteDatabase_GetsTheColumnFromTheSafetyNet()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE EventFiles DROP COLUMN MediaProbedAt");

        Sportarr.Api.Startup.DatabaseInitializer.EnsureCriticalColumns(db);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('EventFiles') WHERE name='MediaProbedAt'";
        (await command.ExecuteScalarAsync()).Should().Be(1L);
    }

    [Fact]
    public async Task ASqliteDatabaseWithTheColumnButNoHistoryRow_StillMigrates()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.MigrateAsync();
        // The safety net can add the column before the migration is recorded.
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" LIKE '%_AddEventFileMediaProbedAt'");

        Sportarr.Api.Startup.DatabaseInitializer.ReconcileExistingColumnMigrations(db);
        var migrate = () => db.Database.MigrateAsync();

        await migrate.Should().NotThrowAsync("an existing column must not fail the ADD COLUMN");
        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(m => m.EndsWith("_AddEventFileMediaProbedAt"));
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

        db.Database.GetMigrations().Should().Contain(m => m.EndsWith("_AddEventFileMediaProbedAt"));
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
}

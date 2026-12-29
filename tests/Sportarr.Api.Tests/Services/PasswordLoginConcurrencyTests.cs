using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A password login takes time, because it makes a slow hash. Another
/// request can save the settings in that time. The login must see that
/// save, and it must not undo it.
///
/// The tests run on SQLite, as the app does. The login writes the stronger
/// hash with a condition on the row, and the plain in-memory database has
/// no such write.
/// </summary>
public class PasswordLoginConcurrencyTests : IAsyncLifetime
{
    private const string Username = "owner";
    private const string Password = "correct horse";
    private const int CurrentRounds = 210000;
    private const int OldRounds = 10000;

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), $"login-{Guid.NewGuid():N}");
    private readonly Hooks _hooks = new();
    private ConfigService _config = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await using var db = NewContext();
        await db.Database.EnsureCreatedAsync();
        _config = new ConfigService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath }).Build(),
            Mock.Of<ILogger<ConfigService>>());
    }

    public async Task DisposeAsync()
    {
        await _connection.DisposeAsync();
        Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public async Task The_second_look_of_a_login_sees_a_password_that_another_request_changed()
    {
        await StoreAsync(CurrentRounds);
        await using var db = NewContext();
        var login = new SimpleAuthService(db, _config, new HookLogger(_hooks));

        var first = await login.ValidateCredentialsAsync(Username, Password);
        var (newHash, newSalt) = HashOf("another password", CurrentRounds);
        await ChangeStoredAsync(copy =>
        {
            copy.PasswordHash = newHash;
            copy.PasswordSalt = newSalt;
        });
        // The login asks again after it has made its session, with the same service.
        var second = await login.ValidateCredentialsAsync(Username, Password);

        first.Should().BeTrue();
        second.Should().BeFalse("the second look must read the row again, not the copy of the first look");
    }

    [Fact]
    public async Task A_login_with_an_old_hash_stores_a_stronger_one_and_changes_nothing_else()
    {
        var before = await StoreAsync(OldRounds);
        await using var db = NewContext();

        var valid = await new SimpleAuthService(db, _config, new HookLogger(_hooks)).ValidateCredentialsAsync(Username, Password);

        valid.Should().BeTrue();
        var after = await StoredAsync();
        after.PasswordIterations.Should().Be(CurrentRounds);
        after.PasswordHash.Should().NotBe(before.PasswordHash);
        after.Should().BeEquivalentTo(before, options => options
            .Excluding(s => s.PasswordHash).Excluding(s => s.PasswordSalt).Excluding(s => s.PasswordIterations));
        var config = await _config.GetConfigAsync();
        config.PasswordHash.Should().Be(after.PasswordHash);
        config.PasswordSalt.Should().Be(after.PasswordSalt);
        config.PasswordIterations.Should().Be(CurrentRounds);

        // The stronger hash is the hash of the same password.
        await using var later = NewContext();
        (await new SimpleAuthService(later, _config, new HookLogger(_hooks)).ValidateCredentialsAsync(Username, Password)).Should().BeTrue();
    }

    [Fact]
    public async Task The_stronger_hash_does_not_undo_a_save_that_another_request_made_in_between()
    {
        await StoreAsync(OldRounds);
        await using var db = NewContext();
        // The login has found the password right and makes the stronger
        // hash. In that time another request saves two other settings.
        _hooks.OnLogLine = line =>
        {
            if (!line.Contains("Password validation result: True", StringComparison.Ordinal)) return;
            _hooks.OnLogLine = null;
            ChangeStoredAsync(copy =>
            {
                copy.AuthenticationRequired = "disabledforlocaladdresses";
                copy.TrustedProxies = "10.9.8.7";
            }).GetAwaiter().GetResult();
        };

        var valid = await new SimpleAuthService(db, _config, new HookLogger(_hooks)).ValidateCredentialsAsync(Username, Password);

        valid.Should().BeTrue();
        var after = await StoredAsync();
        after.AuthenticationRequired.Should().Be("disabledforlocaladdresses", "the login must not write the block back that it read at its start");
        after.TrustedProxies.Should().Be("10.9.8.7");
        after.PasswordIterations.Should().Be(CurrentRounds, "the stronger hash goes into the row as the save left it");
    }

    [Fact]
    public async Task The_stronger_hash_goes_into_the_row_as_it_is_now_also_when_the_request_read_the_row_before()
    {
        await StoreAsync(OldRounds);
        await using var db = NewContext();
        // The gate reads the settings row before a Basic sign-in checks
        // the password, and the database context keeps that row.
        _ = await db.AppSettings.FirstAsync();
        _hooks.OnLogLine = line =>
        {
            if (!line.Contains("Password validation result: True", StringComparison.Ordinal)) return;
            _hooks.OnLogLine = null;
            ChangeStoredAsync(copy => copy.AuthenticationRequired = "disabledforlocaladdresses").GetAwaiter().GetResult();
        };

        var valid = await new SimpleAuthService(db, _config, new HookLogger(_hooks)).ValidateCredentialsAsync(Username, Password);

        valid.Should().BeTrue();
        var after = await StoredAsync();
        after.AuthenticationRequired.Should().Be("disabledforlocaladdresses");
        after.PasswordIterations.Should().Be(CurrentRounds, "the login must read the row again and not take the row that the context keeps");
    }

    [Fact]
    public async Task The_stronger_hash_does_not_bring_back_a_password_that_another_request_changed()
    {
        await StoreAsync(OldRounds);
        await using var db = NewContext();
        var (newHash, newSalt) = HashOf("another password", CurrentRounds);
        _hooks.OnLogLine = line =>
        {
            if (!line.Contains("Password validation result: True", StringComparison.Ordinal)) return;
            _hooks.OnLogLine = null;
            ChangeStoredAsync(copy =>
            {
                copy.PasswordHash = newHash;
                copy.PasswordSalt = newSalt;
                copy.PasswordIterations = CurrentRounds;
            }).GetAwaiter().GetResult();
        };

        await new SimpleAuthService(db, _config, new HookLogger(_hooks)).ValidateCredentialsAsync(Username, Password);

        var after = await StoredAsync();
        after.PasswordHash.Should().Be(newHash, "the new password stays");
        after.PasswordSalt.Should().Be(newSalt);
        (await _config.GetConfigAsync()).PasswordIterations.Should().Be(OldRounds, "the file is not touched either");
    }

    [Fact]
    public async Task A_save_that_lands_just_before_the_write_of_the_stronger_hash_wins()
    {
        await StoreAsync(OldRounds);
        await using var db = NewContext();
        var reachedTheWrite = false;
        // The login has read the row again. Another request then saves a setting.
        _hooks.BeforeSettingsRowUpdate = () =>
        {
            reachedTheWrite = true;
            ChangeStoredAsync(copy => copy.AuthenticationRequired = "disabledforlocaladdresses").GetAwaiter().GetResult();
        };

        var valid = await new SimpleAuthService(db, _config, new HookLogger(_hooks)).ValidateCredentialsAsync(Username, Password);

        valid.Should().BeTrue("the sign-in stands when the upgrade of the hash does not happen");
        reachedTheWrite.Should().BeTrue();
        var after = await StoredAsync();
        after.AuthenticationRequired.Should().Be("disabledforlocaladdresses", "the write must not go over a row that changed after it was read");
        after.PasswordIterations.Should().Be(OldRounds, "the next sign-in upgrades the hash");
        (await _config.GetConfigAsync()).PasswordIterations.Should().Be(OldRounds);
    }

    [Fact]
    public async Task The_stronger_hash_does_not_go_into_a_file_that_holds_a_newer_password()
    {
        await StoreAsync(OldRounds);
        await using var db = NewContext();
        var config = await _config.GetConfigAsync();
        var (newHash, newSalt) = HashOf("another password", CurrentRounds);
        // A save has written the new password to config.xml. Its copy to the database comes next.
        _hooks.BeforeSettingsRowUpdate = () =>
        {
            config.PasswordHash = newHash;
            config.PasswordSalt = newSalt;
            config.PasswordIterations = CurrentRounds;
        };

        await new SimpleAuthService(db, _config, new HookLogger(_hooks)).ValidateCredentialsAsync(Username, Password);

        (await _config.GetConfigAsync()).PasswordHash.Should().Be(newHash);
        (await _config.GetConfigAsync()).PasswordSalt.Should().Be(newSalt);
    }

    /// <summary>
    /// Stores the password in the settings row and in config.xml, as a save does.
    /// </summary>
    private async Task<SecuritySettings> StoreAsync(int rounds)
    {
        var (hash, salt) = HashOf(Password, rounds);
        var stored = new SecuritySettings
        {
            AuthenticationMethod = "forms",
            AuthenticationRequired = "enabled",
            Username = Username,
            ApiKey = "testkey",
            TrustedProxies = "",
            PasswordHash = hash,
            PasswordSalt = salt,
            PasswordIterations = rounds,
        };

        await using var db = NewContext();
        db.AppSettings.Add(new AppSettings { Id = 1, SecuritySettings = JsonSerializer.Serialize(stored) });
        await db.SaveChangesAsync();
        await _config.UpdateConfigAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.Username = Username;
            config.PasswordHash = hash;
            config.PasswordSalt = salt;
            config.PasswordIterations = rounds;
        });
        return stored;
    }

    private async Task<SecuritySettings> StoredAsync()
    {
        await using var db = NewContext();
        var row = await db.AppSettings.AsNoTracking().FirstAsync();
        return JsonSerializer.Deserialize<SecuritySettings>(row.SecuritySettings)!;
    }

    /// <summary>
    /// Another request changes the row, through a database context of its own.
    /// </summary>
    private async Task ChangeStoredAsync(Action<SecuritySettings> change)
    {
        await using var db = NewContext();
        var row = await db.AppSettings.FirstAsync();
        var copy = JsonSerializer.Deserialize<SecuritySettings>(row.SecuritySettings)!;
        change(copy);
        row.SecuritySettings = JsonSerializer.Serialize(copy);
        await db.SaveChangesAsync();
    }

    private SportarrDbContext NewContext() => new(new DbContextOptionsBuilder<SportarrDbContext>()
        .UseSqlite(_connection)
        .AddInterceptors(new SettingsRowUpdateHook(_hooks))
        .Options);

    private static (string Hash, string Salt) HashOf(string password, int rounds)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = KeyDerivation.Pbkdf2(password, salt, KeyDerivationPrf.HMACSHA512, rounds, 32);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    private sealed class Hooks
    {
        public Action<string>? OnLogLine { get; set; }
        public Action? BeforeSettingsRowUpdate { get; set; }
    }

    private sealed class HookLogger(Hooks hooks) : ILogger<SimpleAuthService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            hooks.OnLogLine?.Invoke(formatter(state, exception));
    }

    /// <summary>
    /// Runs the hook just before a set-based update of the settings row reaches the database.
    /// </summary>
    private sealed class SettingsRowUpdateHook(Hooks hooks) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE \"AppSettings\"", StringComparison.Ordinal))
            {
                // One time only. The hook itself can write the same row.
                var hook = hooks.BeforeSettingsRowUpdate;
                hooks.BeforeSettingsRowUpdate = null;
                hook?.Invoke();
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

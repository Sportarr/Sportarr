using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.SingleSignOn;
using Sportarr.Api.Startup;
using Xunit;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// A change that signs everybody out moves the gate to a new generation, in
/// the write that changes the gate's copy of the settings. A session says
/// which generation it was made for. So a session from before the change is
/// not valid, also when its row could not be removed.
/// </summary>
public class SessionGenerationTests : IDisposable
{
    private const string Ip = "192.168.1.50";
    private const string Agent = "TestBrowser/1.0";

    private readonly string _database = $"sessions-{Guid.NewGuid():N}";
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), $"sessions-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dataPath))
        {
            Directory.Delete(_dataPath, recursive: true);
        }
    }

    private SportarrDbContext NewContext() =>
        new(new DbContextOptionsBuilder<SportarrDbContext>().UseInMemoryDatabase(_database).Options);

    private SessionService Sessions(SportarrDbContext db) => new(db, Mock.Of<ILogger<SessionService>>());

    private Task StoreCopyAsync(SecuritySettings copy) => StoreCopyTextAsync(JsonSerializer.Serialize(copy));

    private async Task StoreCopyTextAsync(string copy)
    {
        await using var db = NewContext();
        var row = await db.AppSettings.FirstOrDefaultAsync();
        if (row == null)
        {
            row = new AppSettings { Id = 1 };
            db.AppSettings.Add(row);
        }

        row.SecuritySettings = copy;
        await db.SaveChangesAsync();
    }

    private async Task<SecuritySettings> CopyAsync()
    {
        await using var db = NewContext();
        return JsonSerializer.Deserialize<SecuritySettings>((await db.AppSettings.AsNoTracking().FirstAsync()).SecuritySettings)!;
    }

    private async Task<bool> IsValidAsync(string sessionId)
    {
        await using var db = NewContext();
        return (await Sessions(db).ValidateSessionAsync(sessionId, Ip, Agent)).IsValid;
    }

    private async Task<string> SignInAsync()
    {
        await using var db = NewContext();
        return await Sessions(db).CreateSessionAsync("owner", Ip, Agent, rememberMe: false);
    }

    [Fact]
    public async Task An_install_from_before_the_generations_keeps_its_sessions_and_its_session_ids()
    {
        // The copy of an earlier version has no generation, and its sessions have plain ids.
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "forms" });
        const string old = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        await using (var db = NewContext())
        {
            db.AuthSessions.Add(new AuthSession { SessionId = old, Username = "owner", IpAddress = Ip, UserAgent = Agent, ExpiresAt = DateTime.UtcNow.AddDays(7) });
            await db.SaveChangesAsync();
        }

        (await IsValidAsync(old)).Should().BeTrue("an update must not sign anybody out");
        var made = await SignInAsync();
        made.Should().MatchRegex("^[0-9A-F]{64}$", "in generation 0 a session id is what it was before");
        (await IsValidAsync(made)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{not json")]
    public async Task With_no_copy_that_can_be_read_the_gate_is_in_generation_0(string? copy)
    {
        // Null stands for an install with no settings row at all.
        if (copy != null)
        {
            await StoreCopyTextAsync(copy);
        }

        var made = await SignInAsync();

        made.Should().MatchRegex("^[0-9A-F]{64}$");
        (await IsValidAsync(made)).Should().BeTrue();
    }

    [Fact]
    public async Task A_session_carries_the_generation_that_it_was_made_for()
    {
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 3 });

        var made = await SignInAsync();

        made.Should().MatchRegex("^3\\.[0-9A-F]{64}$");
        (await IsValidAsync(made)).Should().BeTrue();
    }

    [Fact]
    public async Task A_session_of_an_earlier_generation_is_not_valid_although_its_row_is_still_there()
    {
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 1 });
        var before = await SignInAsync();

        // The write that takes a way in away adds one. No session row is removed here.
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 2 });

        (await IsValidAsync(before)).Should().BeFalse();
        await using (var db = NewContext())
        {
            (await db.AuthSessions.CountAsync()).Should().Be(1, "the gate only reads here, the row goes with the next cleanup");
        }

        var after = await SignInAsync();
        after.Should().StartWith("2.");
        (await IsValidAsync(after)).Should().BeTrue();
    }

    [Fact]
    public async Task A_session_of_a_later_generation_is_not_valid_either()
    {
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 3 });
        var made = await SignInAsync();

        // A copy with a lower number, such as one from an older backup, is another generation too.
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 1 });

        (await IsValidAsync(made)).Should().BeFalse();
    }

    [Fact]
    public async Task A_plain_session_id_from_generation_0_is_not_valid_in_a_later_generation()
    {
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "forms" });
        var plain = await SignInAsync();

        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 1 });

        (await IsValidAsync(plain)).Should().BeFalse();
    }

    [Fact]
    public async Task Another_number_in_front_of_a_session_id_does_not_make_it_valid_again()
    {
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 1 });
        var before = await SignInAsync();
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 2 });

        // The id is the key of the row. With another number it names no row.
        (await IsValidAsync("2." + before[2..])).Should().BeFalse();
        (await IsValidAsync(before[2..])).Should().BeFalse();
    }

    [Theory]
    [InlineData("12.ABCDEF", 12)]
    [InlineData("1.ABCDEF", 1)]
    [InlineData("ABCDEF", 0)]
    [InlineData(".ABCDEF", 0)]
    [InlineData("-1.ABCDEF", 0)]
    [InlineData("+1.ABCDEF", 0)]
    [InlineData(" 1.ABCDEF", 0)]
    [InlineData("1e3.ABCDEF", 0)]
    [InlineData("99999999999999999999.ABCDEF", 0)]
    [InlineData("", 0)]
    public void The_generation_of_a_session_id_is_the_whole_number_before_its_first_dot(string sessionId, int expected)
    {
        SessionService.GenerationOf(sessionId).Should().Be(expected);
    }

    [Fact]
    public void A_session_id_gets_a_number_in_front_only_from_generation_1_on()
    {
        SessionService.WithGeneration(0, "ABCDEF").Should().Be("ABCDEF");
        SessionService.WithGeneration(7, "ABCDEF").Should().Be("7.ABCDEF");
    }

    [Fact]
    public async Task A_new_password_and_a_new_username_keep_the_generation_and_the_account_keys_of_the_copy()
    {
        // A copy that lost its generation would bring every session back that an earlier change ended.
        await StoreCopyAsync(new SecuritySettings
        {
            AuthenticationMethod = "sso",
            SsoAllowPassword = true,
            SessionGeneration = 4,
            SsoAccountKeys = ["key-of-jane"],
        });
        var config = new ConfigService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath }).Build(),
            Mock.Of<ILogger<ConfigService>>());

        await using (var db = NewContext())
        {
            await new SimpleAuthService(db, config, Mock.Of<ILogger<SimpleAuthService>>()).SetCredentialsAsync("owner", "correct horse");
        }

        var afterPassword = await CopyAsync();
        afterPassword.Username.Should().Be("owner");
        afterPassword.SessionGeneration.Should().Be(4);
        afterPassword.SsoAccountKeys.Should().Equal("key-of-jane");
        afterPassword.SsoAllowPassword.Should().BeTrue();

        await using (var db = NewContext())
        {
            await new SimpleAuthService(db, config, Mock.Of<ILogger<SimpleAuthService>>()).SetUsernameAsync("boss");
        }

        var afterUsername = await CopyAsync();
        afterUsername.Username.Should().Be("boss");
        afterUsername.SessionGeneration.Should().Be(4);
        afterUsername.SsoAccountKeys.Should().Equal("key-of-jane");
    }

    // ---- A very long User-Agent ----

    [Fact]
    public async Task A_browser_with_a_very_long_user_agent_gets_a_session_that_stays_valid()
    {
        var agent = "Mozilla/5.0 " + new string('A', 600);
        string made;
        await using (var db = NewContext())
        {
            made = await Sessions(db).CreateSessionAsync("owner", Ip, agent, rememberMe: false);
        }

        await using (var db = NewContext())
        {
            // The session row of PostgreSQL takes 500 characters. SQLite takes any length.
            (await db.AuthSessions.AsNoTracking().SingleAsync()).UserAgent.Should().HaveLength(500);
            (await Sessions(db).ValidateSessionAsync(made, Ip, agent)).IsValid.Should().BeTrue();
            // Another browser is still another browser.
            (await Sessions(db).ValidateSessionAsync(made, Ip, "Mozilla/5.0 " + new string('B', 600))).IsValid.Should().BeFalse();
            (await Sessions(db).ValidateSessionAsync(made, Ip, Agent)).IsValid.Should().BeFalse();
        }
    }

    [Fact]
    public async Task A_session_from_before_with_a_whole_long_user_agent_in_its_row_stays_valid()
    {
        // SQLite kept the whole text. An update must not sign that browser out.
        var agent = "Mozilla/5.0 " + new string('A', 600);
        await using (var db = NewContext())
        {
            db.AuthSessions.Add(new AuthSession { SessionId = "ABCDEF0123", Username = "owner", IpAddress = Ip, UserAgent = agent, ExpiresAt = DateTime.UtcNow.AddDays(7) });
            await db.SaveChangesAsync();
        }

        await using (var later = NewContext())
        {
            (await Sessions(later).ValidateSessionAsync("ABCDEF0123", Ip, agent)).IsValid.Should().BeTrue();
        }
    }

    [Fact]
    public void A_cut_user_agent_does_not_end_in_half_a_character_pair()
    {
        // The smiling face takes two places, 500 and 501.
        var agent = new string('A', 499) + "\U0001F600" + "tail";

        SessionService.ClipUserAgent(agent).Should().Be(new string('A', 499));
        SessionService.ClipUserAgent("short").Should().Be("short");
        SessionService.ClipUserAgent(new string('A', 500)).Should().HaveLength(500);
        SessionService.ClipUserAgent(new string('A', 501)).Should().HaveLength(500);
    }

    // ---- The write of the copy at startup ----

    private static Config FileWithSingleSignOn(bool allowPassword, params string[] subjects) => new()
    {
        AuthenticationMethod = "Sso",
        AuthenticationRequired = "Enabled",
        Username = "owner",
        PasswordHash = "hash",
        PasswordSalt = "salt",
        PasswordIterations = 210000,
        ApiKey = "0123456789abcdef0123456789abcdef",
        CertificateValidation = "DisabledForLocalAddresses",
        TrustedProxies = "10.0.0.2",
        SsoProviderType = "oidc",
        SsoIssuer = "https://id.test/",
        SsoAllowPassword = allowPassword,
        SsoAccounts = subjects.Select(subject => new SsoAccount { ProviderKey = "https://id.test/", Subject = subject, Label = subject }).ToList(),
    };

    // What the app does with the copy at each start, with the file as it is then.
    private async Task<int> StartAsync(Config file)
    {
        await using var db = NewContext();
        var row = await db.AppSettings.FirstOrDefaultAsync();
        if (row == null)
        {
            row = new AppSettings { Id = 1 };
            db.AppSettings.Add(row);
        }

        return await SsoGateCopy.WriteAtStartupAsync(db, row, file);
    }

    private async Task<int> SessionRowsAsync()
    {
        await using var db = NewContext();
        return await db.AuthSessions.CountAsync();
    }

    [Fact]
    public async Task The_start_writes_every_value_that_the_gate_reads_from_the_file()
    {
        var file = FileWithSingleSignOn(allowPassword: true, "subject-jane");
        file.ExternalAuthLegacyProxyTrust = true;
        file.Password = "a plain password that must not get into the copy";

        (await StartAsync(file)).Should().Be(0, "a first start has no session to end");

        var copy = await CopyAsync();
        copy.AuthenticationMethod.Should().Be("sso");
        copy.AuthenticationRequired.Should().Be("enabled");
        copy.Username.Should().Be("owner");
        copy.Password.Should().BeEmpty();
        copy.PasswordHash.Should().Be("hash");
        copy.PasswordSalt.Should().Be("salt");
        copy.PasswordIterations.Should().Be(210000);
        copy.ApiKey.Should().Be("0123456789abcdef0123456789abcdef");
        copy.CertificateValidation.Should().Be("disabledforlocaladdresses");
        copy.TrustedProxies.Should().Be("10.0.0.2");
        copy.LegacyProxyTrust.Should().BeTrue();
        copy.SsoAllowPassword.Should().BeTrue();
        copy.SsoAccountKeys.Should().ContainSingle();
        copy.SessionGeneration.Should().BeGreaterThan(0, "with no copy to compare with, the count starts");
        copy.Sso.Should().BeNull("the client secret stays in config.xml");
    }

    [Fact]
    public async Task The_start_fills_in_what_a_short_file_leaves_out()
    {
        (await StartAsync(new Config { AuthenticationMethod = "None", AuthenticationRequired = "DisabledForLocalAddresses", PasswordIterations = 0 })).Should().Be(0);

        var copy = await CopyAsync();
        copy.AuthenticationMethod.Should().Be("none");
        copy.AuthenticationRequired.Should().Be("disabledforlocaladdresses");
        copy.PasswordIterations.Should().Be(10000, "a file with no count means the count of the first versions");
        copy.SsoAllowPassword.Should().BeFalse();
        copy.SsoAccountKeys.Should().BeNull();
    }

    [Fact]
    public async Task A_start_with_the_same_file_signs_nobody_out()
    {
        var file = FileWithSingleSignOn(allowPassword: true, "subject-jane");
        await StartAsync(file);
        var first = await CopyAsync();
        var session = await SignInAsync();

        (await StartAsync(file)).Should().Be(0);
        (await StartAsync(file)).Should().Be(0);

        var again = await CopyAsync();
        again.SessionGeneration.Should().Be(first.SessionGeneration, "a start that takes no way in away keeps the generation");
        again.SsoAccountKeys.Should().Equal(first.SsoAccountKeys);
        (await IsValidAsync(session)).Should().BeTrue();
        (await SessionRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_start_ends_every_session_when_the_file_took_a_way_in_away()
    {
        var file = FileWithSingleSignOn(allowPassword: true, "subject-jane", "subject-bob");
        await StartAsync(file);
        var generation = (await CopyAsync()).SessionGeneration;
        var first = await SignInAsync();
        var second = await SignInAsync();

        // The file changed while the app was stopped. The copy still allowed the password.
        file.SsoAllowPassword = false;
        (await StartAsync(file)).Should().Be(2);

        var copy = await CopyAsync();
        copy.SsoAllowPassword.Should().BeFalse();
        copy.SessionGeneration.Should().Be(generation + 1);
        (await IsValidAsync(first)).Should().BeFalse();
        (await IsValidAsync(second)).Should().BeFalse();
        (await SessionRowsAsync()).Should().Be(0);

        // Then an account leaves the list in the file.
        var third = await SignInAsync();
        file.SsoAccounts.RemoveAt(1);
        (await StartAsync(file)).Should().Be(1);

        (await CopyAsync()).SessionGeneration.Should().Be(generation + 2);
        (await IsValidAsync(third)).Should().BeFalse();
    }

    // The copy as the release before single sign-on writes it at its start.
    // It has neither of the two gate values and no flag for the password.
    private static string CopyOfTheReleaseBefore(string method) =>
        $$"""{"AuthenticationMethod":"{{method}}","AuthenticationRequired":"enabled","ApiKey":"k","CertificateValidation":"enabled","TrustedProxies":"","LegacyProxyTrust":false,"Username":"owner","Password":"","PasswordHash":"hash","PasswordSalt":"salt","PasswordIterations":210000}""";

    [Fact]
    public async Task An_update_from_the_release_before_keeps_the_sessions_of_an_install_without_single_sign_on()
    {
        await StoreCopyTextAsync(CopyOfTheReleaseBefore("forms"));
        var session = await SignInAsync();
        var file = new Config { AuthenticationMethod = "Forms", AuthenticationRequired = "Enabled", Username = "owner", PasswordHash = "hash", PasswordSalt = "salt", PasswordIterations = 210000 };

        (await StartAsync(file)).Should().Be(0, "an update must not sign anybody out");

        (await CopyAsync()).SessionGeneration.Should().Be(0);
        (await IsValidAsync(session)).Should().BeTrue();
        (await SessionRowsAsync()).Should().Be(1);

        // The next start and the one after it change nothing either.
        (await StartAsync(file)).Should().Be(0);
        (await IsValidAsync(session)).Should().BeTrue();
    }

    [Fact]
    public async Task A_step_back_to_the_release_before_and_forward_again_ends_the_sessions_that_it_made()
    {
        // Single sign-on is on, and the stored password is turned off.
        var file = FileWithSingleSignOn(allowPassword: false, "subject-jane");
        await StartAsync(file);

        // The release before does not know single sign-on. It writes its own
        // copy at its start, it takes the stored password although that is
        // turned off, and its session ids are plain.
        await StoreCopyTextAsync(CopyOfTheReleaseBefore("sso"));
        var madeByTheReleaseBefore = await SignInAsync();
        madeByTheReleaseBefore.Should().MatchRegex("^[0-9A-F]{64}$");
        (await IsValidAsync(madeByTheReleaseBefore)).Should().BeTrue("this is the state while the release before runs");

        (await StartAsync(file)).Should().Be(1);

        (await CopyAsync()).SessionGeneration.Should().BeGreaterThan(0, "single sign-on never runs in generation 0");
        (await IsValidAsync(madeByTheReleaseBefore)).Should().BeFalse();

        // The removal of a row can fail. The number in the copy must refuse the session by itself.
        await using (var db = NewContext())
        {
            db.AuthSessions.Add(new AuthSession { SessionId = madeByTheReleaseBefore, Username = "owner", IpAddress = Ip, UserAgent = Agent, ExpiresAt = DateTime.UtcNow.AddDays(7) });
            await db.SaveChangesAsync();
        }

        (await IsValidAsync(madeByTheReleaseBefore)).Should().BeFalse();

        // The next start finds the copy of this version, and signs nobody out again.
        var after = await SignInAsync();
        (await StartAsync(file)).Should().Be(0);
        (await IsValidAsync(after)).Should().BeTrue();
    }

    [Fact]
    public async Task A_session_from_the_time_of_single_sign_on_is_not_good_after_the_release_before_changed_the_method()
    {
        // The install came from the release before with the password method. Its sessions have no number.
        await StoreCopyTextAsync(CopyOfTheReleaseBefore("forms"));
        var passwordFile = new Config { AuthenticationMethod = "Forms", AuthenticationRequired = "Enabled", Username = "owner", PasswordHash = "hash", PasswordSalt = "salt", PasswordIterations = 210000 };
        await StartAsync(passwordFile);
        var fromThePassword = await SignInAsync();
        fromThePassword.Should().MatchRegex("^[0-9A-F]{64}$");

        // Single sign-on comes on with the password allowed. No way in goes away, but the count must start.
        var file = FileWithSingleSignOn(allowPassword: true, "subject-jane");
        (await StartAsync(file)).Should().Be(1, "single sign-on never runs in generation 0");
        var generation = (await CopyAsync()).SessionGeneration;
        generation.Should().BeGreaterThan(0);
        (await IsValidAsync(fromThePassword)).Should().BeFalse();
        var jane = await SignInAsync();
        jane.Should().StartWith($"{generation}.");

        // The release before runs. The person picks the password method on its settings page, and
        // it writes its copy with no number. Then this version starts again.
        await StoreCopyTextAsync(CopyOfTheReleaseBefore("forms"));
        var madeByTheReleaseBefore = await SignInAsync();
        (await StartAsync(passwordFile)).Should().Be(0, "the password is the way in on both sides");

        (await CopyAsync()).SessionGeneration.Should().Be(0);
        (await IsValidAsync(jane)).Should().BeFalse("only the provider let this account in, and the provider is not the method any more");
        (await IsValidAsync(madeByTheReleaseBefore)).Should().BeTrue();

        // Single sign-on comes on again. Every row from before goes, and the count starts again.
        (await StartAsync(file)).Should().Be(2);
        (await IsValidAsync(jane)).Should().BeFalse();
        (await IsValidAsync(madeByTheReleaseBefore)).Should().BeFalse();
    }

    [Fact]
    public async Task An_install_with_single_sign_on_keeps_its_sessions_when_the_copy_has_no_version()
    {
        // The copy as the build without LDAP writes it: the method, the
        // generation, and no version.
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 5 });
        var session = await SingleSignOnAsync();
        session.Should().StartWith("5.");

        (await StartAsync(FileWithSingleSignOn(allowPassword: true, "subject-jane"))).Should().Be(0);

        var copy = await CopyAsync();
        copy.SessionGeneration.Should().Be(5, "the rule of LDAP does not touch single sign-on");
        copy.CopyVersion.Should().Be(SsoGateCopy.CurrentCopyVersion, "the copy gets the version of this build");
        (await IsValidAsync(session!)).Should().BeTrue();
        (await SessionRowsAsync()).Should().Be(1);
    }

    // ---- The whole startup step, with config.xml on disk ----

    private ConfigService FileService() => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath }).Build(),
        Mock.Of<ILogger<ConfigService>>());

    [Fact]
    public async Task The_start_hashes_a_plain_password_of_the_file_before_it_writes_the_copy()
    {
        // A file from before the hash. The app never writes a plain password, so the test writes this file itself.
        Directory.CreateDirectory(_dataPath);
        var path = Path.Combine(_dataPath, "config.xml");
        await File.WriteAllTextAsync(path, """
            <Config>
              <AuthenticationMethod>Forms</AuthenticationMethod>
              <AuthenticationRequired>Enabled</AuthenticationRequired>
              <Username>owner</Username>
              <Password>correct horse</Password>
            </Config>
            """);
        var files = FileService();
        (await files.GetConfigAsync()).Password.Should().Be("correct horse", "the plain password of the file is read");
        (await files.GetConfigAsync()).PasswordHash.Should().BeNullOrEmpty();

        await using (var db = NewContext())
        {
            await DatabaseInitializer.SyncSecuritySettingsAsync(db, files);
        }

        var copy = await CopyAsync();
        copy.AuthenticationMethod.Should().Be("forms");
        copy.Password.Should().BeEmpty();
        copy.PasswordHash.Should().NotBeNullOrEmpty("the copy is written after the hash is made");
        copy.PasswordSalt.Should().NotBeNullOrEmpty();
        var stored = await files.GetConfigAsync();
        stored.Password.Should().BeEmpty("the plain password leaves the settings");
        stored.PasswordHash.Should().Be(copy.PasswordHash);
        stored.PasswordSalt.Should().Be(copy.PasswordSalt);
        stored.PasswordIterations.Should().Be(copy.PasswordIterations);
        var written = await File.ReadAllTextAsync(path);
        written.Should().NotContain("correct horse", "the plain password leaves the file");
        written.Should().Contain($"<PasswordHash>{copy.PasswordHash}</PasswordHash>");
        // The next start reads the file again and finds the same password.
        (await FileService().GetConfigAsync()).PasswordHash.Should().Be(copy.PasswordHash);
        await using (var db = NewContext())
        {
            var login = new SimpleAuthService(db, files, Mock.Of<ILogger<SimpleAuthService>>());
            (await login.ValidateCredentialsAsync("owner", "correct horse")).Should().BeTrue("the password signs in against the copy");
            (await login.ValidateCredentialsAsync("owner", "another password")).Should().BeFalse();
        }
    }

    [Fact]
    public async Task The_start_ends_every_session_when_config_xml_took_the_password_away()
    {
        var files = FileService();
        await files.UpdateConfigAsync(config =>
        {
            var wanted = FileWithSingleSignOn(allowPassword: true, "subject-jane");
            config.AuthenticationMethod = wanted.AuthenticationMethod;
            config.AuthenticationRequired = wanted.AuthenticationRequired;
            config.Username = wanted.Username;
            config.PasswordHash = wanted.PasswordHash;
            config.PasswordSalt = wanted.PasswordSalt;
            config.PasswordIterations = wanted.PasswordIterations;
            config.SsoProviderType = wanted.SsoProviderType;
            config.SsoIssuer = wanted.SsoIssuer;
            config.SsoAllowPassword = true;
            config.SsoAccounts = wanted.SsoAccounts;
        });
        await using (var db = NewContext())
        {
            await DatabaseInitializer.SyncSecuritySettingsAsync(db, files);
        }

        var generation = (await CopyAsync()).SessionGeneration;
        var session = await SignInAsync();

        // A start with the same file signs nobody out.
        await using (var db = NewContext())
        {
            await DatabaseInitializer.SyncSecuritySettingsAsync(db, files);
        }

        (await IsValidAsync(session)).Should().BeTrue();

        // The file turns the password off while the app is stopped.
        await files.UpdateConfigAsync(config => config.SsoAllowPassword = false);
        await using (var db = NewContext())
        {
            await DatabaseInitializer.SyncSecuritySettingsAsync(db, files);
        }

        var copy = await CopyAsync();
        copy.SsoAllowPassword.Should().BeFalse();
        copy.SessionGeneration.Should().Be(generation + 1);
        (await IsValidAsync(session)).Should().BeFalse();
        (await SessionRowsAsync()).Should().Be(0);
    }

    // ---- The session of a single sign-on ----

    private async Task<string?> SingleSignOnAsync()
    {
        await using var db = NewContext();
        return await Sessions(db).CreateSessionForMethodAsync(SecondWayIn.Sso, "Jane Example", Ip, Agent, rememberMe: false);
    }

    [Fact]
    public async Task A_single_sign_on_gets_a_session_of_the_generation_that_the_copy_names()
    {
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "sso", SessionGeneration = 41 });

        var session = await SingleSignOnAsync();

        session.Should().StartWith("41.");
        (await IsValidAsync(session!)).Should().BeTrue();
        await using var db = NewContext();
        var row = await db.AuthSessions.SingleAsync();
        row.Username.Should().Be("Jane Example");
        row.RememberMe.Should().BeFalse();
        (row.ExpiresAt - row.CreatedAt).Should().BeCloseTo(TimeSpan.FromDays(7), TimeSpan.FromMinutes(1));
    }

    [Theory]
    // The copy names another method. A save wrote single sign-on to config.xml and did not get to the copy.
    [InlineData("""{"AuthenticationMethod":"forms","SessionGeneration":41}""")]
    [InlineData("""{"AuthenticationMethod":"none","SessionGeneration":41}""")]
    // A copy as a release from before the generations writes it.
    [InlineData("""{"AuthenticationMethod":"sso"}""")]
    [InlineData("""{"AuthenticationMethod":"sso","SessionGeneration":0}""")]
    // A settings row that was just made, and text that is no copy.
    [InlineData("{}")]
    [InlineData("not a copy")]
    [InlineData("")]
    public async Task A_single_sign_on_gets_no_session_unless_the_copy_names_it_with_a_number(string copy)
    {
        await StoreCopyTextAsync(copy);

        (await SingleSignOnAsync()).Should().BeNull();

        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_single_sign_on_gets_no_session_when_the_settings_row_is_not_there()
    {
        (await SingleSignOnAsync()).Should().BeNull();

        (await SessionRowsAsync()).Should().Be(0);
    }

    // ---- The startup of the app itself, on a new SQLite database ----

    [Fact]
    public async Task The_startup_of_the_app_writes_the_copy_and_ends_the_sessions_that_the_file_took_away()
    {
        // The database lives as long as this one connection is open.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath }).Build());
        services.AddSingleton<ConfigService>();
        services.AddDbContext<SportarrDbContext>(options => options.UseSqlite(connection));
        services.AddScoped<FileFormatManager>();
        services.AddScoped<SessionService>();
        await using var app = services.BuildServiceProvider();
        var files = app.GetRequiredService<ConfigService>();
        var wanted = FileWithSingleSignOn(allowPassword: true, "subject-jane");
        await files.UpdateConfigAsync(config =>
        {
            config.AuthenticationMethod = wanted.AuthenticationMethod;
            config.AuthenticationRequired = wanted.AuthenticationRequired;
            config.Username = wanted.Username;
            config.PasswordHash = wanted.PasswordHash;
            config.PasswordSalt = wanted.PasswordSalt;
            config.PasswordIterations = wanted.PasswordIterations;
            config.SsoProviderType = wanted.SsoProviderType;
            config.SsoIssuer = wanted.SsoIssuer;
            config.SsoAllowPassword = true;
            config.SsoAccounts = wanted.SsoAccounts;
        });

        // The routine that Program.cs runs before the app takes its first request.
        await DatabaseInitializer.InitializeAsync(app);

        string session;
        int generation;
        using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var copy = SsoGateCopy.Read((await db.AppSettings.AsNoTracking().SingleAsync()).SecuritySettings);
            copy.Should().NotBeNull("the gate has nothing to read without the copy");
            copy!.AuthenticationMethod.Should().Be("sso");
            copy.SsoAllowPassword.Should().BeTrue();
            copy.SsoAccountKeys.Should().ContainSingle();
            generation = copy.SessionGeneration;
            generation.Should().BeGreaterThan(0);
            var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
            session = await sessions.CreateSessionAsync("owner", Ip, Agent, rememberMe: false);
            (await sessions.ValidateSessionAsync(session, Ip, Agent)).IsValid.Should().BeTrue();
        }

        // The file turns the password off while the app is stopped. The next start must end the session.
        await files.UpdateConfigAsync(config => config.SsoAllowPassword = false);
        await DatabaseInitializer.InitializeAsync(app);

        using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var copy = SsoGateCopy.Read((await db.AppSettings.AsNoTracking().SingleAsync()).SecuritySettings);
            copy!.SsoAllowPassword.Should().BeFalse();
            copy.SessionGeneration.Should().Be(generation + 1);
            (await scope.ServiceProvider.GetRequiredService<SessionService>().ValidateSessionAsync(session, Ip, Agent)).IsValid.Should().BeFalse();
            (await db.AuthSessions.CountAsync()).Should().Be(0);
        }
    }

    [Fact]
    public async Task A_save_that_removes_an_account_the_copy_never_keyed_moves_the_generation()
    {
        // The file holds Jane and Bob by hand. The copy from before holds
        // only the key of Jane, as a hand edit of the file or a save that
        // failed half way leaves it.
        var stored = FileWithSingleSignOn(allowPassword: true, "subject-jane", "subject-bob");
        var keyJane = SsoGateCopy.AccountKeys(FileWithSingleSignOn(allowPassword: true, "subject-jane")).Single();
        var before = new SecuritySettings
        {
            AuthenticationMethod = "sso",
            SessionGeneration = 7,
            SsoAccountKeys = [keyJane],
            SsoAllowPassword = true,
        };

        // A passed test for the values, and the save names only Jane. Its
        // decision says that every session ends, because an account left
        // the list. The block keeps the stored values, as the page does
        // when it removes one account from the list.
        var block = new SsoSettingsBlock
        {
            Accounts = [new SsoAccount { ProviderKey = "https://id.test/", Subject = "subject-jane" }],
        };
        var pending = new SsoPendingStore();
        var prepared = pending.PrepareTest(SsoProviderSettings.FromBlock(block, stored, null, "••••••••"), freshSignIn: false)!;
        pending.StartTest(prepared.Id);
        pending.PassTest(prepared.Id, "subject-jane", "Jane Example");
        block.TestId = prepared.Id;

        var (decision, error) = SsoSettingsSave.Check(stored,
            new SecuritySettings { AuthenticationMethod = "sso", CertificateValidation = stored.CertificateValidation, Sso = block, Username = "owner", Password = "correct horse" },
            host: null, "••••••••", pending);

        error.Should().BeNull();
        decision!.EndSessions.Should().BeTrue("an account left the list");
        decision.ApplyTo(stored);

        // The write of the copy passes the decision on. The generation
        // moves with it, also when the keys show no account that left.
        var next = SsoGateCopy.FromConfig(stored);
        SsoGateCopy.Stamp(JsonSerializer.Serialize(before), next, stored, decision.EndSessions).Should().BeTrue();
        next.SessionGeneration.Should().Be(8);
    }

    [Fact]
    public async Task A_save_of_another_settings_page_brings_the_copy_in_line_when_it_names_single_sign_on()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            config.SsoAllowPassword = true;
            config.Username = "owner";
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });

        var generation = (await server.StoredSecurityAsync()).SessionGeneration;
        var session = server.AddSession("owner");
        session.Should().StartWith($"{generation}.");

        // A save to Forms fails at the write of the copy. config.xml says
        // Forms and the copy still says sso.
        var failed = false;
        server.OnSavingChanges = context =>
        {
            if (!failed && context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                failed = true;
                throw new InvalidOperationException("The database is locked.");
            }
        };
        using var first = await server.SaveAsync(security => security["authenticationMethod"] = "forms");

        first.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        failed.Should().BeTrue();
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be("forms");
        (await server.StoredSecurityAsync()).AuthenticationMethod.Should().Be("sso");
        (await server.IsSessionValidAsync(session)).Should().BeTrue("the gate works with the copy from before");

        // A save of another settings page, with no security block. The
        // copy names a delegated method, so the write runs and brings the
        // copy in line.
        server.OnSavingChanges = null;
        using var second = await server.SaveSettingsAsync(settings => settings["securitySettings"] = "null");

        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        var copy = await server.StoredSecurityAsync();
        copy.AuthenticationMethod.Should().Be("forms");
        copy.SessionGeneration.Should().Be(generation + 1);
        (await server.IsSessionValidAsync(session)).Should().BeFalse();
        (await server.SessionsAsync()).Should().BeEmpty();
    }
}

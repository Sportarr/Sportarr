using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Ldap;
using Sportarr.Api.Services.SingleSignOn;
using Xunit;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The sessions of an LDAP sign-in. LDAP never runs in generation 0, and
/// every change that signs everybody out moves the gate to a new
/// generation. An account can leave the list, the directory can change,
/// the second way in can go off, and the method can change to or from
/// LDAP.
/// </summary>
public class LdapSessionTests : IDisposable
{
    private const string Ip = "192.168.1.50";
    private const string Agent = "TestBrowser/1.0";

    private readonly string _database = $"ldap-sessions-{Guid.NewGuid():N}";
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), $"ldap-sessions-{Guid.NewGuid():N}");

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

    /// <summary>A session of the plain password method, as the forms login makes it.</summary>
    private async Task<string> SignInAsync()
    {
        await using var db = NewContext();
        return await Sessions(db).CreateSessionAsync("owner", Ip, Agent, rememberMe: false);
    }

    /// <summary>The session of an LDAP sign-in, as the login route makes it.</summary>
    private async Task<string?> LdapSignInAsync()
    {
        await using var db = NewContext();
        return await Sessions(db).CreateSessionForMethodAsync(SecondWayIn.Ldap, "jane", Ip, Agent, rememberMe: false);
    }

    /// <summary>The session of a single sign-on, as the callback makes it.</summary>
    private async Task<string?> SsoSignInAsync()
    {
        await using var db = NewContext();
        return await Sessions(db).CreateSessionForMethodAsync(SecondWayIn.Sso, "Jane Example", Ip, Agent, rememberMe: false);
    }

    /// <summary>The session of the local pair, as the login route makes it under LDAP.</summary>
    private async Task<string?> LocalPairSessionAsync()
    {
        await using var db = NewContext();
        return await Sessions(db).CreateSessionForMethodAsync(SecondWayIn.Ldap, "owner", Ip, Agent, rememberMe: false);
    }

    private static Config FileWithLdap(bool allowPassword, params string[] subjects) => new()
    {
        AuthenticationMethod = "Ldap",
        AuthenticationRequired = "Enabled",
        Username = "owner",
        PasswordHash = "hash",
        PasswordSalt = "salt",
        PasswordIterations = 210000,
        ApiKey = "0123456789abcdef0123456789abcdef",
        CertificateValidation = "DisabledForLocalAddresses",
        LdapHost = "ldap.test",
        LdapBaseDn = "dc=example,dc=com",
        LdapIdAttribute = "entryUUID",
        LdapAllowPassword = allowPassword,
        LdapAccounts = subjects.Select(subject => new SsoAccount
        {
            ProviderKey = "ldap://ldap.test/dc=example,dc=com#entryuuid",
            Subject = subject,
            Label = subject,
        }).ToList(),
    };

    private static Config FileWithSingleSignOn(params string[] subjects) => new()
    {
        AuthenticationMethod = "Sso",
        AuthenticationRequired = "Enabled",
        Username = "owner",
        PasswordHash = "hash",
        PasswordSalt = "salt",
        PasswordIterations = 210000,
        ApiKey = "0123456789abcdef0123456789abcdef",
        CertificateValidation = "DisabledForLocalAddresses",
        SsoProviderType = "oidc",
        SsoIssuer = "https://id.test/",
        SsoAllowPassword = true,
        SsoAccounts = subjects.Select(subject => new SsoAccount
        {
            ProviderKey = "https://id.test/",
            Subject = subject,
            Label = subject,
        }).ToList(),
    };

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

    // The copy as the release before the generations writes it at its start.
    // It has neither of the two gate values and no flag for the password.
    private static string OldCopy(string method) =>
        $$"""{"AuthenticationMethod":"{{method}}","AuthenticationRequired":"enabled","ApiKey":"k","CertificateValidation":"enabled","TrustedProxies":"","LegacyProxyTrust":false,"Username":"owner","Password":"","PasswordHash":"hash","PasswordSalt":"salt","PasswordIterations":210000}""";

    [Theory]
    // The copy names another method. A save wrote LDAP to config.xml and did not get to the copy.
    [InlineData("""{"AuthenticationMethod":"forms","SessionGeneration":41}""")]
    [InlineData("""{"AuthenticationMethod":"none","SessionGeneration":41}""")]
    // A copy as a release from before the generations writes it.
    [InlineData("""{"AuthenticationMethod":"ldap"}""")]
    [InlineData("""{"AuthenticationMethod":"ldap","SessionGeneration":0}""")]
    // A settings row that was just made, and text that is no copy.
    [InlineData("{}")]
    [InlineData("not a copy")]
    [InlineData("")]
    public async Task Ldap_never_runs_in_generation_0(string copy)
    {
        await StoreCopyTextAsync(copy);

        (await LdapSignInAsync()).Should().BeNull();

        await using var db = NewContext();
        (await db.AuthSessions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Every_session_ends_when_an_account_leaves_the_list()
    {
        var file = FileWithLdap(allowPassword: true, "subject-jane", "subject-bob");
        await StartAsync(file);
        var generation = (await CopyAsync()).SessionGeneration;
        generation.Should().BeGreaterThan(0, "LDAP never runs in generation 0");

        var first = await LdapSignInAsync();
        var second = await LdapSignInAsync();
        first.Should().StartWith($"{generation}.");
        second.Should().StartWith($"{generation}.");

        // The file loses one account while the app was stopped.
        file.LdapAccounts.RemoveAt(1);
        (await StartAsync(file)).Should().Be(2, "both sessions end, also the one of the account that stays");

        var copy = await CopyAsync();
        copy.SessionGeneration.Should().Be(generation + 1);
        copy.SsoAccountKeys.Should().ContainSingle();
        (await IsValidAsync(first!)).Should().BeFalse();
        (await IsValidAsync(second!)).Should().BeFalse();
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Every_session_ends_when_the_directory_changes()
    {
        var file = FileWithLdap(allowPassword: true, "subject-jane");
        await StartAsync(file);
        var generation = (await CopyAsync()).SessionGeneration;
        var session = await LdapSignInAsync();
        session.Should().StartWith($"{generation}.");

        // Another host is another directory. The same subject gets another
        // key, so the account reads as one that left the list.
        file.LdapHost = "ldap2.test";
        file.LdapAccounts[0].ProviderKey = "ldap://ldap2.test/dc=example,dc=com#entryuuid";
        (await StartAsync(file)).Should().Be(1);

        var copy = await CopyAsync();
        copy.SessionGeneration.Should().Be(generation + 1);
        (await IsValidAsync(session!)).Should().BeFalse();
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Every_session_ends_when_the_second_way_in_goes_off()
    {
        var file = FileWithLdap(allowPassword: true, "subject-jane");
        await StartAsync(file);
        var generation = (await CopyAsync()).SessionGeneration;
        var session = await LdapSignInAsync();
        session.Should().StartWith($"{generation}.");

        file.LdapAllowPassword = false;
        (await StartAsync(file)).Should().Be(1);

        var copy = await CopyAsync();
        copy.LdapAllowPassword.Should().BeFalse();
        copy.SessionGeneration.Should().Be(generation + 1);
        (await IsValidAsync(session!)).Should().BeFalse();
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Every_session_ends_when_the_method_changes_to_ldap()
    {
        // From forms with a session. Forms runs in generation 0.
        await StoreCopyTextAsync(OldCopy("forms"));
        var fromForms = await SignInAsync();
        fromForms.Should().MatchRegex("^[0-9A-F]{64}$");

        (await StartAsync(FileWithLdap(allowPassword: true, "subject-jane"))).Should().Be(1);

        var copy = await CopyAsync();
        copy.AuthenticationMethod.Should().Be("ldap");
        copy.SessionGeneration.Should().BeGreaterThan(0, "LDAP never runs in generation 0");
        (await IsValidAsync(fromForms)).Should().BeFalse("the forms session does not carry over to LDAP");

        // From single sign-on with a session.
        await StartAsync(FileWithSingleSignOn("subject-jane"));
        var fromSso = await SsoSignInAsync();
        fromSso.Should().NotBeNull();

        (await StartAsync(FileWithLdap(allowPassword: true, "subject-jane"))).Should().Be(1);

        (await CopyAsync()).AuthenticationMethod.Should().Be("ldap");
        (await IsValidAsync(fromSso!)).Should().BeFalse("the single sign-on session does not carry over to LDAP");
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("Forms")]
    [InlineData("None")]
    [InlineData("Sso")]
    public async Task Every_session_ends_when_the_method_changes_from_ldap(string target)
    {
        await StartAsync(FileWithLdap(allowPassword: true, "subject-jane"));
        var generation = (await CopyAsync()).SessionGeneration;
        var session = await LdapSignInAsync();
        session.Should().StartWith($"{generation}.");

        var file = target switch
        {
            "Forms" => new Config { AuthenticationMethod = "Forms", AuthenticationRequired = "Enabled", Username = "owner", PasswordHash = "hash", PasswordSalt = "salt", PasswordIterations = 210000 },
            "None" => new Config { AuthenticationMethod = "None", AuthenticationRequired = "Enabled", Username = "owner", PasswordHash = "hash", PasswordSalt = "salt", PasswordIterations = 210000 },
            _ => FileWithSingleSignOn("subject-jane"),
        };
        (await StartAsync(file)).Should().Be(1);

        (await CopyAsync()).AuthenticationMethod.Should().Be(target.ToLower());
        (await IsValidAsync(session!)).Should().BeFalse("the LDAP session does not carry over to {0}", target);
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_save_that_changes_nothing_of_the_sign_in_keeps_the_sessions()
    {
        var file = FileWithLdap(allowPassword: true, "subject-jane");
        await StartAsync(file);
        var generation = (await CopyAsync()).SessionGeneration;
        var session = await LdapSignInAsync();
        session.Should().StartWith($"{generation}.");

        // A start with the same file, as a save of another settings page does.
        (await StartAsync(file)).Should().Be(0);
        (await CopyAsync()).SessionGeneration.Should().Be(generation, "a start that takes no way in away keeps the generation");
        (await IsValidAsync(session!)).Should().BeTrue();

        // A new bind password is not part of the directory key or of the keys.
        file.LdapBindPassword = "a-new-bind-password";
        (await StartAsync(file)).Should().Be(0);
        (await CopyAsync()).SessionGeneration.Should().Be(generation);
        (await IsValidAsync(session!)).Should().BeTrue("the sessions of the sign-in stay");
        (await SessionRowsAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("Forms")]
    [InlineData("None")]
    public async Task An_install_that_never_used_ldap_or_single_sign_on_stays_in_generation_0(string method)
    {
        await StoreCopyTextAsync(OldCopy(method.ToLower()));
        var session = await SignInAsync();
        session.Should().MatchRegex("^[0-9A-F]{64}$", "the install runs in generation 0");

        var file = new Config { AuthenticationMethod = method, AuthenticationRequired = "Enabled", Username = "owner", PasswordHash = "hash", PasswordSalt = "salt", PasswordIterations = 210000 };
        (await StartAsync(file)).Should().Be(0);

        (await CopyAsync()).SessionGeneration.Should().Be(0, "an install without a delegated method stays in generation 0");
        (await IsValidAsync(session)).Should().BeTrue("an update must not sign anybody out");
        (await SessionRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task An_install_with_forms_keeps_its_sessions_when_the_copy_has_no_version()
    {
        // The copy as the build without LDAP writes it: the method, the
        // generation, and no version.
        await StoreCopyTextAsync("""{"AuthenticationMethod":"forms","SessionGeneration":5}""");
        var session = await SignInAsync();
        session.Should().StartWith("5.");

        var file = new Config { AuthenticationMethod = "Forms", AuthenticationRequired = "Enabled", Username = "owner", PasswordHash = "hash", PasswordSalt = "salt", PasswordIterations = 210000 };
        (await StartAsync(file)).Should().Be(0, "the rule of LDAP does not touch an install without LDAP");

        var copy = await CopyAsync();
        copy.SessionGeneration.Should().Be(5);
        copy.CopyVersion.Should().Be(SsoGateCopy.CurrentCopyVersion, "the copy gets the version of this build");
        (await IsValidAsync(session)).Should().BeTrue("an update must not sign anybody out");
        (await SessionRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_session_that_a_build_without_ldap_made_is_refused_when_this_build_runs_again()
    {
        // The copy as a build with single sign-on only, one that knows
        // the generations, writes it: the method from the file, the
        // count it runs, and no version, no flag for the password, no
        // keys.
        const int generation = 41;
        await StoreCopyTextAsync($$"""{"AuthenticationMethod":"ldap","SessionGeneration":{{generation}}}""");

        // Its login page took the stored username and the password. The
        // session carries the generation.
        var session = await SignInAsync();
        session.Should().StartWith($"{generation}.");

        // This build runs again with the same file.
        (await StartAsync(FileWithLdap(allowPassword: true, "subject-jane"))).Should().Be(1);

        var copy = await CopyAsync();
        copy.SessionGeneration.Should().Be(generation + 1);
        copy.CopyVersion.Should().Be(SsoGateCopy.CurrentCopyVersion);
        (await IsValidAsync(session)).Should().BeFalse("the build without LDAP made it, and LDAP is the method now");
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_session_that_a_build_without_ldap_made_is_refused_by_a_save_of_another_settings_page()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Ldap";
            config.LdapHost = LdapTestServer.Host;
            config.LdapBaseDn = LdapTestServer.BaseDn;
            config.LdapIdAttribute = LdapTestServer.IdAttribute;
            config.LdapAllowPassword = true;
            config.Username = "owner";
            config.PasswordHash = "hash";
            config.PasswordSalt = "salt";
            config.PasswordIterations = 210000;
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" });
        });

        // The copy as the build without LDAP writes it, and a session of
        // that generation, as the login page of that build makes it.
        const int generation = 41;
        using (var scope = server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var row = db.AppSettings.First();
            row.SecuritySettings = $$"""{"AuthenticationMethod":"ldap","SessionGeneration":{{generation}}}""";
            db.SaveChanges();
        }

        var session = server.AddSession("owner");
        session.Should().StartWith($"{generation}.");

        // A save of another settings page, with no security block.
        using var saved = await server.SaveSettingsAsync(settings => settings["securitySettings"] = "null");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var copy = await server.StoredSecurityAsync();
        copy.SessionGeneration.Should().Be(generation + 1);
        copy.CopyVersion.Should().Be(SsoGateCopy.CurrentCopyVersion);
        (await server.IsSessionValidAsync(session)).Should().BeFalse();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_settings_read_does_not_show_the_copy_version_and_a_save_does_not_take_it_from_the_request()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Ldap";
            config.LdapHost = LdapTestServer.Host;
            config.LdapBaseDn = LdapTestServer.BaseDn;
            config.LdapIdAttribute = LdapTestServer.IdAttribute;
            config.LdapAllowPassword = true;
            config.Username = "owner";
            config.PasswordHash = "hash";
            config.PasswordSalt = "salt";
            config.PasswordIterations = 210000;
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" });
        });

        // The read builds the block from config.xml. It shows no version.
        var read = await server.SecurityAsync();
        read.ContainsKey("copyVersion").Should().BeFalse();

        var generation = (await server.StoredSecurityAsync()).SessionGeneration;
        var session = server.AddSession("owner");

        // A save that sends a version of its own. The copy takes the
        // version from the build that writes it, never from the request.
        using var saved = await server.SaveAsync(security => security["copyVersion"] = 99);

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var copy = await server.StoredSecurityAsync();
        copy.CopyVersion.Should().Be(SsoGateCopy.CurrentCopyVersion, "the save does not take the version from the request");
        copy.SessionGeneration.Should().Be(generation, "the save changes no sign-in value");
        (await server.IsSessionValidAsync(session)).Should().BeTrue();
    }

    [Fact]
    public async Task A_session_of_an_old_generation_is_refused_also_when_its_row_is_still_there()
    {
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "ldap", SessionGeneration = 1 });
        var before = await LdapSignInAsync();
        before.Should().StartWith("1.");

        // The write that takes a way in away adds one. No session row is removed here.
        await StoreCopyAsync(new SecuritySettings { AuthenticationMethod = "ldap", SessionGeneration = 2 });

        (await IsValidAsync(before!)).Should().BeFalse();
        await using (var db = NewContext())
        {
            (await db.AuthSessions.CountAsync()).Should().Be(1, "the gate only reads here, the row goes with the next cleanup");
        }

        var after = await LdapSignInAsync();
        after.Should().StartWith("2.");
        (await IsValidAsync(after!)).Should().BeTrue();
    }

    [Fact]
    public async Task An_edit_of_config_xml_that_removes_an_account_ends_the_sessions_at_the_next_start()
    {
        var file = FileWithLdap(allowPassword: true, "subject-jane", "subject-bob");
        await StartAsync(file);
        var generation = (await CopyAsync()).SessionGeneration;
        var session = await LdapSignInAsync();
        session.Should().StartWith($"{generation}.");

        // The file loses an account by hand while the app was stopped.
        file.LdapAccounts.RemoveAt(0);
        (await StartAsync(file)).Should().Be(1, "the one session row goes with the next start");

        var copy = await CopyAsync();
        copy.SessionGeneration.Should().Be(generation + 1);
        copy.SsoAccountKeys.Should().ContainSingle();
        (await IsValidAsync(session!)).Should().BeFalse();
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_edit_of_config_xml_that_changes_the_user_filter_ends_the_sessions_at_the_next_start()
    {
        var file = FileWithLdap(allowPassword: true, "subject-jane");
        await StartAsync(file);
        var generation = (await CopyAsync()).SessionGeneration;
        var session = await LdapSignInAsync();
        session.Should().StartWith($"{generation}.");

        // The filter decides who can sign in. A tighter one shuts people
        // out, so its sessions end at the next start. The account key
        // holds the filter, so the account reads as one that left.
        file.LdapUserFilter = "(mail={username})";
        (await StartAsync(file)).Should().Be(1);

        var copy = await CopyAsync();
        copy.SessionGeneration.Should().Be(generation + 1);
        (await IsValidAsync(session!)).Should().BeFalse();
        (await SessionRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_save_of_another_settings_page_brings_the_copy_in_line_when_it_names_a_delegated_method()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Ldap";
            config.LdapHost = LdapTestServer.Host;
            config.LdapBaseDn = LdapTestServer.BaseDn;
            config.LdapIdAttribute = LdapTestServer.IdAttribute;
            config.LdapAllowPassword = true;
            config.Username = "owner";
            config.PasswordHash = "hash";
            config.PasswordSalt = "salt";
            config.PasswordIterations = 210000;
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" });
        });

        var generation = (await server.StoredSecurityAsync()).SessionGeneration;
        var session = server.AddSession("owner");
        session.Should().StartWith($"{generation}.");

        // A save to Forms fails at the write of the copy. config.xml says
        // Forms and the copy still says ldap.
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
        (await server.StoredSecurityAsync()).AuthenticationMethod.Should().Be("ldap");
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

    [Fact]
    public async Task A_save_that_removes_an_account_the_copy_never_keyed_moves_the_generation()
    {
        // The file holds A and B by hand. The copy from before holds only
        // the key of A, as a hand edit of the file or a save that failed
        // half way leaves it.
        var stored = FileWithLdap(allowPassword: false, "subject-a", "subject-b");
        var keyA = SsoGateCopy.LdapAccountKeys(FileWithLdap(allowPassword: false, "subject-a")).Single();
        var before = new SecuritySettings
        {
            AuthenticationMethod = "ldap",
            SessionGeneration = 7,
            SsoAccountKeys = [keyA],
        };

        // A passed test for the values, and the save names only A. Its
        // decision says that every session ends, because an account left
        // the list.
        var tests = new LdapTestStore();
        var testId = tests.Add(LdapSettings.FromConfig(stored), "subject-a", "A");
        var (decision, error) = LdapSettingsSave.Check(stored, new SecuritySettings
        {
            AuthenticationMethod = "ldap",
            CertificateValidation = stored.CertificateValidation,
            Ldap = new LdapSettingsBlock
            {
                Accounts = [new SsoAccount { ProviderKey = LdapSettings.FromConfig(stored).DirectoryKey, Subject = "subject-a", Label = "A" }],
                TestId = testId,
            },
        }, "••••••••", tests);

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
    public async Task A_sign_in_of_an_account_that_joined_the_file_by_hand_ends_with_the_save_that_removes_it()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "ldap";
            config.LdapHost = LdapTestServer.Host;
            config.LdapBaseDn = LdapTestServer.BaseDn;
            config.LdapIdAttribute = LdapTestServer.IdAttribute;
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" });
        });

        // Jane signs in, so the save has a row to remove.
        var jane = server.Browser();
        using var janeLogin = await jane.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });
        janeLogin.StatusCode.Should().Be(HttpStatusCode.OK);

        // Bob joins the file by hand while the app runs. The copy still
        // holds the key of Jane only.
        var files = server.Services.GetRequiredService<ConfigService>();
        await files.UpdateConfigAsync(config => config.LdapAccounts.Add(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-bob", Label = "bob" }));
        var generation = (await server.StoredSecurityAsync()).SessionGeneration;

        // The page reads the list and removes Bob, with a passed test.
        var block = (await server.SecurityAsync())["ldap"]!.DeepClone().AsObject();
        block["accounts"] = new JsonArray(new JsonObject
        {
            ["providerKey"] = LdapTestServer.DirectoryKey,
            ["subject"] = "id-jane",
            ["label"] = "jane",
        });
        var testId = await server.RunTestAsync(block);
        block["testId"] = testId;

        // Bob signs in inside the save, between the removal of the rows
        // and the write of the file. The file still lists him, so the
        // sign-in passes and its row survives the removal.
        var bob = server.Browser("192.168.1.60");
        string? bobSession = null;
        var bobStatus = 0;
        var ran = false;
        server.OnSavingChanges = context =>
        {
            if (!ran && context.ChangeTracker.Entries<AuthSession>().Any(entry => entry.State == EntityState.Deleted))
            {
                ran = true;
                using var login = bob.SendAsync(HttpMethod.Post, "/api/login", new { username = "bob", password = "bobsecret", rememberMe = false }).GetAwaiter().GetResult();
                bobStatus = (int)login.StatusCode;
                bobSession = bob.Cookie("SportarrAuth");
            }
        };

        using var saved = await server.SaveAsync(security => security["ldap"] = block);

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        ran.Should().BeTrue("the save removed the row of Jane");
        bobStatus.Should().Be((int)HttpStatusCode.OK, "the file still listed Bob when the save removed the rows");
        bobSession.Should().StartWith($"{generation}.");
        // The probe comes from Bob's own browser and his own address, so
        // the gate judges the session on its own values alone.
        using var bobProbe = await bob.GetAsync("/api/probe");
        bobProbe.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the session of Bob is refused after the save");
        (await server.StoredSecurityAsync()).SessionGeneration.Should().Be(generation + 1,
            "the decision of the save ends the sessions with the write of the copy, also when the copy never keyed Bob");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_method_change_from_ldap_to_single_sign_on_ends_the_session_when_no_account_moves()
    {
        // LDAP with the second way in on and an empty list. The session is
        // of the local pair, as the login route makes it.
        await StartAsync(FileWithLdap(allowPassword: true));
        var generation = (await CopyAsync()).SessionGeneration;
        var session = await LocalPairSessionAsync();
        session.Should().StartWith($"{generation}.");

        // A save to single sign-on with its second way in on and an empty
        // list. No account moves and no way in goes off. The method change
        // alone ends the session.
        (await StartAsync(FileWithSingleSignOn())).Should().Be(1);

        var copy = await CopyAsync();
        copy.AuthenticationMethod.Should().Be("sso");
        (await IsValidAsync(session!)).Should().BeFalse("the LDAP session does not carry over to single sign-on");
        (await SessionRowsAsync()).Should().Be(0);
    }
}
using System.Xml.Serialization;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Novell.Directory.Ldap;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The order of the rules of a sign-in. An empty password never goes out,
/// the list is checked before the bind, and a directory that fails is no
/// refusal. Every refusal names its reason. A password never reaches a log
/// line.
/// </summary>
public class LdapSignInServiceTests
{
    private const string DirectoryKey = "ldap://ldap.test/dc=example,dc=com#entryuuid";
    private const string FoundDn = "uid=jane,dc=example,dc=com";

    private static LdapSettings Settings => new("ldap.test", 636, LdapSettings.Ldaps, "", "",
        "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

    [Fact]
    public async Task An_empty_password_is_refused_before_any_contact_with_the_directory()
    {
        var directory = new FakeLdapDirectory();
        var service = NewService(directory, Listed(DirectoryKey, ("id-jane", "jane")));

        var outcome = await service.SignInAsync("jane", "", CancellationToken.None);

        WhyOf(outcome).Should().Be(LdapSignInOutcome.EmptyPassword);
        directory.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_password_of_white_space_only_is_refused_like_an_empty_one()
    {
        var directory = new FakeLdapDirectory();
        var service = NewService(directory, Listed(DirectoryKey, ("id-jane", "jane")));

        var outcome = await service.SignInAsync("jane", "   ", CancellationToken.None);

        WhyOf(outcome).Should().Be(LdapSignInOutcome.EmptyPassword);
        directory.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_callers_cancellation_goes_through_as_it_is()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, ct) => throw new OperationCanceledException(ct),
        };

        var failure = await Record.ExceptionAsync(() =>
            NewService(directory, Listed(DirectoryKey, ("id-jane", "jane")))
                .SignInAsync("jane", "hunter2", cts.Token));

        failure.Should().BeOfType<OperationCanceledException>();
    }

    [Fact]
    public async Task An_unexpected_directory_error_is_a_directory_failure_and_no_log_holds_its_text()
    {
        const string rareText = "rare-unexpected-qqz-778";
        var logger = new CapturingLogger();
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => throw new InvalidOperationException(rareText),
        };
        var service = NewService(directory, Listed(DirectoryKey, ("id-jane", "jane")), logger);

        var outcome = await service.SignInAsync("jane", "hunter2", CancellationToken.None);

        var failed = outcome.Should().BeOfType<LdapSignInOutcome.DirectoryFailed>().Subject;
        failed.Message.Should().Be("The directory server returned an error that Sportarr did not expect.");
        logger.Lines.Should().NotContain(line => line.Contains(rareText, StringComparison.Ordinal));
        logger.Lines.Should().Contain(line => line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_warning_line_of_a_directory_failure_holds_the_detail_after_the_code()
    {
        const string rareServerText = "rare-server-text-qqz";
        var logger = new CapturingLogger();
        var inner = new LdapException("key", LdapException.UnwillingToPerform, rareServerText);
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
                "The directory server at ldap.test did not answer.", inner),
        };
        var service = NewService(directory, Listed(DirectoryKey, ("id-jane", "jane")), logger);

        var outcome = await service.SignInAsync("jane", "hunter2", CancellationToken.None);

        outcome.Should().BeOfType<LdapSignInOutcome.DirectoryFailed>();
        // The detail is the type of the inner exception and its result
        // code. The line holds it after the code of the step.
        logger.Lines.Should().Contain(line => line.Contains("unreachable LdapException 53", StringComparison.Ordinal));
        // Neither the server message of the inner exception nor its own
        // message goes in, because either can hold text of the server.
        logger.Lines.Should().NotContain(line => line.Contains(rareServerText, StringComparison.Ordinal));
        logger.Lines.Should().NotContain(line => line.Contains(inner.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_subject_that_differs_only_in_letter_case_is_not_on_the_list()
    {
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "ID-JANE")),
        };
        var service = NewService(directory, Listed(DirectoryKey, ("id-jane", "jane")));

        var outcome = await service.SignInAsync("jane", "hunter2", CancellationToken.None);

        WhyOf(outcome).Should().Be(LdapSignInOutcome.NotListed);
        directory.Binds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_account_that_is_not_on_the_list_is_refused_and_its_password_never_reaches_the_directory()
    {
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "id-jane")),
        };

        // The list is empty.
        var emptyList = NewService(directory);
        WhyOf(await emptyList.SignInAsync("jane", "hunter2", CancellationToken.None))
            .Should().Be(LdapSignInOutcome.NotListed);

        // The list holds another subject.
        var otherSubject = NewService(directory, Listed(DirectoryKey, ("id-bob", "bob")));
        WhyOf(await otherSubject.SignInAsync("jane", "hunter2", CancellationToken.None))
            .Should().Be(LdapSignInOutcome.NotListed);

        directory.Calls.Should().HaveCount(2).And.OnlyContain(call => call.Method == "Find");
        directory.Binds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_account_of_another_directory_with_the_same_id_is_not_on_the_list()
    {
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "id-jane")),
        };
        // The same id under another directory key is another account.
        var service = NewService(directory,
            Listed("ldap://other.test/dc=example,dc=com#entryuuid", ("id-jane", "jane")));

        var outcome = await service.SignInAsync("jane", "hunter2", CancellationToken.None);

        WhyOf(outcome).Should().Be(LdapSignInOutcome.NotListed);
        directory.Binds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_listed_account_with_a_wrong_password_is_refused()
    {
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "id-jane")),
            Bind = (_, _, _, _) => Task.FromResult(false),
        };
        var service = NewService(directory, Listed(DirectoryKey, ("id-jane", "jane")));

        var outcome = await service.SignInAsync("jane", "wrong-password", CancellationToken.None);

        WhyOf(outcome).Should().Be(LdapSignInOutcome.WrongPassword);
        directory.Binds.Should().ContainSingle().Which.Dn.Should().Be(FoundDn);
    }

    [Fact]
    public async Task A_listed_account_with_the_right_password_signs_in()
    {
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "id-jane")),
        };
        var service = NewService(directory, Listed(DirectoryKey, ("id-jane", "Jane Example")));

        var outcome = await service.SignInAsync("jane", "hunter2", CancellationToken.None);

        var signedIn = outcome.Should().BeOfType<LdapSignInOutcome.SignedIn>().Subject;
        signedIn.DirectoryKey.Should().Be(DirectoryKey);
        signedIn.Id.Should().Be("id-jane");
        signedIn.Label.Should().Be("jane", "the label is the typed username");

        // The bind uses the DN of the lookup, not the typed username.
        directory.Binds.Should().ContainSingle().Which.Dn.Should().Be(FoundDn);
        directory.Binds.Should().ContainSingle().Which.Password.Should().Be("hunter2");
    }

    [Fact]
    public async Task No_entry_two_entries_and_an_entry_with_no_id_are_refused()
    {
        // No entry.
        var none = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.NotFound()),
        };
        WhyOf(await NewService(none, Listed(DirectoryKey, ("id-jane", "jane")))
            .SignInAsync("jane", "hunter2", CancellationToken.None))
            .Should().Be(LdapSignInOutcome.NotFound);

        // Two entries.
        var two = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Ambiguous()),
        };
        WhyOf(await NewService(two, Listed(DirectoryKey, ("id-jane", "jane")))
            .SignInAsync("jane", "hunter2", CancellationToken.None))
            .Should().Be(LdapSignInOutcome.Ambiguous);

        // An entry with no value of the ID attribute.
        var noId = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.NoId(FoundDn)),
        };
        WhyOf(await NewService(noId, Listed(DirectoryKey, ("id-jane", "jane")))
            .SignInAsync("jane", "hunter2", CancellationToken.None))
            .Should().Be(LdapSignInOutcome.NoId);

        none.Binds.Should().BeEmpty();
        two.Binds.Should().BeEmpty();
        noId.Binds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_directory_that_fails_is_reported_and_is_no_refusal()
    {
        // FindAsync throws.
        var findFails = new FakeLdapDirectory
        {
            Find = (_, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
                "The directory server at ldap.test did not answer."),
        };
        var outcome = await NewService(findFails, Listed(DirectoryKey, ("id-jane", "jane")))
            .SignInAsync("jane", "hunter2", CancellationToken.None);
        outcome.Should().BeOfType<LdapSignInOutcome.DirectoryFailed>()
            .Which.Message.Should().Be("The directory server at ldap.test did not answer.");

        // BindAsync throws.
        var bindFails = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "id-jane")),
            Bind = (_, _, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Search,
                "The directory did not answer the search."),
        };
        var failed = await NewService(bindFails, Listed(DirectoryKey, ("id-jane", "jane")))
            .SignInAsync("jane", "hunter2", CancellationToken.None);
        failed.Should().BeOfType<LdapSignInOutcome.DirectoryFailed>()
            .Which.Message.Should().Be("The directory did not answer the search.");
    }

    [Fact]
    public async Task A_test_sign_in_needs_no_list_and_still_refuses_an_empty_password()
    {
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "id-jane")),
        };
        // The stored config holds no account. The test takes the settings it is given.
        var service = NewService(directory);

        var passed = await service.TestAsync(Settings, "jane", "hunter2", CancellationToken.None);
        var signedIn = passed.Should().BeOfType<LdapSignInOutcome.SignedIn>().Subject;
        signedIn.DirectoryKey.Should().Be(DirectoryKey);
        signedIn.Id.Should().Be("id-jane");
        signedIn.Label.Should().Be("jane");

        directory.Calls.Should().HaveCount(2);

        var refused = await service.TestAsync(Settings, "jane", "", CancellationToken.None);
        WhyOf(refused).Should().Be(LdapSignInOutcome.EmptyPassword);
        directory.Calls.Should().HaveCount(2, "an empty password makes no contact with the directory");
    }

    [Fact]
    public async Task No_log_line_holds_the_password()
    {
        const string typedPassword = "rare-typed-qqz-441";
        const string bindPassword = "rare-bind-xkw-992";
        var logger = new CapturingLogger();
        var directory = new FakeLdapDirectory
        {
            Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Found(FoundDn, "id-jane")),
            Bind = (_, _, _, _) => Task.FromResult(false),
        };
        var listed = Listed(DirectoryKey, ("id-jane", "jane"));
        var service = new LdapSignInService(
            ConfigWith(config =>
            {
                listed(config);
                config.LdapBindPassword = bindPassword;
            }),
            directory, logger);

        await service.SignInAsync("jane", typedPassword, CancellationToken.None);

        // A failed directory writes a warning line too. It must not hold a
        // password either.
        var failing = new FakeLdapDirectory
        {
            Find = (_, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Other,
                "The directory server returned an error that Sportarr did not expect."),
        };
        await new LdapSignInService(ConfigWith(config => config.LdapBindPassword = bindPassword), failing, logger)
            .SignInAsync("jane", typedPassword, CancellationToken.None);

        logger.Lines.Should().NotBeEmpty();
        logger.Lines.Should().NotContain(line => line.Contains(typedPassword, StringComparison.Ordinal));
        logger.Lines.Should().NotContain(line => line.Contains(bindPassword, StringComparison.Ordinal));
    }

    private static string WhyOf(LdapSignInOutcome outcome) =>
        outcome.Should().BeOfType<LdapSignInOutcome.Refused>().Subject.Why;

    private static Action<Config> Listed(string providerKey, params (string Subject, string Label)[] accounts) => config =>
    {
        config.LdapHost = "ldap.test";
        config.LdapBaseDn = "dc=example,dc=com";
        foreach (var (subject, label) in accounts)
        {
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = providerKey, Subject = subject, Label = label });
        }
    };

    private static LdapSignInService NewService(FakeLdapDirectory directory, Action<Config>? configure = null,
        ILogger<LdapSignInService>? logger = null) =>
        new(ConfigWith(configure), directory, logger ?? NullLogger<LdapSignInService>.Instance);

    /// <summary>
    /// A ConfigService over a config.xml of its own in the temp folder.
    /// </summary>
    private static ConfigService ConfigWith(Action<Config>? configure)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ldap-signin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        var config = new Config { SettingsUpgradeLevel = 999, ApiKey = "testkey" };
        configure?.Invoke(config);
        using (var stream = File.Create(Path.Combine(path, "config.xml")))
        {
            new XmlSerializer(typeof(Config)).Serialize(stream, config);
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = path })
            .Build();
        return new ConfigService(configuration, NullLogger<ConfigService>.Instance);
    }

    /// <summary>
    /// An ILogger that keeps every formatted line, so a test can read what
    /// the service would write to the log.
    /// </summary>
    private sealed class CapturingLogger : ILogger<LdapSignInService>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose() { }
        }
    }
}
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Novell.Directory.Ldap;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

// The stuck-StartTLS count and the cleanup are static, and one test drives
// the count to the breaker. The class runs as one collection with
// parallelization off, so no test sees another test's connections.
[CollectionDefinition(NovellLdapDirectoryCollection.Name, DisableParallelization = true)]
public sealed class NovellLdapDirectoryCollection
{
    public const string Name = "Novell LDAP directory";
}

/// <summary>
/// A server that is not there must fail fast, with a code the login page
/// can show. A server that takes the connection and never answers must
/// give up within the limits. The tests need no directory server.
/// </summary>
[Collection(NovellLdapDirectoryCollection.Name)]
public class NovellLdapDirectoryTests
{
    [Theory]
    [InlineData(LdapSettings.Ldaps)]
    [InlineData(LdapSettings.StartTls)]
    [InlineData(LdapSettings.None)]
    public async Task A_server_that_is_not_there_fails_with_the_code_unreachable(string encryption)
    {
        var settings = new LdapSettings("127.0.0.1", ClosedPort(), encryption, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");
        var directory = new NovellLdapDirectory();

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().BeOneOf(LdapDirectoryException.Unreachable, LdapDirectoryException.Tls);
    }

    [Theory]
    [InlineData(LdapSettings.Ldaps)]
    [InlineData(LdapSettings.StartTls)]
    [InlineData(LdapSettings.None)]
    public async Task A_server_that_never_answers_gives_up_within_the_limit(string encryption)
    {
        await using var server = new SilentServer();
        var settings = new LdapSettings("127.0.0.1", server.Port, encryption, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");
        var directory = new NovellLdapDirectory { ConnectTimeoutMs = 1_000, OperationTimeoutMs = 1_000 };
        var watch = Stopwatch.StartNew();

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        watch.Stop();
        failure.Should().BeOfType<LdapDirectoryException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task With_no_encryption_a_name_that_leads_to_a_public_address_gets_the_sentence_and_no_connection()
    {
        // The typed password and the directory answer would travel in
        // the clear. A name that leads to a public address is no own
        // network, so the decision ends before any contact.
        await using var server = new SilentServer();
        var directory = new NovellLdapDirectory
        {
            ConnectTimeoutMs = 1_000,
            OperationTimeoutMs = 1_000,
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
        };
        var settings = new LdapSettings("ldap.public.test", server.Port, LdapSettings.None, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.Other);
        exception.Message.Should().Be(
            "The directory server at ldap.public.test is not on your own network, so Sportarr does not connect to it without encryption. Use LDAPS or StartTLS.");
        server.AcceptedCount.Should().Be(0, "the decision ends before any contact");
    }

    [Fact]
    public async Task With_no_encryption_a_name_that_leads_to_the_server_connects_to_that_address()
    {
        await using var server = new SilentServer();
        var directory = new NovellLdapDirectory
        {
            ConnectTimeoutMs = 1_000,
            OperationTimeoutMs = 1_000,
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.1") }),
        };
        var settings = new LdapSettings("ldap.local.test", server.Port, LdapSettings.None, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");
        var watch = Stopwatch.StartNew();

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        watch.Stop();
        failure.Should().BeOfType<LdapDirectoryException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        server.AcceptedCount.Should().Be(1, "the connect went to the address of the lookup");
    }

    [Fact]
    public async Task Following_local_addresses_a_name_that_leads_to_the_server_connects_to_that_address()
    {
        await using var server = new SilentServer();
        var directory = new NovellLdapDirectory
        {
            ConnectTimeoutMs = 1_000,
            OperationTimeoutMs = 1_000,
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.1") }),
        };
        var settings = new LdapSettings("ldap.local.test", server.Port, LdapSettings.Ldaps, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "disabledforlocaladdresses");
        var watch = Stopwatch.StartNew();

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        watch.Stop();
        failure.Should().BeOfType<LdapDirectoryException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        server.AcceptedCount.Should().Be(1, "the connect went to the address of the lookup");
    }

    [Fact]
    public async Task With_no_encryption_the_walk_tries_the_addresses_of_the_one_lookup_in_order()
    {
        // The lookup gives ::1 first and nothing listens there. The
        // walk moves to 127.0.0.1, where the server takes the
        // connection. The lookup runs one time for the whole walk.
        await using var server = new SilentServer();
        var lookups = 0;
        var directory = new NovellLdapDirectory
        {
            ConnectTimeoutMs = 2_000,
            OperationTimeoutMs = 1_000,
            Resolve = (_, _) =>
            {
                lookups++;
                return Task.FromResult(new[] { IPAddress.Parse("::1"), IPAddress.Parse("127.0.0.1") });
            },
        };
        var settings = new LdapSettings("ldap.walk.test", server.Port, LdapSettings.None, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        failure.Should().BeOfType<LdapDirectoryException>();
        server.AcceptedCount.Should().Be(1, "the walk moved past ::1 to the address that took the connection");
        lookups.Should().Be(1, "the walk runs on the one lookup");
    }

    [Fact]
    public async Task The_walk_ends_at_the_first_address_that_takes_the_connection()
    {
        await using var server = new SilentServer();
        var directory = new NovellLdapDirectory
        {
            ConnectTimeoutMs = 2_000,
            OperationTimeoutMs = 1_000,
            Resolve = (_, _) =>
                Task.FromResult(new[] { IPAddress.Parse("127.0.0.1"), IPAddress.Parse("::1") }),
        };
        var settings = new LdapSettings("ldap.walk.test", server.Port, LdapSettings.None, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        failure.Should().BeOfType<LdapDirectoryException>();
        server.AcceptedCount.Should().Be(1, "the first address took the connection and ended the walk");
    }

    [Theory]
    [InlineData(LdapSettings.None)]
    [InlineData(LdapSettings.Ldaps)]
    public async Task When_no_address_answers_the_failure_is_unreachable_and_the_lookup_ran_one_time(string encryption)
    {
        var port = ClosedPort();
        var lookups = 0;
        var directory = new NovellLdapDirectory
        {
            ConnectTimeoutMs = 2_000,
            OperationTimeoutMs = 1_000,
            Resolve = (_, _) =>
            {
                lookups++;
                return Task.FromResult(new[] { IPAddress.Parse("::1"), IPAddress.Parse("127.0.0.1") });
            },
        };
        var settings = new LdapSettings("ldap.walk.test", port, encryption, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "disabledforlocaladdresses");

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.Unreachable);
        lookups.Should().Be(1, "the walk runs on the one lookup");
    }

    [Theory]
    [InlineData(10_000, 1, 10_000)]
    [InlineData(10_000, 2, 5_000)]
    [InlineData(9_000, 3, 3_000)]
    public void The_share_of_the_connect_limit_divides_the_time_left_by_the_addresses_not_yet_tried(
        long timeLeftMs, int addressesLeft, long expected)
    {
        NovellLdapDirectory.AttemptShareMs(timeLeftMs, addressesLeft).Should().Be(expected);
    }

    [Fact]
    public void The_only_failure_is_kept_when_nothing_was_kept_yet()
    {
        var failure = new SocketException();

        NovellLdapDirectory.KeepFailure(null, failure).Should().BeSameAs(failure);
    }

    [Fact]
    public void A_tls_failure_is_never_replaced_by_a_failure_that_is_no_tls_failure()
    {
        var tls = new AuthenticationException("The handshake failed.");

        NovellLdapDirectory.KeepFailure(tls, new SocketException()).Should().BeSameAs(tls);
    }

    [Fact]
    public void A_new_tls_failure_replaces_a_kept_failure_that_is_no_tls_failure()
    {
        var tls = new AuthenticationException("The handshake failed.");

        NovellLdapDirectory.KeepFailure(new SocketException(), tls).Should().BeSameAs(tls);
    }

    [Fact]
    public void The_newest_failure_is_kept_when_the_kept_one_is_no_tls_failure()
    {
        var newer = new TimeoutException("The address took too long.");

        NovellLdapDirectory.KeepFailure(new SocketException(), newer).Should().BeSameAs(newer);
    }

    [Fact]
    public async Task The_addresses_share_the_connect_limit()
    {
        // A machine without IPv6, or a port that ::1 refuses, proves
        // nothing here. The test returns with no check.
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        await using var first = new SilentServer(IPAddress.Loopback, 0);
        SilentServer second;
        try
        {
            second = new SilentServer(IPAddress.IPv6Loopback, first.Port);
        }
        catch (SocketException)
        {
            return;
        }

        await using (second)
        {
            var directory = new NovellLdapDirectory
            {
                ConnectTimeoutMs = 2_000,
                OperationTimeoutMs = 2_000,
                Resolve = (_, _) =>
                    Task.FromResult(new[] { IPAddress.Parse("127.0.0.1"), IPAddress.Parse("::1") }),
            };
            var settings = new LdapSettings("ldap.walk.test", first.Port, LdapSettings.Ldaps, "", "",
                "dc=example,dc=com", "(uid={username})", "entryUUID", "disabledforlocaladdresses");

            var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

            failure.Should().BeOfType<LdapDirectoryException>();
            second.AcceptedCount.Should().BeGreaterThan(0, "the second address got a share of the limit");
        }
    }

    [Fact]
    public async Task When_the_caller_goes_away_during_the_walk_the_cancellation_goes_up_at_once()
    {
        await using var server = new SilentServer();
        var directory = new NovellLdapDirectory
        {
            Resolve = (_, _) =>
                Task.FromResult(new[] { IPAddress.Parse("127.0.0.1"), IPAddress.Parse("::1") }),
        };
        var settings = new LdapSettings("ldap.walk.test", server.Port, LdapSettings.Ldaps, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "disabledforlocaladdresses");
        using var caller = new CancellationTokenSource(200);

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", caller.Token));

        failure.Should().BeOfType<OperationCanceledException>();

        // The half-open connection goes with the cancellation. The server
        // sees the client side close, as the leaves-no-connection-behind
        // tests prove with the same helper.
        var closed = await server.ClientSideClosedAsync(TimeSpan.FromSeconds(10));
        closed.Should().BeTrue("the listener side should read end of stream or a reset");
    }

    [Theory]
    [InlineData(LdapSettings.Ldaps)]
    [InlineData(LdapSettings.StartTls)]
    [InlineData(LdapSettings.None)]
    public async Task A_bind_against_a_server_that_never_answers_gives_up_within_the_limit(string encryption)
    {
        await using var server = new SilentServer();
        var settings = new LdapSettings("127.0.0.1", server.Port, encryption, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");
        var directory = new NovellLdapDirectory { ConnectTimeoutMs = 1_000, OperationTimeoutMs = 1_000 };
        var watch = Stopwatch.StartNew();

        var failure = await Record.ExceptionAsync(() =>
            directory.BindAsync(settings, "uid=jane,dc=example,dc=com", "hunter2", CancellationToken.None));

        watch.Stop();
        failure.Should().BeOfType<LdapDirectoryException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task An_encryption_value_the_code_does_not_know_ends_before_any_contact()
    {
        // The rules refuse such a value on the settings page, but a
        // hand-edited config can still hold one. Plain text with it would
        // send the password in the clear.
        var settings = new LdapSettings("127.0.0.1", ClosedPort(), "LDAPS", "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");
        var directory = new NovellLdapDirectory();

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.Other);
        exception.Message.Should().Be("The encryption value of the LDAP settings is not one that Sportarr knows. Set it to ldaps, starttls or none.");
    }

    [Fact]
    public async Task A_bind_dn_with_no_bind_password_ends_with_the_search_account_code_before_any_contact()
    {
        // A hand-edited config.xml can hold a bind DN and no password.
        // A bind with a name and no password can read as anonymous
        // (RFC 4513 5.1.2), so the search refuses these values before
        // the connect.
        await using var server = new SilentServer();
        var settings = new LdapSettings("127.0.0.1", server.Port, LdapSettings.Ldaps, "cn=search,dc=example,dc=com", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");
        var directory = new NovellLdapDirectory();

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.SearchAccount);
        server.AcceptedCount.Should().Be(0, "the silent server sees no connection");
    }

    [Fact]
    public async Task A_bind_password_with_no_bind_dn_ends_with_the_search_account_code_before_any_contact()
    {
        // The other way round of the rule above. A hand-edited config.xml
        // can hold a bind password and no DN. The search refuses these
        // values before the connect.
        await using var server = new SilentServer();
        var settings = new LdapSettings("127.0.0.1", server.Port, LdapSettings.Ldaps, "", "hunter2",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");
        var directory = new NovellLdapDirectory();

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.SearchAccount);
        server.AcceptedCount.Should().Be(0, "the silent server sees no connection");
    }

    [Theory]
    [InlineData("", "hunter2")]
    [InlineData("uid=jane,dc=example,dc=com", "")]
    public async Task An_empty_dn_or_an_empty_password_returns_false_and_makes_no_connection(string dn, string password)
    {
        // No password and no DN never goes out. A bind with a name and
        // no password can read as anonymous (RFC 4513 5.1.2 and 6.3.1),
        // and a directory can answer success to it.
        await using var server = new SilentServer();
        var settings = Settings(server.Port, LdapSettings.Ldaps);
        var directory = new NovellLdapDirectory();

        var result = await directory.BindAsync(settings, dn, password, CancellationToken.None);

        result.Should().BeFalse();
        server.AcceptedCount.Should().Be(0, "the silent server sees no connection");
    }

    [Fact]
    public async Task A_starttls_server_that_never_answers_leaves_no_connection_behind()
    {
        await using var server = new SilentServer();
        var directory = OneSecondDirectory();
        var settings = Settings(server.Port, LdapSettings.StartTls);

        await LeavesNoConnectionBehind(server, ct => directory.FindAsync(settings, "jane", ct));
    }

    [Theory]
    [InlineData(LdapSettings.Ldaps)]
    [InlineData(LdapSettings.None)]
    public async Task A_find_against_a_server_that_never_answers_leaves_no_connection_behind(string encryption)
    {
        await using var server = new SilentServer();
        var directory = OneSecondDirectory();
        var settings = Settings(server.Port, encryption);

        await LeavesNoConnectionBehind(server, ct => directory.FindAsync(settings, "jane", ct));
    }

    [Theory]
    [InlineData(LdapSettings.StartTls)]
    [InlineData(LdapSettings.Ldaps)]
    [InlineData(LdapSettings.None)]
    public async Task A_bind_against_a_server_that_never_answers_leaves_no_connection_behind(string encryption)
    {
        await using var server = new SilentServer();
        var directory = OneSecondDirectory();
        var settings = Settings(server.Port, encryption);

        await LeavesNoConnectionBehind(server,
            ct => directory.BindAsync(settings, "uid=jane,dc=example,dc=com", "hunter2", ct));
    }

    [Fact]
    public async Task When_the_transport_cannot_be_closed_the_connection_is_counted_and_the_ninth_attempt_fails_at_once()
    {
        // Let a cleanup a previous test started settle first, so a count it
        // adds cannot land after the reset below.
        await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0, TimeSpan.FromSeconds(10));
        NovellLdapDirectory.ResetStuckStartTlsCount();
        await using var server = new SilentServer();
        var directory = OneSecondDirectory();
        var settings = Settings(server.Port, LdapSettings.StartTls);
        directory.CloseTransportHook = _ => false;
        // The no-op release holds the stuck calls, so the count stays at
        // the limit while the test proves the breaker.
        directory.ReleaseSemaphoreHook = _ => { };
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));
                failure.Should().BeOfType<LdapDirectoryException>();
            }

            // The eight cleanups ran off the request and each counted one.
            var settled = await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0,
                TimeSpan.FromSeconds(15));
            settled.Should().BeTrue("the eight cleanups should finish");
            NovellLdapDirectory.StuckStartTlsCount.Should().Be(8);

            var watch = Stopwatch.StartNew();
            var ninth = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));
            watch.Stop();

            var exception = ninth.Should().BeOfType<LdapDirectoryException>().Subject;
            exception.Code.Should().Be(LdapDirectoryException.Unreachable);
            exception.Message.Should().Be(
                "The directory server at 127.0.0.1 did not answer earlier StartTLS requests, and Sportarr holds too many of them open. Restart Sportarr, or use LDAPS.");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
        }
        finally
        {
            directory.CloseTransportHook = null;
            directory.ReleaseSemaphoreHook = null;
            NovellLdapDirectory.ResetStuckStartTlsCount();
        }
    }

    [Fact]
    public async Task When_the_counted_connections_end_the_count_heals_and_a_new_attempt_goes_to_the_server()
    {
        // Let a cleanup a previous test started settle first, so a count it
        // adds cannot land after the reset below.
        await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0, TimeSpan.FromSeconds(10));
        NovellLdapDirectory.ResetStuckStartTlsCount();
        await using var server = new SilentServer();
        var directory = OneSecondDirectory();
        var settings = Settings(server.Port, LdapSettings.StartTls);
        var held = new System.Collections.Concurrent.ConcurrentBag<LdapConnection>();
        directory.CloseTransportHook = connection =>
        {
            held.Add(connection);
            return false;
        };
        // The no-op release holds the stuck calls, so the count stays at
        // the limit until the test ends the connections itself.
        directory.ReleaseSemaphoreHook = _ => { };
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));
                failure.Should().BeOfType<LdapDirectoryException>();
            }

            var settled = await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0,
                TimeSpan.FromSeconds(15));
            settled.Should().BeTrue("the eight cleanups should finish");
            NovellLdapDirectory.StuckStartTlsCount.Should().Be(8);
            held.Should().HaveCount(8);

            // The stop is on. A new attempt fails at once.
            var stopped = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));
            stopped.Should().BeOfType<LdapDirectoryException>().Subject.Message
                .Should().Contain("Restart Sportarr, or use LDAPS");

            // The server closes the held connections, and the write semaphore
            // each stuck flow holds is freed, as the cleanup of a normal
            // stuck connection does. Every stuck call then ends, takes its
            // connection off the count, and the stop heals.
            EndHeldConnections(server, held);
            var healed = await WaitUntilAsync(() => NovellLdapDirectory.StuckStartTlsCount == 0, TimeSpan.FromSeconds(10));
            healed.Should().BeTrue("the eight ends should take the connections off the count");

            // A new attempt goes to the server again. It fails as a silent
            // server fails, not as the stop.
            var attempt = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));
            var exception = attempt.Should().BeOfType<LdapDirectoryException>().Subject;
            exception.Message.Should().Be(
                "The directory server at 127.0.0.1 did not answer. Check the host, the port and the encryption.");

            // Let the last cleanup finish counting, then end the last
            // connection so the count drains before the reset.
            settled = await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0, TimeSpan.FromSeconds(10));
            settled.Should().BeTrue();
            EndHeldConnections(server, held);
            var drained = await WaitUntilAsync(() => NovellLdapDirectory.StuckStartTlsCount == 0, TimeSpan.FromSeconds(10));
            drained.Should().BeTrue();
        }
        finally
        {
            directory.CloseTransportHook = null;
            directory.ReleaseSemaphoreHook = null;
            NovellLdapDirectory.ResetStuckStartTlsCount();
        }
    }

    [Fact]
    public async Task When_the_transport_cannot_be_closed_the_freed_semaphore_ends_the_stuck_call()
    {
        // Let a cleanup a previous test started settle first, so a count it
        // adds cannot land after the reset below.
        await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0, TimeSpan.FromSeconds(10));
        NovellLdapDirectory.ResetStuckStartTlsCount();
        await using var server = new SilentServer();
        var lines = new CapturingLogger();
        var directory = new NovellLdapDirectory(lines) { ConnectTimeoutMs = 1_000, OperationTimeoutMs = 1_000 };
        var settings = Settings(server.Port, LdapSettings.StartTls);
        // The transport close fails and the connection stays open. The
        // cleanup frees the write semaphore anyway, because the release
        // reaches other members of the library. The freed semaphore wakes
        // the stuck call, and the call takes its connection off the count.
        directory.CloseTransportHook = _ => false;
        try
        {
            var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));
            failure.Should().BeOfType<LdapDirectoryException>();

            // The cleanup writes the count warning when it counts the
            // connection. It stays in the lines, so the count is not a
            // race the test has to catch between two polls.
            var counted = await WaitUntilAsync(
                () => lines.Lines.Any(line => line.Contains("took a StartTLS connection", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(5));
            counted.Should().BeTrue("the cleanup should count the connection");

            // Only the end of the stuck call takes the count off, so a
            // drain proves the freed semaphore woke it.
            var drained = await WaitUntilAsync(() => NovellLdapDirectory.StuckStartTlsCount == 0,
                TimeSpan.FromSeconds(10));
            drained.Should().BeTrue("the freed semaphore should end the stuck call");

            var settled = await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0,
                TimeSpan.FromSeconds(10));
            settled.Should().BeTrue();
        }
        finally
        {
            directory.CloseTransportHook = null;
            NovellLdapDirectory.ResetStuckStartTlsCount();
        }
    }

    /// <summary>
    /// An ILogger that keeps every formatted line, so a test can read what
    /// the directory would write to the log.
    /// </summary>
    private sealed class CapturingLogger : ILogger<NovellLdapDirectory>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));
    }

    /// <summary>
    /// Closes the connections the server holds and frees the library write
    /// semaphore each stuck StartTLS flow holds, the same way the cleanup of
    /// a normal stuck connection does. The stuck call then ends.
    /// </summary>
    private static void EndHeldConnections(SilentServer server, System.Collections.Concurrent.ConcurrentBag<LdapConnection> held)
    {
        server.CloseHeld();
        foreach (var connection in held)
        {
            var libraryConnection = typeof(LdapConnection)
                .GetProperty("Connection", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetValue(connection);
            if (libraryConnection == null)
            {
                continue;
            }

            var type = libraryConnection.GetType();
            var ownerField = type.GetField("_writeSemaphoreOwner", BindingFlags.NonPublic | BindingFlags.Instance);
            if (ownerField?.GetValue(libraryConnection) is int ownerId && ownerId != 0)
            {
                type.GetMethod("FreeWriteSemaphore", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?.Invoke(libraryConnection, new object[] { ownerId });
            }
        }
    }

    [Fact]
    public void The_private_member_of_the_library_is_still_there()
    {
        // The cleanup and ForbidReconnect reach these by reflection. A package
        // update that moves one makes the cleanup or the forbid fail and this
        // test fail with it.
        var connection = new LdapConnection();
        var property = typeof(LdapConnection).GetProperty("Connection", BindingFlags.NonPublic | BindingFlags.Instance);
        property.Should().NotBeNull("the library keeps its private Connection property");

        var libraryConnection = property!.GetValue(connection);
        libraryConnection.Should().NotBeNull();
        var type = libraryConnection!.GetType();

        foreach (var name in new[] { "_inStream", "_outStream", "_socket", "_nonTlsBackup", "_writeSemaphoreOwner" })
        {
            type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).Should()
                .NotBeNull($"the library keeps the private field {name}");
        }

        type.GetMethod("FreeWriteSemaphore", BindingFlags.NonPublic | BindingFlags.Instance).Should()
            .NotBeNull("the library keeps FreeWriteSemaphore");

        // ForbidReconnect takes the host away through this property and its
        // set method, which the library does not make public.
        var hostProperty = type.GetProperty("Host", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        hostProperty.Should().NotBeNull("the library keeps the Host property");
        hostProperty!.GetSetMethod(nonPublic: true).Should().NotBeNull("the library keeps the set method of Host");
    }

    private static NovellLdapDirectory OneSecondDirectory() => new() { ConnectTimeoutMs = 1_000, OperationTimeoutMs = 1_000 };

    private static LdapSettings Settings(int port, string encryption) =>
        new("127.0.0.1", port, encryption, "", "", "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

    /// <summary>
    /// Runs one directory call against a silent server and proves the call
    /// ends at the limit, the client side of the connection closes, and no
    /// connection stays behind.
    /// </summary>
    private static async Task LeavesNoConnectionBehind(SilentServer server, Func<CancellationToken, Task> call)
    {
        // Let a cleanup a previous test started settle first, so a count it
        // adds cannot land after the reset below.
        await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0, TimeSpan.FromSeconds(10));
        NovellLdapDirectory.ResetStuckStartTlsCount();
        var watch = Stopwatch.StartNew();

        var failure = await Record.ExceptionAsync(() => call(CancellationToken.None));

        watch.Stop();
        failure.Should().BeOfType<LdapDirectoryException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));

        var closed = await server.ClientSideClosedAsync(TimeSpan.FromSeconds(10));
        closed.Should().BeTrue("the listener side should read end of stream or a reset");

        var settled = await WaitUntilAsync(() => NovellLdapDirectory.PendingStartTlsCleanups == 0,
            TimeSpan.FromSeconds(10));
        settled.Should().BeTrue("the off-request cleanup should finish");
        NovellLdapDirectory.StuckStartTlsCount.Should().Be(0);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < timeout)
        {
            await Task.Delay(10);
        }

        return condition();
    }

    /// <summary>
    /// A port on this computer that nothing listens on.
    /// </summary>
    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// A server that takes every connection and never writes to it. It
    /// stays open for the whole test and every accepted connection is held
    /// open, so the call under test waits for an answer that never comes.
    /// A test gives it an address and a port of its own when a second
    /// listener must share the port on another loopback address.
    /// </summary>
    private sealed class SilentServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _held = [];
        private readonly Task _accepting;

        public SilentServer() : this(IPAddress.Loopback, 0)
        {
        }

        public SilentServer(IPAddress address, int port)
        {
            _listener = new TcpListener(address, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAndHoldAsync();
        }

        public int Port { get; }

        /// <summary>
        /// How many connections the server has taken. A test proves with
        /// it that a decision before the connect kept the connection
        /// away, or that the connect went to the address of the lookup.
        /// </summary>
        public int AcceptedCount
        {
            get { lock (_held) return _held.Count; }
        }

        /// <summary>
        /// Reads from the held connection until the client side closes it.
        /// True when the read reaches end of stream or a reset. False when
        /// the timeout comes first and the connection is still open. The
        /// bytes the app sent are drained first, because this server never
        /// reads them.
        /// </summary>
        public async Task<bool> ClientSideClosedAsync(TimeSpan timeout)
        {
            TcpClient client;
            lock (_held)
            {
                if (_held.Count == 0)
                {
                    return false;
                }

                client = _held[^1];
            }

            using var cts = new CancellationTokenSource(timeout);
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[512];
                while (await stream.ReadAsync(buffer, cts.Token) != 0)
                {
                    // Drain the bytes the app sent. The server never writes.
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch (SocketException)
            {
                return true;
            }
        }

        /// <summary>
        /// Closes every held connection, as a server that restarts or drops
        /// its clients would. The stuck calls on them end.
        /// </summary>
        public void CloseHeld()
        {
            lock (_held)
            {
                foreach (var client in _held)
                {
                    client.Dispose();
                }

                _held.Clear();
            }
        }

        private async Task AcceptAndHoldAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                // The connection is held open. The server never writes to it.
                lock (_held)
                {
                    _held.Add(client);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accepting;
            lock (_held)
            {
                foreach (var client in _held)
                {
                    client.Dispose();
                }
            }

            _stop.Dispose();
        }
    }
}
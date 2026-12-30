using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Novell.Directory.Ldap;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The library must not connect again in plain text for a bind. A
/// StartTLS connection that ends after the handshake and before the bind
/// must not send the bind DN and the password in the clear. These tests
/// run a server that speaks TLS and a little LDAP on 127.0.0.1, so the
/// connection takes its self-signed certificate.
/// </summary>
[Collection(NovellLdapDirectoryCollection.Name)]
public class NovellLdapDirectoryTlsTests
{
    private const string T1BindDn = "cn=search,dc=example,dc=com";
    private const string T1BindPassword = "clear-text-canary-7731";
    private const string T4BindDn = "uid=jane,dc=example,dc=com";
    private const string T4BindPassword = "jane-canary-5512";

    [Fact]
    public async Task When_the_connection_ends_after_starttls_the_bind_never_goes_out_in_plain_text()
    {
        // The test sets the order of the end: StartTLS completes, the
        // connect takes the host away, the hook signals the server, the
        // server closes the socket, the library sees the end, then the
        // bind goes out. Without the fix the library connects again in
        // plain text and sends the bind DN and the password. With the fix
        // the library has no host and the bind fails.
        await using var server = new TlsDirectoryServer(LdapSettings.StartTls) { CloseWhenSignaled = true };
        var directory = TlsDirectory();
        var sawTheEnd = false;
        directory.ConnectedHook = async connection =>
        {
            server.SignalClose();
            sawTheEnd = await WaitUntilNotConnectedAsync(connection);
        };
        var settings = Settings(server.Port, LdapSettings.StartTls, T1BindDn, T1BindPassword);

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        failure.Should().BeOfType<LdapDirectoryException>();

        // The hook runs after StartTLS passed and after the connect took
        // the host away. The test proves nothing unless the library saw the
        // connection end before the bind.
        sawTheEnd.Should().BeTrue("the library must see the connection end before the bind goes out");

        // Wait one second for a second connection.
        await Task.Delay(1_000);

        server.ConnectionCount.Should().Be(1, "the library must not connect again in plain text");
        foreach (var record in server.Connections)
        {
            var text = Encoding.Latin1.GetString(record.PlainBytesOutsideTls.ToArray());
            text.Should().NotContain(T1BindPassword, "the password must not leave in plain text");
            text.Should().NotContain(T1BindDn, "the bind DN must not leave in plain text");
        }
    }

    [Fact]
    public async Task When_the_library_cannot_be_kept_from_reconnecting_starttls_is_refused()
    {
        await using var server = new TlsDirectoryServer(LdapSettings.StartTls);
        var directory = TlsDirectory();
        directory.ForbidReconnectHook = _ => false;
        var settings = Settings(server.Port, LdapSettings.StartTls);

        var failure = await Record.ExceptionAsync(() => directory.FindAsync(settings, "jane", CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.Other);
        exception.Message.Should().Be("Sportarr cannot use StartTLS with this version of its LDAP library. Use LDAPS.");
        server.BindRequestCount.Should().Be(0, "the server read no bind request");
    }

    [Theory]
    [InlineData(LdapSettings.Ldaps)]
    [InlineData(LdapSettings.None)]
    public async Task When_the_library_cannot_be_kept_from_reconnecting_ldaps_and_none_go_on(string encryption)
    {
        await using var server = new TlsDirectoryServer(encryption);
        var directory = TlsDirectory();
        directory.ForbidReconnectHook = _ => false;
        var settings = Settings(server.Port, encryption);

        var result = await directory.BindAsync(settings, T4BindDn, T4BindPassword, CancellationToken.None);

        result.Should().BeTrue("the server answers the bind with 0, so the connection is used");
    }

    [Fact]
    public async Task Starttls_sends_the_bind_dn_and_the_password_inside_tls()
    {
        await using var server = new TlsDirectoryServer(LdapSettings.StartTls);
        var directory = TlsDirectory();
        var settings = Settings(server.Port, LdapSettings.StartTls);

        var result = await directory.BindAsync(settings, T4BindDn, T4BindPassword, CancellationToken.None);

        result.Should().BeTrue();
        server.BindRequestCount.Should().Be(1, "the server read one bind request");
        foreach (var record in server.Connections)
        {
            var text = Encoding.Latin1.GetString(record.PlainBytesOutsideTls.ToArray());
            text.Should().NotContain(T4BindPassword, "the bind travels inside TLS");
            text.Should().NotContain("uid=jane", "the bind DN travels inside TLS");
        }
    }

    [Fact]
    public async Task Ldaps_sends_the_bind_dn_and_the_password_inside_tls()
    {
        await using var server = new TlsDirectoryServer(LdapSettings.Ldaps);
        var directory = TlsDirectory();
        var settings = Settings(server.Port, LdapSettings.Ldaps);

        var result = await directory.BindAsync(settings, T4BindDn, T4BindPassword, CancellationToken.None);

        result.Should().BeTrue();
        server.BindRequestCount.Should().Be(1, "the server read one bind request");
    }

    [Fact]
    public async Task A_bind_answer_of_49_returns_false_and_of_53_ends_with_the_other_code()
    {
        await using (var invalid = new TlsDirectoryServer(LdapSettings.None) { BindResult = 49 })
        {
            var directory = TlsDirectory();
            var settings = Settings(invalid.Port, LdapSettings.None);

            var result = await directory.BindAsync(settings, T4BindDn, T4BindPassword, CancellationToken.None);

            result.Should().BeFalse("the server answers the bind with invalid credentials");
        }

        await using (var unwilling = new TlsDirectoryServer(LdapSettings.None) { BindResult = 53 })
        {
            var directory = TlsDirectory();
            var settings = Settings(unwilling.Port, LdapSettings.None);

            var failure = await Record.ExceptionAsync(() =>
                directory.BindAsync(settings, T4BindDn, T4BindPassword, CancellationToken.None));

            var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
            exception.Code.Should().Be(LdapDirectoryException.Other);
        }
    }

    [Theory]
    [InlineData(LdapSettings.Ldaps)]
    [InlineData(LdapSettings.None)]
    public async Task The_warning_when_the_library_cannot_be_kept_holds_the_host_and_no_secret(string encryption)
    {
        await using var server = new TlsDirectoryServer(encryption);
        var lines = new CapturingLogger();
        var directory = new NovellLdapDirectory(lines) { ConnectTimeoutMs = 5_000, OperationTimeoutMs = 5_000 };
        directory.ForbidReconnectHook = _ => false;
        var settings = Settings(server.Port, encryption);

        var result = await directory.BindAsync(settings, T4BindDn, T4BindPassword, CancellationToken.None);

        result.Should().BeTrue("the connection is used");
        var warnings = lines.Lines.Where(line => line.StartsWith("[LDAP]", StringComparison.Ordinal)).ToList();
        warnings.Should().ContainSingle("the directory writes one warning");
        warnings[0].Should().Contain("127.0.0.1", "the warning holds the host");
        warnings[0].Should().NotContain(T4BindPassword, "the warning holds no secret");
        warnings[0].Should().NotContain("uid=jane", "the warning holds no secret");
    }

    private static NovellLdapDirectory TlsDirectory() => new() { ConnectTimeoutMs = 5_000, OperationTimeoutMs = 5_000 };

    private static LdapSettings Settings(int port, string encryption, string bindDn = "", string bindPassword = "") =>
        new("127.0.0.1", port, encryption, bindDn, bindPassword, "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

    /// <summary>
    /// Waits until the library sees the connection end, asking every 20
    /// milliseconds. After five seconds it goes on anyway. True when the
    /// library saw the end.
    /// </summary>
    private static async Task<bool> WaitUntilNotConnectedAsync(LdapConnection connection)
    {
        var watch = Stopwatch.StartNew();
        while (connection.Connected && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
        }

        return !connection.Connected;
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
}
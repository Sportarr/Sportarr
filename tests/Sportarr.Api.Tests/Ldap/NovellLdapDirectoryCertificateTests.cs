using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using FluentAssertions;
using Sportarr.Api.Services.Ldap;
using Xunit;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The one read of the name before the connect. It decides the
/// addresses the connection tries and whether the connection takes a
/// certificate with errors, as the app's other TLS connections read
/// the Certificate Validation setting and the host. A made-up
/// resolver keeps the tests off the network.
/// </summary>
public class NovellLdapDirectoryCertificateTests
{
    private static readonly Func<string, CancellationToken, Task<IPAddress[]>> ResolvedAddresses = (host, _) => host switch
    {
        "ldap.lan" => Task.FromResult(new[] { IPAddress.Parse("192.168.1.20") }),
        "ldap.test" => Task.FromResult(new[] { IPAddress.Parse("192.168.1.20") }),
        "mixed.example" => Task.FromResult(new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("8.8.8.8") }),
        "two-local.test" => Task.FromResult(new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("192.168.2.20") }),
        "twice.test" => Task.FromResult(new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("192.168.1.20") }),
        "localhost" => Task.FromResult(new[] { IPAddress.Parse("::1"), IPAddress.Parse("127.0.0.1") }),
        "no-such.test" => throw new SocketException(),
        _ => throw new InvalidOperationException($"The test did not expect the name {host}."),
    };

    private static LdapSettings Settings(string host, string mode) =>
        new(host, 636, LdapSettings.Ldaps, "", "", "dc=example,dc=com", "(uid={username})", "entryUUID", mode);

    private static async Task<NovellLdapDirectory.LdapConnectTarget> DecideAsync(string host, string mode)
    {
        var directory = new NovellLdapDirectory { Resolve = ResolvedAddresses };
        return await directory.DecideTargetAsync(Settings(host, mode), CancellationToken.None);
    }

    /// <summary>
    /// The matrix runs every mode with every kind of host. The kinds are a
    /// private address, a public address, a name with one private and one
    /// public address, a name that cannot be looked up, localhost, and a
    /// loopback literal. The fourth value is the list of addresses the
    /// target holds.
    /// </summary>
    public static TheoryData<string, string, bool, string[]> DecisionMatrix()
    {
        var data = new TheoryData<string, string, bool, string[]>();
        foreach (var mode in new[] { "enabled", "weird", "" })
        {
            // Every other mode runs no lookup and takes no error. The
            // name is the one address, whatever it leads to.
            data.Add(mode, "192.168.1.20", false, new[] { "192.168.1.20" });
            data.Add(mode, "8.8.8.8", false, new[] { "8.8.8.8" });
            data.Add(mode, "ldap.lan", false, new[] { "ldap.lan" });
            data.Add(mode, "mixed.example", false, new[] { "mixed.example" });
            data.Add(mode, "no-such.test", false, new[] { "no-such.test" });
            // localhost and a loopback literal are the one exception.
            // They take the certificate, and the connect walks the
            // loopback addresses of the lookup.
            data.Add(mode, "localhost", true, new[] { "::1", "127.0.0.1" });
            data.Add(mode, "127.0.0.1", true, new[] { "127.0.0.1" });
        }

        // Disabled takes every certificate error and connects to the name.
        data.Add("disabled", "192.168.1.20", true, new[] { "192.168.1.20" });
        data.Add("disabled", "8.8.8.8", true, new[] { "8.8.8.8" });
        data.Add("disabled", "ldap.lan", true, new[] { "ldap.lan" });
        data.Add("disabled", "mixed.example", true, new[] { "mixed.example" });
        data.Add("disabled", "no-such.test", true, new[] { "no-such.test" });
        data.Add("disabled", "localhost", true, new[] { "localhost" });
        data.Add("disabled", "127.0.0.1", true, new[] { "127.0.0.1" });

        // Disabled for local addresses looks the name up. When every
        // address is local, the connection takes the certificate as it is.
        // The connect then walks the addresses of the lookup. In every
        // other case the connect goes to the name.
        data.Add("disabledforlocaladdresses", "192.168.1.20", true, new[] { "192.168.1.20" });
        data.Add("disabledforlocaladdresses", "8.8.8.8", false, new[] { "8.8.8.8" });
        data.Add("disabledforlocaladdresses", "ldap.lan", true, new[] { "192.168.1.20" });
        data.Add("disabledforlocaladdresses", "mixed.example", false, new[] { "mixed.example" });
        data.Add("disabledforlocaladdresses", "localhost", true, new[] { "::1", "127.0.0.1" });
        data.Add("disabledforlocaladdresses", "127.0.0.1", true, new[] { "127.0.0.1" });
        // Two local addresses give both, in the order of the lookup.
        data.Add("disabledforlocaladdresses", "two-local.test", true, new[] { "192.168.1.20", "192.168.2.20" });
        // An address that the lookup gives twice is in the list one time.
        data.Add("disabledforlocaladdresses", "twice.test", true, new[] { "192.168.1.20" });
        return data;
    }

    [Theory]
    [MemberData(nameof(DecisionMatrix))]
    public async Task The_decision_and_the_addresses_follow_the_mode_and_the_host(string mode, string host, bool takes, string[] addresses)
    {
        var target = await DecideAsync(host, mode);

        target.AcceptCertificateErrors.Should().Be(takes);
        target.Addresses.Should().Equal(addresses);
    }

    [Fact]
    public async Task With_no_encryption_two_addresses_of_the_own_network_give_both_addresses()
    {
        var directory = new NovellLdapDirectory { Resolve = ResolvedAddresses };
        var settings = new LdapSettings("two-local.test", 636, LdapSettings.None, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

        var target = await directory.DecideTargetAsync(settings, CancellationToken.None);

        target.AcceptCertificateErrors.Should().BeFalse();
        target.Addresses.Should().Equal(new[] { "192.168.1.20", "192.168.2.20" });
    }

    [Fact]
    public async Task A_name_that_cannot_be_looked_up_ends_before_the_connect_when_local_addresses_are_followed()
    {
        var failure = await Record.ExceptionAsync(() => DecideAsync("no-such.test", "disabledforlocaladdresses"));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.Unreachable);
        exception.Message.Should().Be("The name no-such.test of the directory server could not be looked up.");
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("disabled")]
    [InlineData("disabledforlocaladdresses")]
    [InlineData("weird")]
    [InlineData("")]
    public async Task No_error_is_taken_in_every_mode_and_an_error_follows_the_one_decision(string mode)
    {
        var target = await DecideAsync("ldap.test", mode);

        NovellLdapDirectory.TakesCertificate(SslPolicyErrors.None, target).Should().BeTrue();
        NovellLdapDirectory.TakesCertificate(SslPolicyErrors.RemoteCertificateChainErrors, target)
            .Should().Be(target.AcceptCertificateErrors, "the callback runs no lookup of its own");
    }

    // ---- With no encryption, only a named list of local addresses is the own network ----

    private static LdapSettings NoneSettings(string host) =>
        new(host, 636, LdapSettings.None, "", "", "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

    private static string OwnNetworkSentence(string host) =>
        $"The directory server at {host} is not on your own network, so Sportarr does not connect to it without encryption. Use LDAPS or StartTLS.";

    [Theory]
    [InlineData("100.64.0.9")]
    [InlineData("2002:c0a8:101::5")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::ffff:8.8.8.8")]
    public async Task With_no_encryption_a_literal_address_that_is_not_local_is_refused(string host)
    {
        // The reverse of the SsrfGuard list would let these through. The
        // carrier-grade NAT range and a 6to4 address are not the own
        // network, so the decision refuses them before any contact.
        var directory = new NovellLdapDirectory();

        var failure = await Record.ExceptionAsync(() => directory.DecideTargetAsync(NoneSettings(host), CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.Other);
        exception.Message.Should().Be(OwnNetworkSentence(host));
    }

    [Fact]
    public async Task With_no_encryption_a_name_that_leads_to_a_public_address_is_refused()
    {
        var directory = new NovellLdapDirectory
        {
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse("192.168.1.5"), IPAddress.Parse("8.8.8.8") }),
        };

        var failure = await Record.ExceptionAsync(() => directory.DecideTargetAsync(NoneSettings("ldap.mixed.test"), CancellationToken.None));

        var exception = failure.Should().BeOfType<LdapDirectoryException>().Subject;
        exception.Code.Should().Be(LdapDirectoryException.Other);
        exception.Message.Should().Be(OwnNetworkSentence("ldap.mixed.test"));
    }

    [Theory]
    [InlineData("fd00::20")]
    [InlineData("169.254.10.10")]
    [InlineData("10.1.2.3")]
    [InlineData("::ffff:192.168.1.5")]
    [InlineData("127.0.1.1")]
    public async Task With_no_encryption_a_name_that_leads_to_a_local_address_gives_that_address(string address)
    {
        var directory = new NovellLdapDirectory
        {
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }),
        };

        var target = await directory.DecideTargetAsync(NoneSettings("ldap.local.test"), CancellationToken.None);

        target.AcceptCertificateErrors.Should().BeFalse();
        target.Addresses.Should().Equal(new[] { IPAddress.Parse(address).ToString() });
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("disabledforlocaladdresses")]
    public async Task A_lookup_that_mixes_a_loopback_and_a_public_address_sends_the_target_to_the_name(string mode)
    {
        // The host is localhost, but the lookup also gives a public
        // address. Not every address is loopback, so the connect goes to
        // the name and takes no certificate with errors.
        var directory = new NovellLdapDirectory
        {
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.1"), IPAddress.Parse("8.8.8.8") }),
        };
        var settings = new LdapSettings("localhost", 636, LdapSettings.Ldaps, "", "",
            "dc=example,dc=com", "(uid={username})", "entryUUID", mode);

        var target = await directory.DecideTargetAsync(settings, CancellationToken.None);

        target.AcceptCertificateErrors.Should().BeFalse("the lookup is not all loopback");
        target.Addresses.Should().Equal(new[] { "localhost" });
    }
}
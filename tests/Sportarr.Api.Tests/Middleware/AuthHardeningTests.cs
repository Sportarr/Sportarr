using System.Net;
using FluentAssertions;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Middleware;
using Sportarr.Api.Models;
using Sportarr.Api.Startup;
using Xunit;

namespace Sportarr.Api.Tests.Middleware;

public class AuthHardeningTests
{
    private static HttpContext Request(string peer, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }
        return context;
    }

    // Runs the capture, then replaces the connection address the way
    // UseForwardedHeaders does with a caller-sent X-Forwarded-For.
    private static async Task<HttpContext> ForwardedRequest(string peer, string forwardedFor, params (string Name, string Value)[] headers)
    {
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UseConnectionPeerCapture();
        app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(forwardedFor);
            return next(context);
        });
        app.Run(_ => Task.CompletedTask);

        var context = Request(peer, headers);
        await app.Build()(context);
        return context;
    }

    [Fact]
    public async Task ThePeerAddressIsTheSocketNotTheForwardedValue()
    {
        var context = await ForwardedRequest("203.0.113.9", "127.0.0.1");

        ConnectionPeer.GetPeerAddress(context).Should().Be(IPAddress.Parse("203.0.113.9"));
        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("127.0.0.1"));
    }

    [Fact]
    public async Task ThroughAPrivateProxyTheLimitsUseTheForwardedClient()
    {
        var context = await ForwardedRequest("172.18.0.2", "203.0.113.50");

        ServiceCollectionExtensions.LoginRateLimitPartitionKey(context).Should().Be("203.0.113.50");
        ConnectionPeer.GetRateLimitAddress(context).Should().Be(IPAddress.Parse("203.0.113.50"));
    }

    [Fact]
    public async Task FromAPublicPeerTheLimitsIgnoreASpoofedForwardedAddress()
    {
        var first = await ForwardedRequest("8.8.8.8", "1.1.1.1");
        var second = await ForwardedRequest("8.8.8.8", "9.9.9.9");

        ServiceCollectionExtensions.LoginRateLimitPartitionKey(first).Should().Be("8.8.8.8");
        ServiceCollectionExtensions.LoginRateLimitPartitionKey(second).Should().Be("8.8.8.8");
        ConnectionPeer.GetRateLimitAddress(second).Should().Be(IPAddress.Parse("8.8.8.8"));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.17.0.5")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.10.1")]
    [InlineData("100.64.1.1")]
    [InlineData("::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:192.168.1.20")]
    public void WithTheLegacyMarkerAndNoListProxyUserHeadersAreIgnoredFromAPrivatePeer(string peer)
    {
        DynamicAuthenticationMiddleware.GetExternalAuthUser(Request(peer, ("Remote-User", "me")), LegacyTrust)
            .Should().BeNull();
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("::ffff:10.0.0.5")]
    public void ProxyUserHeadersAreReadFromAListedPeer(string peer)
    {
        DynamicAuthenticationMiddleware.GetExternalAuthUser(
                Request(peer, ("Remote-User", "me")),
                new SecuritySettings { AuthenticationMethod = "external", TrustedProxies = "10.0.0.5" })
            .Should().Be("me");
    }

    // An install that used External before Trusted proxies existed.
    private static readonly SecuritySettings LegacyTrust = new() { AuthenticationMethod = "external", LegacyProxyTrust = true };

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("::ffff:8.8.8.8")]
    public void ProxyUserHeadersAreIgnoredFromAPublicPeer(string peer)
    {
        DynamicAuthenticationMiddleware.GetExternalAuthUser(Request(peer, ("Remote-User", "me")), LegacyTrust)
            .Should().BeNull();
    }

    [Fact]
    public async Task AForwardedPrivateAddressDoesNotMakeAPublicPeerTrusted()
    {
        var context = await ForwardedRequest("8.8.8.8", "127.0.0.1", ("X-Forwarded-User", "me"));

        DynamicAuthenticationMiddleware.GetExternalAuthUser(context, LegacyTrust).Should().BeNull();
        DynamicAuthenticationMiddleware.GetExternalAuthUser(context, new SecuritySettings { TrustedProxies = "127.0.0.1" })
            .Should().BeNull();
    }

    [Theory]
    [InlineData("POST", "/api/system/restart", "cross-site", true)]
    [InlineData("PUT", "/api/settings", "cross-site", true)]
    [InlineData("PATCH", "/api/league/1", "Cross-Site", true)]
    [InlineData("DELETE", "/api/event/1", "cross-site", true)]
    [InlineData("POST", "/api/login", "cross-site", true)]
    [InlineData("GET", "/api/settings", "cross-site", false)]
    [InlineData("POST", "/api/settings", "same-origin", false)]
    [InlineData("POST", "/api/settings", "same-site", false)]
    [InlineData("POST", "/api/settings", "none", false)]
    [InlineData("POST", "/api/settings", null, false)]
    [InlineData("POST", "/login", "cross-site", false)]
    public void CrossSiteApiWritesAreDetected(string method, string path, string? fetchSite, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        if (fetchSite != null)
        {
            context.Request.Headers["Sec-Fetch-Site"] = fetchSite;
        }

        DynamicAuthenticationMiddleware.IsCrossSiteApiWrite(context).Should().Be(expected);
    }

    private static HttpContext OriginRequest(string peer, string host, string scheme, params (string Name, string Value)[] headers)
    {
        var context = Request(peer, headers);
        context.Request.Method = "POST";
        context.Request.Path = "/api/settings";
        context.Request.Host = new HostString(host);
        context.Request.Scheme = scheme;
        return context;
    }

    [Theory]
    [InlineData("http://192.168.1.5:1867", true)]
    [InlineData("HTTP://192.168.1.5:1867", true)]
    [InlineData("http://192.168.1.5:8080", false)]
    [InlineData("http://evil.example", false)]
    [InlineData("null", false)]
    [InlineData("file://x", false)]
    public void TheOriginMustNameThisServer(string origin, bool expected)
    {
        var context = OriginRequest("8.8.8.8", "192.168.1.5:1867", "http", ("Origin", origin));

        DynamicAuthenticationMiddleware.IsSameOriginOrUnknown(context).Should().Be(expected);
    }

    [Theory]
    [InlineData("http://192.168.1.5:1867/settings", true)]
    [InlineData("http://192.168.1.5:8080/page", false)]
    [InlineData("not a url", false)]
    public void WithoutAnOriginTheRefererIsCompared(string referer, bool expected)
    {
        var context = OriginRequest("8.8.8.8", "192.168.1.5:1867", "http", ("Referer", referer));

        DynamicAuthenticationMiddleware.IsSameOriginOrUnknown(context).Should().Be(expected);
    }

    [Fact]
    public void ARequestWithNoOriginAndNoRefererIsAllowed()
    {
        var context = OriginRequest("8.8.8.8", "192.168.1.5:1867", "http");

        DynamicAuthenticationMiddleware.IsSameOriginOrUnknown(context).Should().BeTrue();
    }

    [Fact]
    public void BehindAPrivateProxyTheForwardedHostIsAccepted()
    {
        var context = OriginRequest("172.18.0.2", "sportarr:1867", "http",
            ("Origin", "https://sportarr.example.com"), ("X-Forwarded-Host", "sportarr.example.com"));

        DynamicAuthenticationMiddleware.IsSameOriginOrUnknown(context).Should().BeTrue();
    }

    [Fact]
    public void BehindAPrivateProxyThatEndsTlsTheHostMatchesWithoutTheScheme()
    {
        var context = OriginRequest("172.18.0.2", "sportarr.example.com", "http",
            ("Origin", "https://sportarr.example.com"));

        DynamicAuthenticationMiddleware.IsSameOriginOrUnknown(context).Should().BeTrue();
    }

    [Fact]
    public void AForwardedHostFromAPublicPeerIsIgnored()
    {
        var context = OriginRequest("8.8.8.8", "sportarr:1867", "http",
            ("Origin", "https://evil.example"), ("X-Forwarded-Host", "evil.example"));

        DynamicAuthenticationMiddleware.IsSameOriginOrUnknown(context).Should().BeFalse();
    }

    [Fact]
    public void TheHostThatForwardedHeadersReplacedStillMatches()
    {
        var context = OriginRequest("172.18.0.2", "sportarr.example.com", "https",
            ("Origin", "http://192.168.1.5:1867"), ("X-Original-Host", "192.168.1.5:1867"), ("X-Original-Proto", "http"));

        DynamicAuthenticationMiddleware.IsSameOriginOrUnknown(context).Should().BeTrue();
    }

    [Theory]
    [InlineData("POST", "/api/settings", true)]
    [InlineData("DELETE", "/api/event/1", true)]
    [InlineData("GET", "/api/settings", false)]
    [InlineData("POST", "/login", false)]
    public void ApiWritesAreDetected(string method, string path, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;

        DynamicAuthenticationMiddleware.IsApiWrite(context).Should().Be(expected);
    }

    private static string Hash(string value) => BasicAuthThrottle.HashCredential(value);

    [Fact]
    public void DistinctWrongCredentialsAreLimitedPerSource()
    {
        var throttle = new BasicAuthThrottle();
        var attacker = IPAddress.Parse("8.8.8.8");

        for (var i = 0; i < BasicAuthThrottle.Limit; i++)
        {
            throttle.TryReserve(attacker, Hash("guess" + i)).Should().BeTrue();
            throttle.Complete(attacker, Hash("guess" + i), succeeded: false);
        }

        throttle.TryReserve(attacker, Hash("right")).Should().BeFalse();
        throttle.TryReserve(IPAddress.Parse("1.1.1.1"), Hash("guess")).Should().BeTrue();
    }

    [Fact]
    public void OneStaleCredentialCountsOnce()
    {
        var throttle = new BasicAuthThrottle();
        var browser = IPAddress.Parse("192.168.1.30");

        for (var i = 0; i < BasicAuthThrottle.Limit * 3; i++)
        {
            throttle.TryReserve(browser, Hash("stale")).Should().BeTrue();
            throttle.Complete(browser, Hash("stale"), succeeded: false);
        }

        throttle.TryReserve(browser, Hash("right")).Should().BeTrue();
    }

    [Fact]
    public void ParallelGuessesCannotPassTheLimitTogether()
    {
        var throttle = new BasicAuthThrottle();
        var attacker = IPAddress.Parse("8.8.8.8");

        var reserved = Enumerable.Range(0, 50)
            .AsParallel()
            .Count(i => throttle.TryReserve(attacker, Hash("guess" + i)));

        reserved.Should().Be(BasicAuthThrottle.Limit);
    }

    [Fact]
    public void ParallelRequestsWithOneCredentialAreNotLimited()
    {
        var throttle = new BasicAuthThrottle();
        var browser = IPAddress.Parse("192.168.1.30");

        var reserved = Enumerable.Range(0, 50).Count(_ => throttle.TryReserve(browser, Hash("right")));

        reserved.Should().Be(50);
    }

    [Fact]
    public void AnIpv6NetworkIsOneSource()
    {
        BasicAuthThrottle.SourceKey(IPAddress.Parse("2001:db8:1:2::1"))
            .Should().Be(BasicAuthThrottle.SourceKey(IPAddress.Parse("2001:db8:1:2:ffff::9")));
        BasicAuthThrottle.SourceKey(IPAddress.Parse("2001:db8:1:3::1"))
            .Should().NotBe(BasicAuthThrottle.SourceKey(IPAddress.Parse("2001:db8:1:2::1")));
        BasicAuthThrottle.SourceKey(IPAddress.Parse("::ffff:8.8.8.8")).Should().Be("8.8.8.8");
    }

    [Fact]
    public void TheOldestSourceIsEvictedAtTheCap()
    {
        var throttle = new BasicAuthThrottle(3, TimeProvider.System);
        var first = IPAddress.Parse("8.8.8.1");
        for (var i = 0; i < BasicAuthThrottle.Limit; i++)
        {
            throttle.TryReserve(first, Hash("guess" + i));
            throttle.Complete(first, Hash("guess" + i), succeeded: false);
        }

        for (var i = 2; i <= 4; i++)
        {
            throttle.TryReserve(IPAddress.Parse("8.8.8." + i), Hash("x"));
        }

        throttle.TrackedSources.Should().Be(3);
        throttle.TryReserve(first, Hash("right")).Should().BeTrue();
    }

    [Fact]
    public void TheThrottleWarningIsLoggedOncePerSource()
    {
        var throttle = new BasicAuthThrottle();
        var attacker = IPAddress.Parse("8.8.8.8");
        throttle.TryReserve(attacker, Hash("guess"));

        throttle.TakeWarning(attacker).Should().BeTrue();
        throttle.TakeWarning(attacker).Should().BeFalse();
    }

    private static Func<Task<AuthenticateResult>> Password(bool correct) => () => Task.FromResult(correct
        ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("Basic")), "Basic"))
        : AuthenticateResult.Fail("wrong"));

    [Fact]
    public async Task ACorrectPasswordUsesNoBudgetButIsRefusedWhenThrottled()
    {
        var throttle = new BasicAuthThrottle();
        HttpContext Attempt(int i) => Request("8.8.8.8", ("Authorization", "Basic guess" + i));
        var correctCalls = 0;
        Func<Task<AuthenticateResult>> correct = () =>
        {
            correctCalls++;
            return Password(true)();
        };

        for (var i = 0; i < BasicAuthThrottle.Limit - 1; i++)
        {
            (await DynamicAuthenticationMiddleware.TryBasicAsync(Attempt(i), throttle, Password(false))).Outcome
                .Should().Be(DynamicAuthenticationMiddleware.BasicOutcome.Failed);
        }

        (await DynamicAuthenticationMiddleware.TryBasicAsync(Attempt(100), throttle, correct)).Outcome
            .Should().Be(DynamicAuthenticationMiddleware.BasicOutcome.Succeeded);

        (await DynamicAuthenticationMiddleware.TryBasicAsync(Attempt(50), throttle, Password(false))).Outcome
            .Should().Be(DynamicAuthenticationMiddleware.BasicOutcome.Failed);

        // Throttled: even the correct password is not checked.
        (await DynamicAuthenticationMiddleware.TryBasicAsync(Attempt(100), throttle, correct)).Outcome
            .Should().Be(DynamicAuthenticationMiddleware.BasicOutcome.Throttled);
        correctCalls.Should().Be(1);
    }

    [Fact]
    public async Task AnErrorInThePasswordCheckUsesNoBudget()
    {
        var throttle = new BasicAuthThrottle();
        for (var i = 0; i < BasicAuthThrottle.Limit * 2; i++)
        {
            var context = Request("8.8.8.8", ("Authorization", "Basic guess" + i));
            var act = () => DynamicAuthenticationMiddleware.TryBasicAsync(context, throttle, () => throw new InvalidOperationException());
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        throttle.TryReserve(IPAddress.Parse("8.8.8.8"), Hash("right")).Should().BeTrue();
    }

    [Fact]
    public async Task BasicIsNotTriedWithoutABasicHeader()
    {
        var context = Request("8.8.8.8", ("Authorization", "Bearer abc"));

        var (outcome, _) = await DynamicAuthenticationMiddleware.TryBasicAsync(context);

        outcome.Should().Be(DynamicAuthenticationMiddleware.BasicOutcome.NotAttempted);
    }
}

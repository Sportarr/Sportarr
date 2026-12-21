using System.Net;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Middleware;

/// <summary>
/// Keeps the address of the real TCP peer for the request.
/// UseForwardedHeaders replaces Connection.RemoteIpAddress with a value from
/// X-Forwarded-For, and any caller can send that header. Security decisions
/// that must not trust the caller read the peer from here.
/// </summary>
public static class ConnectionPeer
{
    private const string ItemKey = "Sportarr.ConnectionPeer";

    /// <summary>
    /// Records the TCP peer address. Register this before UseForwardedHeaders.
    /// </summary>
    public static IApplicationBuilder UseConnectionPeerCapture(this IApplicationBuilder app)
    {
        return app.Use((context, next) =>
        {
            context.Items[ItemKey] = context.Connection.RemoteIpAddress;
            return next(context);
        });
    }

    /// <summary>
    /// Returns the TCP peer address. Falls back to the connection address
    /// when the capture middleware did not run.
    /// </summary>
    public static IPAddress? GetPeerAddress(HttpContext context)
    {
        if (context.Items.TryGetValue(ItemKey, out var value) && value is IPAddress captured)
        {
            return captured;
        }

        return context.Connection.RemoteIpAddress;
    }

    /// <summary>
    /// Returns the address that failure limits count against. A private peer
    /// is usually your reverse proxy, so the forwarded client address is used.
    /// A public peer sets its own forwarded header, so the peer is used.
    /// </summary>
    public static IPAddress? GetRateLimitAddress(HttpContext context)
    {
        var peer = GetPeerAddress(context);
        if (peer != null && !SsrfGuard.IsPublicAddress(peer))
        {
            return context.Connection.RemoteIpAddress ?? peer;
        }

        return peer;
    }

    /// <summary>
    /// True when the TCP peer is loopback or on a private, link-local,
    /// shared or unique-local network.
    /// </summary>
    public static bool IsPrivatePeer(HttpContext context)
    {
        var peer = GetPeerAddress(context);
        return peer != null && !SsrfGuard.IsPublicAddress(peer);
    }

    /// <summary>
    /// True when the TCP peer is one of the trusted proxies. With an empty
    /// list no peer is trusted, except on an install that used External
    /// authentication before the list existed. That install keeps trusting
    /// private peers until the user sets the list.
    /// </summary>
    public static bool IsTrustedProxy(HttpContext context, string? trustedProxies, bool legacyPrivateTrust)
    {
        var peer = GetPeerAddress(context);
        if (peer == null)
        {
            return false;
        }

        var networks = SsrfGuard.ParseTrustedProxies(trustedProxies);
        if (networks.Count > 0)
        {
            return SsrfGuard.IsTrustedAddress(peer, networks);
        }

        return legacyPrivateTrust && !SsrfGuard.IsPublicAddress(peer);
    }
}

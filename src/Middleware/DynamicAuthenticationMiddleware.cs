using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Sportarr.Api.Data;
using Sportarr.Api.Models;

namespace Sportarr.Api.Middleware;

/// <summary>
/// Dynamic Authentication Middleware
/// Selects authentication scheme based on configuration
/// </summary>
public class DynamicAuthenticationMiddleware
{
    private readonly RequestDelegate _next;

    public DynamicAuthenticationMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, SportarrDbContext db, IConfiguration configuration, ILogger<DynamicAuthenticationMiddleware> logger)
    {
        var path = context.Request.Path.Value?.ToLower() ?? string.Empty;

        // Trace indexer manager requests at Debug. The manager polls /api/v1/* on a tight
        // loop, so logging every request (plus headers) at Information floods the
        // log on any instance with an indexer proxy configured. Operators who
        // need this turn on debug logging.
        // Sanitize user-controlled values to prevent log injection attacks
        if (path.StartsWith("/api/v1/"))
        {
            var sanitizedPath = SanitizeForLog(path);
            logger.LogDebug("[PROWLARR MIDDLEWARE] Request to {Path}", sanitizedPath);
            // Only log non-sensitive headers to prevent credential leakage
            var safeHeaders = context.Request.Headers
                .Where(h => !IsSensitiveHeader(h.Key))
                .Select(h => $"{SanitizeForLog(h.Key)}={SanitizeForLog(h.Value)}");
            logger.LogDebug("[PROWLARR MIDDLEWARE] Headers: {Headers}", string.Join(", ", safeHeaders));
        }

        // A browser sends cached Basic credentials and cookies on requests that
        // other sites start. Refuse cross-site writes to the API unless the
        // request carries a valid API key, which another site cannot know.
        if (IsCrossSiteApiWrite(context))
        {
            var crossSiteKeyResult = await context.AuthenticateAsync("API");
            if (!crossSiteKeyResult.Succeeded)
            {
                logger.LogWarning("[AUTH] Refused cross-site {Method} to {Path}",
                    context.Request.Method, SanitizeForLog(path));
                context.Response.StatusCode = 403;
                await context.Response.WriteAsJsonAsync(new { error = "Forbidden", message = "Cross-site requests to the API need an API key." });
                return;
            }
        }

        // Over plain HTTP a browser sends no Sec-Fetch-Site header. Compare the
        // Origin, or else the Referer, with this server. Public paths such as
        // the login use no stored credential, so they skip this check.
        if (IsApiWrite(context) && !IsPublicPath(path, context.Request.Method) && !IsSameOriginOrUnknown(context))
        {
            var originKeyResult = await context.AuthenticateAsync("API");
            if (!originKeyResult.Succeeded)
            {
                logger.LogWarning("[AUTH] Refused {Method} to {Path} from another origin",
                    context.Request.Method, SanitizeForLog(path));
                context.Response.StatusCode = 403;
                await context.Response.WriteAsJsonAsync(new { error = "Forbidden", message = "Requests to the API from another origin need an API key." });
                return;
            }
        }

        // Allow public paths
        if (IsPublicPath(path, context.Request.Method))
        {
            await _next(context);
            return;
        }

        // Get authentication settings
        var settings = await db.AppSettings.FirstOrDefaultAsync();
        SecuritySettings? securitySettings = null;

        if (settings != null)
        {
            try
            {
                securitySettings = JsonSerializer.Deserialize<SecuritySettings>(settings.SecuritySettings);
            }
            catch (Exception ex)
            {
                // Falls through to authMethod "none", which leaves the API key
                // as the only gate on /api. Say so: the key gate on
                // /initialize.json treats unreadable settings as auth-enabled
                // and withholds the key, so the two disagree and the UI loads
                // with no key and every call it makes is refused. Silently
                // that looks like the app is simply broken.
                logger.LogError(ex, "[AUTH] Security settings could not be read. Treating authentication as disabled; the UI may be unable to obtain its API key until this is repaired.");
            }
        }

        // Determine authentication method. Normalize both values: config.xml
        // carries PascalCase ("DisabledForLocalAddresses") and the startup sync
        // stores lowercase in the database, so a case-sensitive compare against
        // "disabledForLocalAddresses" silently never matches and the
        // enforcement decisions below misfire.
        var authMethod = (securitySettings?.AuthenticationMethod ?? "none").ToLowerInvariant();
        var authRequired = (securitySettings?.AuthenticationRequired ?? "disabledForLocalAddresses").ToLowerInvariant();

        // ALWAYS try API key first (highest priority, works regardless of auth settings)
        var apiKeyResult = await context.AuthenticateAsync("API");
        if (apiKeyResult.Succeeded)
        {
            if (path.StartsWith("/api/v1/"))
            {
                logger.LogDebug("[PROWLARR MIDDLEWARE] API key authentication succeeded");
            }
            context.User = apiKeyResult.Principal;
            await _next(context);
            return;
        }
        else if (path.StartsWith("/api/v1/"))
        {
            logger.LogWarning("[PROWLARR MIDDLEWARE] API key authentication failed");
        }

        // Handle External authentication (oauth-proxy, Authelia, Authentik, etc.)
        // External auth trusts the reverse proxy to handle authentication
        if (authMethod == "external")
        {
            // Check for common proxy auth headers
            var externalUser = GetExternalAuthUser(context, securitySettings);

            // Determine if we should enforce external auth headers
            bool shouldEnforceExternalAuth = authRequired == "enabled" ||
                                             !ExternalLocalExemptionApplies(context, securitySettings, authRequired);

            if (shouldEnforceExternalAuth && string.IsNullOrEmpty(externalUser))
            {
                // External auth is required and no trusted user header is present.
                // GetExternalAuthUser reads the header only from a trusted proxy,
                // so another caller cannot send the header itself.
                logger.LogWarning("[AUTH] External authentication required but no trusted auth headers found from {IP}",
                    ConnectionPeer.GetPeerAddress(context));
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = "Unauthorized", message = "External authentication required. Access through your authentication proxy. If you are locked out, stop Sportarr, then edit TrustedProxies or AuthenticationMethod in config.xml." });
                return;
            }

            if (!string.IsNullOrEmpty(externalUser))
            {
                logger.LogDebug("[AUTH] External authentication: user={User}", externalUser);
            }
            else
            {
                // No proxy header, so the local-address exemption is what let
                // this request through. Hold it to the same API key rule the
                // other methods apply below. Without it, external auth was the
                // one method that served settings and download client
                // credentials to any local caller with no key at all.
                var externalApiKey = configuration[Sportarr.Api.Constants.ConfigurationKeys.ApiKey];
                if (context.Request.Path.StartsWithSegments("/api") && !string.IsNullOrWhiteSpace(externalApiKey))
                {
                    context.Response.StatusCode = 401;
                    await context.Response.WriteAsJsonAsync(new { error = "Unauthorized", message = "API key required" });
                    return;
                }
            }

            // External auth - trust that the proxy handled authentication
            // Use None scheme to create an anonymous principal
            var noneResult = await context.AuthenticateAsync("None");
            if (noneResult.Succeeded)
            {
                context.User = noneResult.Principal;
            }

            await _next(context);
            return;
        }

        // Check if authentication should be enforced
        bool shouldEnforceAuth = authMethod != "none" &&
                                 (authRequired == "enabled" ||
                                  (authRequired == "disabledforlocaladdresses" && !IsLocalAddress(context)));

        if (!shouldEnforceAuth)
        {
            // Even when the browser-facing UI auth is disabled, the
            // API key gates the API itself. Without this, a port-forwarded install left at
            // the default AuthenticationMethod "none" exposes every /api/* endpoint to
            // anonymous callers (settings, download-client credentials, self-update, the
            // file editor) even though an API key is configured. The web UI and configured
            // integrations send the key (X-Api-Key / ?apikey=), so only anonymous callers
            // are rejected. We reach this branch only after the "API" scheme already failed.
            var configuredApiKey = configuration[Sportarr.Api.Constants.ConfigurationKeys.ApiKey];
            if (context.Request.Path.StartsWithSegments("/api") && !string.IsNullOrWhiteSpace(configuredApiKey))
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = "Unauthorized", message = "API key required" });
                return;
            }

            // No authentication required - use None scheme
            var noneResult = await context.AuthenticateAsync("None");
            if (noneResult.Succeeded)
            {
                context.User = noneResult.Principal;
            }

            await _next(context);
            return;
        }

        // Authentication is required - try schemes based on auth method

        // 1. Try Forms/Cookie authentication first (for browser sessions)
        var formsResult = await context.AuthenticateAsync("Forms");
        if (formsResult.Succeeded)
        {
            context.User = formsResult.Principal;
            await _next(context);
            return;
        }

        // 1b. The app's forms login does not issue an ASP.NET cookie ticket —
        // /api/login stores a DB-backed session id in the SportarrAuth cookie,
        // so the ticket scheme above can never decrypt it and always fails for
        // real browser sessions. Validate the DB session exactly the way
        // /api/auth/check does (same strict IP / user-agent binding). Without
        // this, a logged-in forms user passes auth/check but every other
        // /api request 401s — the UI loads with no data and settings refuse
        // to save.
        var sessionCookie = context.Request.Cookies["SportarrAuth"];
        if (!string.IsNullOrEmpty(sessionCookie))
        {
            var sessionService = context.RequestServices.GetRequiredService<Sportarr.Api.Services.SessionService>();
            var sessionIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var sessionUserAgent = context.Request.Headers["User-Agent"].ToString();
            var (sessionValid, sessionUser) = await sessionService.ValidateSessionAsync(
                sessionCookie, sessionIp, sessionUserAgent,
                strictIpCheck: true, strictUserAgentCheck: true);
            if (sessionValid)
            {
                var identity = new System.Security.Claims.ClaimsIdentity("Session");
                identity.AddClaim(new System.Security.Claims.Claim(
                    System.Security.Claims.ClaimTypes.Name, sessionUser ?? "user"));
                context.User = new System.Security.Claims.ClaimsPrincipal(identity);
                await _next(context);
                return;
            }
        }

        // 2. Try Basic authentication only when Basic is the configured method.
        // In other modes it would be a second password check with no limit.
        if (authMethod == "basic")
        {
            var (basicOutcome, basicPrincipal) = await TryBasicAsync(context);
            if (basicOutcome == BasicOutcome.Succeeded)
            {
                context.User = basicPrincipal!;
                await _next(context);
                return;
            }

            if (basicOutcome == BasicOutcome.Throttled)
            {
                // Answer 401 with a challenge, not 429. The browser then asks
                // for the password again when the window ends.
                var throttledPeer = ConnectionPeer.GetRateLimitAddress(context);
                if (BasicThrottle.TakeWarning(throttledPeer))
                {
                    logger.LogWarning("[AUTH] Too many failed Basic attempts from {IP}", throttledPeer);
                }
            }
        }

        // No valid authentication found - send challenge based on method and request type
        if (authMethod == "basic")
        {
            // For API requests or if Accept header indicates JSON, send 401 with WWW-Authenticate
            // This triggers browser's built-in Basic Auth dialog
            await context.ChallengeAsync("Basic");
        }
        else if (authMethod == "forms")
        {
            // Check if this is an API request (returns JSON)
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                // API request - return 401 (frontend will handle redirect)
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" });
            }
            else
            {
                // SPA route - let it through to serve index.html
                // The frontend React app handles auth redirects for non-API routes
                // This prevents the flash-of-login-screen issue on page refresh
                await _next(context);
            }
        }
        else
        {
            // Default to 401 for API, pass through for SPA routes
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = 401;
            }
            else
            {
                await _next(context);
            }
        }
    }

    internal static bool IsCrossSiteApiWrite(HttpContext context)
    {
        return IsApiWrite(context) &&
               string.Equals(context.Request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsApiWrite(HttpContext context)
    {
        var method = context.Request.Method;
        var isWrite = HttpMethods.IsPost(method) || HttpMethods.IsPut(method) ||
                      HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);
        return isWrite && context.Request.Path.StartsWithSegments("/api");
    }

    /// <summary>
    /// True when the Origin header, or else the Referer header, names this
    /// server. A request with neither header comes from a client that is not
    /// a browser, so it is also true. "Origin: null" is never a match.
    /// </summary>
    internal static bool IsSameOriginOrUnknown(HttpContext context)
    {
        var headers = context.Request.Headers;
        string source;
        if (headers.TryGetValue("Origin", out var origin) && !string.IsNullOrEmpty(origin.ToString()))
        {
            source = origin.ToString();
        }
        else if (headers.TryGetValue("Referer", out var referer) && !string.IsNullOrEmpty(referer.ToString()))
        {
            source = referer.ToString();
        }
        else
        {
            return true;
        }

        if (!Uri.TryCreate(source, UriKind.Absolute, out var sourceUri) ||
            (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        return OwnOrigins(context).Any(own => OriginMatches(sourceUri, own.Scheme, own.Host));
    }

    /// <summary>
    /// Lists the scheme and host that a browser can use to reach this server.
    /// A null scheme means any scheme.
    /// </summary>
    private static IEnumerable<(string? Scheme, HostString Host)> OwnOrigins(HttpContext context)
    {
        var request = context.Request;
        yield return (request.Scheme, request.Host);

        // UseForwardedHeaders keeps the Host header it replaced here.
        var originalHost = request.Headers["X-Original-Host"].ToString();
        if (!string.IsNullOrEmpty(originalHost))
        {
            var originalProto = request.Headers["X-Original-Proto"].ToString();
            yield return (string.IsNullOrEmpty(originalProto) ? request.Scheme : originalProto, new HostString(originalHost));
        }

        // Only a private peer can be your reverse proxy. A proxy that ends TLS
        // and sends no X-Forwarded-Proto makes the scheme unknown here.
        if (!ConnectionPeer.IsPrivatePeer(context))
        {
            yield break;
        }

        yield return (null, request.Host);
        if (!string.IsNullOrEmpty(originalHost))
        {
            yield return (null, new HostString(originalHost));
        }

        foreach (var forwarded in request.Headers["X-Forwarded-Host"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return (null, new HostString(forwarded));
        }
    }

    private static bool OriginMatches(Uri source, string? scheme, HostString host)
    {
        if (!host.HasValue ||
            !string.Equals(source.Host.Trim('[', ']'), host.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (scheme == null)
        {
            // The scheme is unknown, so an explicit port is the only check.
            return host.Port == null || host.Port == source.Port;
        }

        if (!string.Equals(source.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var port = host.Port ?? (string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        return port == source.Port;
    }

    internal enum BasicOutcome
    {
        NotAttempted,
        Succeeded,
        Failed,
        Throttled
    }

    internal static readonly BasicAuthThrottle BasicThrottle = new();

    /// <summary>
    /// Tries Basic credentials. Failures count per client address, with the
    /// same address rule as the login endpoint.
    /// </summary>
    internal static async Task<(BasicOutcome Outcome, System.Security.Claims.ClaimsPrincipal? Principal)> TryBasicAsync(HttpContext context)
    {
        if (!context.Request.Headers.Authorization.ToString().StartsWith("Basic ", StringComparison.Ordinal))
        {
            return (BasicOutcome.NotAttempted, null);
        }

        return await TryBasicAsync(context, BasicThrottle, () => context.AuthenticateAsync("Basic"));
    }

    internal static async Task<(BasicOutcome Outcome, System.Security.Claims.ClaimsPrincipal? Principal)> TryBasicAsync(
        HttpContext context, BasicAuthThrottle throttle, Func<Task<AuthenticateResult>> authenticate)
    {
        // A throttled source gets no password check at all, so it cannot
        // keep guessing. The caller answers with a new Basic challenge.
        var peer = ConnectionPeer.GetRateLimitAddress(context);
        var credential = BasicAuthThrottle.HashCredential(context.Request.Headers.Authorization.ToString());
        if (!throttle.TryReserve(peer, credential))
        {
            return (BasicOutcome.Throttled, null);
        }

        // An error in the check is not a wrong password, so it uses no budget.
        var counted = true;
        try
        {
            var result = await authenticate();
            counted = !result.Succeeded;
            return result.Succeeded
                ? (BasicOutcome.Succeeded, result.Principal)
                : (BasicOutcome.Failed, null);
        }
        catch
        {
            counted = false;
            throw;
        }
        finally
        {
            throttle.Complete(peer, credential, succeeded: !counted);
        }
    }

    internal static bool IsPublicPath(string path, string method)
    {
        return path.StartsWith("/assets/") ||
               // v3-compatible SignalR hub for Bazarr. The WebSocket
               // transport can't send the X-Api-Key header, so Bazarr passes
               // the key as the access_token query param; the dynamic-auth gate
               // here only knows the "apikey" query name and would 401 the
               // connection, keeping Bazarr's status DOWN. The hub exposes no
               // data (Bazarr syncs over REST), so serving it without the gate
               // is safe.
               path.StartsWith("/signalr/") ||
               path.StartsWith("/login") ||
               path.StartsWith("/api/login") ||
               path.StartsWith("/api/logout") ||
               path.StartsWith("/api/auth/check") ||
               IsPublicIptvStreamPath(path) ||
               IsPublicHlsAssetPath(path, method) ||
               path.StartsWith("/api/metadata/agents/") || // Read-only media-server agent metadata (Plex/Emby/Jellyfin send no api key)
               path.StartsWith("/api/metadata/match") ||   // Read-only single-event match for media agents
               path.StartsWith("/api/health") ||           // Agent config validators probe this with no api key
               path.StartsWith("/api/images/league/") ||   // Season/series art the agents fetch directly
               path.StartsWith("/initialize") ||
               path.StartsWith("/ping") ||
               path.StartsWith("/health") ||
               path == "/" ||
               // Static-asset extensions are public ONLY for non-API paths. Matching the
               // extension against the whole request path previously let any API route be
               // reached anonymously just by ending the final segment in ".png"/".css"/etc
               // (e.g. DELETE /api/system/backup/x.css), bypassing the auth gate entirely.
               (!path.StartsWith("/api/") && IsStaticAssetPath(path));
    }

    // Media players fetch the stream proxy and send no API key. Only the two
    // proxy routes are public. A prefix match also opened the debug route,
    // which returns the provider URL with its login in it.
    private static bool IsPublicIptvStreamPath(string path)
    {
        if (!path.StartsWith("/api/iptv/stream/"))
        {
            return false;
        }

        var parts = path["/api/iptv/stream/".Length..]
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 1
            && (parts[0] == "url" || parts[0].All(char.IsAsciiDigit));
    }

    private static bool IsPublicHlsAssetPath(string path, string method)
    {
        if (!HttpMethods.IsGet(method) || !path.StartsWith("/api/v1/stream/"))
        {
            return false;
        }

        var parts = path["/api/v1/stream/".Length..]
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2
            && (parts[1] == "playlist.m3u8" || parts[1].EndsWith(".ts", StringComparison.Ordinal));
    }

    private static bool IsStaticAssetPath(string path)
    {
        return path.EndsWith(".js") ||
               path.EndsWith(".css") ||
               path.EndsWith(".html") ||
               path.EndsWith(".svg") ||
               path.EndsWith(".png") ||
               path.EndsWith(".jpg") ||
               path.EndsWith(".ico");
    }

    // Static so the /initialize.json and index.html key-exposure gate in Program.cs
    // can reuse the exact same local-address decision as the auth middleware.
    public static bool IsLocalAddress(HttpContext context)
    {
        // Fail closed when the request arrived through a reverse proxy.
        // The "disabledForLocalAddresses" decision is based on the raw TCP peer
        // (context.Connection.RemoteIpAddress). Behind nginx/Traefik/Caddy/SWAG the
        // peer is the proxy itself, whose address is loopback or a private/docker IP,
        // so EVERY internet visitor would otherwise be classified as "local" and skip
        // authentication. We do not have a trusted-proxy allowlist configured, and the
        // forwarded client IP is attacker-spoofable, so any request carrying a
        // forwarding header is treated as remote (auth enforced) rather than local.
        // Direct LAN/loopback connections (no proxy, no forwarding header) keep the
        // convenience of the "disabled for local addresses" mode.
        if (HasForwardingHeaders(context))
        {
            return false;
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp == null)
        {
            return false;
        }

        // Kestrel reports IPv4 peers on a dual-stack socket as IPv4-mapped
        // IPv6 (::ffff:127.0.0.1 / ::ffff:192.168.1.5), which none of the
        // string checks below ever match - loopback and LAN clients were
        // silently classified as remote.
        if (remoteIp.IsIPv4MappedToIPv6)
        {
            remoteIp = remoteIp.MapToIPv4();
        }

        // Check for localhost
        if (System.Net.IPAddress.IsLoopback(remoteIp))
        {
            return true;
        }

        var ipString = remoteIp.ToString();

        // Check for local network (192.168.x.x, 10.x.x.x, 172.16-31.x.x)
        return ipString.StartsWith("192.168.") ||
               ipString.StartsWith("10.") ||
               (ipString.StartsWith("172.") && IsPrivateClass172(ipString));
    }

    /// <summary>
    /// Returns true when the request carries reverse-proxy forwarding headers, meaning
    /// the raw connection IP is a proxy and cannot be trusted for local-address decisions.
    /// </summary>
    public static bool HasForwardingHeaders(HttpContext context)
    {
        var headers = context.Request.Headers;
        return headers.ContainsKey("X-Forwarded-For") ||
               headers.ContainsKey("X-Real-IP") ||
               headers.ContainsKey("Forwarded") ||
               headers.ContainsKey("X-Forwarded-Host") ||
               // UseForwardedHeaders runs before this and does not leave the
               // headers behind: it applies X-Forwarded-For to the connection
               // and renames it to X-Original-For. Checking only the incoming
               // names therefore saw a clean request, while the address it went
               // on to judge was one the caller had supplied. A caller sending
               // X-Forwarded-For: 127.0.0.1 was read as loopback and handed the
               // master API key by the /initialize.json gate.
               headers.ContainsKey("X-Original-For") ||
               headers.ContainsKey("X-Original-Proto") ||
               headers.ContainsKey("X-Original-Host");
    }

    private static bool IsPrivateClass172(string ipString)
    {
        var parts = ipString.Split('.');
        if (parts.Length < 2) return false;

        if (int.TryParse(parts[1], out int secondOctet))
        {
            return secondOctet >= 16 && secondOctet <= 31;
        }

        return false;
    }

    /// <summary>
    /// True when External authentication lets a local caller in without a
    /// sign-in header. Once Trusted proxies is set, it does not. Only an
    /// install on the legacy private-network trust keeps the exemption.
    /// </summary>
    public static bool ExternalLocalExemptionApplies(HttpContext context, SecuritySettings? securitySettings, string authRequired)
    {
        if (!string.Equals(authRequired, "disabledforlocaladdresses", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Sportarr.Api.Helpers.SsrfGuard.ParseTrustedProxies(securitySettings?.TrustedProxies).Count > 0)
        {
            return false;
        }

        return IsLocalAddress(context);
    }

    /// <summary>
    /// Get username from external auth proxy headers
    /// Supports common headers used by oauth-proxy, Authelia, Authentik, Traefik Forward Auth, etc.
    /// </summary>
    public static string? GetExternalAuthUser(HttpContext context, SecuritySettings? securitySettings)
    {
        // Any caller can send these headers. Only a trusted proxy can be the
        // one that set them.
        if (securitySettings == null ||
            !ConnectionPeer.IsTrustedProxy(context, securitySettings.TrustedProxies, securitySettings.LegacyProxyTrust))
        {
            return null;
        }

        return ReadProxyUserHeader(context);
    }

    // Common headers used by various auth proxies
    // Priority order: most specific to most generic
    // The settings page lists these names. Keep the two the same.
    internal static readonly string[] ProxyUserHeaders =
    {
        "X-Forwarded-User",      // oauth2-proxy, Traefik Forward Auth
        "X-Auth-Request-User",   // oauth2-proxy (alternative)
        "Remote-User",           // Standard HTTP header for proxy auth
        "X-Authentik-Username",  // Authentik
        "X-Remote-User",         // Various proxies
        "X-WebAuth-User",        // Authelia
    };

    /// <summary>
    /// Returns the first proxy user header, with no check of who sent it.
    /// Use <see cref="GetExternalAuthUser"/> for a sign-in decision.
    /// </summary>
    public static string? ReadProxyUserHeader(HttpContext context)
    {
        foreach (var header in ProxyUserHeaders)
        {
            if (context.Request.Headers.TryGetValue(header, out var value) && !string.IsNullOrEmpty(value))
            {
                return value.ToString();
            }
        }

        return null;
    }

    /// <summary>
    /// Sanitize user-controlled input for logging to prevent log injection attacks (CWE-117).
    /// Strips all control characters and truncates to prevent log flooding.
    /// </summary>
    private static string SanitizeForLog(string? input, int maxLength = 256)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sanitized = new string(input.Where(c => !char.IsControl(c)).ToArray());
        if (sanitized.Length > maxLength)
            sanitized = sanitized[..maxLength] + "...";

        return sanitized;
    }

    /// <summary>
    /// Returns true for headers that may contain credentials or secrets.
    /// </summary>
    private static bool IsSensitiveHeader(string headerName)
    {
        return headerName.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
               headerName.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase) ||
               headerName.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
               headerName.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase);
    }
}

public static class DynamicAuthenticationMiddlewareExtensions
{
    public static IApplicationBuilder UseDynamicAuthentication(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<DynamicAuthenticationMiddleware>();
    }
}

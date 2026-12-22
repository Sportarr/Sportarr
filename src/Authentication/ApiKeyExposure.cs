using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Middleware;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Authentication;

/// <summary>
/// The check for /initialize.json and the index page. Both are public and
/// both can carry the master API key.
/// </summary>
public static class ApiKeyExposure
{
    // Decide whether the master API key may be returned to the current caller.
    // Safe to expose when UI auth is disabled ("none", so there is no auth boundary to defeat),
    // when a reverse proxy has already authenticated the request ("external"), or when the
    // request itself is already authenticated via the API key or a Forms session.
    public static async Task<bool> IsAllowedAsync(HttpContext context, SportarrDbContext db)
    {
        var authMethod = "none";
        SecuritySettings? securitySettings = null;
        var appSettings = await db.AppSettings.FirstOrDefaultAsync();
        if (appSettings != null)
        {
            try
            {
                // Normalized like the auth middleware: config.xml carries
                // PascalCase and the startup sync stores lowercase, so the
                // comparisons below only work on lowercased values.
                securitySettings = JsonSerializer.Deserialize<SecuritySettings>(appSettings.SecuritySettings);
                authMethod = (securitySettings?.AuthenticationMethod ?? "none").ToLowerInvariant();
            }
            catch
            {
                // Treat malformed settings as auth-enabled (fail closed) below.
                authMethod = "unknown";
            }
        }

        if (authMethod == "none")
        {
            return true;
        }

        var apiResult = await context.AuthenticateAsync("API");
        if (apiResult.Succeeded)
        {
            return true;
        }

        // External mode delegates authentication to a reverse proxy (oauth2-proxy,
        // Authelia, Authentik, ...). A browser behind the proxy has no forms session
        // and no key to send, so without this branch the UI can never obtain the key
        // and every write action fails. Mirror the middleware's trust decision: the
        // proxy's auth headers mean the request was already authenticated upstream
        // (GetExternalAuthUser reads them only from a trusted proxy peer).
        // A direct connection gets no key, even from a local address.
        // /initialize.json is a public path, so this gate, not the
        // middleware, is what stands between an anonymous caller and the key.
        if (authMethod == "external")
        {
            return !string.IsNullOrEmpty(DynamicAuthenticationMiddleware.GetExternalAuthUser(context, securitySettings));
        }

        var formsResult = await context.AuthenticateAsync("Forms");
        if (formsResult.Succeeded)
        {
            return true;
        }

        // Basic auth carries its credentials on every request, so a page load
        // that got this far under Basic IS the authenticated user. This scheme
        // was never consulted here, so installs using Basic served the UI but
        // withheld the API key from it - every page rendered and every API call
        // the frontend made then failed ("API key not found in initialize data").
        // Only in Basic mode, and with the same failure limit as the middleware.
        // This path is public, so it must not become an unlimited password check.
        if (authMethod == "basic")
        {
            var (basicOutcome, _) = await DynamicAuthenticationMiddleware.TryBasicAsync(context);
            if (basicOutcome == DynamicAuthenticationMiddleware.BasicOutcome.Succeeded)
            {
                return true;
            }
        }

        // The app's forms login stores a DB-backed session id in the
        // SportarrAuth cookie rather than an ASP.NET cookie ticket, so the
        // "Forms" scheme above never succeeds for real browser sessions.
        // Validate the DB session the same way /api/auth/check does; without
        // this, a logged-in forms user never receives the API key and the UI
        // cannot make a single authenticated request.
        var sessionCookie = context.Request.Cookies["SportarrAuth"];
        if (!string.IsNullOrEmpty(sessionCookie))
        {
            var sessionService = context.RequestServices.GetRequiredService<SessionService>();
            var sessionIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var sessionUserAgent = context.Request.Headers["User-Agent"].ToString();
            var (sessionValid, _) = await sessionService.ValidateSessionAsync(
                sessionCookie, sessionIp, sessionUserAgent,
                strictIpCheck: true, strictUserAgentCheck: true);
            return sessionValid;
        }

        return false;
    }
}

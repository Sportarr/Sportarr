using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Services;
using Sportarr.Api.Models;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Endpoints;

public static class AuthEndpoints
{
    /// <summary>
    /// Sets the session cookie of a browser sign-in. The password sign-in
    /// and single sign-on end in the same cookie.
    /// </summary>
    internal static void AppendSessionCookie(HttpContext context, string sessionId, bool rememberMe)
    {
        // The cookie is Secure when the request came over HTTPS, also when a
        // reverse proxy ended the TLS (X-Forwarded-Proto: https). Over plain
        // HTTP on the own network, the browser would not send a Secure
        // cookie back, and the sign-in would fail.
        var isHttps = context.Request.IsHttps ||
            string.Equals(context.Request.Headers["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase);

        var cookieOptions = new CookieOptions
        {
            HttpOnly = true,
            Secure = isHttps,
            SameSite = SameSiteMode.Strict,
            Expires = rememberMe ? DateTimeOffset.UtcNow.AddDays(30) : DateTimeOffset.UtcNow.AddDays(7),
            Path = "/"
        };
        context.Response.Cookies.Append("SportarrAuth", sessionId, cookieOptions);
    }

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/login", async (
            LoginRequest request,
            SimpleAuthService authService,
            SessionService sessionService,
            HttpContext context,
            ILogger<Program> logger) =>
        {
            logger.LogInformation("[AUTH LOGIN] Login attempt for user: {Username}", request.Username);

            // With single sign-on, the password signs in only when the
            // settings allow it. Every other method works as before.
            if (await authService.IsPasswordSignInOffAsync())
            {
                logger.LogWarning("[AUTH LOGIN] Refused: the username and password are turned off for single sign-on");
                return Results.Json(new { error = "The username and password are turned off. Use single sign-on." }, statusCode: 403);
            }

            var isValid = await authService.ValidateCredentialsAsync(request.Username, request.Password);

            if (isValid)
            {
                logger.LogInformation("[AUTH LOGIN] Login successful for user: {Username}", request.Username);

                var ipAddress = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var userAgent = context.Request.Headers["User-Agent"].ToString();

                var sessionId = await sessionService.CreateSessionAsync(request.Username, ipAddress, userAgent, request.RememberMe);

                // Ask again now the session exists. A password change ends
                // every session, but it does that between the check above and
                // this line, so a login validated against the old password
                // created its session just after the wipe and outlived the
                // change meant to lock it out. Anything saved after this point
                // ends this session along with the rest.
                if (!await authService.ValidateCredentialsAsync(request.Username, request.Password))
                {
                    await sessionService.DeleteSessionAsync(sessionId);
                    logger.LogWarning("[AUTH LOGIN] Credentials changed while {Username} was signing in. Session ended.", request.Username);
                    return Results.Unauthorized();
                }

                // The same for single sign-on. A save that turns the
                // password off ends every session, but not one that is
                // written just after it.
                if (await authService.IsPasswordSignInOffAsync())
                {
                    await sessionService.DeleteSessionAsync(sessionId);
                    logger.LogWarning("[AUTH LOGIN] The username and password were turned off while {Username} was signing in. Session ended.", request.Username);
                    return Results.Json(new { error = "The username and password are turned off. Use single sign-on." }, statusCode: 403);
                }

                AppendSessionCookie(context, sessionId, request.RememberMe);

                logger.LogInformation("[AUTH LOGIN] Session created from IP: {IP}", ipAddress);

                // Do not echo the session id in the body — it is delivered via the HttpOnly
                // cookie above, and returning it in JSON needlessly exposes the session secret
                // (and the frontend authenticates via the cookie, not this field).
                return Results.Ok(new LoginResponse { Success = true, Message = "Login successful" });
            }

            logger.LogWarning("[AUTH LOGIN] Login failed for user: {Username}", request.Username);
            return Results.Unauthorized();
        }).WithRequestValidation<LoginRequest>().RequireRateLimiting("login");

        app.MapPost("/api/logout", async (
            SessionService sessionService,
            HttpContext context,
            ILogger<Program> logger) =>
        {
            logger.LogInformation("[AUTH LOGOUT] Logout requested");

            var sessionId = context.Request.Cookies["SportarrAuth"];
            if (!string.IsNullOrEmpty(sessionId))
            {
                await sessionService.DeleteSessionAsync(sessionId);
            }

            context.Response.Cookies.Delete("SportarrAuth");
            return Results.Ok(new { message = "Logged out successfully" });
        });

        // Auth check endpoint - determines if user needs to login.
        // No setup wizard; auth disabled by default.
        app.MapGet("/api/auth/check", async (
            SimpleAuthService authService,
            SessionService sessionService,
            ConfigService configService,
            HttpContext context,
            ILogger<Program> logger) =>
        {
            try
            {
                logger.LogInformation("[AUTH CHECK] Starting auth check");

                var authMethod = await authService.GetAuthenticationMethodAsync();
                var isAuthRequired = await authService.IsAuthenticationRequiredAsync();
                logger.LogInformation("[AUTH CHECK] AuthMethod={AuthMethod}, IsAuthRequired={IsAuthRequired}", authMethod, isAuthRequired);

                if (!isAuthRequired || authMethod == "none")
                {
                    logger.LogInformation("[AUTH CHECK] Authentication disabled, auto-authenticating");
                    return Results.Ok(new { authenticated = true, authDisabled = true });
                }

                if (authMethod == "external")
                {
                    logger.LogInformation("[AUTH CHECK] External authentication enabled, trusting proxy");
                    return Results.Ok(new { authenticated = true, authMethod = "external" });
                }

                // The login page needs the name for its button and must know
                // whether to show the password form. Nothing else about the
                // provider is told to a caller that is not signed in.
                var isSso = Services.SingleSignOn.SingleSignOnService.IsMethod(authMethod);
                var ssoProviderName = isSso ? (await configService.GetConfigAsync()).SsoProviderName : null;
                var ssoPasswordAllowed = isSso && !await authService.IsPasswordSignInOffAsync();

                var sessionId = context.Request.Cookies["SportarrAuth"];
                if (string.IsNullOrEmpty(sessionId))
                {
                    logger.LogInformation("[AUTH CHECK] No session cookie found");
                    return isSso
                        ? Results.Ok(new { authenticated = false, authMethod = "sso", ssoProviderName, ssoPasswordAllowed })
                        : Results.Ok(new { authenticated = false });
                }

                var ipAddress = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var userAgent = context.Request.Headers["User-Agent"].ToString();

                var (isValid, username) = await sessionService.ValidateSessionAsync(
                    sessionId,
                    ipAddress,
                    userAgent,
                    strictIpCheck: true,
                    strictUserAgentCheck: true
                );

                if (isValid)
                {
                    logger.LogInformation("[AUTH CHECK] Valid session for user {Username} from IP {IP}", username, ipAddress);
                    return isSso
                        ? Results.Ok(new { authenticated = true, username, authMethod = "sso", ssoProviderName, ssoPasswordAllowed })
                        : Results.Ok(new { authenticated = true, username });
                }
                else
                {
                    logger.LogWarning("[AUTH CHECK] Invalid session - IP or User-Agent mismatch");
                    context.Response.Cookies.Delete("SportarrAuth");
                    return isSso
                        ? Results.Ok(new { authenticated = false, authMethod = "sso", ssoProviderName, ssoPasswordAllowed })
                        : Results.Ok(new { authenticated = false });
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[AUTH CHECK] CRITICAL ERROR: {Message}", ex.Message);
                logger.LogError(ex, "[AUTH CHECK] Stack trace: {StackTrace}", ex.StackTrace);

                // Fail closed. Reporting authDisabled here told the UI that this
                // install needs no login, on nothing more than a failed read of
                // the settings row. The login screen is the safe answer when we
                // cannot tell what the settings say.
                // The answer also says that the method is not known. The login
                // page then offers a new try. Without that, it showed the
                // password form also to an install with single sign-on only.
                return Results.Ok(new { authenticated = false, unavailable = true });
            }
        });

        return app;
    }
}

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Sportarr.Api.Constants;
using Sportarr.Api.Models;
using Sportarr.Api.Services.SingleSignOn;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Endpoints;

public static class SingleSignOnEndpoints
{
    public static IEndpointRouteBuilder MapSingleSignOnEndpoints(this IEndpointRouteBuilder app)
    {
        // Starts a sign-in, or a test sign-in that the settings page prepared.
        // The answer sends the browser to the provider.
        app.MapGet(SsoProviderSettings.StartPath, async (HttpContext context, SingleSignOnService sso, CancellationToken cancellationToken) =>
        {
            var query = context.Request.Query;
            var outcome = await sso.StartAsync(new SsoStartRequest(
                TestId: TextOrNull(query["test"]),
                ReturnUrl: TextOrNull(query["returnUrl"]),
                HasCanonicalMark: query.ContainsKey(SingleSignOnService.CanonicalMark),
                Scheme: context.Request.Scheme,
                Host: context.Request.Host,
                QueryString: context.Request.QueryString.Value ?? ""), cancellationToken);

            context.Response.Headers.CacheControl = "no-store";
            switch (outcome)
            {
                case SsoStartOutcome.ToAppAddress moved:
                    return Results.Redirect(moved.Url);

                case SsoStartOutcome.ToProvider next:
                    // Lax, because the provider sends the browser back from
                    // another site. A Strict cookie would stay behind.
                    context.Response.Cookies.Append(AuthenticationConstants.SsoBindingCookieName, next.Binding, new CookieOptions
                    {
                        HttpOnly = true,
                        Secure = next.Secure,
                        SameSite = SameSiteMode.Lax,
                        Path = next.CookiePath,
                        MaxAge = SsoPendingStore.Lifetime,
                        IsEssential = true,
                    });
                    return Results.Redirect(next.Url);

                case SsoStartOutcome.Failed failed:
                    return Results.Redirect(OwnAddress(context, failed.LoginUrl));

                case SsoStartOutcome.TestFailed test:
                    return Results.Content(SsoPages.TestFailed(test.Reason), "text/html; charset=utf-8");

                default:
                    return Results.NotFound();
            }
        }).RequireRateLimiting("login");

        // The provider sends the browser here after the sign-in. This is a
        // GET, because the gate refuses a POST from another site.
        app.MapGet(SsoProviderSettings.CallbackPath, async (HttpContext context, SingleSignOnService sso, CancellationToken cancellationToken) =>
        {
            var query = context.Request.Query;
            var outcome = await sso.CallbackAsync(new SsoCallbackRequest(
                State: TextOrNull(query["state"]),
                Code: TextOrNull(query["code"]),
                Error: TextOrNull(query["error"]),
                IssuerParameter: query.ContainsKey("iss") ? query["iss"].ToString() : null,
                Binding: context.Request.Cookies[AuthenticationConstants.SsoBindingCookieName],
                IpAddress: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                UserAgent: context.Request.Headers.UserAgent.ToString()), cancellationToken);

            context.Response.Headers.CacheControl = "no-store";
            // The cookie did its work, whatever the result is.
            context.Response.Cookies.Delete(AuthenticationConstants.SsoBindingCookieName, new CookieOptions
            {
                Path = context.Request.PathBase + SingleSignOnService.BindingCookiePath,
            });

            switch (outcome)
            {
                case SsoCallbackOutcome.SignedIn signedIn:
                    AuthEndpoints.AppendSessionCookie(context, signedIn.SessionId, rememberMe: false);
                    return Results.Content(SsoPages.SignedIn(signedIn.ReturnPath), "text/html; charset=utf-8");

                case SsoCallbackOutcome.TestPassed:
                    return Results.Content(SsoPages.TestPassed(), "text/html; charset=utf-8");

                case SsoCallbackOutcome.TestFailed test:
                    return Results.Content(SsoPages.TestFailed(test.Reason), "text/html; charset=utf-8");

                case SsoCallbackOutcome.Failed failed:
                    return Results.Redirect(OwnAddress(context, failed.LoginUrl ?? $"/login?error={Uri.EscapeDataString(failed.Code)}"));

                default:
                    return Results.NotFound();
            }
        }).RequireRateLimiting("login");

        // Keeps the values on the settings page for one test sign-in. The
        // page then opens the start address in a new tab.
        app.MapPost("/api/settings/sso/test", async (SsoTestRequest request, HttpContext context, SingleSignOnService sso, CancellationToken cancellationToken) =>
        {
            var (test, error) = await sso.PrepareTestAsync(request.Sso, request.CertificateValidation, request.FreshSignIn,
                context.Request.PathBase.Value ?? "", SettingsEndpoints.MaskedSecret, cancellationToken);
            if (test == null)
            {
                return Results.BadRequest(new { error });
            }

            return Results.Ok(new
            {
                testId = test.Id,
                startUrl = $"{context.Request.PathBase}{SsoProviderSettings.StartPath}?test={test.Id}",
            });
        }).WithRequestValidation<SsoTestRequest>();

        // The settings page asks here until the test sign-in has ended. The
        // id comes in the query, because the request log writes the path.
        app.MapGet("/api/settings/sso/test", (string? id, SsoPendingStore pending) =>
        {
            var test = pending.GetTest(id);
            if (test == null)
            {
                return Results.NotFound(new { error = "The test sign-in is not known. Start it again." });
            }

            var passed = test.Status == SsoTestStatus.Passed;
            return Results.Ok(new
            {
                status = test.Status switch
                {
                    SsoTestStatus.Passed => "passed",
                    SsoTestStatus.Failed => "failed",
                    SsoTestStatus.Expired => "expired",
                    _ => "pending",
                },
                providerKey = passed ? test.Settings.ProviderKey : null,
                subject = passed ? test.Subject : null,
                label = passed ? test.Label : null,
                error = test.Status == SsoTestStatus.Failed ? test.Error : null,
            });
        });

        return app;
    }

    private static string? TextOrNull(Microsoft.Extensions.Primitives.StringValues values)
    {
        var text = values.ToString();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>
    /// A path of this Sportarr gets the URL base. A full address stays as it is.
    /// </summary>
    private static string OwnAddress(HttpContext context, string address) =>
        address.StartsWith('/') ? context.Request.PathBase + address : address;
}

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Ldap;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Endpoints;

public static class LdapEndpoints
{
    public static IEndpointRouteBuilder MapLdapEndpoints(this IEndpointRouteBuilder app)
    {
        // The test sign-in of the settings page. It takes the values of the
        // page, saved or not, and a username and a password of a directory
        // account. It makes no session and sets no cookie. A passed test
        // goes into the store, and a save reads it as the proof of the
        // values. The route is behind the gate, like the other settings
        // routes.
        app.MapPost("/api/settings/ldap/test", async (LdapTestRequest request, ConfigService configService,
            LdapSignInService ldap, LdapTestStore tests, CancellationToken cancellationToken) =>
        {
            var config = await configService.GetConfigAsync();
            // The mask in the block means the stored bind password, as on a save.
            var settings = LdapSettings.FromBlock(request.Ldap, config, request.CertificateValidation, SettingsEndpoints.MaskedSecret);

            // A value that breaks a rule is refused before any contact with
            // the directory.
            var error = await LdapSettingsRules.CheckAsync(settings, ct: cancellationToken);
            if (error != null)
            {
                return Results.BadRequest(new { error });
            }

            var outcome = await ldap.TestAsync(settings, request.Username!, request.Password ?? "", cancellationToken);
            return outcome switch
            {
                LdapSignInOutcome.SignedIn signedIn => Results.Ok(new
                {
                    testId = tests.Add(settings, signedIn.Id, signedIn.Label),
                    providerKey = signedIn.DirectoryKey,
                    subject = signedIn.Id,
                    label = signedIn.Label,
                }),

                // This route is the only place that turns a reason into a sentence.
                LdapSignInOutcome.Refused refused => Results.BadRequest(new { error = Refusal(refused.Why) }),

                LdapSignInOutcome.DirectoryFailed failed => Results.BadRequest(new { error = failed.Message }),

                _ => Results.NotFound(),
            };
        }).WithRequestValidation<LdapTestRequest>();

        return app;
    }

    /// <summary>
    /// One sentence for each reason of a refusal, for the person who sets
    /// LDAP up.
    /// </summary>
    private static string Refusal(string why) => why switch
    {
        LdapSignInOutcome.EmptyPassword => "Enter the password of the account.",
        LdapSignInOutcome.NotFound => "No entry matches the user filter for this username.",
        LdapSignInOutcome.Ambiguous => "More than one entry matches the user filter. The filter must find exactly one entry.",
        LdapSignInOutcome.NoId => "The entry has no value for the ID attribute. Choose an attribute that every account has.",
        // The test has no list, so a refusal of the list cannot reach here.
        // It gets the sentence of a wrong password, as the login page gives it.
        _ => "The directory refused this username and password.",
    };
}
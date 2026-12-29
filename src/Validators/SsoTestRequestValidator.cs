using FluentValidation;
using Sportarr.Api.Models;

namespace Sportarr.Api.Validators;

/// <summary>
/// Limits the size of the values of a test sign-in. The meaning of each
/// value is checked by the single sign-on rules.
/// </summary>
public class SsoTestRequestValidator : AbstractValidator<SsoTestRequest>
{
    public SsoTestRequestValidator()
    {
        RuleFor(x => x.Sso).NotNull().WithMessage("The single sign-on values are required.");
        RuleFor(x => x.CertificateValidation).MaximumLength(40);

        When(x => x.Sso != null, () =>
        {
            RuleFor(x => x.Sso!.ProviderType).MaximumLength(20);
            RuleFor(x => x.Sso!.Issuer).MaximumLength(2000);
            RuleFor(x => x.Sso!.AuthorizeUrl).MaximumLength(2000);
            RuleFor(x => x.Sso!.TokenUrl).MaximumLength(2000);
            RuleFor(x => x.Sso!.UserInfoUrl).MaximumLength(2000);
            RuleFor(x => x.Sso!.IdField).MaximumLength(64);
            RuleFor(x => x.Sso!.Scopes).MaximumLength(512);
            RuleFor(x => x.Sso!.ClientId).MaximumLength(512);
            RuleFor(x => x.Sso!.ClientSecret).MaximumLength(2048);
            RuleFor(x => x.Sso!.AppUrl).MaximumLength(2000);
        });
    }
}

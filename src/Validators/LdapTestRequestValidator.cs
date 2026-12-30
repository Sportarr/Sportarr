using FluentValidation;
using Sportarr.Api.Models;

namespace Sportarr.Api.Validators;

/// <summary>
/// Limits the size of the values of a test sign-in. The meaning of each
/// value is checked by the LDAP rules.
/// </summary>
public class LdapTestRequestValidator : AbstractValidator<LdapTestRequest>
{
    public LdapTestRequestValidator()
    {
        RuleFor(x => x.Ldap).NotNull().WithMessage("The LDAP values are required.");
        RuleFor(x => x.CertificateValidation).MaximumLength(40);

        // The username of an LDAP sign-in can have 100 characters at most.
        // A longer one cannot sign in, so the route refuses it here.
        // An empty password reaches the service, which refuses it with its
        // own reason.
        RuleFor(x => x.Username).NotEmpty().WithMessage("Username is required.").MaximumLength(100);
        RuleFor(x => x.Password).MaximumLength(256);

        When(x => x.Ldap != null, () =>
        {
            RuleFor(x => x.Ldap!.Host).MaximumLength(255);
            RuleFor(x => x.Ldap!.Encryption).MaximumLength(20);
            RuleFor(x => x.Ldap!.BindDn).MaximumLength(2000);
            RuleFor(x => x.Ldap!.BindPassword).MaximumLength(1000);
            RuleFor(x => x.Ldap!.BaseDn).MaximumLength(2000);
            RuleFor(x => x.Ldap!.UserFilter).MaximumLength(1000);
            RuleFor(x => x.Ldap!.IdAttribute).MaximumLength(64);
        });
    }
}
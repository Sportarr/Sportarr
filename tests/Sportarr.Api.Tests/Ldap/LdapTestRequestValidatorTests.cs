using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The size limits of a test sign-in request. The meaning of each value
/// is checked by the LDAP rules, not here.
/// </summary>
public class LdapTestRequestValidatorTests
{
    private readonly LdapTestRequestValidator _validator = new();

    [Fact]
    public void A_request_without_the_block_is_refused()
    {
        var result = _validator.Validate(new LdapTestRequest
        {
            Username = "jane",
            Password = "hunter2",
        });

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.PropertyName == nameof(LdapTestRequest.Ldap));
    }

    [Fact]
    public void An_empty_username_is_refused()
    {
        var result = _validator.Validate(new LdapTestRequest
        {
            Ldap = new LdapSettingsBlock { Host = "ldap.test" },
            Username = "",
            Password = "hunter2",
        });

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_username_of_101_characters_is_refused()
    {
        // A longer username cannot sign in, so the route refuses it here.
        var result = _validator.Validate(new LdapTestRequest
        {
            Ldap = new LdapSettingsBlock { Host = "ldap.test" },
            Username = new string('u', 101),
            Password = "hunter2",
        });

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_password_of_257_characters_is_refused()
    {
        var result = _validator.Validate(new LdapTestRequest
        {
            Ldap = new LdapSettingsBlock { Host = "ldap.test" },
            Username = "jane",
            Password = new string('p', 257),
        });

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_small_request_passes()
    {
        var result = _validator.Validate(new LdapTestRequest
        {
            Ldap = new LdapSettingsBlock { Host = "ldap.test", Encryption = "ldaps" },
            CertificateValidation = "enabled",
            Username = "jane",
            Password = "hunter2",
        });

        result.IsValid.Should().BeTrue();
    }
}
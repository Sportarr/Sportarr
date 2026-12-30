namespace Sportarr.Api.Models;

/// <summary>
/// The LDAP values inside the security settings JSON. On a save,
/// a null value keeps the stored value.
/// </summary>
public class LdapSettingsBlock
{
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Encryption { get; set; }
    public string? BindDn { get; set; }
    public string? BindPassword { get; set; }
    public string? BaseDn { get; set; }
    public string? UserFilter { get; set; }
    public string? IdAttribute { get; set; }
    public bool? AllowPassword { get; set; }
    public List<SsoAccount>? Accounts { get; set; }

    /// <summary>
    /// Save only. The passed test sign-in that proves the values.
    /// </summary>
    public string? TestId { get; set; }

    /// <summary>
    /// Read only. True when the username and password are the second way
    /// in now. A save can then keep the stored password.
    /// </summary>
    public bool PasswordSet { get; set; }
}

/// <summary>
/// The body of a test sign-in request from the settings page.
/// </summary>
public class LdapTestRequest
{
    public LdapSettingsBlock? Ldap { get; set; }

    /// <summary>
    /// The Certificate Validation value on the page, saved or not.
    /// </summary>
    public string? CertificateValidation { get; set; }

    /// <summary>
    /// The username and the password of a directory account to test with.
    /// </summary>
    public string? Username { get; set; }

    public string? Password { get; set; }
}
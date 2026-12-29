namespace Sportarr.Api.Models;

/// <summary>
/// One provider account that may sign in with single sign-on.
/// </summary>
public class SsoAccount
{
    /// <summary>
    /// Names the provider that knows the subject. A subject of one provider
    /// means nothing at another.
    /// </summary>
    public string ProviderKey { get; set; } = "";

    public string Subject { get; set; } = "";

    /// <summary>
    /// A name for the settings page. It decides nothing.
    /// </summary>
    public string Label { get; set; } = "";
}

/// <summary>
/// The single sign-on values inside the security settings JSON. On a save,
/// a null value keeps the stored value.
/// </summary>
public class SsoSettingsBlock
{
    public string? ProviderType { get; set; }
    public string? ProviderName { get; set; }
    public string? Issuer { get; set; }
    public string? AuthorizeUrl { get; set; }
    public string? TokenUrl { get; set; }
    public string? UserInfoUrl { get; set; }
    public string? IdField { get; set; }
    public string? Scopes { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? AppUrl { get; set; }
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
public class SsoTestRequest
{
    public SsoSettingsBlock? Sso { get; set; }

    /// <summary>
    /// The Certificate Validation value on the page, saved or not.
    /// </summary>
    public string? CertificateValidation { get; set; }

    /// <summary>
    /// True when the list on the page already holds an account. The
    /// provider is then asked for a fresh sign-in.
    /// </summary>
    public bool FreshSignIn { get; set; }
}

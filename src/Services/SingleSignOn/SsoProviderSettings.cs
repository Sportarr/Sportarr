using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// The values of one single sign-on setup. A sign-in uses the stored values.
/// A test sign-in uses the values on the settings page, saved or not.
/// </summary>
public sealed record SsoProviderSettings
{
    public const string Oidc = "oidc";
    public const string OAuth2 = "oauth2";
    public const string StartPath = "/api/auth/sso/start";
    public const string CallbackPath = "/api/auth/sso/callback";
    public const string OidcScopes = "openid profile email";

    public string ProviderType { get; init; } = Oidc;
    public string Issuer { get; init; } = "";
    public string AuthorizeUrl { get; init; } = "";
    public string TokenUrl { get; init; } = "";
    public string UserInfoUrl { get; init; } = "";
    public string IdField { get; init; } = "id";
    public string Scopes { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";

    /// <summary>
    /// The address of this Sportarr with its URL base and no slash at the end.
    /// </summary>
    public string AppUrl { get; init; } = "";

    public string CertificateValidation { get; init; } = "enabled";

    public bool IsOidc => ProviderType == Oidc;

    /// <summary>
    /// Names the provider that a subject belongs to. When this value
    /// changes, the listed accounts are accounts of another provider.
    /// </summary>
    public string ProviderKey => IsOidc ? Issuer : $"{UserInfoUrl}#{IdField}";

    public string RedirectUri => AppUrl + CallbackPath;

    /// <summary>
    /// Trims every value. The issuer keeps its exact text, because the
    /// provider must report the same text.
    /// </summary>
    public SsoProviderSettings Normalized() => this with
    {
        ProviderType = (ProviderType ?? "").Trim().ToLowerInvariant(),
        Issuer = (Issuer ?? "").Trim(),
        AuthorizeUrl = (AuthorizeUrl ?? "").Trim(),
        TokenUrl = (TokenUrl ?? "").Trim(),
        UserInfoUrl = (UserInfoUrl ?? "").Trim(),
        IdField = (IdField ?? "").Trim(),
        Scopes = string.Join(' ', (Scopes ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
        ClientId = (ClientId ?? "").Trim(),
        ClientSecret = (ClientSecret ?? "").Trim(),
        AppUrl = (AppUrl ?? "").Trim().TrimEnd('/'),
        CertificateValidation = (CertificateValidation ?? "").Trim().ToLowerInvariant(),
    };

    /// <summary>
    /// One value for every setting that a sign-in uses. A save compares it
    /// with the value of the passed test. The values of the other provider
    /// type are left out, because a sign-in does not read them. The type
    /// goes in as it is written, so a type that no sign-in accepts never
    /// has the fingerprint of a type that works.
    /// </summary>
    public string Fingerprint()
    {
        var used = IsOidc
            ? new[] { ProviderType, Issuer, ClientId, ClientSecret, AppUrl, CertificateValidation }
            : new[] { ProviderType, AuthorizeUrl, TokenUrl, UserInfoUrl, IdField, Scopes, ClientId, ClientSecret, AppUrl, CertificateValidation };
        // A JSON array keeps the values apart, whatever text they hold.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(used))));
    }

    public static SsoProviderSettings FromConfig(Config config) => new SsoProviderSettings
    {
        ProviderType = config.SsoProviderType,
        Issuer = config.SsoIssuer,
        AuthorizeUrl = config.SsoAuthorizeUrl,
        TokenUrl = config.SsoTokenUrl,
        UserInfoUrl = config.SsoUserInfoUrl,
        IdField = config.SsoIdField,
        Scopes = config.SsoScopes,
        ClientId = config.SsoClientId,
        ClientSecret = config.SsoClientSecret,
        AppUrl = config.SsoAppUrl,
        CertificateValidation = config.CertificateValidation,
    }.Normalized();

    /// <summary>
    /// The values that a save or a test asks for. A null value, and the mask
    /// in place of the secret, mean the stored value.
    /// </summary>
    public static SsoProviderSettings FromBlock(SsoSettingsBlock? block, Config stored, string? certificateValidation, string maskedSecret)
    {
        var secret = block?.ClientSecret;
        return new SsoProviderSettings
        {
            ProviderType = block?.ProviderType ?? stored.SsoProviderType,
            Issuer = block?.Issuer ?? stored.SsoIssuer,
            AuthorizeUrl = block?.AuthorizeUrl ?? stored.SsoAuthorizeUrl,
            TokenUrl = block?.TokenUrl ?? stored.SsoTokenUrl,
            UserInfoUrl = block?.UserInfoUrl ?? stored.SsoUserInfoUrl,
            IdField = block?.IdField ?? stored.SsoIdField,
            Scopes = block?.Scopes ?? stored.SsoScopes,
            ClientId = block?.ClientId ?? stored.SsoClientId,
            ClientSecret = secret == null || secret == maskedSecret ? stored.SsoClientSecret : secret,
            AppUrl = block?.AppUrl ?? stored.SsoAppUrl,
            CertificateValidation = certificateValidation ?? stored.CertificateValidation,
        }.Normalized();
    }
}

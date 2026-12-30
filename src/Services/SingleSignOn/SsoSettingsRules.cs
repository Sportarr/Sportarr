using System.Net;
using System.Text.RegularExpressions;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// The checks that single sign-on values pass before a test or a save.
/// Each check returns null, or one sentence for the settings page.
/// </summary>
public static partial class SsoSettingsRules
{
    public const int MaxProviderNameLength = 50;
    private const int MaxAddressLength = 2000;
    private const string LookupFailed = " has a host name that Sportarr could not look up.";

    public delegate Task<IPAddress[]> HostResolver(string host, CancellationToken cancellationToken);

    public static async Task<string?> CheckAsync(SsoProviderSettings settings, string urlBase,
        HostResolver? resolve = null, CancellationToken cancellationToken = default)
    {
        if (settings.ProviderType != SsoProviderSettings.Oidc && settings.ProviderType != SsoProviderSettings.OAuth2)
        {
            return "Provider type must be OpenID Connect or OAuth2.";
        }

        if (settings.ClientId.Length == 0) return "Client ID is required.";
        if (settings.ClientId.Length > 512) return "Client ID is too long.";
        if (settings.ClientSecret.Length == 0) return "Client secret is required.";
        if (settings.ClientSecret.Length > 2048) return "Client secret is too long.";

        if (settings.IsOidc)
        {
            var issuerError = await CheckProviderAddressAsync("Issuer address", settings.Issuer, allowQuery: false, resolve, cancellationToken);
            if (issuerError != null) return issuerError;
        }
        else
        {
            foreach (var (name, address) in new[]
                     {
                         ("Authorize address", settings.AuthorizeUrl),
                         ("Token address", settings.TokenUrl),
                         ("User info address", settings.UserInfoUrl),
                     })
            {
                var addressError = await CheckProviderAddressAsync(name, address, allowQuery: true, resolve, cancellationToken);
                if (addressError != null) return addressError;
            }

            if (!IdFieldRegex().IsMatch(settings.IdField))
            {
                return "ID field must be the name of one field in the user info answer, such as id.";
            }

            if (settings.Scopes.Length > 512 || !ScopesRegex().IsMatch(settings.Scopes))
            {
                return "Scopes must be scope names with a space between them.";
            }
        }

        return CheckAppUrl(settings.AppUrl, urlBase);
    }

    /// <summary>
    /// A provider address must be https. Plain http is good only for a host
    /// on the person's own network, because the client secret and the
    /// tokens travel to this address.
    /// </summary>
    public static async Task<string?> CheckProviderAddressAsync(string name, string address, bool allowQuery,
        HostResolver? resolve = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address)) return $"{name} is required.";
        if (address.Length > MaxAddressLength) return $"{name} is too long.";

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return $"{name} must be a full address that starts with https://.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo)) return $"{name} must not hold a username or a password.";
        if (!string.IsNullOrEmpty(uri.Fragment)) return $"{name} must not hold a # part.";
        if (!allowQuery && !string.IsNullOrEmpty(uri.Query)) return $"{name} must not hold a ? part.";

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            var ownNetwork = await IsOwnNetworkHostAsync(uri, resolve, cancellationToken);
            if (ownNetwork == null)
            {
                return name + LookupFailed;
            }

            if (ownNetwork == false)
            {
                return $"{name} must start with https://. Plain http works only for a provider on your own network.";
            }
        }

        return null;
    }

    /// <summary>
    /// True when the error says that a host name could not be looked up.
    /// That is a failure of the moment. It does not say that a value is wrong.
    /// </summary>
    public static bool IsLookupFailure(string? error) =>
        error != null && error.EndsWith(LookupFailed, StringComparison.Ordinal);

    /// <summary>
    /// The checks that a save runs on values that changed, whatever the
    /// provider type uses of them. Every value goes into config.xml, so
    /// each one needs a known type, a sane length and text that XML can hold.
    /// </summary>
    public static string? CheckStorable(SsoProviderSettings settings)
    {
        if (settings.ProviderType != SsoProviderSettings.Oidc && settings.ProviderType != SsoProviderSettings.OAuth2)
        {
            return "Provider type must be OpenID Connect or OAuth2.";
        }

        foreach (var (name, value, limit) in new[]
                 {
                     ("Issuer address", settings.Issuer, MaxAddressLength),
                     ("Authorize address", settings.AuthorizeUrl, MaxAddressLength),
                     ("Token address", settings.TokenUrl, MaxAddressLength),
                     ("User info address", settings.UserInfoUrl, MaxAddressLength),
                     ("ID field", settings.IdField, 64),
                     ("Scopes", settings.Scopes, 512),
                     ("Client ID", settings.ClientId, 512),
                     ("Client secret", settings.ClientSecret, 2048),
                     ("The address of this Sportarr", settings.AppUrl, MaxAddressLength),
                 })
        {
            if (value.Length > limit) return $"{name} is too long.";
            if (!IsStorableText(value)) return $"{name} must be plain text.";
        }

        return null;
    }

    /// <summary>
    /// True when config.xml can hold the text. XML has no place for a
    /// control character, for U+FFFE and U+FFFF, or for one half of a
    /// character pair. The file writer refuses such text, and the settings
    /// in memory would then hold a value that no later save can write.
    /// </summary>
    public static bool IsStorableText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c) || char.IsControl(c) || c is '\uFFFE' or '\uFFFF')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when the address is plain http. The settings page then shows a warning.
    /// </summary>
    public static bool IsPlainHttp(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp;

    /// <summary>
    /// The app address must be the address of this Sportarr. Its path must be
    /// the URL base, or the provider sends the browser back to a path that
    /// this Sportarr does not serve.
    /// </summary>
    public static string? CheckAppUrl(string appUrl, string urlBase)
    {
        const string error = "The address of this Sportarr could not be read. Open the settings page on the address that you use for Sportarr, then try again.";
        if (string.IsNullOrWhiteSpace(appUrl) || appUrl.Length > MaxAddressLength) return error;

        if (!Uri.TryCreate(appUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return error;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return string.Equals(path, NormalizeUrlBase(urlBase), StringComparison.OrdinalIgnoreCase) ? null : error;
    }

    public static string? CheckProviderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Provider name is required. It is the text on the sign-in button.";
        if (name.Trim().Length > MaxProviderNameLength) return $"Provider name can have up to {MaxProviderNameLength} characters.";
        return IsStorableText(name) ? null : "Provider name must be plain text.";
    }

    /// <summary>
    /// The URL base with one slash in front and none at the end. Empty when there is none.
    /// </summary>
    public static string NormalizeUrlBase(string? urlBase)
    {
        var trimmed = (urlBase ?? "").Trim().Trim('/');
        return trimmed.Length == 0 ? "" : "/" + trimmed;
    }

    /// <summary>
    /// True for a host on the own network, false for a host with a public
    /// address, and null when the name could not be looked up.
    /// </summary>
    internal static Task<bool?> IsOwnNetworkHostAsync(Uri uri, HostResolver? resolve, CancellationToken cancellationToken) =>
        IsOwnNetworkHostAsync(uri.DnsSafeHost, resolve, cancellationToken);

    /// <summary>
    /// True for a host on the own network, false for a host with a public
    /// address, and null when the name could not be looked up. The LDAP
    /// rules run the same test for a host with no encryption.
    /// </summary>
    internal static async Task<bool?> IsOwnNetworkHostAsync(string host, HostResolver? resolve,
        CancellationToken cancellationToken)
    {
        // The name localhost is this computer. No lookup is needed for it.
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await (resolve ?? Dns.GetHostAddressesAsync)(host, cancellationToken);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
            {
                return null;
            }
        }

        // One public address is enough to refuse. The name could lead there.
        return addresses.Length > 0 && addresses.All(address => !SsrfGuard.IsPublicAddress(address));
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$")]
    private static partial Regex IdFieldRegex();

    // RFC 6749 3.3 allows these characters in a scope name.
    [GeneratedRegex(@"^(?:[\x21\x23-\x5B\x5D-\x7E]+(?: [\x21\x23-\x5B\x5D-\x7E]+)*)?$")]
    private static partial Regex ScopesRegex();
}

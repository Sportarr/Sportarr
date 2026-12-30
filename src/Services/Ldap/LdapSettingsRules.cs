using System.Net;
using System.Text.RegularExpressions;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// The checks that the LDAP values pass before a test or a save.
/// Each check returns null, or one sentence for the settings page.
/// </summary>
public static partial class LdapSettingsRules
{
    // The same words that the single sign-on rules use for a name that
    // could not be looked up. A lookup failure is a failure of the moment.
    // It does not say that a value is wrong.
    private const string LookupFailed = " has a host name that Sportarr could not look up.";

    public static async Task<string?> CheckAsync(LdapSettings settings, SsoSettingsRules.HostResolver? resolve = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.Host)) return "Host is required.";
        if (settings.Host.Length > 255) return "Host is too long.";
        if (!IsBareHost(settings.Host))
        {
            return "Host must be a host name or an IP address with no scheme, no path and no space.";
        }

        // A user part or a bracketed address in the host is not a bare
        // host name.
        if (settings.Host.Contains('@') || settings.Host.Contains('[') || settings.Host.Contains(']'))
        {
            return "Host must be a host name or an IP address with no scheme, no path and no space.";
        }

        // A colon in a host that is no IP address is a port. The port has
        // its own field.
        if (settings.Host.Contains(':') && !IPAddress.TryParse(settings.Host, out _))
        {
            return "Host must not hold a port. Use the Port field.";
        }

        if (settings.Port is < 1 or > 65535) return "Port must be a number from 1 to 65535.";

        if (settings.Encryption != LdapSettings.Ldaps &&
            settings.Encryption != LdapSettings.StartTls &&
            settings.Encryption != LdapSettings.None)
        {
            return "Encryption must be ldaps, starttls or none.";
        }

        if (string.IsNullOrWhiteSpace(settings.BaseDn)) return "Base DN is required.";
        if (settings.BaseDn.Length > 2000) return "Base DN is too long.";

        if (string.IsNullOrEmpty(settings.UserFilter)) return "User filter is required.";
        if (settings.UserFilter.Length > 1000) return "User filter is too long.";
        if (!settings.UserFilter.Contains("{username}", StringComparison.Ordinal))
        {
            return "User filter must hold {username} at least one time.";
        }

        if (!settings.UserFilter.StartsWith('(') || !settings.UserFilter.EndsWith(')') ||
            !ParenthesesBalanced(settings.UserFilter))
        {
            return "User filter must start with ( and end with ), with balanced parentheses.";
        }

        if (!IdAttributeRegex().IsMatch(settings.IdAttribute))
        {
            return "ID attribute must be the name of one attribute in the directory, such as entryUUID.";
        }

        if (settings.BindDn.Length > 2000) return "Bind DN is too long.";
        if (settings.BindPassword.Length > 1000) return "Bind password is too long.";

        if (settings.BindDn.Length > 0 && settings.BindPassword.Length == 0)
        {
            return "Enter a bind password for the bind DN, or leave the bind DN empty to search anonymously.";
        }

        if (settings.BindPassword.Length > 0 && settings.BindDn.Length == 0)
        {
            return "Enter a bind DN for the bind password, or leave the bind password empty.";
        }

        // Every value goes into config.xml, so each one needs text that XML
        // can hold. The ID attribute is covered by its own rule above, which
        // admits no character that XML could not hold.
        foreach (var (name, value) in new[]
                 {
                     ("Host", settings.Host),
                     ("Bind DN", settings.BindDn),
                     ("Bind password", settings.BindPassword),
                     ("Base DN", settings.BaseDn),
                     ("User filter", settings.UserFilter),
                     ("ID attribute", settings.IdAttribute),
                 })
        {
            if (!SsoSettingsRules.IsStorableText(value)) return $"{name} must be plain text.";
        }

        if (settings.Encryption == LdapSettings.None)
        {
            // The typed password and the directory answer travel to this host
            // in clear text. The host must be on the own network, as plain
            // http is for single sign-on.
            var ownNetwork = await SsoSettingsRules.IsOwnNetworkHostAsync(settings.Host, resolve, ct);
            if (ownNetwork == null)
            {
                return "Host" + LookupFailed;
            }

            if (ownNetwork == false)
            {
                return "Host must be on your own network when Encryption is none.";
            }
        }

        return null;
    }

    /// <summary>
    /// True when the error says that a host name could not be looked up.
    /// </summary>
    public static bool IsLookupFailure(string? error) =>
        error != null && error.EndsWith(LookupFailed, StringComparison.Ordinal);

    /// <summary>
    /// A host name or an IP address with no scheme, no path and no space.
    /// </summary>
    private static bool IsBareHost(string host) =>
        !host.Contains("://", StringComparison.Ordinal) &&
        !host.Contains('/', StringComparison.Ordinal) &&
        !host.Any(char.IsWhiteSpace);

    /// <summary>
    /// True when every parenthesis has its pair and the depth never goes
    /// below zero.
    /// </summary>
    private static bool ParenthesesBalanced(string filter)
    {
        var depth = 0;
        foreach (var c in filter)
        {
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth < 0) return false;
            }
        }

        return depth == 0;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9;-]{0,63}$")]
    private static partial Regex IdAttributeRegex();
}
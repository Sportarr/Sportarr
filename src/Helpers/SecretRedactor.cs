using System.Text.RegularExpressions;

namespace Sportarr.Api.Helpers;

/// <summary>
/// Hides credentials in text that goes to the log. Logs travel in support
/// bundles and issue reports, so an indexer key or a tracker passkey written
/// here is a key the user has to rotate.
/// </summary>
public static partial class SecretRedactor
{
    private const string Mask = "***";

    /// <summary>
    /// Masks the value of any query parameter that carries a credential.
    /// </summary>
    public static string Url(string? url)
    {
        if (string.IsNullOrEmpty(url)) return url ?? string.Empty;
        var masked = UrlSecretRegex().Replace(url, m => $"{m.Groups[1].Value}={Mask}");
        masked = UrlUserInfoRegex().Replace(masked, m => $"{m.Groups[1].Value}{Mask}@");
        masked = XtreamPathRegex().Replace(masked, m => $"{m.Groups[1].Value}{Mask}/{Mask}");
        masked = XtreamBarePathRegex().Replace(masked, m => $"{m.Groups[1].Value}{Mask}/{Mask}/");
        return XtreamBareBaseRegex().Replace(masked, m => $"{m.Groups[1].Value}{Mask}/{Mask}/");
    }

    /// <summary>
    /// Keeps only the scheme, host and port of a URL. Use it where the path
    /// itself can be the secret, such as a webhook id.
    /// </summary>
    public static string UrlOrigin(string? url)
    {
        if (string.IsNullOrEmpty(url)) return url ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Mask;
        // Text such as user:pass@host has no scheme of its own. The parser
        // reads its first part as the scheme and finds no host. That first
        // part must not show.
        if (string.IsNullOrEmpty(uri.Authority)) return Mask;

        // Authority leaves out the user info, so credentials do not appear.
        return $"{uri.Scheme}://{uri.Authority}";
    }

    /// <summary>
    /// Masks the value of any JSON property that carries a credential. Works on
    /// the raw request body, so it does not need the payload to parse.
    /// </summary>
    public static string Json(string? json)
    {
        if (string.IsNullOrEmpty(json)) return json ?? string.Empty;
        var masked = JsonSecretRegex().Replace(json, m => $"{m.Groups[1].Value}\"{Mask}\"");
        masked = JsonFieldSecretRegex().Replace(masked, m => $"{m.Groups[1].Value}\"{Mask}\"");

        // The same pair the other way round. Which order a serializer emits
        // depends on how the type declares its properties, and only one order
        // was recognised, so the other wrote the credential out in full.
        return JsonFieldSecretReversedRegex().Replace(masked,
            m => $"{m.Groups[1].Value}\"{Mask}\"{m.Groups[2].Value}");
    }

    /// <summary>
    /// Make an arbitrary message safe to write to a log line.
    ///
    /// Exception messages carry whatever the failing operation was handling,
    /// which routinely includes a URL with a key in it. They can also carry
    /// line breaks, and a message that spans lines can be made to look like
    /// several separate log entries by anyone who can influence it.
    /// </summary>
    public static string Message(string? message)
    {
        if (string.IsNullOrEmpty(message)) return message ?? string.Empty;

        var masked = Url(message);
        masked = Json(masked);
        return masked
            .Replace("\r\n", " ")
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }

    // The names after "cookie" belong to single sign-on and LDAP. They come
    // in an address and in the form text of a token request.
    [GeneratedRegex(@"\b(apikey|api_key|passkey|pass_key|rsskey|token|auth|username|password|secret|cookie|client_secret|bind_password|code_verifier|id_token|refresh_token|access_token)=[^&\s""]*",
        RegexOptions.IgnoreCase)]
    private static partial Regex UrlSecretRegex();

    [GeneratedRegex(@"(https?://[^\s?""'<>]{0,2048}/(?:live|movie|series|timeshift)/)[^/?#\s""'<>]+/[^/?#\s""'<>]+",
        RegexOptions.IgnoreCase)]
    private static partial Regex XtreamPathRegex();

    [GeneratedRegex(@"(https?://[^/?#\s""'<>]+/)[^/?#\s""'<>]+/[^/?#\s""'<>]+/(?=[0-9]{1,12}\.(?:ts|m3u8?|mp4)(?:$|[?#\s""'<>).,;]|\]|\}))",
        RegexOptions.IgnoreCase)]
    private static partial Regex XtreamBarePathRegex();

    // Mask ambiguous bases. They can contain IPTV credentials.
    // Keep versioned API routes visible for connection troubleshooting.
    [GeneratedRegex(@"(https?://[^/?#\s""'<>]+/)(?!api/v[0-9]+/)[^/?#\s""'<>]+/[^/?#\s""'<>]+/(?=$|[?#\s""'<>).,;]|\]|\})",
        RegexOptions.IgnoreCase)]
    private static partial Regex XtreamBareBaseRegex();

    // Credentials written into the host part, as http://user:pass@host.
    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9+.-]{0,23}://)[^/@\s]+@", RegexOptions.IgnoreCase)]
    private static partial Regex UrlUserInfoRegex();

    // The value consumes escaped quotes rather than stopping at the first
    // one. A secret containing \" ended the match early and its tail was
    // written out beside the mask.
    [GeneratedRegex(@"(""(?:apikey|api_key|passkey|pass_key|rsskey|token|password|secret|cookie|apiKey|client_secret|clientSecret|bind_password|bindPassword|code_verifier|id_token|refresh_token|access_token)""\s*:\s*)""(?:[^""\\]|\\.)*""",
        RegexOptions.IgnoreCase)]
    private static partial Regex JsonSecretRegex();

    // Another property of the same field object, between "name" and "value":
    // a string, a literal (null, false, 2) or an array with no object in it.
    // The indexer manager's field is {"order":2,"name":"apiKey","label":"API Key",
    // "helpText":null,"helpLink":null,"value":"...",...}, so the two are not
    // side by side, and a pattern that wanted them adjacent wrote the key out
    // in full on every indexer test. No brace can match here, so the pair
    // never spans two objects.
    private const string OtherFieldProperty =
        @"\s*,\s*""(?!value""|name"")(?:[^""\\]|\\.)*""\s*:\s*" +
        @"(?:""(?:[^""\\]|\\.)*""|\[(?:[^\[\]{}""]|""(?:[^""\\]|\\.)*"")*\]|[^\s,{}\[\]""]+)";

    // The fields-array payload carries credentials as
    // {"name":"apiKey","value":"..."} rather than a named property.
    [GeneratedRegex(@"(""name""\s*:\s*""(?:apikey|api_key|passkey|pass_key|rsskey|token|password|secret|cookie)""(?:" + OtherFieldProperty + @")*\s*,\s*""value""\s*:\s*)""(?:[^""\\]|\\.)*""",
        RegexOptions.IgnoreCase)]
    private static partial Regex JsonFieldSecretRegex();

    // {"value":"...","name":"apiKey"}, the same pair emitted the other way.
    [GeneratedRegex(@"(""value""\s*:\s*)""(?:[^""\\]|\\.)*""((?:" + OtherFieldProperty + @")*\s*,\s*""name""\s*:\s*""(?:apikey|api_key|passkey|pass_key|rsskey|token|password|secret|cookie)"")",
        RegexOptions.IgnoreCase)]
    private static partial Regex JsonFieldSecretReversedRegex();
}

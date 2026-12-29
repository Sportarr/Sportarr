using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// Keeps the provider's configuration for the stored settings, so a sign-in
/// does not read it from the provider each time.
/// </summary>
public sealed class SsoDiscoveryCache
{
    private readonly object _gate = new();
    private string? _key;
    private ConfigurationManager<OpenIdConnectConfiguration>? _manager;

    public ConfigurationManager<OpenIdConnectConfiguration> Get(string key, Func<ConfigurationManager<OpenIdConnectConfiguration>> create)
    {
        lock (_gate)
        {
            if (_manager == null || _key != key)
            {
                _manager = create();
                _key = key;
            }

            return _manager;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _manager = null;
            _key = null;
        }
    }
}

/// <summary>
/// Talks to the sign-in provider. It reads the provider's configuration,
/// trades the code for tokens, checks the ID token and reads the account.
/// </summary>
public sealed class SsoProviderClient
{
    public static readonly string[] CertificateModes = ["enabled", "disabledforlocaladdresses", "disabled"];
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    public const int MaxAnswerBytes = 1024 * 1024;
    public const int MaxSubjectLength = 255;
    public const int MaxLabelLength = 100;
    private const string WellKnownPath = "/.well-known/openid-configuration";

    // Only signatures that need the provider's private key. A token with a
    // shared-secret signature or with no signature is never accepted.
    private static readonly string[] SignatureAlgorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SsoDiscoveryCache _discovery;
    private readonly ILogger<SsoProviderClient> _logger;
    private readonly TimeProvider _time;

    public SsoProviderClient(IHttpClientFactory httpClientFactory, SsoDiscoveryCache discovery,
        ILogger<SsoProviderClient> logger, TimeProvider time)
    {
        _httpClientFactory = httpClientFactory;
        _discovery = discovery;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// The name of the HTTP client for a Certificate Validation mode. A test
    /// sign-in can run with a mode that is not saved yet, so each mode has
    /// its own client.
    /// </summary>
    public static string ClientName(string? certificateValidation)
    {
        var mode = (certificateValidation ?? "").Trim().ToLowerInvariant();
        return "SingleSignOn." + (Array.IndexOf(CertificateModes, mode) >= 0 ? mode : CertificateModes[0]);
    }

    /// <summary>
    /// Builds the address at the provider that starts a sign-in.
    /// </summary>
    public async Task<string> BuildAuthorizeUrlAsync(SsoProviderSettings settings, string state, string nonce,
        string verifier, bool freshSignIn, bool freshConfiguration, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = settings.RedirectUri,
            ["state"] = state,
            ["code_challenge"] = SsoTokens.Challenge(verifier),
            ["code_challenge_method"] = "S256",
        };

        string endpoint;
        if (settings.IsOidc)
        {
            var configuration = await ReadConfigurationAsync(settings, freshConfiguration, cancellationToken);
            endpoint = await RequireAddressAsync("authorization address", configuration.AuthorizationEndpoint, cancellationToken);
            parameters["scope"] = SsoProviderSettings.OidcScopes;
            parameters["nonce"] = nonce;
            if (freshSignIn)
            {
                // The provider then asks for the account again. Without it,
                // the provider signs in the account of its own session, and
                // a second account could not be added.
                parameters["prompt"] = "login";
            }
        }
        else
        {
            endpoint = settings.AuthorizeUrl;
            if (settings.Scopes.Length > 0)
            {
                parameters["scope"] = settings.Scopes;
            }
        }

        return QueryHelpers.AddQueryString(endpoint, parameters);
    }

    /// <summary>
    /// Trades the code from the provider for the account that signed in.
    /// Every check of the provider's answer is in here.
    /// </summary>
    public Task<SsoIdentity> RedeemAsync(SsoProviderSettings settings, string code, string verifier, string nonce,
        string? issuerParameter, bool freshConfiguration, CancellationToken cancellationToken)
    {
        return settings.IsOidc
            ? RedeemOidcAsync(settings, code, verifier, nonce, issuerParameter, freshConfiguration, cancellationToken)
            : RedeemOAuth2Async(settings, code, verifier, cancellationToken);
    }

    private async Task<SsoIdentity> RedeemOidcAsync(SsoProviderSettings settings, string code, string verifier,
        string nonce, string? issuerParameter, bool freshConfiguration, CancellationToken cancellationToken)
    {
        var configuration = await ReadConfigurationAsync(settings, freshConfiguration, cancellationToken);

        // RFC 9207 2.4. An answer that names an issuer must name this one.
        // A provider that always names its issuer must have done so.
        if (issuerParameter != null && !string.Equals(issuerParameter, settings.Issuer, StringComparison.Ordinal))
        {
            throw new SsoException(SsoException.ProviderAnswer, "The sign-in answer names another issuer than the one in the settings.");
        }

        if (issuerParameter == null && configuration.AuthorizationResponseIssParameterSupported)
        {
            throw new SsoException(SsoException.ProviderAnswer, "The sign-in answer does not name its issuer, and this provider always names it.");
        }

        var tokenEndpoint = await RequireAddressAsync("token address", configuration.TokenEndpoint, cancellationToken);

        // HTTP Basic is the default. The body is used only when the provider
        // says that it takes the body and not Basic.
        var methods = configuration.TokenEndpointAuthMethodsSupported;
        var inBody = methods.Count > 0 && !methods.Contains("client_secret_basic") && methods.Contains("client_secret_post");

        using var answer = await RequestTokenAsync(settings, tokenEndpoint, code, verifier, basicAuthentication: !inBody, cancellationToken);
        var idToken = ReadString(answer.RootElement, "id_token");
        if (string.IsNullOrEmpty(idToken))
        {
            throw new SsoException(SsoException.ProviderAnswer, "The provider's token answer holds no ID token.");
        }

        var token = await ValidateIdTokenAsync(settings, configuration, idToken, nonce, freshConfiguration, cancellationToken);
        var subject = token.Subject;
        var label = FirstText(name => token.TryGetPayloadValue<string>(name, out var value) ? value : null, "name", "preferred_username", "email")
                    ?? await ReadOidcLabelAsync(settings, configuration, ReadString(answer.RootElement, "access_token"), subject, cancellationToken);

        return new SsoIdentity(subject, CleanLabel(label, subject));
    }

    private async Task<JsonWebToken> ValidateIdTokenAsync(SsoProviderSettings settings, OpenIdConnectConfiguration configuration,
        string idToken, string nonce, bool freshKeys, CancellationToken cancellationToken)
    {
        var handler = new JsonWebTokenHandler();

        try
        {
            handler.ReadJsonWebToken(idToken);
        }
        catch (Exception ex)
        {
            // The token is text from outside. Whatever is wrong with it, the answer is a refusal.
            throw new SsoException(SsoException.ProviderAnswer, "The ID token could not be read.", ex);
        }

        var result = await handler.ValidateTokenAsync(idToken, IdTokenParameters(settings, configuration.SigningKeys));

        // A provider can change its keys, with a new key id or with the
        // old one. The kept keys then fail the signature. Read the keys
        // one more time before the refusal.
        if (!result.IsValid && !freshKeys &&
            result.Exception is SecurityTokenInvalidSignatureException or SecurityTokenSignatureKeyNotFoundException)
        {
            _discovery.Reset();
            configuration = await ReadConfigurationAsync(settings, fresh: true, cancellationToken);
            result = await handler.ValidateTokenAsync(idToken, IdTokenParameters(settings, configuration.SigningKeys));
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            throw new SsoException(SsoException.ProviderAnswer, $"The ID token is not valid, because {DescribeTokenFailure(result.Exception)}.", result.Exception);
        }

        if (!string.IsNullOrEmpty(token.Azp) && !string.Equals(token.Azp, settings.ClientId, StringComparison.Ordinal))
        {
            throw new SsoException(SsoException.ProviderAnswer, "The ID token is not valid, because it was issued to another client.");
        }

        if (!token.TryGetPayloadValue<string>("nonce", out var tokenNonce) || !SsoTokens.SameText(tokenNonce, nonce))
        {
            throw new SsoException(SsoException.ProviderAnswer, "The ID token is not valid, because it does not belong to this sign-in.");
        }

        // The token must say when it was made, and that time cannot be later than now.
        if (!token.TryGetPayloadValue<long>("iat", out var issuedAt) ||
            DateTimeOffset.FromUnixTimeSeconds(issuedAt) > _time.GetUtcNow() + ClockSkew)
        {
            throw new SsoException(SsoException.ProviderAnswer, "The ID token is not valid, because its issue time is missing or in the future.");
        }

        if (!IsUsableSubject(token.Subject))
        {
            throw new SsoException(SsoException.ProviderAnswer, "The ID token is not valid, because it names no account.");
        }

        return token;
    }

    /// <summary>
    /// The checks that the token library runs on an ID token. They cover
    /// the signature with one of the provider's keys, the signature method,
    /// the issuer, the audience and the times.
    /// </summary>
    internal static TokenValidationParameters IdTokenParameters(SsoProviderSettings settings, IEnumerable<SecurityKey> signingKeys) => new()
    {
        ValidateIssuer = true,
        ValidIssuer = settings.Issuer,
        ValidateAudience = true,
        ValidAudience = settings.ClientId,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = ClockSkew,
        RequireSignedTokens = true,
        ValidateIssuerSigningKey = true,
        IssuerSigningKeys = signingKeys,
        ValidAlgorithms = SignatureAlgorithms,
    };

    private static string DescribeTokenFailure(Exception? exception) => exception switch
    {
        SecurityTokenExpiredException => "it has expired",
        SecurityTokenNotYetValidException => "it is not valid yet",
        SecurityTokenNoExpirationException => "it has no expiry time",
        SecurityTokenInvalidLifetimeException => "its times do not fit together",
        SecurityTokenInvalidIssuerException => "its issuer is not the issuer in the settings",
        SecurityTokenInvalidAudienceException => "it was issued to another client",
        SecurityTokenInvalidAlgorithmException => "its signature method is not allowed",
        SecurityTokenSignatureKeyNotFoundException => "its signing key is not one of the provider's keys",
        SecurityTokenInvalidSignatureException => "its signature is wrong",
        _ => "it failed the checks",
    };

    private async Task<string?> ReadOidcLabelAsync(SsoProviderSettings settings, OpenIdConnectConfiguration configuration,
        string? accessToken, string subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(configuration.UserInfoEndpoint))
        {
            return null;
        }

        try
        {
            var endpoint = await RequireAddressAsync("user info address", configuration.UserInfoEndpoint, cancellationToken);
            using var info = await GetJsonAsync(settings, endpoint, accessToken, cancellationToken);

            // The answer is about this account only when it names the same subject.
            if (!string.Equals(ReadString(info.RootElement, "sub"), subject, StringComparison.Ordinal))
            {
                return null;
            }

            var root = info.RootElement;
            return FirstText(name => ReadString(root, name), "name", "preferred_username", "email");
        }
        catch (SsoException ex)
        {
            // The label is only a name on the settings page. The sign-in stands without it.
            _logger.LogDebug("[SSO] The user info answer gave no label: {Reason}", ex.Message);
            return null;
        }
    }

    private async Task<SsoIdentity> RedeemOAuth2Async(SsoProviderSettings settings, string code, string verifier,
        CancellationToken cancellationToken)
    {
        using var answer = await RequestTokenAsync(settings, settings.TokenUrl, code, verifier, basicAuthentication: false, cancellationToken);
        var accessToken = ReadString(answer.RootElement, "access_token");
        if (string.IsNullOrEmpty(accessToken))
        {
            throw new SsoException(SsoException.ProviderRefused, "The provider's token answer holds no access token.");
        }

        using var info = await GetJsonAsync(settings, settings.UserInfoUrl, accessToken, cancellationToken);
        var subject = ReadSubject(info.RootElement, settings.IdField)
                      ?? throw new SsoException(SsoException.ProviderAnswer, $"The user info answer holds no usable \"{settings.IdField}\" field.");
        var root = info.RootElement;
        var label = FirstText(name => ReadString(root, name), "login", "name", "email");

        return new SsoIdentity(subject, CleanLabel(label, subject));
    }

    private async Task<JsonDocument> RequestTokenAsync(SsoProviderSettings settings, string endpoint, string code,
        string verifier, bool basicAuthentication, CancellationToken cancellationToken)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", settings.RedirectUri),
            new("code_verifier", verifier),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (basicAuthentication)
        {
            // RFC 6749 2.3.1 encodes the id and the secret before they are joined.
            var pair = $"{Uri.EscapeDataString(settings.ClientId)}:{Uri.EscapeDataString(settings.ClientSecret)}";
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
        }
        else
        {
            form.Add(new("client_id", settings.ClientId));
            form.Add(new("client_secret", settings.ClientSecret));
        }

        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var (status, document) = await SendForJsonAsync(settings, request, cancellationToken);

        // A refusal has an error code. Some providers send it with status 200.
        var error = ReadString(document.RootElement, "error");
        if (status != 200 || !string.IsNullOrEmpty(error))
        {
            document.Dispose();
            var reason = CleanCode(error) ?? $"status {status}";
            // RFC 6749 5.2. With invalid_client, the provider did not accept
            // the client id with its secret. With unauthorized_client, the
            // client may not use this grant type. Some providers send that
            // code for a wrong client secret too, so its hint names both.
            var hint = error switch
            {
                "invalid_client" => " Check the client ID and the client secret.",
                "unauthorized_client" => " Check the client ID and the client secret. Check also that the provider lets this client use the authorization code flow.",
                _ => "",
            };
            throw new SsoException(SsoException.ProviderRefused, $"The provider refused the token request ({reason}).{hint}");
        }

        return document;
    }

    private async Task<JsonDocument> GetJsonAsync(SsoProviderSettings settings, string address, string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var (status, document) = await SendForJsonAsync(settings, request, cancellationToken);
        if (status != 200)
        {
            document.Dispose();
            throw new SsoException(SsoException.ProviderRefused, $"The provider refused the user info request (status {status}).");
        }

        return document;
    }

    private async Task<(int Status, JsonDocument Document)> SendForJsonAsync(SsoProviderSettings settings,
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var origin = SecretRedactor.UrlOrigin(request.RequestUri!.ToString());
        await RequireAddressAsync("address", request.RequestUri.ToString(), cancellationToken);

        var client = _httpClientFactory.CreateClient(ClientName(settings.CertificateValidation));
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            var status = (int)response.StatusCode;
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return (status, document);
                }

                document.Dispose();
            }
            catch (JsonException)
            {
                // Reported below. The text can hold a token, so it is not kept.
            }

            throw new SsoException(SsoException.ProviderAnswer, $"The answer from {origin} is not a JSON object (status {status}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogCause(origin, ex);
            throw new SsoException(SsoException.ProviderUnreachable,
                IsSecureConnectionFailure(ex) ? SecureConnectionFailed(origin) : $"The provider did not answer at {origin}.", ex);
        }
    }

    private async Task<OpenIdConnectConfiguration> ReadConfigurationAsync(SsoProviderSettings settings, bool fresh,
        CancellationToken cancellationToken)
    {
        // Discovery 4.1 takes a slash at the end off before it adds the path.
        var metadataAddress = settings.Issuer.TrimEnd('/') + WellKnownPath;
        var retriever = new DocumentRetriever(this, settings);

        OpenIdConnectConfiguration configuration;
        try
        {
            configuration = fresh
                ? await OpenIdConnectConfigurationRetriever.GetAsync(metadataAddress, retriever, cancellationToken)
                : await _discovery
                    .Get($"{settings.Issuer}\n{settings.CertificateValidation}",
                        () => new ConfigurationManager<OpenIdConnectConfiguration>(metadataAddress, new OpenIdConnectConfigurationRetriever(), retriever))
                    .GetConfigurationAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not SsoException && !cancellationToken.IsCancellationRequested)
        {
            // The library wraps the cause. A cause of this code has the clear sentence.
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
            {
                if (inner is SsoException known)
                {
                    throw new SsoException(known.Code, known.Message, ex);
                }
            }

            var origin = SecretRedactor.UrlOrigin(metadataAddress);
            LogCause(origin, ex);
            throw new SsoException(SsoException.ProviderUnreachable, IsSecureConnectionFailure(ex)
                ? SecureConnectionFailed(origin)
                : $"The provider's configuration could not be read from {origin}. Check the issuer address.", ex);
        }

        // Discovery 4.3. The provider must report the same issuer, letter for letter.
        if (!string.Equals(configuration.Issuer, settings.Issuer, StringComparison.Ordinal))
        {
            throw new SsoException(SsoException.ProviderAnswer,
                $"The provider reports the issuer \"{CleanText(configuration.Issuer, 300)}\". Enter exactly that as the issuer address.");
        }

        return configuration;
    }

    /// <summary>
    /// True when the connection failed in the TLS handshake. A certificate
    /// that does not pass the check ends there.
    /// </summary>
    private static bool IsSecureConnectionFailure(Exception exception)
    {
        for (Exception? cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }

    private static string SecureConnectionFailed(string origin) =>
        $"The secure connection to {origin} failed. If the provider has a certificate that this computer does not trust, see Certificate Validation in the advanced settings.";

    /// <summary>
    /// Writes the first cause of a failed request to the log. The sentence
    /// for the person does not say why the connection failed.
    /// </summary>
    private void LogCause(string origin, Exception exception)
    {
        var cause = exception;
        while (cause.InnerException != null)
        {
            cause = cause.InnerException;
        }

        _logger.LogWarning("[SSO] The request to {Origin} failed with {Error}: {Message}", origin, cause.GetType().Name,
            SecretRedactor.Message(cause.Message));
    }

    /// <summary>
    /// Every address of the provider passes the same rule as the addresses
    /// on the settings page, also when the provider's own configuration
    /// names it.
    /// </summary>
    private static async Task<string> RequireAddressAsync(string name, string? address, CancellationToken cancellationToken)
    {
        var error = await SsoSettingsRules.CheckProviderAddressAsync("It", address ?? "", allowQuery: true, null, cancellationToken);
        if (error != null)
        {
            throw new SsoException(
                SsoSettingsRules.IsLookupFailure(error) ? SsoException.ProviderUnreachable : SsoException.ProviderAnswer,
                $"The provider's {name} cannot be used. {error}");
        }

        return address!;
    }

    private sealed class DocumentRetriever(SsoProviderClient owner, SsoProviderSettings settings) : IDocumentRetriever
    {
        public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            await RequireAddressAsync("configuration address", address, cancel);

            var client = owner._httpClientFactory.CreateClient(ClientName(settings.CertificateValidation));
            using var response = await client.GetAsync(address, cancel);
            if (!response.IsSuccessStatusCode)
            {
                throw new IOException($"Status {(int)response.StatusCode} from {SecretRedactor.UrlOrigin(address)}.");
            }

            return await response.Content.ReadAsStringAsync(cancel);
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? FirstText(Func<string, string?> read, params string[] names)
    {
        foreach (var name in names)
        {
            var value = read(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the account id of an OAuth2 provider as text. A JSON number is
    /// kept in plain digits, so 12345678 does not become 1.2345678E7.
    /// </summary>
    internal static string? ReadSubject(JsonElement root, string field)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(field, out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number when IsPlainInteger(value.GetRawText()) => value.GetRawText(),
            _ => null,
        };

        return IsUsableSubject(text) ? text : null;
    }

    private static bool IsPlainInteger(string text)
    {
        var digits = text.StartsWith('-') ? text.AsSpan(1) : text.AsSpan();
        return digits.Length > 0 && digits.Length <= 30 && digits.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static bool IsUsableSubject(string? subject) =>
        !string.IsNullOrWhiteSpace(subject) && subject.Length <= MaxSubjectLength && SsoSettingsRules.IsStorableText(subject);

    /// <summary>
    /// The label goes into the session row, the settings page and the log.
    /// It comes from the provider, so it is cut and made plain here.
    /// </summary>
    internal static string CleanLabel(string? label, string subject)
    {
        var clean = CleanText(label, MaxLabelLength);
        return clean.Length > 0 ? clean : CleanText(subject, MaxLabelLength);
    }

    private static string CleanText(string? text, int maxLength)
    {
        // The text goes into config.xml, which cannot hold a control
        // character, U+FFFE, U+FFFF or one half of a character pair. Each
        // becomes a space. A half pair reads as U+FFFD in this loop.
        var plain = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            plain.Append(Rune.IsControl(rune) || rune.Value is 0xFFFE or 0xFFFF ? " " : rune.ToString());
        }

        var clean = string.Join(' ', plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length <= maxLength)
        {
            return clean;
        }

        // The cut must not go through a character pair.
        var end = char.IsHighSurrogate(clean[maxLength - 1]) ? maxLength - 1 : maxLength;
        return clean[..end].TrimEnd();
    }

    /// <summary>
    /// An error code of the provider, cut down to plain code characters.
    /// </summary>
    internal static string? CleanCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var clean = new string(code.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.').Take(60).ToArray());
        return clean.Length > 0 ? clean : null;
    }
}

using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// A made-up sign-in provider inside the test process, with its own signing
/// key. It answers the calls that the app makes to a provider. Authorize
/// plays the part of the browser at the provider.
/// Each switch makes the provider wrong in one way.
/// </summary>
public sealed class FakeProvider
{
    public const string Origin = "https://id.test";
    public const string ClientId = "sportarr-client";
    public const string ClientSecret = "fake-secret:7Hq2 +&=";
    public const string AppUrl = "https://sportarr.test";

    public string Issuer { get; set; } = Origin + "/application/o/sportarr/";

    // What the provider knows about the account that signs in.
    public Dictionary<string, object?> Account { get; set; } = new()
    {
        ["sub"] = "subject-jane",
        ["name"] = "Jane Example",
        ["email"] = "jane@example.test",
    };

    public Dictionary<string, object?> OAuthUser { get; set; } = new()
    {
        ["id"] = 583231,
        ["login"] = "octocat",
        ["name"] = "The Octocat",
    };

    // Switches.
    public string? ReportedIssuer { get; set; }
    public bool IssParameterSupported { get; set; }
    public string[]? TokenAuthMethods { get; set; }
    public bool Unreachable { get; set; }
    public HttpStatusCode? DiscoveryStatus { get; set; }
    public Dictionary<string, object?> DiscoveryExtra { get; } = new();
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }
    public Action<Dictionary<string, object?>>? EditClaims { get; set; }
    public Action<Dictionary<string, object?>>? EditHeader { get; set; }
    public Func<string, string>? EditIdToken { get; set; }
    public Action<Dictionary<string, object?>>? EditTokenAnswer { get; set; }
    public Func<Dictionary<string, object?>, string>? UserInfoBody { get; set; }
    public bool OAuthAnswersWithFormText { get; set; }

    /// <summary>
    /// A provider that is set up wrong. Its key set also holds a shared secret.
    /// </summary>
    public byte[]? SharedKey { get; set; }
    public const string SharedKeyId = "shared-1";

    public List<RecordedRequest> Requests { get; } = new();

    /// <summary>Every code and token that the provider gave out. No log line may hold one.</summary>
    public List<string> Issued { get; } = new();
    public AuthorizeRequest? LastAuthorize { get; private set; }

    private readonly Dictionary<string, Grant> _grants = new();
    private readonly Dictionary<string, Dictionary<string, object?>> _accessTokens = new();
    private RSA _key = RSA.Create(2048);
    public string KeyId { get; private set; } = "key-1";
    private int _keyNumber = 1;

    public sealed record RecordedRequest(HttpMethod Method, string Url, string? Authorization, string Body, string? UserAgent, string? Accept);

    public sealed record AuthorizeRequest(string Endpoint, Dictionary<string, string> Parameters);

    private sealed record Grant(string RedirectUri, string? Challenge, string? Nonce, bool OAuth2);

    public SsoProviderSettings OidcSettings() => new SsoProviderSettings
    {
        ProviderType = "oidc",
        Issuer = Issuer,
        ClientId = ClientId,
        ClientSecret = ClientSecret,
        AppUrl = AppUrl,
    }.Normalized();

    public SsoProviderSettings OAuth2Settings() => new SsoProviderSettings
    {
        ProviderType = "oauth2",
        AuthorizeUrl = Origin + "/oauth/authorize",
        TokenUrl = Origin + "/oauth/token",
        UserInfoUrl = Origin + "/oauth/user",
        IdField = "id",
        Scopes = "read:user",
        ClientId = ClientId,
        ClientSecret = ClientSecret,
        AppUrl = AppUrl,
    }.Normalized();

    /// <summary>
    /// The provider gets a new signing key. A careless provider keeps the
    /// key id of the old key for it.
    /// </summary>
    public void RotateKey(bool keepKeyId = false)
    {
        _key = RSA.Create(2048);
        if (!keepKeyId)
        {
            KeyId = $"key-{++_keyNumber}";
        }
    }

    /// <summary>
    /// The browser arrives at the provider with the authorize address, and
    /// the person signs in. Returns the address that the provider sends the
    /// browser back to.
    /// </summary>
    public Uri Authorize(string authorizeUrl)
    {
        var uri = new Uri(authorizeUrl);
        var query = HttpUtility.ParseQueryString(uri.Query);
        var parameters = query.AllKeys.Where(k => k != null).ToDictionary(k => k!, k => query[k]!);
        LastAuthorize = new AuthorizeRequest(uri.GetLeftPart(UriPartial.Path), parameters);

        var code = "code-" + Guid.NewGuid().ToString("N");
        Issued.Add(code);
        var oauth2 = uri.AbsolutePath.StartsWith("/oauth/", StringComparison.Ordinal);
        _grants[code] = new Grant(parameters.GetValueOrDefault("redirect_uri") ?? "",
            parameters.GetValueOrDefault("code_challenge"), parameters.GetValueOrDefault("nonce"), oauth2);

        var back = $"{parameters["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(parameters.GetValueOrDefault("state") ?? "")}";
        if (IssParameterSupported)
        {
            back += "&iss=" + Uri.EscapeDataString(Issuer);
        }

        return new Uri(back);
    }

    public IServiceCollection AddTo(IServiceCollection services)
    {
        foreach (var mode in SsoProviderClient.CertificateModes)
        {
            services.AddHttpClient(SsoProviderClient.ClientName(mode))
                .ConfigurePrimaryHttpMessageHandler(() => new Handler(this));
        }

        return services;
    }

    private sealed class Handler(FakeProvider provider) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return provider.Answer(request, body);
        }
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, string body)
    {
        lock (Requests)
        {
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(), body,
                request.Headers.UserAgent.ToString(), request.Headers.Accept.ToString()));
        }

        if (Unreachable)
        {
            throw new HttpRequestException("Connection refused (id.test:443)");
        }

        var intercepted = Intercept?.Invoke(request);
        if (intercepted != null)
        {
            return intercepted;
        }

        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        if (url == Issuer.TrimEnd('/') + "/.well-known/openid-configuration") return Discovery();
        if (url == Origin + "/jwks") return Json(HttpStatusCode.OK, Jwks());
        if (url == Origin + "/token" && request.Method == HttpMethod.Post) return Token(request, body, oauth2: false);
        if (url == Origin + "/userinfo") return UserInfo(request, Account);
        if (url == Origin + "/oauth/token" && request.Method == HttpMethod.Post) return Token(request, body, oauth2: true);
        if (url == Origin + "/oauth/user") return UserInfo(request, OAuthUser);
        return Json(HttpStatusCode.NotFound, new Dictionary<string, object?> { ["error"] = "not_found" });
    }

    private HttpResponseMessage Discovery()
    {
        if (DiscoveryStatus is { } status)
        {
            return new HttpResponseMessage(status) { Content = new StringContent("no") };
        }

        var document = new Dictionary<string, object?>
        {
            ["issuer"] = ReportedIssuer ?? Issuer,
            ["authorization_endpoint"] = Origin + "/authorize",
            ["token_endpoint"] = Origin + "/token",
            ["userinfo_endpoint"] = Origin + "/userinfo",
            ["jwks_uri"] = Origin + "/jwks",
            ["response_types_supported"] = new[] { "code" },
            ["subject_types_supported"] = new[] { "public" },
            ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
        };
        if (TokenAuthMethods != null) document["token_endpoint_auth_methods_supported"] = TokenAuthMethods;
        if (IssParameterSupported) document["authorization_response_iss_parameter_supported"] = true;
        foreach (var (name, value) in DiscoveryExtra) document[name] = value;
        return Json(HttpStatusCode.OK, document);
    }

    private Dictionary<string, object?> Jwks()
    {
        var parameters = _key.ExportParameters(false);
        var keys = new List<Dictionary<string, object?>>
        {
            new()
            {
                ["kty"] = "RSA",
                ["use"] = "sig",
                ["alg"] = "RS256",
                ["kid"] = KeyId,
                ["n"] = Base64Url.EncodeToString(parameters.Modulus),
                ["e"] = Base64Url.EncodeToString(parameters.Exponent),
            },
        };
        if (SharedKey != null)
        {
            keys.Add(new()
            {
                ["kty"] = "oct",
                ["use"] = "sig",
                ["alg"] = "HS256",
                ["kid"] = SharedKeyId,
                ["k"] = Base64Url.EncodeToString(SharedKey),
            });
        }

        return new Dictionary<string, object?> { ["keys"] = keys };
    }

    private HttpResponseMessage Token(HttpRequestMessage request, string body, bool oauth2)
    {
        var form = HttpUtility.ParseQueryString(body);

        // The client proves itself by HTTP Basic or in the body, never both.
        string? id;
        string? secret;
        var basic = request.Headers.Authorization is { Scheme: "Basic" } header ? header.Parameter : null;
        if (basic != null)
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(basic)).Split(':', 2);
            id = Uri.UnescapeDataString(pair[0]);
            secret = Uri.UnescapeDataString(pair[1]);
            if (form["client_secret"] != null) return Refuse("invalid_request");
        }
        else
        {
            id = form["client_id"];
            secret = form["client_secret"];
        }

        var allowed = TokenAuthMethods ?? new[] { "client_secret_basic", "client_secret_post" };
        if (!allowed.Contains(basic != null ? "client_secret_basic" : "client_secret_post")) return Refuse("invalid_client");
        if (oauth2 && basic != null) return Refuse("invalid_client");
        if (id != ClientId || secret != ClientSecret) return Refuse("invalid_client");

        if (form["grant_type"] != "authorization_code") return Refuse("unsupported_grant_type");
        var code = form["code"];
        if (code == null || !_grants.Remove(code, out var grant) || grant.OAuth2 != oauth2) return Refuse("invalid_grant");
        if (form["redirect_uri"] != grant.RedirectUri) return Refuse("invalid_grant");
        if (grant.Challenge != null && SsoTokens.Challenge(form["code_verifier"] ?? "") != grant.Challenge) return Refuse("invalid_grant");

        var accessToken = "access-" + Guid.NewGuid().ToString("N");
        _accessTokens[accessToken] = oauth2 ? OAuthUser : Account;
        var answer = new Dictionary<string, object?>
        {
            ["access_token"] = accessToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = 300,
        };
        if (!oauth2)
        {
            answer["id_token"] = IdToken(grant.Nonce);
        }

        Issued.Add(accessToken);
        if (answer.GetValueOrDefault("id_token") is string issuedIdToken)
        {
            Issued.Add(issuedIdToken);
            // The signature alone also must not show up.
            Issued.Add(issuedIdToken.Split('.')[^1]);
        }

        EditTokenAnswer?.Invoke(answer);

        if (oauth2 && OAuthAnswersWithFormText)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"access_token={accessToken}&scope=&token_type=bearer") };
        }

        return Json(HttpStatusCode.OK, answer);
    }

    private HttpResponseMessage UserInfo(HttpRequestMessage request, Dictionary<string, object?> account)
    {
        if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: { } token } || !_accessTokens.ContainsKey(token))
        {
            return Json(HttpStatusCode.Unauthorized, new Dictionary<string, object?> { ["error"] = "invalid_token" });
        }

        if (UserInfoBody != null)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(UserInfoBody(account), Encoding.UTF8, "application/json") };
        }

        return Json(HttpStatusCode.OK, account);
    }

    /// <summary>
    /// Makes an ID token by hand, so a test can make it wrong in any way.
    /// </summary>
    public string IdToken(string? nonce)
    {
        var now = DateTimeOffset.UtcNow;
        var header = new Dictionary<string, object?> { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = KeyId };
        var claims = new Dictionary<string, object?>(Account)
        {
            ["iss"] = Issuer,
            ["aud"] = ClientId,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
        };
        if (nonce != null) claims["nonce"] = nonce;
        EditHeader?.Invoke(header);
        EditClaims?.Invoke(claims);

        var token = Sign(header, claims);
        return EditIdToken?.Invoke(token) ?? token;
    }

    public string Sign(Dictionary<string, object?> header, Dictionary<string, object?> claims, RSA? key = null)
    {
        var signed = $"{Encode(header)}.{Encode(claims)}";
        var signature = (header["alg"] as string) switch
        {
            "none" => "",
            // The attack uses the public key as a shared secret. With a
            // shared key in the key set, that key signs.
            "HS256" => Base64Url.EncodeToString(HMACSHA256.HashData(
                SharedKey != null && (header.GetValueOrDefault("kid") as string) == SharedKeyId ? SharedKey : PublicKeyBytes(),
                Encoding.ASCII.GetBytes(signed))),
            _ => Base64Url.EncodeToString((key ?? _key).SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)),
        };
        return $"{signed}.{signature}";
    }

    public byte[] PublicKeyBytes() => Encoding.ASCII.GetBytes(_key.ExportSubjectPublicKeyInfoPem());

    private static string Encode(Dictionary<string, object?> value) =>
        Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));

    private static HttpResponseMessage Refuse(string error) =>
        Json(HttpStatusCode.BadRequest, new Dictionary<string, object?> { ["error"] = error, ["error_description"] = "The fake provider refused the request." });

    public static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}

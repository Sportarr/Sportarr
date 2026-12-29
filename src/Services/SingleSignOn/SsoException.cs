namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// A sign-in step that failed. The code goes to the login page. The message
/// is one sentence for the person who sets single sign-on up. Neither holds
/// a secret, a code or a token.
/// </summary>
public sealed class SsoException : Exception
{
    public const string ProviderUnreachable = "provider_unreachable";
    public const string ProviderRefused = "provider_refused";
    public const string ProviderAnswer = "provider_answer";
    public const string Canceled = "canceled";
    public const string NotAllowed = "not_allowed";
    public const string Expired = "expired";
    public const string NotConfigured = "not_configured";
    public const string Busy = "busy";

    public string Code { get; }

    public SsoException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

/// <summary>
/// The account that the provider signed in.
/// </summary>
public sealed record SsoIdentity(string Subject, string Label);

using Microsoft.AspNetCore.Http;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services.SingleSignOn;

public sealed record SsoStartRequest(string? TestId, string? ReturnUrl, bool HasCanonicalMark, string Scheme, HostString Host, string QueryString);

public abstract record SsoStartOutcome
{
    public sealed record NotFound : SsoStartOutcome;

    /// <summary>The browser is on another address than the app address. Send it there once.</summary>
    public sealed record ToAppAddress(string Url) : SsoStartOutcome;

    public sealed record ToProvider(string Url, string Binding, bool Secure, string CookiePath) : SsoStartOutcome;

    public sealed record Failed(string LoginUrl) : SsoStartOutcome;

    public sealed record TestFailed(string Reason) : SsoStartOutcome;
}

public sealed record SsoCallbackRequest(string? State, string? Code, string? Error, string? IssuerParameter,
    string? Binding, string IpAddress, string UserAgent);

public abstract record SsoCallbackOutcome
{
    public sealed record SignedIn(string SessionId, string ReturnPath) : SsoCallbackOutcome;

    public sealed record TestPassed : SsoCallbackOutcome;

    public sealed record TestFailed(string Reason) : SsoCallbackOutcome;

    /// <summary>A null address means the login page of the address that the browser is on.</summary>
    public sealed record Failed(string Code, string? LoginUrl) : SsoCallbackOutcome;
}

/// <summary>
/// Runs a single sign-on in two steps. The start sends the browser to the
/// provider. The return ends in a session or in a refusal. A test sign-in
/// from the settings page takes the same two steps.
/// </summary>
public sealed class SingleSignOnService
{
    public const string MethodName = "sso";
    public const string CanonicalMark = "canonical";
    public const string BindingCookiePath = "/api/auth/sso";

    private readonly ConfigService _config;
    private readonly SsoPendingStore _pending;
    private readonly SsoProviderClient _provider;
    private readonly SessionService _sessions;
    private readonly ILogger<SingleSignOnService> _logger;

    public SingleSignOnService(ConfigService config, SsoPendingStore pending, SsoProviderClient provider,
        SessionService sessions, ILogger<SingleSignOnService> logger)
    {
        _config = config;
        _pending = pending;
        _provider = provider;
        _sessions = sessions;
        _logger = logger;
    }

    /// <summary>
    /// True for the method name of single sign-on, in any letter case. The
    /// gate reads the name the same way, so the two never disagree.
    /// </summary>
    public static bool IsMethod(string? method) =>
        string.Equals(method, MethodName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps the values of the settings page for one test sign-in. Returns
    /// the test, or one sentence that says why the values are not good.
    /// </summary>
    public async Task<(SsoTest? Test, string? Error)> PrepareTestAsync(SsoSettingsBlock? block, string? certificateValidation,
        bool freshSignIn, string urlBase, string maskedSecret, CancellationToken cancellationToken)
    {
        var config = await _config.GetConfigAsync();
        var settings = SsoProviderSettings.FromBlock(block, config, certificateValidation, maskedSecret);

        var error = await SsoSettingsRules.CheckAsync(settings, urlBase, null, cancellationToken);
        if (error != null)
        {
            return (null, error);
        }

        var test = _pending.PrepareTest(settings, freshSignIn);
        return test == null
            ? (null, "Too many sign-ins are in progress. Try again in a few minutes.")
            : (test, null);
    }

    public async Task<SsoStartOutcome> StartAsync(SsoStartRequest request, CancellationToken cancellationToken)
    {
        var isTest = !string.IsNullOrEmpty(request.TestId);
        SsoProviderSettings settings;
        if (isTest)
        {
            var prepared = _pending.PeekPreparedTest(request.TestId);
            if (prepared == null)
            {
                return new SsoStartOutcome.NotFound();
            }

            settings = prepared.Settings;
        }
        else
        {
            var config = await _config.GetConfigAsync();
            if (!IsMethod(config.AuthenticationMethod))
            {
                return new SsoStartOutcome.NotFound();
            }

            settings = SsoProviderSettings.FromConfig(config);

            // The file can be edited by hand. Values that do not pass the
            // rules of the settings page start no sign-in.
            var error = await SsoSettingsRules.CheckAsync(settings, AppBasePath(settings), null, cancellationToken);
            if (error != null)
            {
                // A name that cannot be looked up now says nothing about the values.
                var lookupFailed = SsoSettingsRules.IsLookupFailure(error);
                _logger.LogWarning("[SSO] The sign-in could not start: {Reason}", error);
                return new SsoStartOutcome.Failed(
                    $"/login?error={(lookupFailed ? SsoException.ProviderUnreachable : SsoException.NotConfigured)}");
            }
        }

        // The cookie of this step must be set on the address that the
        // provider sends the browser back to. Send the browser there first,
        // one time. A request with the mark is never sent on again, because
        // a proxy that passes another host name would make a loop.
        if (!request.HasCanonicalMark && !IsAppAddress(settings.AppUrl, request.Scheme, request.Host))
        {
            var query = string.IsNullOrEmpty(request.QueryString) ? "?" : request.QueryString + "&";
            return new SsoStartOutcome.ToAppAddress($"{settings.AppUrl}{SsoProviderSettings.StartPath}{query}{CanonicalMark}=1");
        }

        string? testId = null;
        var freshSignIn = false;
        if (isTest)
        {
            var started = _pending.StartTest(request.TestId);
            if (started == null)
            {
                return new SsoStartOutcome.NotFound();
            }

            testId = started.Id;
            freshSignIn = started.FreshSignIn;
        }

        var state = SsoTokens.Random();
        var nonce = SsoTokens.Random();
        var verifier = SsoTokens.Random();
        var binding = SsoTokens.Random();

        try
        {
            var authorizeUrl = await _provider.BuildAuthorizeUrlAsync(settings, state, nonce, verifier, freshSignIn,
                freshConfiguration: isTest, cancellationToken);

            var flow = new SsoPendingFlow
            {
                State = state,
                Settings = settings,
                Nonce = nonce,
                Verifier = verifier,
                BindingHash = SsoTokens.Hash(binding),
                ReturnPath = SsoReturnPath.Normalize(request.ReturnUrl, AppBasePath(settings)),
                TestId = testId,
            };
            _pending.AddFlow(flow);

            _logger.LogDebug("[SSO] A {Kind} goes to the provider at {Provider}", isTest ? "test sign-in" : "sign-in",
                SecretRedactor.UrlOrigin(authorizeUrl));
            return new SsoStartOutcome.ToProvider(authorizeUrl, binding,
                Secure: settings.AppUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
                CookiePath: AppBasePath(settings) + BindingCookiePath);
        }
        catch (SsoException ex)
        {
            _logger.LogWarning("[SSO] The {Kind} could not start: {Reason}", isTest ? "test sign-in" : "sign-in", ex.Message);
            if (testId != null)
            {
                _pending.FailTest(testId, ex.Message);
                return new SsoStartOutcome.TestFailed(ex.Message);
            }

            return new SsoStartOutcome.Failed(LoginUrl(settings, ex.Code));
        }
    }

    public async Task<SsoCallbackOutcome> CallbackAsync(SsoCallbackRequest request, CancellationToken cancellationToken)
    {
        // The state names the sign-in, and the cookie shows that this
        // browser started it. The answer does not say which one was wrong.
        var flow = _pending.TakeFlow(request.State);
        if (flow == null ||
            string.IsNullOrEmpty(request.Binding) ||
            !SsoTokens.SameText(SsoTokens.Hash(request.Binding), flow.BindingHash))
        {
            _logger.LogWarning("[SSO] A sign-in answer came with no pending sign-in for this browser");
            return new SsoCallbackOutcome.Failed(SsoException.Expired, null);
        }

        try
        {
            if (!string.IsNullOrEmpty(request.Error))
            {
                throw request.Error == "access_denied"
                    ? new SsoException(SsoException.Canceled, "Sign-in was canceled at the provider.")
                    : new SsoException(SsoException.ProviderRefused,
                        $"The provider answered with an error ({SsoProviderClient.CleanCode(request.Error) ?? "no code"}).");
            }

            if (string.IsNullOrEmpty(request.Code))
            {
                throw new SsoException(SsoException.ProviderAnswer, "The sign-in answer holds no code.");
            }

            var identity = await _provider.RedeemAsync(flow.Settings, request.Code, flow.Verifier, flow.Nonce,
                request.IssuerParameter, freshConfiguration: flow.TestId != null, cancellationToken);

            if (flow.TestId != null)
            {
                _pending.PassTest(flow.TestId, identity.Subject, identity.Label);
                _logger.LogInformation("[SSO] The test sign-in passed for {Label}", identity.Label);
                return new SsoCallbackOutcome.TestPassed();
            }

            var refusal = await WhyNotAsync(flow, identity);
            if (refusal != null)
            {
                throw refusal;
            }

            var sessionId = await _sessions.CreateSessionForMethodAsync(SecondWayIn.Sso, identity.Label, request.IpAddress, request.UserAgent, rememberMe: false);
            if (sessionId == null)
            {
                // The file config.xml has single sign-on, and the gate does
                // not work with it yet. A save failed half way, and it was
                // not sent again.
                throw new SsoException(SsoException.NotConfigured,
                    "Sportarr does not use the single sign-on settings yet. Save the settings again, or restart Sportarr.");
            }

            // Ask again now the session exists. A save that takes the
            // account off the list ends every session, but this session
            // did not exist when that save ran.
            refusal = await WhyNotAsync(flow, identity);
            if (refusal != null)
            {
                await _sessions.DeleteSessionAsync(sessionId);
                throw refusal;
            }

            _logger.LogInformation("[SSO] {Label} signed in from {IP}", identity.Label, request.IpAddress);
            return new SsoCallbackOutcome.SignedIn(sessionId, flow.ReturnPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // An error that this code did not expect also ends in a refusal.
            // Its text is not shown, because it was not written for a reader.
            var known = ex as SsoException;
            var reason = known?.Message ?? "The sign-in failed with an error in Sportarr. The log has the details.";
            if (known != null)
            {
                _logger.LogWarning("[SSO] A {Kind} was refused: {Reason}", flow.TestId != null ? "test sign-in" : "sign-in", reason);
            }
            else
            {
                _logger.LogError("[SSO] A sign-in failed with {Error}: {Message}", ex.GetType().Name, SecretRedactor.Message(ex.Message));
            }

            if (flow.TestId != null)
            {
                _pending.FailTest(flow.TestId, reason);
                return new SsoCallbackOutcome.TestFailed(reason);
            }

            return new SsoCallbackOutcome.Failed(known?.Code ?? SsoException.ProviderAnswer, LoginUrl(flow.Settings, known?.Code ?? SsoException.ProviderAnswer));
        }
    }

    /// <summary>
    /// Returns null when the account may sign in. Single sign-on must still
    /// be on with the values that this sign-in started with, and the account
    /// must be on the list.
    /// </summary>
    private async Task<SsoException?> WhyNotAsync(SsoPendingFlow flow, SsoIdentity identity)
    {
        var config = await _config.GetConfigAsync();
        if (!IsMethod(config.AuthenticationMethod) ||
            SsoProviderSettings.FromConfig(config).Fingerprint() != flow.Settings.Fingerprint())
        {
            return new SsoException(SsoException.Expired, "The sign-in settings changed while this sign-in was on its way.");
        }

        return IsListed(config.SsoAccounts, flow.Settings.ProviderKey, identity.Subject)
            ? null
            : new SsoException(SsoException.NotAllowed, $"{identity.Label} is not on the list of accounts that may sign in.");
    }

    public static bool IsListed(IEnumerable<SsoAccount>? accounts, string providerKey, string subject) =>
        accounts != null && accounts.Any(account =>
            string.Equals(account.ProviderKey, providerKey, StringComparison.Ordinal) &&
            string.Equals(account.Subject, subject, StringComparison.Ordinal));

    /// <summary>
    /// The URL base as the path of the app address. Empty when there is none.
    /// </summary>
    public static string AppBasePath(SsoProviderSettings settings) =>
        Uri.TryCreate(settings.AppUrl, UriKind.Absolute, out var uri)
            ? SsoSettingsRules.NormalizeUrlBase(uri.AbsolutePath)
            : "";

    private static string LoginUrl(SsoProviderSettings settings, string code) =>
        $"{settings.AppUrl}/login?error={Uri.EscapeDataString(code)}";

    /// <summary>
    /// True when the request came in on the scheme, host and port of the app address.
    /// </summary>
    internal static bool IsAppAddress(string appUrl, string scheme, HostString host)
    {
        if (!Uri.TryCreate(appUrl, UriKind.Absolute, out var app) || !host.HasValue)
        {
            return false;
        }

        var port = host.Port ?? (string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        return string.Equals(app.Scheme, scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(app.Host.Trim('[', ']'), host.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) &&
               app.Port == port;
    }
}

using Sportarr.Api.Models;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// What a settings save does to single sign-on, after it passed the rules.
/// </summary>
public sealed record SsoSaveDecision(SsoProviderSettings Settings, string ProviderName, bool AllowPassword,
    List<SsoAccount> Accounts, bool EndSessions)
{
    public void ApplyTo(Config config)
    {
        config.SsoProviderType = Settings.ProviderType;
        config.SsoProviderName = ProviderName;
        config.SsoIssuer = Settings.Issuer;
        config.SsoAuthorizeUrl = Settings.AuthorizeUrl;
        config.SsoTokenUrl = Settings.TokenUrl;
        config.SsoUserInfoUrl = Settings.UserInfoUrl;
        config.SsoIdField = Settings.IdField;
        config.SsoScopes = Settings.Scopes;
        config.SsoClientId = Settings.ClientId;
        config.SsoClientSecret = Settings.ClientSecret;
        config.SsoAppUrl = Settings.AppUrl;
        config.SsoAllowPassword = AllowPassword;
        config.SsoAccounts = Accounts;
    }
}

/// <summary>
/// The rules for a settings save that has single sign-on on after it.
///
/// A wrong value here locks the person out, so a change is saved only after
/// a test sign-in with the same values has passed. An account gets on the
/// list only through such a test, so nobody can type an account in.
/// </summary>
public static class SsoSettingsSave
{
    private static readonly string[] Methods = ["none", "forms", "basic", "external", SingleSignOnService.MethodName];

    /// <summary>
    /// The longest username and password that can sign in. The login takes
    /// a username of 128 and a password of 256 characters
    /// (LoginRequestValidator), and the session row holds 100 characters of
    /// the username on PostgreSQL. A longer value is no way in.
    /// </summary>
    public const int MaxUsernameLength = 100;
    public const int MinPasswordLength = 6;
    public const int MaxPasswordLength = 256;

    private const string EnterCredentials = "Enter a username and a password, or turn off \"Also allow the username and password\".";

    /// <summary>
    /// Returns an error sentence, or the decision. The decision is null
    /// when single sign-on is not the method after the save.
    /// </summary>
    /// <remarks>
    /// A save with no security block changes no value of single sign-on,
    /// but its host block can still move the address. So the rules run for
    /// every save.
    /// </remarks>
    public static (SsoSaveDecision? Decision, string? Error) Check(Config stored, SecuritySettings? incoming,
        HostSettings? host, string maskedSecret, SsoPendingStore? pending, SsoRunningAddress? running = null)
    {
        // The gate reads the name in any letter case and takes no space
        // off, so this code reads it the same way.
        var storedMethod = (stored.AuthenticationMethod ?? "").ToLowerInvariant();
        var method = (incoming?.AuthenticationMethod ?? stored.AuthenticationMethod ?? "").ToLowerInvariant();

        // A method name that the code does not know would be half a method.
        // A stored value stays as it is, so an old file does not block the
        // save of another settings page.
        if (method != storedMethod && !Methods.Contains(method))
        {
            return (null, "The authentication method is not one that Sportarr knows.");
        }

        if (method != SingleSignOnService.MethodName)
        {
            return (null, null);
        }

        var wasOn = storedMethod == SingleSignOnService.MethodName;
        var block = incoming?.Sso;
        var before = SsoProviderSettings.FromConfig(stored);
        var after = SsoProviderSettings.FromBlock(block, stored, incoming?.CertificateValidation, maskedSecret);
        var providerName = (block?.ProviderName ?? stored.SsoProviderName ?? "").Trim();
        var allowPassword = block?.AllowPassword ?? DefaultAllowPassword(stored);

        // A value that changes must be one that a sign-in can use and that
        // config.xml can hold. The test sign-in proves only the values that
        // the provider type uses. A stored value stays as it is, so an old
        // file does not block the save of another settings page.
        if (!wasOn || providerName != (stored.SsoProviderName ?? "").Trim())
        {
            var nameError = SsoSettingsRules.CheckProviderName(providerName);
            if (nameError != null)
            {
                return (null, nameError);
            }
        }

        if (!wasOn || after != before)
        {
            var valueError = SsoSettingsRules.CheckStorable(after);
            if (valueError != null)
            {
                return (null, valueError);
            }
        }

        // The passed test proves the values only when it ran with the same values.
        var test = pending?.PassedTest(block?.TestId);
        var testFits = test != null && test.Settings.Fingerprint() == after.Fingerprint();

        // The accounts of another provider mean nothing for this one.
        var kept = stored.SsoAccounts.Where(account => account.ProviderKey == after.ProviderKey).ToList();
        var accounts = new List<SsoAccount>();
        var unproven = false;
        foreach (var asked in block?.Accounts ?? kept)
        {
            if (SingleSignOnService.IsListed(accounts, asked.ProviderKey, asked.Subject))
            {
                continue;
            }

            var known = kept.FirstOrDefault(account => account.ProviderKey == asked.ProviderKey && account.Subject == asked.Subject);
            if (known != null)
            {
                accounts.Add(known);
            }
            else if (testFits && asked.ProviderKey == after.ProviderKey && asked.Subject == test!.Subject)
            {
                // The subject and the label come from the test, not from the request.
                accounts.Add(new SsoAccount { ProviderKey = after.ProviderKey, Subject = test.Subject!, Label = test.Label ?? test.Subject! });
            }
            else
            {
                unproven = true;
            }
        }

        var valuesChanged = !wasOn || after.Fingerprint() != before.Fingerprint();
        // An account of another provider that a hand-made file still holds
        // is not on the list. It does not count as a change when it goes.
        var accountRemoved = kept.Any(account => !SingleSignOnService.IsListed(accounts, account.ProviderKey, account.Subject));
        var accountsChanged = accountRemoved || accounts.Count != kept.Count || unproven;
        var passwordWasOff = wasOn && !stored.SsoAllowPassword;
        var passwordGoesOff = !allowPassword && !passwordWasOff;

        if (valuesChanged || accountsChanged || passwordGoesOff)
        {
            if (!testFits)
            {
                return (null, test == null
                    ? "Use Sign in to test first. A change of the single sign-on settings is saved only after a test sign-in with these values has passed in the last 10 minutes."
                    : "The values changed after the test sign-in. Use Sign in to test again, then save.");
            }

            if (unproven)
            {
                return (null, "An account gets on the list only by a test sign-in. Use Sign in to test, then save.");
            }

            if (!SingleSignOnService.IsListed(accounts, after.ProviderKey, test!.Subject!))
            {
                return (null, "The account of the test sign-in must be on the list. Without it, nobody could sign in after this save.");
            }
        }

        // The save writes the username of the request, also an empty one,
        // and also while the password is off. It stores a new password
        // only when the request has a username too.
        var usernameAfter = incoming?.Username ?? stored.Username ?? "";
        var newPassword = !string.IsNullOrWhiteSpace(incoming?.Username) && !string.IsNullOrWhiteSpace(incoming?.Password)
            ? incoming!.Password
            : null;

        if (!SsoSettingsRules.IsStorableText(usernameAfter))
        {
            return (null, "Username must be plain text.");
        }

        // A new password has the lengths that the other methods ask for and
        // that the login takes. Forms and Basic ask for 6 characters at
        // least, and the login takes 256 at most. The rule holds also
        // while the password is off, so no save stores a password that
        // breaks it.
        if (newPassword is { Length: < MinPasswordLength })
        {
            return (null, $"Password must be at least {MinPasswordLength} characters.");
        }

        if (newPassword is { Length: > MaxPasswordLength })
        {
            return (null, $"Password must be at most {MaxPasswordLength} characters.");
        }

        if (allowPassword)
        {
            // A password from before does not carry over. The save sees
            // only its hash. It cannot know that the login takes that
            // password, because the Basic method takes a longer one than
            // the login does. It cannot know either that the person still
            // has it. Other rules lean on this way in, such as a new URL
            // base. So the stored password counts only when it is the
            // second way in already, and a save that starts this way in
            // must name the username and the password.
            var inUse = PasswordInUse(stored);
            if (string.IsNullOrWhiteSpace(usernameAfter) || (!inUse && newPassword == null))
            {
                var storedFromBefore = !inUse && !string.IsNullOrWhiteSpace(stored.PasswordHash);
                return (null, storedFromBefore
                    ? EnterCredentials + " A password that was set before does not carry over."
                    : EnterCredentials);
            }

            if (usernameAfter.Length > MaxUsernameLength)
            {
                return (null, $"Username must be at most {MaxUsernameLength} characters.");
            }
        }
        else
        {
            // The URL base and the port take effect at the next restart. No
            // test sign-in can prove an address that does not exist yet, so
            // the password must stay a way in until Sportarr runs on it.
            var urlBaseAfter = SsoSettingsRules.NormalizeUrlBase(host?.UrlBase ?? stored.UrlBase);
            var portAfter = host?.Port ?? stored.Port;
            var changesNow = urlBaseAfter != SsoSettingsRules.NormalizeUrlBase(stored.UrlBase) || portAfter != stored.Port;
            var differsFromThisRun = running is { Port: { } runningPort, UrlBase: { } runningUrlBase }
                ? urlBaseAfter != runningUrlBase || portAfter != runningPort
                : changesNow;

            if (differsFromThisRun && changesNow)
            {
                return (null, "With single sign-on on, the URL base and the port can change only while the username and password are allowed. Turn that on first.");
            }

            if (differsFromThisRun && passwordGoesOff)
            {
                return (null, "The URL base or the port changes at the next restart. Keep the username and password allowed until Sportarr has restarted.");
            }
        }

        var providerChanged = wasOn && ProviderIdentity(after) != ProviderIdentity(before);

        return (new SsoSaveDecision(after, providerName, allowPassword, accounts,
            EndSessions: providerChanged || (wasOn && accountRemoved) || passwordGoesOff), null);
    }

    /// <summary>
    /// The value of "Also allow the username and password" when a request
    /// does not say. While single sign-on is on, it is the stored choice.
    /// Before that, it is on when a password is stored. The save then asks
    /// for the username and the password, so the change to single sign-on
    /// does not take that way in away without a word.
    /// </summary>
    public static bool DefaultAllowPassword(Config stored) =>
        SingleSignOnService.IsMethod(stored.AuthenticationMethod) ? stored.SsoAllowPassword : HasPassword(stored);

    public static bool HasPassword(Config stored) =>
        !string.IsNullOrWhiteSpace(stored.Username) && !string.IsNullOrWhiteSpace(stored.PasswordHash);

    /// <summary>
    /// True when the username and password are the second way in now. A
    /// save that had single sign-on after it named both, so the stored
    /// password passed the rules of that save.
    /// </summary>
    public static bool PasswordInUse(Config stored) =>
        SingleSignOnService.IsMethod(stored.AuthenticationMethod) && stored.SsoAllowPassword && HasPassword(stored);

    /// <summary>
    /// True when the settings have single sign-on on and the password off.
    /// </summary>
    public static bool IsPasswordOff(SecuritySettings? settings) =>
        settings != null && SingleSignOnService.IsMethod(settings.AuthenticationMethod) && !settings.SsoAllowPassword;

    /// <summary>
    /// The values that say which provider signs people in. The client id,
    /// the secret and the app address are not part of it.
    /// </summary>
    internal static string ProviderIdentity(SsoProviderSettings settings) => settings.IsOidc
        ? $"oidc\n{settings.Issuer}"
        : $"oauth2\n{settings.AuthorizeUrl}\n{settings.TokenUrl}\n{settings.UserInfoUrl}\n{settings.IdField}";
}

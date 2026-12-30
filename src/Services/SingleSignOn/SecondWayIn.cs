using Sportarr.Api.Models;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// The local username and password beside a delegated method. Single
/// sign-on and LDAP are the two delegated methods, and the rules of the
/// second way in are one implementation here for both.
/// </summary>
public static class SecondWayIn
{
    public const string Sso = "sso";
    public const string Ldap = "ldap";

    /// <summary>
    /// The longest username and password that can sign in. The login takes
    /// a username of 128 and a password of 256 characters
    /// (LoginRequestValidator), and the session row holds 100 characters of
    /// the username on PostgreSQL. A longer value is no way in.
    /// </summary>
    public const int MaxUsernameLength = 100;
    public const int MinPasswordLength = 6;
    public const int MaxPasswordLength = 256;

    /// <summary>
    /// True for the method name of LDAP, in any letter case. The gate reads
    /// the name the same way, so the two never disagree.
    /// </summary>
    public static bool IsLdap(string? method) =>
        string.Equals(method, Ldap, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for the two methods that sign people in through another system
    /// and can hold the local username and password beside them.
    /// </summary>
    public static bool IsDelegated(string? method) =>
        IsLdap(method) || SingleSignOnService.IsMethod(method);

    /// <summary>
    /// The flag of the second way in for the stored method. It is the flag
    /// of single sign-on while that is the method, the flag of LDAP while
    /// that is the method, and false for any other method.
    /// </summary>
    public static bool AllowFlag(Config stored)
    {
        if (SingleSignOnService.IsMethod(stored.AuthenticationMethod)) return stored.SsoAllowPassword;
        if (IsLdap(stored.AuthenticationMethod)) return stored.LdapAllowPassword;
        return false;
    }

    /// <summary>
    /// The flag of the second way in for the gate's copy, read the same way
    /// as for config.xml.
    /// </summary>
    public static bool AllowFlag(SecuritySettings copy)
    {
        if (SingleSignOnService.IsMethod(copy.AuthenticationMethod)) return copy.SsoAllowPassword;
        if (IsLdap(copy.AuthenticationMethod)) return copy.LdapAllowPassword;
        return false;
    }

    public static bool HasPassword(Config stored) =>
        !string.IsNullOrWhiteSpace(stored.Username) && !string.IsNullOrWhiteSpace(stored.PasswordHash);

    /// <summary>
    /// The value of "Also allow the username and password" when a request
    /// does not say. While a delegated method is on, it is the stored
    /// choice. Before that, it is on when a password is stored. The save
    /// then asks for the username and the password, so the change to the
    /// delegated method does not take that way in away without a word.
    /// </summary>
    public static bool DefaultAllowPassword(Config stored) =>
        IsDelegated(stored.AuthenticationMethod) ? AllowFlag(stored) : HasPassword(stored);

    /// <summary>
    /// True when the username and password are the second way in now. A
    /// save that had a delegated method after it named both, so the stored
    /// password passed the rules of that save. A change from one delegated
    /// method to the other keeps the password in use, because it passed the
    /// same rules.
    /// </summary>
    public static bool PasswordInUse(Config stored) =>
        IsDelegated(stored.AuthenticationMethod) && AllowFlag(stored) && HasPassword(stored);

    /// <summary>
    /// True when the settings have a delegated method on and the password
    /// off.
    /// </summary>
    public static bool IsPasswordOff(SecuritySettings? settings) =>
        settings != null && IsDelegated(settings.AuthenticationMethod) && !AllowFlag(settings);

    /// <summary>
    /// The rules of the username and the password of a save. The save
    /// writes the username of the request, also an empty one, and also
    /// while the password is off. It stores a new password only when the
    /// request has a username too. The box name is the text of the
    /// checkbox of the method in use, which the sentence quotes.
    /// Returns the sentence or null.
    /// </summary>
    public static string? CheckCredentials(Config stored, SecuritySettings? incoming, bool allowPassword, string boxName)
    {
        var usernameAfter = incoming?.Username ?? stored.Username ?? "";
        var newPassword = !string.IsNullOrWhiteSpace(incoming?.Username) && !string.IsNullOrWhiteSpace(incoming?.Password)
            ? incoming!.Password
            : null;

        if (!SsoSettingsRules.IsStorableText(usernameAfter))
        {
            return "Username must be plain text.";
        }

        // A new password has the lengths that the other methods ask for and
        // that the login takes. Forms and Basic ask for 6 characters at
        // least, and the login takes 256 at most. The rule holds also
        // while the password is off, so no save stores a password that
        // breaks it.
        if (newPassword is { Length: < MinPasswordLength })
        {
            return $"Password must be at least {MinPasswordLength} characters.";
        }

        if (newPassword is { Length: > MaxPasswordLength })
        {
            return $"Password must be at most {MaxPasswordLength} characters.";
        }

        if (allowPassword)
        {
            // A password from before does not carry over. The save sees
            // only its hash. It cannot know that the login takes that
            // password, because the Basic method takes a longer one than
            // the login does. It cannot know either that the person still
            // has it. Other rules lean on this way in. So the stored
            // password counts only when it is the second way in already,
            // and a save that starts this way in must name the username
            // and the password.
            var inUse = PasswordInUse(stored);
            if (string.IsNullOrWhiteSpace(usernameAfter) || (!inUse && newPassword == null))
            {
                var storedFromBefore = !inUse && !string.IsNullOrWhiteSpace(stored.PasswordHash);
                return storedFromBefore
                    ? EnterCredentials(boxName) + " A password that was set before does not carry over."
                    : EnterCredentials(boxName);
            }

            if (usernameAfter.Length > MaxUsernameLength)
            {
                return $"Username must be at most {MaxUsernameLength} characters.";
            }
        }

        return null;
    }

    private static string EnterCredentials(string boxName) =>
        $"Enter a username and a password, or turn off \"{boxName}\".";
}
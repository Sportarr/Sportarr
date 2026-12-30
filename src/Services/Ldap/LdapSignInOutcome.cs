namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// The answer of a sign-in or of a test sign-in.
/// </summary>
public abstract record LdapSignInOutcome
{
    // The reasons of a refusal. Only the test route of the settings page
    // turns a reason into a sentence. The login page answers every refusal
    // the same way and never sends the reason.
    public const string EmptyPassword = "empty_password";
    public const string NotFound = "not_found";
    public const string Ambiguous = "ambiguous";
    public const string NoId = "no_id";
    public const string NotListed = "not_listed";
    public const string WrongPassword = "wrong_password";

    /// <summary>The directory key, the ID value, the label of the typed
    /// username, made plain, and the fingerprint of the LDAP settings the
    /// sign-in ran with. A sign-in that began under the settings from
    /// before gets no session.</summary>
    public sealed record SignedIn(string DirectoryKey, string Id, string Label, string Fingerprint) : LdapSignInOutcome;

    /// <summary>Wrong name, wrong password, or not on the list. The reason
    /// says which step refused.</summary>
    public sealed record Refused(string Why) : LdapSignInOutcome;

    /// <summary>The directory did not answer. One sentence for the login page.</summary>
    public sealed record DirectoryFailed(string Message) : LdapSignInOutcome;
}
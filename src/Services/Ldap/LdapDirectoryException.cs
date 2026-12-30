using Novell.Directory.Ldap;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// A directory step that failed. The code says which step. The message is
/// one sentence for the person who sets LDAP up. Neither holds a password.
/// </summary>
public sealed class LdapDirectoryException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public const string Unreachable = "unreachable";
    public const string Tls = "tls";
    public const string SearchAccount = "search_account";
    public const string Search = "search";
    public const string Other = "other";

    public string Code { get; } = code;

    /// <summary>
    /// The cause of the failure for the log line. It is the type name of
    /// the inner exception, and for an LdapException also its numeric
    /// result code, as "LdapException 53". The message of the inner
    /// exception never goes in, because it can hold text of the server.
    /// Null when the exception has no inner one.
    /// </summary>
    public string? Detail => Describe(InnerException);

    private static string? Describe(Exception? cause) => cause switch
    {
        null => null,
        LdapException ldap => $"{ldap.GetType().Name} {ldap.ResultCode}",
        _ => cause.GetType().Name,
    };
}
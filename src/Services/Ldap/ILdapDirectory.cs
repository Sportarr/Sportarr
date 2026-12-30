namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// The only code that talks to a directory server. The tests replace it.
/// </summary>
public interface ILdapDirectory
{
    /// <summary>
    /// Binds with the search account (or anonymously when BindDn is empty),
    /// then searches. Throws LdapDirectoryException when the server cannot
    /// be reached or refuses the search account.
    /// </summary>
    Task<LdapLookup> FindAsync(LdapSettings settings, string username, CancellationToken ct);

    /// <summary>
    /// True when the server takes the DN and the password. False for invalid
    /// credentials. Throws LdapDirectoryException for every other failure.
    /// </summary>
    Task<bool> BindAsync(LdapSettings settings, string dn, string password, CancellationToken ct);
}
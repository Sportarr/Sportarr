namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// What the directory search found for one username.
/// </summary>
public abstract record LdapLookup
{
    /// <summary>Exactly one entry. Its DN is the only name the bind may use.</summary>
    public sealed record Found(string Dn, string Id) : LdapLookup;

    /// <summary>No entry holds the username.</summary>
    public sealed record NotFound : LdapLookup;

    /// <summary>Two or more entries hold the username. The sign-in is refused.</summary>
    public sealed record Ambiguous : LdapLookup;

    /// <summary>The entry has no value of the ID attribute.</summary>
    public sealed record NoId(string Dn) : LdapLookup;
}
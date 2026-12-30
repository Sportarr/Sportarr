using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// One call the sign-in service made to the directory. For a search the DN
/// slot holds the username that was searched for.
/// </summary>
internal sealed record LdapDirectoryCall(string Method, string Dn, string Password);

/// <summary>
/// The made-up directory of the tests. It records every call, so a test can
/// see which method ran, with which DN and which password.
/// </summary>
internal sealed class FakeLdapDirectory : ILdapDirectory
{
    public List<LdapDirectoryCall> Calls { get; } = [];

    /// <summary>What FindAsync answers. Null gives NotFound.</summary>
    public Func<LdapSettings, string, CancellationToken, Task<LdapLookup>>? Find { get; set; }

    /// <summary>What BindAsync answers. Null gives true.</summary>
    public Func<LdapSettings, string, string, CancellationToken, Task<bool>>? Bind { get; set; }

    public List<LdapDirectoryCall> Binds => Calls.Where(call => call.Method == "Bind").ToList();

    public Task<LdapLookup> FindAsync(LdapSettings settings, string username, CancellationToken ct)
    {
        Calls.Add(new LdapDirectoryCall("Find", username, ""));
        return Find?.Invoke(settings, username, ct) ?? Task.FromResult<LdapLookup>(new LdapLookup.NotFound());
    }

    public Task<bool> BindAsync(LdapSettings settings, string dn, string password, CancellationToken ct)
    {
        Calls.Add(new LdapDirectoryCall("Bind", dn, password));
        return Bind?.Invoke(settings, dn, password, ct) ?? Task.FromResult(true);
    }
}
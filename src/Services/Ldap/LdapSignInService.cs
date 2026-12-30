using Sportarr.Api.Models;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// The sign-in of the login page and the test of the settings page. Both
/// search for the account, then bind with the typed password.
/// </summary>
public sealed class LdapSignInService
{
    private readonly ConfigService _config;
    private readonly ILdapDirectory _directory;
    private readonly ILogger<LdapSignInService> _logger;

    public LdapSignInService(ConfigService config, ILdapDirectory directory, ILogger<LdapSignInService> logger)
    {
        _config = config;
        _directory = directory;
        _logger = logger;
    }

    /// <summary>
    /// The sign-in of the login page. The order is the rule:
    /// 1. An empty or white-space-only password is refused. No contact with
    ///    the directory.
    /// 2. FindAsync. NotFound, Ambiguous and NoId are refused.
    /// 3. The account must be on the list (config.LdapAccounts, ProviderKey
    ///    and Subject). If not, refused, and BindAsync is NOT called, so the
    ///    typed password never reaches the directory.
    /// 4. BindAsync with the DN of the lookup and the typed password. False
    ///    is refused.
    /// </summary>
    public async Task<LdapSignInOutcome> SignInAsync(string username, string password, CancellationToken ct)
    {
        var config = await _config.GetConfigAsync();
        var settings = LdapSettings.FromConfig(config);
        // The list of a Config made in code can be null. That reads as
        // "nobody on the list", as the single sign-on rules read it.
        return await RunAsync(settings, config.LdapAccounts ?? new List<SsoAccount>(), username, password, ct);
    }

    /// <summary>
    /// The test of the settings page. Steps 1, 2 and 4 with the given
    /// settings. No list.
    /// </summary>
    public Task<LdapSignInOutcome> TestAsync(LdapSettings settings, string username, string password, CancellationToken ct) =>
        RunAsync(settings, null, username, password, ct);

    private async Task<LdapSignInOutcome> RunAsync(LdapSettings settings, List<SsoAccount>? accounts,
        string username, string password, CancellationToken ct)
    {
        // A directory can answer "success" to a bind with a name and no
        // password (RFC 4513 6.3.1), so a password of white space only is
        // no password. Neither goes out.
        if (string.IsNullOrWhiteSpace(password))
        {
            return new LdapSignInOutcome.Refused(LdapSignInOutcome.EmptyPassword);
        }

        try
        {
            var lookup = await _directory.FindAsync(settings, username, ct);
            if (lookup is LdapLookup.Found found)
            {
                if (accounts != null && !SingleSignOnService.IsListed(accounts, settings.DirectoryKey, found.Id))
                {
                    // The password of an account that is not on the list never
                    // reaches the directory, so Sportarr cannot say whether it
                    // is right. The answer is the same as a wrong password.
                    return new LdapSignInOutcome.Refused(LdapSignInOutcome.NotListed);
                }

                if (!await _directory.BindAsync(settings, found.Dn, password, ct))
                {
                    return new LdapSignInOutcome.Refused(LdapSignInOutcome.WrongPassword);
                }

                // The label goes into config.xml with the account of the
                // test, and the file writer refuses a control character.
                // The typed username can hold one, so it goes in as the
                // single sign-on label does, made plain. The fingerprint
                // names the settings the sign-in ran with.
                return new LdapSignInOutcome.SignedIn(settings.DirectoryKey, found.Id,
                    SsoProviderClient.CleanLabel(username, found.Id), settings.Fingerprint());
            }

            // No entry, two entries, or an entry with no ID value. The reason
            // says which one.
            return new LdapSignInOutcome.Refused(lookup switch
            {
                LdapLookup.NotFound => LdapSignInOutcome.NotFound,
                LdapLookup.Ambiguous => LdapSignInOutcome.Ambiguous,
                LdapLookup.NoId => LdapSignInOutcome.NoId,
                _ => LdapSignInOutcome.NotFound,
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller is gone. Its cancellation goes through as it is.
            throw;
        }
        catch (LdapDirectoryException ex)
        {
            // The code and the host go to the log, and the detail of the
            // cause goes after the code. The password never does. The
            // detail is a type name and a result code, never server text.
            var detail = ex.Detail is null ? "" : " " + ex.Detail;
            _logger.LogWarning("[LDAP] The directory at {Host} failed with {Code}{Detail}: {Message}",
                settings.Host, ex.Code, detail, ex.Message);
            return new LdapSignInOutcome.DirectoryFailed(ex.Message);
        }
        catch (Exception ex)
        {
            // A failure that is not a known one is a directory failure, not
            // a refusal. The log holds the type name only, because the
            // message of an unknown exception can hold any text the library
            // read.
            _logger.LogWarning("[LDAP] The directory at {Host} failed with an unexpected {Type}.",
                settings.Host, ex.GetType().Name);
            return new LdapSignInOutcome.DirectoryFailed("The directory server returned an error that Sportarr did not expect.");
        }
    }
}
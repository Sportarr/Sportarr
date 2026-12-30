using Sportarr.Api.Models;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// What a settings save does to LDAP, after it passed the rules.
/// </summary>
public sealed record LdapSaveDecision(LdapSettings Settings, bool AllowPassword, List<SsoAccount> Accounts, bool EndSessions)
{
    public void ApplyTo(Config config)
    {
        config.LdapHost = Settings.Host;
        config.LdapPort = Settings.Port;
        config.LdapEncryption = Settings.Encryption;
        config.LdapBindDn = Settings.BindDn;
        config.LdapBindPassword = Settings.BindPassword;
        config.LdapBaseDn = Settings.BaseDn;
        config.LdapUserFilter = Settings.UserFilter;
        config.LdapIdAttribute = Settings.IdAttribute;
        config.LdapAllowPassword = AllowPassword;
        config.LdapAccounts = Accounts;
    }
}

/// <summary>
/// The rules for a settings save that has LDAP on after it.
///
/// A wrong value here locks the person out, so a change is saved only after
/// a test sign-in with the same values has passed. An account gets on the
/// list only through such a test, so nobody can type an account in.
///
/// No value rule runs here. A value that changes needs a passed test with
/// the same fingerprint, and the test route ran LdapSettingsRules on
/// exactly those values.
/// </summary>
public static class LdapSettingsSave
{
    private const string BoxName = "Also allow the local username and password";

    /// <summary>
    /// Returns an error sentence, or the decision. The decision is null
    /// when LDAP is not the method after the save.
    /// </summary>
    /// <remarks>
    /// A save with no security block changes no value of LDAP. The rules
    /// still run for every save, so a save of another page brings the
    /// copy for the gate up to date.
    /// </remarks>
    public static (LdapSaveDecision? Decision, string? Error) Check(Config stored, SecuritySettings? incoming,
        string maskedSecret, LdapTestStore? tests)
    {
        // The gate reads the name in any letter case and takes no space
        // off, so this code reads it the same way.
        var storedMethod = (stored.AuthenticationMethod ?? "").ToLowerInvariant();
        var method = (incoming?.AuthenticationMethod ?? stored.AuthenticationMethod ?? "").ToLowerInvariant();

        if (!SecondWayIn.IsLdap(method))
        {
            return (null, null);
        }

        var wasOn = SecondWayIn.IsLdap(storedMethod);
        var block = incoming?.Ldap;
        var before = LdapSettings.FromConfig(stored);
        var after = LdapSettings.FromBlock(block, stored, incoming?.CertificateValidation, maskedSecret);
        var allowPassword = block?.AllowPassword ?? SecondWayIn.DefaultAllowPassword(stored);

        // The passed test proves the values only when it ran with the same values.
        var test = tests?.PassedTest(block?.TestId);
        var testFits = test != null && test.Fingerprint == after.Fingerprint();

        // The accounts of another directory mean nothing for this one.
        var kept = (stored.LdapAccounts ?? []).Where(account => account.ProviderKey == after.DirectoryKey).ToList();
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
            else if (testFits && asked.ProviderKey == after.DirectoryKey && asked.Subject == test!.Subject)
            {
                // The subject and the label come from the test, not from the request.
                accounts.Add(new SsoAccount { ProviderKey = after.DirectoryKey, Subject = test.Subject, Label = test.Label });
            }
            else
            {
                unproven = true;
            }
        }

        var valuesChanged = !wasOn || after.Fingerprint() != before.Fingerprint();
        // An account of another directory that a hand-made file still holds
        // is not on the list. It does not count as a change when it goes.
        var accountRemoved = kept.Any(account => !SingleSignOnService.IsListed(accounts, account.ProviderKey, account.Subject));
        var accountsChanged = accountRemoved || accounts.Count != kept.Count || unproven;
        var passwordWasOff = wasOn && !stored.LdapAllowPassword;
        var passwordGoesOff = !allowPassword && !passwordWasOff;

        if (valuesChanged || accountsChanged || passwordGoesOff)
        {
            if (!testFits)
            {
                return (null, test == null
                    ? "Use Test sign-in first. A change of the LDAP settings is saved only after a test sign-in with these values has passed in the last 10 minutes."
                    : "The values changed after the test sign-in. Use Test sign-in again, then save.");
            }

            if (unproven)
            {
                return (null, "An account gets on the list only by a test sign-in. Use Test sign-in, then save.");
            }

            if (!SingleSignOnService.IsListed(accounts, after.DirectoryKey, test!.Subject))
            {
                return (null, "The account of the test sign-in must be on the list. Without it, nobody could sign in after this save.");
            }
        }

        var credentialsError = SecondWayIn.CheckCredentials(stored, incoming, allowPassword, BoxName);
        if (credentialsError != null)
        {
            return (null, credentialsError);
        }

        // A session of the directory from before, of a filter that changed,
        // of an account that leaves the list, or of the password that is
        // turned off must not stay signed in. The filter decides who can
        // sign in, so a tighter one ends the sessions of the people it
        // shuts out.
        var directoryChanged = wasOn && after.DirectoryKey != before.DirectoryKey;
        var filterChanged = wasOn && after.UserFilter != before.UserFilter;

        return (new LdapSaveDecision(after, allowPassword, accounts,
            EndSessions: directoryChanged || filterChanged || (wasOn && accountRemoved) || passwordGoesOff), null);
    }
}
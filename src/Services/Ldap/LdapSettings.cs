using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// The values of one directory setup. A sign-in uses the stored values.
/// A test sign-in uses the values on the settings page, saved or not.
/// </summary>
public sealed record LdapSettings(string Host, int Port, string Encryption, string BindDn, string BindPassword,
    string BaseDn, string UserFilter, string IdAttribute, string CertificateValidation)
{
    public const string Ldaps = "ldaps", StartTls = "starttls", None = "none";

    /// <summary>
    /// Names the directory that an account belongs to. Another host, base DN
    /// or ID attribute is another directory, and the accounts of one say
    /// nothing for another.
    /// </summary>
    public string DirectoryKey => $"ldap://{Host.ToLowerInvariant()}/{BaseDn}#{IdAttribute.ToLowerInvariant()}";

    /// <summary>
    /// One value for every setting that a sign-in uses. A save compares it
    /// with the value of the passed test. A JSON array keeps the values
    /// apart, whatever text they hold.
    /// </summary>
    public string Fingerprint()
    {
        var used = new object[]
        {
            Host, Port, Encryption, BindDn, BindPassword, BaseDn, UserFilter, IdAttribute, CertificateValidation,
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(used))));
    }

    public static LdapSettings FromConfig(Config config) => new LdapSettings(
        config.LdapHost,
        config.LdapPort,
        config.LdapEncryption,
        config.LdapBindDn,
        config.LdapBindPassword,
        config.LdapBaseDn,
        config.LdapUserFilter,
        config.LdapIdAttribute,
        config.CertificateValidation).Normalized();

    /// <summary>
    /// The values that a save or a test asks for. A null value, and the mask
    /// in place of the bind password, mean the stored value.
    /// </summary>
    public static LdapSettings FromBlock(LdapSettingsBlock? block, Config stored, string? certificateValidation, string maskedSecret)
    {
        var secret = block?.BindPassword;
        return new LdapSettings(
            block?.Host ?? stored.LdapHost,
            block?.Port ?? stored.LdapPort,
            block?.Encryption ?? stored.LdapEncryption,
            block?.BindDn ?? stored.LdapBindDn,
            secret == null || secret == maskedSecret ? stored.LdapBindPassword : secret,
            block?.BaseDn ?? stored.LdapBaseDn,
            block?.UserFilter ?? stored.LdapUserFilter,
            block?.IdAttribute ?? stored.LdapIdAttribute,
            certificateValidation ?? stored.CertificateValidation
        ).Normalized();
    }

    /// <summary>
    /// Trims every text value but the bind password, which can begin or
    /// end with a space. The host goes in as lower case, so the fingerprint
    /// and the directory key read it the same way. The certificate
    /// validation mode is read in any letter case, so it goes in as lower
    /// case.
    /// </summary>
    private LdapSettings Normalized() => this with
    {
        Host = (Host ?? "").Trim().ToLowerInvariant(),
        Encryption = (Encryption ?? "").Trim(),
        BindDn = (BindDn ?? "").Trim(),
        BindPassword = BindPassword ?? "",
        BaseDn = (BaseDn ?? "").Trim(),
        UserFilter = (UserFilter ?? "").Trim(),
        IdAttribute = (IdAttribute ?? "").Trim(),
        CertificateValidation = (CertificateValidation ?? "").Trim().ToLowerInvariant(),
    };
}
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// The gate works with a copy of the security settings in the database
/// (AppSettings.SecuritySettings). config.xml is written first, so the copy
/// is behind it after a save that failed half way, and after an edit of the
/// file. The copy that is replaced is what the gate worked with, so the
/// comparison with it decides whether the sessions must end. A comparison
/// with config.xml would find no change in the save that is sent again.
/// </summary>
public static class SsoGateCopy
{
    /// <summary>
    /// The copy as config.xml gives it. The save of the settings and the
    /// startup both write it, so both build it here.
    /// </summary>
    public static SecuritySettings FromConfig(Config config) => new()
    {
        AuthenticationMethod = config.AuthenticationMethod?.ToLower() ?? "none",
        AuthenticationRequired = config.AuthenticationRequired?.ToLower() ?? "disabledforlocaladdresses",
        Username = config.Username ?? "",
        // The plain password never goes into the copy.
        Password = "",
        ApiKey = config.ApiKey ?? "",
        CertificateValidation = config.CertificateValidation?.ToLower() ?? "enabled",
        TrustedProxies = config.TrustedProxies ?? "",
        LegacyProxyTrust = config.ExternalAuthLegacyProxyTrust,
        // Only the flag. The client secret stays in config.xml.
        SsoAllowPassword = config.SsoAllowPassword,
        PasswordHash = config.PasswordHash ?? "",
        PasswordSalt = config.PasswordSalt ?? "",
        PasswordIterations = config.PasswordIterations > 0 ? config.PasswordIterations : 10000,
    };

    /// <summary>
    /// Returns the copy, or null when there is none or it cannot be read.
    /// </summary>
    public static SecuritySettings? Read(string? copy)
    {
        if (string.IsNullOrWhiteSpace(copy))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(copy);
            // A settings row that was just made holds an empty object. No
            // write of the copy made it, so it is no copy.
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.EnumerateObject().Any())
            {
                return null;
            }

            return document.RootElement.Deserialize<SecuritySettings>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Completes the copy that replaces the one the gate read until now. It
    /// gets the keys of the accounts on the list, and its generation.
    /// Returns true when every session must end. The generation is then one
    /// higher, so the write of the copy itself ends the sessions. Nothing
    /// depends on the removal of their rows, which can fail or come late.
    /// </summary>
    public static bool Stamp(string? copyBefore, SecuritySettings next, Config config)
    {
        var before = Read(copyBefore);
        // The list counts only while single sign-on is the method. Without
        // this, an edit of the stored list in config.xml would end the
        // sessions of another method.
        next.SsoAccountKeys = SingleSignOnService.IsMethod(next.AuthenticationMethod) ? AccountKeys(config) : null;
        // With no copy to compare with, nothing shows which sessions are still good.
        var mustEnd = before == null || SessionsMustEnd(before, next) || NeedsANumber(before, next);
        if (!mustEnd)
        {
            next.SessionGeneration = before!.SessionGeneration;
        }
        else if (before == null || before.SessionGeneration == 0)
        {
            // The count starts here. An earlier count can have used the
            // low numbers, for example before the copy was lost, or before
            // an older version of the app wrote the copy without its
            // number. A random start means that a session row from such a
            // count cannot hold the same number.
            next.SessionGeneration = RandomNumberGenerator.GetInt32(1, 1 << 30);
        }
        else
        {
            next.SessionGeneration = before.SessionGeneration + 1;
        }

        return mustEnd;
    }

    /// <summary>
    /// True when the next copy takes a way in away. The password goes off,
    /// or an account is not on the list any more, or single sign-on itself
    /// goes off. A change of the provider changes the key of every account,
    /// so it reads as accounts that left the list.
    /// </summary>
    public static bool SessionsMustEnd(SecuritySettings before, SecuritySettings next)
    {
        var passwordGoesOff = SsoSettingsSave.IsPasswordOff(next) && !SsoSettingsSave.IsPasswordOff(before);
        var accountLeft = (before.SsoAccountKeys ?? []).Except(next.SsoAccountKeys ?? []).Any();
        // A session does not say how it was made. Without this, an account
        // of the provider would stay signed in under the method that comes
        // next, where only its own way in should count.
        var ssoGoesOff = SingleSignOnService.IsMethod(before.AuthenticationMethod) && !SingleSignOnService.IsMethod(next.AuthenticationMethod);
        return passwordGoesOff || accountLeft || ssoGoesOff;
    }

    /// <summary>
    /// True when single sign-on is the method in the next copy and the
    /// count has not started. Single sign-on never runs in generation 0.
    /// No copy with single sign-on is written without a number, and
    /// SessionService makes no session for single sign-on without one, so
    /// every session from its time has a number in front.
    ///
    /// A release from before the generations does not know single sign-on.
    /// It takes the stored password also when that is turned off, it can
    /// change the method, and it writes the copy with no number, which
    /// reads as generation 0. That release looks only at the session row,
    /// so it takes every session while it runs. With this rule, a session
    /// from the time of single sign-on is not good any more when this
    /// version runs again after such a step back, and a session that such
    /// a release made is never good under single sign-on. An install that
    /// never used single sign-on stays in generation 0 and keeps its
    /// sessions over an update.
    /// </summary>
    public static bool NeedsANumber(SecuritySettings before, SecuritySettings next) =>
        before.SessionGeneration == 0 && SingleSignOnService.IsMethod(next.AuthenticationMethod);

    /// <summary>
    /// One key for each account that may sign in, or null when there is
    /// none. A key stands for the provider and the account together.
    /// </summary>
    public static List<string>? AccountKeys(Config config)
    {
        var settings = SsoProviderSettings.FromConfig(config);
        var identity = SsoSettingsSave.ProviderIdentity(settings);
        var keys = config.SsoAccounts
            .Where(account => account.ProviderKey == settings.ProviderKey)
            // A JSON array keeps the two values apart, whatever text they hold.
            .Select(account => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { identity, account.Subject })))))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        return keys.Count > 0 ? keys : null;
    }

    /// <summary>
    /// The write of the copy at startup. The copy is behind config.xml
    /// after a save that failed half way, and after an edit of the file.
    /// When the file takes a way in away that the copy still had, the new
    /// copy gets the next generation, and every session ends with this
    /// write. Returns how many session rows it removed.
    /// </summary>
    public static async Task<int> WriteAtStartupAsync(SportarrDbContext db, AppSettings appSettings, Config config)
    {
        var next = FromConfig(config);
        var ended = 0;
        if (Stamp(appSettings.SecuritySettings, next, config))
        {
            var sessions = await db.AuthSessions.ToListAsync();
            db.AuthSessions.RemoveRange(sessions);
            ended = sessions.Count;
        }

        appSettings.SecuritySettings = JsonSerializer.Serialize(next);
        await db.SaveChangesAsync();
        return ended;
    }
}

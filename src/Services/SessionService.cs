using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Services;

/// <summary>
/// Secure session management with IP and User-Agent validation
/// Protects against cookie theft and remote access attacks
/// </summary>
public class SessionService
{
    private readonly SportarrDbContext _db;
    private readonly ILogger<SessionService> _logger;

    public SessionService(SportarrDbContext db, ILogger<SessionService> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// Create a new secure session with cryptographically random session ID
    /// Stores IP address and User-Agent for validation
    /// </summary>
    public async Task<string> CreateSessionAsync(string username, string ipAddress, string userAgent, bool rememberMe) =>
        await CreateSessionAsync(await CurrentGenerationAsync(), username, ipAddress, userAgent, rememberMe);

    /// <summary>
    /// Makes the session of a delegated method: single sign-on or LDAP.
    /// Returns null when the copy of the security settings that the gate
    /// reads does not name exactly that method, or has no generation yet.
    ///
    /// The sign-in itself works with config.xml, and the copy is behind
    /// that file after a save that failed half way. A session from that
    /// time would be good under the method that the copy still names, and
    /// no later change would end it.
    ///
    /// The method and the generation come from one read of the copy. A
    /// save that turns the method off after this read moves the gate
    /// to the next generation, so it ends this session too.
    /// </summary>
    public async Task<string?> CreateSessionForMethodAsync(string method, string username, string ipAddress, string userAgent, bool rememberMe)
    {
        var copy = SsoGateCopy.Read(await CopyAsync());
        if (copy == null || copy.SessionGeneration == 0 ||
            !string.Equals(copy.AuthenticationMethod, method, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return await CreateSessionAsync(copy.SessionGeneration, username, ipAddress, userAgent, rememberMe);
    }

    private async Task<string> CreateSessionAsync(int generation, string username, string ipAddress, string userAgent, bool rememberMe)
    {
        // Generate cryptographically secure random session ID
        var sessionId = WithGeneration(generation, GenerateSecureSessionId());

        var session = new AuthSession
        {
            SessionId = sessionId,
            Username = username,
            IpAddress = ipAddress,
            UserAgent = ClipUserAgent(userAgent),
            RememberMe = rememberMe,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = rememberMe ? DateTime.UtcNow.AddDays(30) : DateTime.UtcNow.AddDays(7)
        };

        _db.AuthSessions.Add(session);
        await _db.SaveChangesAsync();

        _logger.LogInformation("[SESSION] Created session {SessionId} for user {Username} from IP {IP}",
            ShortSessionId(sessionId), username, ipAddress);

        return sessionId;
    }

    /// <summary>
    /// Validate session with security checks:
    /// 1. Session exists in database
    /// 2. Session not expired
    /// 3. IP address matches (configurable)
    /// 4. User-Agent matches (configurable)
    /// </summary>
    /// <summary>
    /// A short, log-safe form of a session id. The cookie value comes from the
    /// client, so taking a fixed eight characters threw on anything shorter and
    /// turned a malformed cookie into a 500 on every request instead of an
    /// ordinary rejection.
    /// </summary>
    private static string ShortSessionId(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return "(empty)";
        return sessionId.Length <= 8 ? sessionId + "..." : sessionId[..8] + "...";
    }

    public async Task<(bool IsValid, string? Username)> ValidateSessionAsync(
        string sessionId,
        string currentIp,
        string currentUserAgent,
        bool strictIpCheck = true,
        bool strictUserAgentCheck = true)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return (false, null);
        }

        // Find session in database
        var session = await _db.AuthSessions
            .FirstOrDefaultAsync(s => s.SessionId == sessionId);

        if (session == null)
        {
            _logger.LogWarning("[SESSION] Session not found: {SessionId}", ShortSessionId(sessionId));
            return (false, null);
        }

        // A change that signs everybody out moves the gate to a new
        // generation. A session of another generation is not valid any
        // more, also when its row is still there.
        if (GenerationOf(sessionId) != await CurrentGenerationAsync())
        {
            _logger.LogWarning("[SESSION] Session {SessionId} is from before a change that signed everybody out", ShortSessionId(sessionId));
            return (false, null);
        }

        // Check expiration
        if (session.ExpiresAt < DateTime.UtcNow)
        {
            _logger.LogWarning("[SESSION] Session expired: {SessionId} (expired at {ExpiresAt})",
                ShortSessionId(sessionId), session.ExpiresAt);

            // Clean up expired session
            _db.AuthSessions.Remove(session);
            await _db.SaveChangesAsync();

            return (false, null);
        }

        // IP address validation (protects against cookie theft from different location)
        if (strictIpCheck && !string.Equals(session.IpAddress, currentIp, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("[SESSION SECURITY] IP mismatch for session {SessionId}. Original: {OriginalIP}, Current: {CurrentIP}",
                ShortSessionId(sessionId), session.IpAddress, currentIp);
            return (false, null);
        }

        // User-Agent validation (protects against cookie theft from different browser/device)
        if (strictUserAgentCheck && !string.Equals(ClipUserAgent(session.UserAgent), ClipUserAgent(currentUserAgent), StringComparison.Ordinal))
        {
            _logger.LogWarning("[SESSION SECURITY] User-Agent mismatch for session {SessionId}. Original: {OriginalUA}, Current: {CurrentUA}",
                ShortSessionId(sessionId), session.UserAgent.Substring(0, Math.Min(50, session.UserAgent.Length)) + "...",
                currentUserAgent.Substring(0, Math.Min(50, currentUserAgent.Length)) + "...");
            return (false, null);
        }

        // Session is valid
        _logger.LogDebug("[SESSION] Valid session for user {Username} from IP {IP}", session.Username, currentIp);
        return (true, session.Username);
    }

    /// <summary>
    /// Delete a specific session (logout)
    /// </summary>
    public async Task DeleteSessionAsync(string sessionId)
    {
        var session = await _db.AuthSessions.FirstOrDefaultAsync(s => s.SessionId == sessionId);
        if (session != null)
        {
            _db.AuthSessions.Remove(session);
            await _db.SaveChangesAsync();
            _logger.LogInformation("[SESSION] Deleted session {SessionId}", ShortSessionId(sessionId));
        }
    }

    /// <summary>
    /// Delete all sessions for a user (logout all devices)
    /// </summary>
    public async Task DeleteAllUserSessionsAsync(string username)
    {
        var sessions = await _db.AuthSessions.Where(s => s.Username == username).ToListAsync();
        if (sessions.Any())
        {
            _db.AuthSessions.RemoveRange(sessions);
            await _db.SaveChangesAsync();
            _logger.LogInformation("[SESSION] Deleted {Count} sessions for user {Username}", sessions.Count, username);
        }
    }

    /// <summary>
    /// Clean up expired sessions (run periodically)
    /// </summary>
    public async Task CleanupExpiredSessionsAsync()
    {
        var expiredSessions = await _db.AuthSessions
            .Where(s => s.ExpiresAt < DateTime.UtcNow)
            .ToListAsync();

        if (expiredSessions.Any())
        {
            _db.AuthSessions.RemoveRange(expiredSessions);
            await _db.SaveChangesAsync();
            _logger.LogInformation("[SESSION] Cleaned up {Count} expired sessions", expiredSessions.Count);
        }
    }

    /// <summary>
    /// Get all active sessions for a user (for security dashboard)
    /// </summary>
    public async Task<List<AuthSession>> GetUserSessionsAsync(string username)
    {
        return await _db.AuthSessions
            .Where(s => s.Username == username && s.ExpiresAt > DateTime.UtcNow)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync();
    }

    /// <summary>
    /// Generate cryptographically secure random session ID
    /// 256 bits = 64 hex characters
    /// </summary>
    /// <summary>
    /// The generation that the gate is in now. It is a number in the copy
    /// of the security settings that the gate reads. The write that changes
    /// that copy adds one when every session must end, so no session can
    /// slip through between that write and the removal of the session rows.
    /// </summary>
    private async Task<int> CurrentGenerationAsync()
    {
        var copy = await CopyAsync();
        if (string.IsNullOrWhiteSpace(copy))
        {
            return 0;
        }

        try
        {
            return JsonSerializer.Deserialize<SecuritySettings>(copy)?.SessionGeneration ?? 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The text of the gate's copy of the security settings, read again
    /// from the database at each call.
    /// </summary>
    private Task<string?> CopyAsync() =>
        _db.AppSettings.AsNoTracking().Select(settings => settings.SecuritySettings).FirstOrDefaultAsync();

    /// <summary>
    /// The longest User-Agent that the session row holds on every database.
    /// </summary>
    internal const int MaxUserAgentLength = 500;

    /// <summary>
    /// PostgreSQL refuses a longer User-Agent for the session row, and
    /// SQLite keeps it whole. The stored text and the text of the request
    /// are cut the same way before they are compared. So a browser with a
    /// very long User-Agent gets a session on both, and a row from before
    /// this rule stays valid. Two browsers whose texts differ only after
    /// that length count as the same browser for this check.
    /// </summary>
    internal static string ClipUserAgent(string userAgent)
    {
        if (userAgent.Length <= MaxUserAgentLength)
        {
            return userAgent;
        }

        // Half of a character pair at the end is no text that a database can hold.
        var end = char.IsHighSurrogate(userAgent[MaxUserAgentLength - 1]) ? MaxUserAgentLength - 1 : MaxUserAgentLength;
        return userAgent[..end];
    }

    /// <summary>
    /// A session id says which generation it was made for. An id from
    /// before the generations has no number in front and counts as 0.
    /// </summary>
    internal static string WithGeneration(int generation, string sessionId) =>
        generation > 0 ? string.Create(CultureInfo.InvariantCulture, $"{generation}.{sessionId}") : sessionId;

    internal static int GenerationOf(string sessionId)
    {
        var dot = sessionId.IndexOf('.');
        return dot > 0 && int.TryParse(sessionId.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            ? generation
            : 0;
    }

    private string GenerateSecureSessionId()
    {
        var bytes = new byte[32]; // 256 bits
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(bytes);
        }
        return Convert.ToHexString(bytes);
    }
}

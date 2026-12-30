using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// A test sign-in that the settings page passed. A save reads it as the
/// proof of the values it saves.
/// </summary>
public sealed record LdapPassedTest
{
    public required string Fingerprint { get; init; }
    public required string DirectoryKey { get; init; }
    public required string Subject { get; init; }
    public required string Label { get; init; }
}

/// <summary>
/// Keeps passed test sign-ins in memory. A restart drops them, and the
/// person runs the test again. Each one ends after ten minutes, and the
/// store holds 100 at most. The 101st pushes the oldest out.
/// </summary>
public sealed class LdapTestStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Only a signed-in settings page runs a test, so few wait at a time.
    /// </summary>
    public const int Capacity = 100;

    private readonly object _gate = new();
    private readonly Dictionary<string, (LdapPassedTest Test, DateTimeOffset AddedAt)> _tests = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public LdapTestStore(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Keeps a passed test and returns its id. The id is 32 random bytes
    /// as base64url, so a guess finds no other test.
    /// </summary>
    public string Add(LdapSettings settings, string subject, string label)
    {
        var id = SsoTokens.Random();
        lock (_gate)
        {
            DropOld();
            while (_tests.Count >= Capacity && Oldest() is { } oldest)
            {
                _tests.Remove(oldest);
            }

            _tests[id] = (new LdapPassedTest
            {
                Fingerprint = settings.Fingerprint(),
                DirectoryKey = settings.DirectoryKey,
                Subject = subject,
                Label = label,
            }, _time.GetUtcNow());
        }

        return id;
    }

    /// <summary>
    /// Returns the test when it passed in the last ten minutes, or null.
    /// A save needs this proof.
    /// </summary>
    public LdapPassedTest? PassedTest(string? testId)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(testId) || !_tests.TryGetValue(testId, out var entry))
            {
                return null;
            }

            return _time.GetUtcNow() - entry.AddedAt <= Lifetime ? entry.Test : null;
        }
    }

    /// <summary>
    /// The id of the test that has waited longest, or null when none waits.
    /// </summary>
    private string? Oldest()
    {
        string? oldest = null;
        var oldestAt = DateTimeOffset.MaxValue;
        foreach (var (id, entry) in _tests)
        {
            if (oldest == null || entry.AddedAt < oldestAt)
            {
                oldest = id;
                oldestAt = entry.AddedAt;
            }
        }

        return oldest;
    }

    private void DropOld()
    {
        // Each add drops what ran out of time, so an old entry does not
        // stay in memory until the store is full.
        var now = _time.GetUtcNow();
        foreach (var (id, entry) in _tests.Where(entry => now - entry.Value.AddedAt > Lifetime).ToList())
        {
            _tests.Remove(id);
        }
    }
}
using System.Collections.Concurrent;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// One sign-in that waits for the browser to come back from the provider.
/// </summary>
public sealed record SsoPendingFlow
{
    public required string State { get; init; }

    /// <summary>
    /// The values that this sign-in runs with. A test carries the values
    /// from the settings page, saved or not.
    /// </summary>
    public required SsoProviderSettings Settings { get; init; }

    public required string Nonce { get; init; }
    public required string Verifier { get; init; }

    /// <summary>
    /// The hash of the value in the browser's cookie. Only the browser that
    /// started the sign-in can end it.
    /// </summary>
    public required string BindingHash { get; init; }

    public string ReturnPath { get; init; } = "/";

    /// <summary>
    /// Set for a test sign-in from the settings page. Null for a sign-in.
    /// </summary>
    public string? TestId { get; init; }
}

public enum SsoTestStatus
{
    Prepared,
    Started,
    Passed,
    Failed,
    Expired,
}

/// <summary>
/// A test sign-in that the settings page prepared.
/// </summary>
public sealed record SsoTest
{
    public required string Id { get; init; }
    public required SsoProviderSettings Settings { get; init; }
    public bool FreshSignIn { get; init; }
    public SsoTestStatus Status { get; init; }
    public DateTimeOffset ChangedAt { get; init; }
    public string? Subject { get; init; }
    public string? Label { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Keeps pending sign-ins and tests in memory. A restart drops them, and the
/// person starts again. Each one ends after ten minutes.
/// </summary>
public sealed class SsoPendingStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The start route is public. The limit keeps a flood of starts from
    /// filling the memory.
    /// </summary>
    public const int FlowCapacity = 2000;

    /// <summary>
    /// Only a signed-in settings page prepares a test, so few wait at a time.
    /// </summary>
    public const int TestCapacity = 100;

    private readonly ConcurrentDictionary<string, (SsoPendingFlow Flow, DateTimeOffset AddedAt)> _flows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SsoTest> _tests = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public SsoPendingStore(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// How many sign-ins and tests the store holds. The tests of this class read it.
    /// </summary>
    internal int Count => _flows.Count + _tests.Count;

    /// <summary>
    /// Keeps the sign-in. A full store drops its oldest sign-in for it.
    /// A refusal would let a slow flood of starts keep everybody out for
    /// as long as it lasts. With the oldest one dropped, a flood must
    /// push a sign-in out in the short time before its return.
    /// </summary>
    public void AddFlow(SsoPendingFlow flow)
    {
        DropOld();
        while (_flows.Count >= FlowCapacity && OldestState() is { } oldest)
        {
            // Another request can take the same sign-in out first. The
            // loop then reads the count again.
            _flows.TryRemove(oldest, out _);
        }

        _flows[flow.State] = (flow, _time.GetUtcNow());
    }

    /// <summary>
    /// The state of the sign-in that has waited longest, or null when none waits.
    /// </summary>
    private string? OldestState()
    {
        string? oldest = null;
        var oldestAt = DateTimeOffset.MaxValue;
        foreach (var (state, entry) in _flows)
        {
            if (oldest == null || entry.AddedAt < oldestAt)
            {
                oldest = state;
                oldestAt = entry.AddedAt;
            }
        }

        return oldest;
    }

    /// <summary>
    /// Returns the sign-in and removes it, so a state works one time.
    /// </summary>
    public SsoPendingFlow? TakeFlow(string? state)
    {
        if (string.IsNullOrEmpty(state) || !_flows.TryRemove(state, out var entry))
        {
            return null;
        }

        return _time.GetUtcNow() - entry.AddedAt <= Lifetime ? entry.Flow : null;
    }

    /// <summary>
    /// Returns null when too many tests wait.
    /// </summary>
    public SsoTest? PrepareTest(SsoProviderSettings settings, bool freshSignIn)
    {
        DropOld();
        if (_tests.Count >= TestCapacity)
        {
            return null;
        }

        var test = new SsoTest
        {
            Id = SsoTokens.Random(),
            Settings = settings,
            FreshSignIn = freshSignIn,
            Status = SsoTestStatus.Prepared,
            ChangedAt = _time.GetUtcNow(),
        };
        _tests[test.Id] = test;
        return test;
    }

    /// <summary>
    /// Returns a prepared test without a change, or null.
    /// </summary>
    public SsoTest? PeekPreparedTest(string? id)
    {
        var test = GetTest(id);
        return test?.Status == SsoTestStatus.Prepared ? test : null;
    }

    /// <summary>
    /// Moves a prepared test to started. A test id starts one sign-in only.
    /// </summary>
    public SsoTest? StartTest(string? id)
    {
        var test = PeekPreparedTest(id);
        if (test == null)
        {
            return null;
        }

        var started = test with { Status = SsoTestStatus.Started, ChangedAt = _time.GetUtcNow() };
        return _tests.TryUpdate(test.Id, started, test) ? started : null;
    }

    public void PassTest(string id, string subject, string label) =>
        EndTest(id, test => test with { Status = SsoTestStatus.Passed, Subject = subject, Label = label });

    public void FailTest(string id, string error) =>
        EndTest(id, test => test with { Status = SsoTestStatus.Failed, Error = error });

    /// <summary>
    /// Returns the test with its status now. A test that waited too long
    /// reads as expired.
    /// </summary>
    public SsoTest? GetTest(string? id)
    {
        if (string.IsNullOrEmpty(id) || !_tests.TryGetValue(id, out var test))
        {
            return null;
        }

        var waited = _time.GetUtcNow() - test.ChangedAt;
        if (waited > Lifetime && test.Status != SsoTestStatus.Failed)
        {
            return test with { Status = SsoTestStatus.Expired };
        }

        return test;
    }

    /// <summary>
    /// Returns the test when it passed in the last ten minutes, or null.
    /// A save needs this proof.
    /// </summary>
    public SsoTest? PassedTest(string? id)
    {
        var test = GetTest(id);
        return test?.Status == SsoTestStatus.Passed ? test : null;
    }

    private void EndTest(string id, Func<SsoTest, SsoTest> change)
    {
        // Only a started test can end. A second answer does not replace the first.
        if (_tests.TryGetValue(id, out var test) && test.Status == SsoTestStatus.Started)
        {
            _tests.TryUpdate(id, change(test) with { ChangedAt = _time.GetUtcNow() }, test);
        }
    }

    private void DropOld()
    {
        // Each add drops what ran out of time, so an old entry does not
        // stay in memory until the store is full.
        var now = _time.GetUtcNow();
        foreach (var (state, entry) in _flows)
        {
            if (now - entry.AddedAt > Lifetime)
            {
                _flows.TryRemove(state, out _);
            }
        }

        // A test passes through three waits of ten minutes at most:
        // prepared, started and passed.
        foreach (var (id, test) in _tests)
        {
            if (now - test.ChangedAt > Lifetime)
            {
                _tests.TryRemove(id, out _);
            }
        }
    }
}

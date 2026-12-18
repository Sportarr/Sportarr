using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Sportarr.Api.Middleware;

/// <summary>
/// Limits wrong Basic credentials per source. A source is one IPv4 address
/// or one IPv6 /64 network. Each distinct wrong credential counts once, so a
/// browser that sends one stale password on many requests counts once.
/// </summary>
public sealed class BasicAuthThrottle
{
    public const int Limit = 10;
    public const int DefaultMaxSources = 10_000;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private sealed class Source
    {
        public DateTimeOffset Start;
        public readonly HashSet<string> Failed = new(StringComparer.Ordinal);
        // Credentials whose check is still running, with a use count each.
        public readonly Dictionary<string, int> Pending = new(StringComparer.Ordinal);
        public bool Warned;
        public LinkedListNode<string> Node = null!;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);
    // Oldest window first, so eviction takes the front.
    private readonly LinkedList<string> _order = new();
    private readonly int _maxSources;
    private readonly TimeProvider _time;

    public BasicAuthThrottle() : this(DefaultMaxSources, TimeProvider.System)
    {
    }

    internal BasicAuthThrottle(int maxSources, TimeProvider time)
    {
        _maxSources = maxSources;
        _time = time;
    }

    internal int TrackedSources
    {
        get
        {
            lock (_gate)
            {
                return _sources.Count;
            }
        }
    }

    /// <summary>
    /// Reserves a password check for a credential. Returns false when the
    /// source is throttled. A true result must be followed by exactly one
    /// call to <see cref="Complete"/>.
    /// </summary>
    public bool TryReserve(IPAddress? peer, string credentialHash)
    {
        lock (_gate)
        {
            var source = GetOrAdd(SourceKey(peer));
            if (source.Failed.Count >= Limit)
            {
                return false;
            }

            // A new credential is a new guess. Checks that still run count
            // too, so parallel guesses cannot pass the limit together.
            var isNew = !source.Failed.Contains(credentialHash) && !source.Pending.ContainsKey(credentialHash);
            if (isNew && source.Failed.Count + source.Pending.Count >= Limit)
            {
                return false;
            }

            source.Pending[credentialHash] = source.Pending.GetValueOrDefault(credentialHash) + 1;
            return true;
        }
    }

    /// <summary>
    /// Ends a reserved check. A correct credential uses no budget.
    /// </summary>
    public void Complete(IPAddress? peer, string credentialHash, bool succeeded)
    {
        lock (_gate)
        {
            if (!_sources.TryGetValue(SourceKey(peer), out var source))
            {
                return;
            }

            if (source.Pending.TryGetValue(credentialHash, out var count))
            {
                if (count <= 1)
                    source.Pending.Remove(credentialHash);
                else
                    source.Pending[credentialHash] = count - 1;
            }

            if (!succeeded && source.Failed.Count < Limit)
            {
                source.Failed.Add(credentialHash);
            }
        }
    }

    /// <summary>
    /// True once per window for a throttled source, so the log gets one
    /// warning and not one line per request.
    /// </summary>
    public bool TakeWarning(IPAddress? peer)
    {
        lock (_gate)
        {
            if (!_sources.TryGetValue(SourceKey(peer), out var source) || source.Warned)
            {
                return false;
            }

            source.Warned = true;
            return true;
        }
    }

    public static string HashCredential(string authorization) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(authorization)), 0, 16);

    internal static string SourceKey(IPAddress? peer)
    {
        if (peer == null)
            return "unknown";

        if (peer.IsIPv4MappedToIPv6)
            peer = peer.MapToIPv4();

        if (peer.AddressFamily != AddressFamily.InterNetworkV6)
            return peer.ToString();

        // One host usually holds a whole /64, so the limit applies to the network.
        var bytes = peer.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    private Source GetOrAdd(string key)
    {
        var now = _time.GetUtcNow();
        if (_sources.TryGetValue(key, out var source))
        {
            // The window starts at the first attempt and does not slide.
            if (now - source.Start >= Window)
            {
                source.Start = now;
                source.Failed.Clear();
                source.Warned = false;
                _order.Remove(source.Node);
                _order.AddLast(source.Node);
            }

            return source;
        }

        while (_sources.Count >= _maxSources && _order.First != null)
        {
            _sources.Remove(_order.First.Value);
            _order.RemoveFirst();
        }

        source = new Source { Start = now };
        source.Node = _order.AddLast(key);
        _sources[key] = source;
        return source;
    }
}

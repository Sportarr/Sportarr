using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace Sportarr.Api.Services;

/// <summary>
/// Maps opaque tokens to the upstream URLs in a rewritten HLS playlist.
///
/// The stream proxy is anonymous, because media players send no API key.
/// A raw upstream URL in the playlist exposed the provider login that many
/// segment URLs carry, and let any caller use the proxy to fetch any URL.
/// A token names only a URL this server put in a playlist itself.
/// </summary>
public sealed class HlsProxyTokenStore : IDisposable
{
    /// <summary>
    /// Memory budget in approximate bytes. Each entry counts the bytes of its
    /// URL, so long segment URLs cannot fill memory.
    /// </summary>
    public const long MaxBytes = 32L * 1024 * 1024;

    /// <summary>
    /// Ceiling on one URL. A real segment URL is far shorter. A longer URL
    /// gets no token, so one URL cannot force repeated compaction.
    /// </summary>
    public const int MaxUrlLength = 8 * 1024;

    public static readonly TimeSpan SlidingExpiration = TimeSpan.FromMinutes(30);

    private const string TokenPrefix = "t:";
    private const string UrlPrefix = "u:";

    // Covers the key, the token and the cache bookkeeping.
    private const int EntryOverheadBytes = 160;

    private readonly MemoryCache _cache;

    public HlsProxyTokenStore() : this(MaxBytes)
    {
    }

    internal HlsProxyTokenStore(long maxBytes)
    {
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = maxBytes });
    }

    /// <summary>
    /// Returns the token for an absolute upstream URL. The same URL keeps the
    /// same token while it is in use, so playlist refreshes do not fill the
    /// store. Returns null for a URL over <see cref="MaxUrlLength"/>.
    /// </summary>
    public string? GetOrCreateToken(string absoluteUrl)
    {
        if (absoluteUrl.Length > MaxUrlLength)
        {
            return null;
        }

        if (_cache.TryGetValue(UrlPrefix + absoluteUrl, out string? existing) &&
            existing != null &&
            _cache.TryGetValue(TokenPrefix + existing, out _))
        {
            return existing;
        }

        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        var options = new MemoryCacheEntryOptions
        {
            Size = EntrySize(absoluteUrl),
            SlidingExpiration = SlidingExpiration
        };
        SetAndKeep(TokenPrefix + token, absoluteUrl, options);
        SetAndKeep(UrlPrefix + absoluteUrl, token, options);
        return token;
    }

    internal static long EntrySize(string url) => (long)url.Length * sizeof(char) + EntryOverheadBytes;

    // A full cache refuses a new entry and compacts later on another thread.
    // The playlist needs this token now, so remove the least recently used
    // entries here once and try again.
    private void SetAndKeep(string key, string value, MemoryCacheEntryOptions options)
    {
        _cache.Set(key, value, options);
        if (_cache.TryGetValue(key, out _))
        {
            return;
        }

        _cache.Compact(0.25);
        _cache.Set(key, value, options);
    }

    /// <summary>
    /// Finds the upstream URL for a token. A hit refreshes its expiry.
    /// </summary>
    public bool TryResolve(string? token, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrEmpty(token) ||
            !_cache.TryGetValue(TokenPrefix + token, out string? found) ||
            found == null)
        {
            return false;
        }

        // Keep the reverse lookup alive too, so a refresh reuses this token.
        _cache.TryGetValue(UrlPrefix + found, out _);
        url = found;
        return true;
    }

    public void Dispose() => _cache.Dispose();
}

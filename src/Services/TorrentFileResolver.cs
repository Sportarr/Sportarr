using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Services;

/// <summary>
/// Downloads a torrent file from an indexer/proxy URL, following redirects
/// manually so that:
///   1. a redirect to a magnet: URI (common for public, magnet-only indexers
///      behind an indexer proxy) is detected and surfaced as a magnet link
///      instead of being handed to an HTTP client that can't follow a
///      cross-scheme redirect, and
///   2. malformed redirect URLs from misbehaving indexers are validated rather
///      than crashing the HTTP stack.
///
/// Every torrent download client routes through this so the magnet-redirect and
/// validation handling is identical regardless of client. (Handing the raw URL
/// straight to the client instead made Transmission/rTorrent stall on a
/// magnet redirect their internal libcurl can't follow, timing out torrent-add.)
/// </summary>
public static class TorrentFileResolver
{
    /// <summary>
    /// Ceiling on a downloaded torrent file. Real ones are tens of kilobytes,
    /// and even a torrent listing thousands of files stays well inside this.
    /// </summary>
    private const long MaxTorrentBytes = 20L * 1024 * 1024;

    /// <summary>
    /// Ceiling on an error body. Only a short preview goes to the log.
    /// </summary>
    private const int MaxErrorPreviewBytes = 4096;

    /// <param name="skipSslValidation">
    /// Asks to skip certificate validation. The indexer TLS policy allows it
    /// only for an HTTPS link to a private address, checked on each hop.
    /// </param>
    public static async Task<TorrentDownloadResult> ResolveAsync(
        string torrentUrl, bool skipSslValidation, IHttpClientFactory httpClientFactory, ILogger logger, CancellationToken ct = default)
    {
        // The body streams, so the response holds its connection until disposed.
        HttpResponseMessage? response = null;
        try
        {
            if (!Uri.TryCreate(torrentUrl, UriKind.Absolute, out var uri))
            {
                return TorrentDownloadResult.Failure("Invalid torrent URL format.");
            }

            if (string.IsNullOrEmpty(uri.Host) || uri.Host.Contains(' ') || uri.Host.StartsWith(".") || uri.Host.EndsWith("."))
            {
                logger.LogWarning("[Torrent Download] Invalid hostname in URL: {Host}", uri.Host);
                return TorrentDownloadResult.Failure(
                    "Indexer returned a URL with an invalid hostname. The indexer may be misconfigured.");
            }

            if (uri.Scheme != "http" && uri.Scheme != "https")
            {
                logger.LogWarning("[Torrent Download] Unsupported URL scheme: {Scheme}", uri.Scheme);
                return TorrentDownloadResult.Failure($"Unsupported URL scheme: {uri.Scheme}. Expected http or https.");
            }

            logger.LogDebug("[Torrent Download] Downloading torrent from: {Url}", SecretRedactor.Url(torrentUrl));

            var fetch = await FetchFollowingRedirectsAsync(
                uri, skipSslValidation, httpClientFactory, logger, "application/x-bittorrent", ct);
            if (fetch.MagnetLink != null)
            {
                return TorrentDownloadResult.MagnetRedirect(fetch.MagnetLink);
            }
            if (fetch.Error != null)
            {
                return TorrentDownloadResult.Failure(fetch.Error);
            }
            response = fetch.Response!;

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var errorBody = await ReadErrorPreviewAsync(response.Content, ct);

                logger.LogWarning("[Torrent Download] Torrent download failed with HTTP {StatusCode}: {Body}",
                    statusCode, SecretRedactor.Message(errorBody.Length > 200 ? errorBody.Substring(0, 200) : errorBody));

                if (statusCode == 429)
                {
                    return TorrentDownloadResult.Failure("Indexer is rate limiting requests (HTTP 429). Wait a few minutes and try again.");
                }
                if (statusCode == 401 || statusCode == 403)
                {
                    return TorrentDownloadResult.Failure($"Indexer requires authentication (HTTP {statusCode}). Check your indexer API key in Prowlarr.");
                }
                if (statusCode == 404)
                {
                    return TorrentDownloadResult.Failure("Torrent not found (HTTP 404). The release may have been removed or the link expired.");
                }
                if (statusCode >= 500)
                {
                    return TorrentDownloadResult.Failure($"Indexer/Prowlarr server error (HTTP {statusCode}). The indexer may be down or the session expired. Try re-testing the indexer in Prowlarr.");
                }

                return TorrentDownloadResult.Failure($"Failed to download torrent: HTTP {statusCode}");
            }

            // Read with a ceiling. A torrent file is tens of kilobytes and the
            // largest real ones are a few megabytes, but this buffered whatever
            // arrived straight into memory, so an indexer serving a huge body,
            // by fault or on purpose, could exhaust the process and take every
            // search, grab and import down with it. The declared length is
            // checked first and the read is capped as well, because a server
            // can omit that header or lie about it.
            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength > MaxTorrentBytes)
            {
                return TorrentDownloadResult.Failure(
                    $"Torrent file is too large ({declaredLength} bytes); the ceiling is {MaxTorrentBytes} bytes.");
            }

            byte[] contentBytes;
            await using (var contentStream = await response.Content.ReadAsStreamAsync(ct))
            using (var buffered = new MemoryStream())
            {
                var chunk = new byte[81920];
                int read;
                while ((read = await contentStream.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffered.Length + read > MaxTorrentBytes)
                    {
                        return TorrentDownloadResult.Failure(
                            $"Torrent file exceeded the {MaxTorrentBytes} byte ceiling while downloading.");
                    }

                    buffered.Write(chunk, 0, read);
                }

                contentBytes = buffered.ToArray();
            }

            if (contentBytes.Length == 0)
            {
                return TorrentDownloadResult.Failure("Downloaded torrent file is empty");
            }

            // Valid torrent files start with 'd' (bencode dictionary). If not,
            // detect an HTML error page so the user gets a useful message.
            if (contentBytes[0] != (byte)'d')
            {
                var preview = Encoding.UTF8.GetString(contentBytes, 0, Math.Min(contentBytes.Length, 100));
                if (preview.TrimStart().StartsWith("<", StringComparison.OrdinalIgnoreCase) ||
                    preview.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                    preview.Contains("<html", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("[Torrent Download] Indexer returned HTML instead of torrent file. Preview: {Preview}",
                        preview.Length > 50 ? preview.Substring(0, 50) + "..." : preview);
                    return TorrentDownloadResult.Failure(
                        "Indexer returned an HTML page instead of a torrent file. " +
                        "The torrent link may have expired or the indexer session timed out. " +
                        "Try re-testing the indexer in Prowlarr.");
                }

                logger.LogWarning("[Torrent Download] Downloaded data doesn't appear to be a valid torrent file. First byte: 0x{FirstByte:X2}",
                    contentBytes[0]);
            }

            string? filename = null;
            if (response.Content.Headers.ContentDisposition?.FileName != null)
            {
                filename = response.Content.Headers.ContentDisposition.FileName.Trim('"');
            }
            if (string.IsNullOrEmpty(filename))
            {
                filename = uri.Segments.LastOrDefault()?.TrimEnd('/');
                if (!string.IsNullOrEmpty(filename) && !filename.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
                {
                    filename += ".torrent";
                }
            }
            filename ??= "download.torrent";

            logger.LogInformation("[Torrent Download] Successfully downloaded torrent: {Size} bytes, filename: {Filename}",
                contentBytes.Length, filename);

            return TorrentDownloadResult.Success(contentBytes, filename);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("[Torrent Download] Network error downloading torrent: {Error}", SecretRedactor.Message(ex.ToString()));
            return TorrentDownloadResult.Failure($"Network error downloading torrent: {SecretRedactor.Message(ex.Message)}");
        }
        catch (TaskCanceledException)
        {
            logger.LogError("[Torrent Download] Torrent download timed out");
            return TorrentDownloadResult.Failure("Torrent download timed out. The indexer may be slow or unreachable.");
        }
        catch (UriFormatException ex)
        {
            logger.LogError("[Torrent Download] Invalid URL from indexer: {Error}. URL: {Url}",
                SecretRedactor.Message(ex.ToString()), SecretRedactor.Url(torrentUrl.Length > 100 ? torrentUrl.Substring(0, 100) + "..." : torrentUrl));
            return TorrentDownloadResult.Failure(
                "Indexer returned an invalid download URL. The indexer may be misconfigured or returning malformed links. " +
                "Try a different indexer or check the indexer settings in Prowlarr.");
        }
        catch (Exception ex)
        {
            logger.LogError("[Torrent Download] Unexpected error downloading torrent: {Error}", SecretRedactor.Message(ex.ToString()));
            return TorrentDownloadResult.Failure($"Error downloading torrent: {SecretRedactor.Message(ex.Message)}");
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <summary>
    /// Sends a GET for an indexer link and follows redirects by hand. Each hop
    /// gets the indexer TLS policy. Only http and https hops are followed.
    /// A redirect to a magnet link stops the walk. The caller owns and must
    /// dispose the returned response, which has only its headers read.
    /// </summary>
    internal static async Task<RedirectFetch> FetchFollowingRedirectsAsync(
        Uri uri, bool skipSslValidation, IHttpClientFactory httpClientFactory, ILogger logger, string accept, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));

        var response = await (await CreateClientAsync(httpClientFactory, skipSslValidation, uri, ct))
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        var currentUri = uri;
        var redirectCount = 0;
        const int maxRedirects = 5;
        while ((response.StatusCode == HttpStatusCode.Redirect ||
                response.StatusCode == HttpStatusCode.MovedPermanently ||
                response.StatusCode == HttpStatusCode.Found ||
                response.StatusCode == HttpStatusCode.SeeOther ||
                response.StatusCode == HttpStatusCode.TemporaryRedirect ||
                response.StatusCode == HttpStatusCode.PermanentRedirect) &&
               redirectCount < maxRedirects)
        {
            var location = response.Headers.Location?.ToString();
            if (string.IsNullOrEmpty(location))
            {
                logger.LogWarning("[Torrent Download] Redirect response without Location header");
                break;
            }

            // The case this resolver exists for: a redirect to a magnet link.
            if (location.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("[Torrent Download] Redirect to magnet link detected");
                response.Dispose();
                return RedirectFetch.Magnet(location);
            }

            Uri redirectUri;
            if (Uri.TryCreate(location, UriKind.Absolute, out redirectUri!))
            {
                // Absolute URL - use as-is
            }
            else if (Uri.TryCreate(currentUri, location, out redirectUri!))
            {
                // Relative URL - resolve against the current hop
            }
            else
            {
                logger.LogWarning("[Torrent Download] Invalid redirect URL from indexer: {Location}",
                    SecretRedactor.Url(location.Length > 100 ? location.Substring(0, 100) + "..." : location));
                response.Dispose();
                return RedirectFetch.Failed(
                    "Indexer returned an invalid redirect URL. The indexer may be misconfigured.");
            }

            if (string.IsNullOrEmpty(redirectUri.Host) || redirectUri.Host.Contains(' '))
            {
                logger.LogWarning("[Torrent Download] Invalid hostname in redirect URL: {Host}", redirectUri.Host);
                response.Dispose();
                return RedirectFetch.Failed(
                    "Indexer redirect URL has an invalid hostname. The indexer may be misconfigured.");
            }

            if (redirectUri.Scheme != "http" && redirectUri.Scheme != "https")
            {
                logger.LogWarning("[Torrent Download] Unsupported redirect scheme: {Scheme}", redirectUri.Scheme);
                response.Dispose();
                return RedirectFetch.Failed($"Indexer redirected to an unsupported URL scheme: {redirectUri.Scheme}.");
            }

            logger.LogDebug("[Torrent Download] Following redirect ({Count}/{Max}): {Url}",
                redirectCount + 1, maxRedirects, SecretRedactor.Url(redirectUri.ToString()));

            response.Dispose();
            var redirectRequest = new HttpRequestMessage(HttpMethod.Get, redirectUri);
            redirectRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            redirectRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));
            response = await (await CreateClientAsync(httpClientFactory, skipSslValidation, redirectUri, ct))
                .SendAsync(redirectRequest, HttpCompletionOption.ResponseHeadersRead, ct);
            currentUri = redirectUri;
            redirectCount++;
        }

        if (redirectCount >= maxRedirects)
        {
            logger.LogWarning("[Torrent Download] Too many redirects ({Count}) - aborting", redirectCount);
            response.Dispose();
            return RedirectFetch.Failed("Too many redirects from indexer. The download link may be broken.");
        }

        return RedirectFetch.Ok(response);
    }

    internal sealed record RedirectFetch(HttpResponseMessage? Response, string? MagnetLink, string? Error)
    {
        public static RedirectFetch Ok(HttpResponseMessage response) => new(response, null, null);
        public static RedirectFetch Magnet(string link) => new(null, link, null);
        public static RedirectFetch Failed(string error) => new(null, null, error);
    }

    // The link is an indexer link. The indexer TLS policy decides, for each
    // hop, if the fetch can skip certificate validation.
    private static async Task<HttpClient> CreateClientAsync(IHttpClientFactory httpClientFactory, bool skipSslValidation, Uri uri, CancellationToken ct) =>
        httpClientFactory.CreateClient(await IndexerTlsPolicy.AllowsSkippingValidationAsync(skipSslValidation, uri, ct)
            ? "TorrentResolverSkipSsl"
            : "TorrentResolver");

    private static async Task<string> ReadErrorPreviewAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxErrorPreviewBytes];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += read;
        }

        return BoundedHttpContent.ResolveEncoding(content).GetString(buffer, 0, total);
    }
}

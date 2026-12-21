using System.Net;
using System.Net.Sockets;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

public static class IndexerTlsPolicy
{
    public static string ClientName(Indexer indexer)
    {
        if (!indexer.DisableSslCertificateValidation)
            return "IndexerClient";

        if (!Uri.TryCreate(indexer.Url, UriKind.Absolute, out var uri) ||
            !IsPrivateHttpsAddress(uri))
            throw new InvalidOperationException(
                "Certificate validation can only be disabled for an HTTPS URL with a private IPv4 address.");

        return "IndexerClientSkipSsl";
    }

    /// <summary>
    /// Decides if a fetch from an indexer link can skip certificate
    /// validation. The request must ask for it, and the link must use HTTPS.
    /// The host must be a private IPv4 address, or a name whose addresses
    /// are all on this machine or a private network.
    /// </summary>
    public static async Task<bool> AllowsSkippingValidationAsync(bool requested, Uri uri, CancellationToken ct)
    {
        if (!requested || uri.Scheme != Uri.UriSchemeHttps)
            return false;

        if (uri.HostNameType != UriHostNameType.Dns)
            return IsPrivateHttpsAddress(uri);

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct);
        }
        catch (SocketException)
        {
            return false;
        }

        return addresses.Length > 0 && addresses.All(a => !Sportarr.Api.Helpers.SsrfGuard.IsPublicAddress(a));
    }

    private static bool IsPrivateHttpsAddress(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !IPAddress.TryParse(uri.Host, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var octets = address.GetAddressBytes();
        return octets[0] == 10 ||
            octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31 ||
            octets[0] == 192 && octets[1] == 168;
    }
}

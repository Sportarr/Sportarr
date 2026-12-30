using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
using Novell.Directory.Ldap;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// The one class that talks to a directory server, behind the Novell
/// library. Every failure becomes a LdapDirectoryException with a code,
/// the detail of its cause, and one sentence for the person who sets LDAP
/// up. A message never holds a password.
/// </summary>
public sealed class NovellLdapDirectory : ILdapDirectory
{
    // Ten seconds to connect and ten seconds for each operation. A sign-in
    // makes two of these calls and each connects on its own. A directory
    // that answers slowly holds a login for up to about 50 seconds with
    // LDAPS or no encryption, and about 70 with StartTLS, where each of
    // the two connections also waits for the StartTLS answer. The tests
    // lower both values to prove the limits hold.
    internal int ConnectTimeoutMs { get; set; } = 10_000;
    internal int OperationTimeoutMs { get; set; } = 10_000;

    private readonly ILogger<NovellLdapDirectory>? _logger;

    public NovellLdapDirectory(ILogger<NovellLdapDirectory>? logger = null)
    {
        _logger = logger;
    }

    // A StartTLS connection that a silent server holds open. The library
    // gives no public way to end the stuck call, so the cleanup reaches its
    // private members. When too many stay behind, every new StartTLS attempt
    // fails at once, and the answer names the restart of Sportarr and LDAPS.
    // A counted connection can still end later and go off the count, but
    // nothing proves that a real server ends them. That is the last line of
    // defense, not the normal path.
    private const int StuckStartTlsLimit = 8;
    private const int CleanupWaitMs = 5_000;

    // The private members of the library that the cleanup and ForbidReconnect
    // reach: the transport of a connection, its write semaphore, and the host
    // that the library uses to connect again. A later package version that
    // moves one makes CloseTransport, the release, or ForbidReconnect return
    // false or do nothing, and the member test fails.
    private static readonly string[] TransportFieldNames =
        ["_inStream", "_outStream", "_socket", "_nonTlsBackup"];

    private const string ConnectionPropertyName = "Connection";
    private const string HostPropertyName = "Host";
    private const string SemaphoreOwnerFieldName = "_writeSemaphoreOwner";
    private const string FreeSemaphoreMethodName = "FreeWriteSemaphore";

    private static int _stuckStartTlsCount;
    private static int _pendingStartTlsCleanups;

    // Seen by the tests. Nothing here changes what the app does.
    internal static int StuckStartTlsCount => Volatile.Read(ref _stuckStartTlsCount);
    internal static int PendingStartTlsCleanups => Volatile.Read(ref _pendingStartTlsCleanups);

    internal static void ResetStuckStartTlsCount() => Volatile.Write(ref _stuckStartTlsCount, 0);

    // The test seam. When set, CloseTransport returns its result instead of
    // reaching the library. A test sets it to prove the count and the breaker.
    internal Func<LdapConnection, bool>? CloseTransportHook { get; set; }

    // The test seam for the write-semaphore release. Null frees the
    // semaphore through the library. A test sets it to a no-op to hold the
    // stuck calls while it proves the count and the breaker.
    internal Action<LdapConnection>? ReleaseSemaphoreHook { get; set; }

    // The test seam for the name lookup. Null reads the addresses through
    // DNS. A test sets it to prove the decision without the network.
    internal Func<string, CancellationToken, Task<IPAddress[]>>? Resolve { get; set; }

    // The test seam for ForbidReconnect. When set, ForbidReconnect returns
    // its result and does not reach the library. A test sets it to prove
    // the refusal and the warning without the library members.
    internal Func<LdapConnection, bool>? ForbidReconnectHook { get; set; }

    // The test seam for the end of the connect. Only a test sets it.
    // ConnectAsync awaits it at its very end, after ForbidReconnect, right
    // before it returns the connection. Null in the app.
    internal Func<LdapConnection, Task>? ConnectedHook { get; set; }

    /// <summary>
    /// The addresses the connection tries, in the order of the one
    /// lookup, and whether the connection takes a certificate with
    /// errors. Both come from the one read of the name before the
    /// connect, so the connect and the certificate callback can
    /// never see different addresses. A target that connects by name
    /// holds the host as its one address.
    /// </summary>
    internal sealed record LdapConnectTarget(bool AcceptCertificateErrors, IReadOnlyList<string> Addresses);

    // The search asks for two entries at most. Two is already ambiguous.
    private const int MaxSearchEntries = 2;
    private const int SearchTimeLimitSeconds = 10;

    // An ID of more than 256 characters is no ID. The ID of an account goes
    // into config.xml, and a longer value carries nothing the list needs.
    private const int MaxIdLength = 256;

    // objectGUID holds binary bytes, whatever the letter case of the name.
    private const string ObjectGuid = "objectGUID";

    // The front of an ID that comes from bytes. A text value that begins
    // with it in any letter case is no ID, because it could not be told
    // from the hex form.
    private const string HexPrefix = "hex:";

    // Throws on a byte sequence that no valid UTF-8 text holds.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public async Task<LdapLookup> FindAsync(LdapSettings settings, string username, CancellationToken ct)
    {
        CheckSearchAccount(settings);
        var connection = await ConnectAsync(settings, ct);
        using (connection)
        {
            await BindSearchAccountAsync(connection, settings, ct);
            return await SearchAsync(connection, settings, username, ct);
        }
    }

    /// <summary>
    /// A config.xml changed by hand can hold a search account with a name
    /// and no password, or a password and no name. A bind with a name and
    /// no password can read as anonymous (RFC 4513 5.1.2), so the search
    /// refuses these values before any contact.
    /// </summary>
    private static void CheckSearchAccount(LdapSettings settings)
    {
        if (settings.BindDn.Length > 0 && string.IsNullOrWhiteSpace(settings.BindPassword))
        {
            throw new LdapDirectoryException(LdapDirectoryException.SearchAccount,
                "Enter a bind password for the bind DN, or leave the bind DN empty to search anonymously.");
        }

        if (settings.BindDn.Length == 0 && settings.BindPassword.Length > 0)
        {
            throw new LdapDirectoryException(LdapDirectoryException.SearchAccount,
                "Enter a bind DN for the bind password, or leave the bind password empty.");
        }
    }

    public async Task<bool> BindAsync(LdapSettings settings, string dn, string password, CancellationToken ct)
    {
        // No password and no DN never goes out. A bind with a name and no
        // password can read as anonymous (RFC 4513 5.1.2 and 6.3.1), and a
        // directory can answer success to it, so false is the answer.
        if (string.IsNullOrWhiteSpace(dn) || string.IsNullOrWhiteSpace(password))
        {
            return false;
        }

        var connection = await ConnectAsync(settings, ct);
        using (connection)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(OperationTimeoutMs);
            try
            {
                await connection.BindAsync(dn, password, timeout.Token);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.InvalidCredentials)
            {
                // Invalid credentials is the one answer that is not a failure.
                return false;
            }
            catch (Exception ex)
            {
                throw new LdapDirectoryException(LdapDirectoryException.Other,
                    "The directory server returned an error that Sportarr did not expect.", ex);
            }
        }
    }

    /// <summary>
    /// The one read of the name, before any contact. It decides the
    /// addresses the connection tries and whether the connection takes a
    /// certificate with errors. With no encryption the connect goes to
    /// addresses of the own network only. The caller's token bounds the
    /// lookup.
    /// </summary>
    internal async Task<LdapConnectTarget> DecideTargetAsync(LdapSettings settings, CancellationToken ct)
    {
        // An IP address literal needs no lookup.
        var literal = IPAddress.TryParse(settings.Host, out var parsed) ? parsed : null;

        if (settings.Encryption == LdapSettings.None)
        {
            // The typed password and the directory answer travel in the
            // clear, so every address must be on the own network, as the
            // rules of the settings page ask. One address that is not local
            // is enough to refuse. The reverse of the SsrfGuard list would
            // let through ranges that are not the own network, such as the
            // carrier-grade NAT range, the documentation and test ranges,
            // multicast, and a 6to4 or NAT64 address that holds a private
            // address. IsLocalAddress names the own network directly. The
            // connect walks the addresses of the lookup, not the name.
            var addresses = literal is { } own
                ? new[] { own }
                : await ResolveAddressesAsync(settings.Host, ct);
            if (addresses.Length == 0 || addresses.Any(address => !CertificateValidationPolicy.IsLocalAddress(address)))
            {
                throw new LdapDirectoryException(LdapDirectoryException.Other,
                    $"The directory server at {settings.Host} is not on your own network, so Sportarr does not connect to it without encryption. Use LDAPS or StartTLS.");
            }

            return new LdapConnectTarget(false, AddressList(addresses));
        }

        // LDAPS and StartTLS. The decision follows the Certificate
        // Validation setting and the host, as the app's other TLS
        // connections read them.
        var mode = settings.CertificateValidation;
        if (string.Equals(mode, "disabled", StringComparison.OrdinalIgnoreCase))
        {
            return new LdapConnectTarget(true, [settings.Host]);
        }

        if (CertificateValidationPolicy.IsLoopbackHost(settings.Host))
        {
            // The host is localhost or a loopback literal. When every
            // address is a loopback address, the connection takes the
            // certificate as it is. The connect then walks the addresses of
            // the lookup. In every other case the connect goes to the name.
            var addresses = literal is { } own
                ? new[] { own }
                : await ResolveAddressesAsync(settings.Host, ct);
            if (addresses.Length > 0 && addresses.All(IPAddress.IsLoopback))
            {
                return new LdapConnectTarget(true, AddressList(addresses));
            }

            return new LdapConnectTarget(false, [settings.Host]);
        }

        if (string.Equals(mode, "disabledforlocaladdresses", StringComparison.OrdinalIgnoreCase))
        {
            // When every address is local, the connection takes the
            // certificate as it is. The connect then walks the addresses of
            // the lookup. In every other case the connect goes to the name.
            var addresses = literal is { } own
                ? new[] { own }
                : await ResolveAddressesAsync(settings.Host, ct);
            if (addresses.Length > 0 && addresses.All(CertificateValidationPolicy.IsLocalAddress))
            {
                return new LdapConnectTarget(true, AddressList(addresses));
            }

            return new LdapConnectTarget(false, [settings.Host]);
        }

        // Every other mode, also an unknown or empty one.
        return new LdapConnectTarget(false, [settings.Host]);
    }

    /// <summary>
    /// The addresses of the lookup as text, in the order of the lookup,
    /// each one time. When the lookup gives one address twice, the walk
    /// tries it once. The library has no way to take a list of addresses,
    /// so the connect walks the list itself.
    /// </summary>
    private static IReadOnlyList<string> AddressList(IPAddress[] addresses) =>
        addresses.Select(address => address.ToString()).Distinct().ToList();

    /// <summary>
    /// The rule of the certificate callback. It runs no lookup. In every
    /// mode the callback takes no error. It takes an error only when the
    /// one decision before the connect was yes.
    /// </summary>
    internal static bool TakesCertificate(SslPolicyErrors errors, LdapConnectTarget target) =>
        errors == SslPolicyErrors.None || target.AcceptCertificateErrors;

    /// <summary>
    /// The addresses of the name, through the test seam or through DNS.
    /// A lookup that fails ends before any contact, with one sentence
    /// for the person who sets LDAP up.
    /// </summary>
    private async Task<IPAddress[]> ResolveAddressesAsync(string host, CancellationToken ct)
    {
        try
        {
            var resolve = Resolve;
            return resolve != null
                ? await resolve(host, ct)
                : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
                $"The name {host} of the directory server could not be looked up.", ex);
        }
    }

    /// <summary>
    /// Connects, and starts TLS when the encryption asks for it. LDAPS uses
    /// TLS from the first byte. StartTLS connects plain and then starts TLS
    /// before any bind. None uses no TLS. The connect walks every address
    /// of the one lookup, because one address can refuse the connection
    /// while another address of the lookup would take it.
    /// </summary>
    private async Task<LdapConnection> ConnectAsync(LdapSettings settings, CancellationToken ct)
    {
        // The last line of defense. After too many StartTLS connections stayed
        // behind, every new StartTLS attempt fails at once. The answer names
        // the restart of Sportarr and LDAPS. The count can still heal when the
        // counted connections end, but nothing proves that a real server ends
        // them.
        if (settings.Encryption == LdapSettings.StartTls &&
            Volatile.Read(ref _stuckStartTlsCount) >= StuckStartTlsLimit)
        {
            throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
                $"The directory server at {settings.Host} did not answer earlier StartTLS requests, and Sportarr holds too many of them open. Restart Sportarr, or use LDAPS.");
        }

        var options = new LdapConnectionOptions();
        switch (settings.Encryption)
        {
            case LdapSettings.Ldaps:
                // LDAPS uses TLS from the first byte.
                options.UseSsl();
                break;
            case LdapSettings.StartTls:
                // Connect plain, then start TLS before any bind.
                break;
            case LdapSettings.None:
                break;
            default:
                // The rules refuse a value the code does not know, but a
                // hand-edited config can still hold one. Plain text with it
                // would send the password in the clear.
                throw new LdapDirectoryException(LdapDirectoryException.Other,
                    "The encryption value of the LDAP settings is not one that Sportarr knows. Set it to ldaps, starttls or none.");
        }

        // The one read of the name, before any contact. It decides the
        // addresses the connection tries and whether the connection takes
        // a certificate with errors, so the connect and the callback see
        // the same addresses. The lookup runs under the connect limit.
        // The addresses share that limit, so the deadline starts at the
        // same moment the limit does.
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(ConnectTimeoutMs);
        // The wall clock can jump. The monotonic count cannot, so the
        // walk keeps a true share of the connect limit.
        var deadline = Environment.TickCount64 + ConnectTimeoutMs;
        LdapConnectTarget target;
        try
        {
            target = await DecideTargetAsync(settings, connectTimeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller is gone. The lookup goes with it.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // The lookup ran to the connect limit.
            throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
                $"The name {settings.Host} of the directory server could not be looked up.", ex);
        }

        var connection = await ConnectEachAddressAsync(settings, target, options, deadline, connectTimeout.Token, ct);

        // The token starts after the walk, so StartTLS gets the whole
        // operation limit. The walk can use most of the connect limit.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OperationTimeoutMs);

        // True while the StartTLS flow is pending. The dispose of the
        // connection would block on the write semaphore the flow holds.
        var startTlsPending = false;
        try
        {
            if (settings.Encryption == LdapSettings.StartTls)
            {
                // StartTLS gets no working limit from the library. The
                // wait for the answer can run on the calling thread, and
                // the library's timeout thread deadlocks on the write
                // semaphore that the flow holds, so a server that takes
                // the connection and never answers would hold the wait
                // forever. The task gives the flow its own thread and the
                // race ends the wait at the operation limit.
                var startTls = Task.Run(() => connection.StartTlsAsync(timeout.Token));
                startTlsPending = true;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(OperationTimeoutMs);
                var finished = await Task.WhenAny(startTls, Task.Delay(Timeout.Infinite, wait.Token));
                if (finished != startTls && !startTls.IsCompleted)
                {
                    // The flow is stuck. Its dispose would block on the write
                    // semaphore it holds. Close the transport and free the
                    // semaphore off the request, so the stuck call ends and the
                    // connection goes away. The caller gets its answer now.
                    StartStuckStartTlsCleanup(connection, startTls, settings.Host);
                    if (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }

                    throw new TimeoutException("The directory did not answer the StartTLS request within the limit.");
                }

                try
                {
                    await startTls;
                }
                finally
                {
                    // The flow completed and released the semaphore.
                    startTlsPending = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller is gone. The half-open connection goes with it.
            // CloseTransport closes the socket that Dispose alone can leave
            // open, as it does when the LDAPS handshake failed before the
            // streams were set.
            if (!startTlsPending)
            {
                CloseTransport(connection);
                connection.Dispose();
            }

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!startTlsPending)
            {
                CloseTransport(connection);
                connection.Dispose();
            }

            throw MapConnectFailure(settings, ex);
        }

        // The library connects again in plain text for a bind when the
        // connection ends after the handshake and before the bind is
        // written. ForbidReconnect takes the host away so a second
        // connection cannot go out in the clear. StartTLS needs the host
        // for the handshake, so this runs after it. LDAPS and none run it
        // after the walk. The refusal stands outside the try block above,
        // so MapConnectFailure never replaces it.
        if (!ForbidReconnect(connection))
        {
            if (settings.Encryption == LdapSettings.StartTls)
            {
                // No bind may go out on this connection.
                CloseTransport(connection);
                connection.Dispose();
                throw new LdapDirectoryException(LdapDirectoryException.Other,
                    "Sportarr cannot use StartTLS with this version of its LDAP library. Use LDAPS.");
            }

            // LDAPS and none go on. A second connection of the library is
            // then of the same kind as the first one.
            _logger?.LogWarning(
                "[LDAP] Sportarr could not keep its LDAP library from connecting again by itself for the directory server at {Host}. A second connection would be of the same kind as the first one.",
                settings.Host);
        }

        var connected = ConnectedHook;
        if (connected != null)
        {
            await connected(connection);
        }

        return connection;
    }

    /// <summary>
    /// The walk through every address of the one lookup. Every address
    /// gets a new connection. The addresses share the connect limit.
    /// The first address that takes the connection ends the walk, and
    /// StartTLS then runs on that connection one time. A StartTLS that
    /// fails or that is stuck does not go to the next address.
    /// </summary>
    private async Task<LdapConnection> ConnectEachAddressAsync(LdapSettings settings, LdapConnectTarget target,
        LdapConnectionOptions options, long deadline, CancellationToken connectLimit, CancellationToken ct)
    {
        var addresses = target.Addresses;
        Exception? kept = null;
        for (var index = 0; index < addresses.Count; index++)
        {
            var timeLeftMs = deadline - Environment.TickCount64;
            if (timeLeftMs <= 0)
            {
                // The connect limit expired. No address gets a share of it.
                break;
            }

            var shareMs = AttemptShareMs(timeLeftMs, addresses.Count - index);
            var connection = NewConnection(settings, target, options);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(connectLimit);
            attempt.CancelAfter((int)Math.Min(shareMs, int.MaxValue));
            try
            {
                await connection.ConnectAsync(addresses[index], settings.Port, attempt.Token);
                return connection;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The caller is gone. The half-open connection goes with it
                // and the walk tries no other address.
                CloseTransport(connection);
                connection.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The address did not take the connection. Close it, keep
                // the failure, and walk to the next address.
                CloseTransport(connection);
                connection.Dispose();
                kept = KeepFailure(kept, ex);
            }
        }

        if (ct.IsCancellationRequested)
        {
            // The caller is gone. The answer is its cancellation, not
            // the failure of the addresses.
            throw new OperationCanceledException(ct);
        }

        throw MapConnectFailure(settings, kept);
    }

    /// <summary>
    /// Makes the connection for one address of the walk. Every address
    /// gets a new options object and a new connection, because a
    /// connection that failed the connect can hold a half-open
    /// transport and the walk must not carry it to the next address.
    /// </summary>
    private LdapConnection NewConnection(LdapSettings settings, LdapConnectTarget target, LdapConnectionOptions options)
    {
        var attemptOptions = new LdapConnectionOptions();
        if (options.Ssl)
        {
            // The switch in the connect decided LDAPS uses TLS from the
            // first byte.
            attemptOptions.UseSsl();
        }

        if (settings.Encryption != LdapSettings.None)
        {
            // The certificate check takes an error only when the
            // decision before the connect was yes. The callback runs
            // no lookup. Every address of the walk shares the one target.
            attemptOptions.ConfigureRemoteCertificateValidationCallback(
                (sender, certificate, chain, errors) => TakesCertificate(errors, target));
        }

        return new LdapConnection(attemptOptions)
        {
            // The library's own ConnectionTimeout races the caller token. When
            // that race won, the library nulled the socket and the socket
            // leaked. Leave the race off. The attempt token of the walk
            // bounds the connect and the handshake instead.
            ConnectionTimeout = 0,
            Constraints = new LdapConstraints { TimeLimit = OperationTimeoutMs, ReferralFollowing = false },
        };
    }

    /// <summary>
    /// The share of the connect limit that one address gets. The share
    /// divides the time left by the addresses the walk has not tried yet.
    /// One address gets the whole limit, as a single connect gets it. Two
    /// addresses split it, and the second gets what is left.
    /// </summary>
    internal static long AttemptShareMs(long timeLeftMs, int addressesLeft) => timeLeftMs / addressesLeft;

    /// <summary>
    /// The failure the walk keeps. The walk never replaces a TLS failure
    /// with a failure that is no TLS failure, so the person reads the
    /// certificate sentence when one address answered and its handshake
    /// failed. In every other case the walk keeps the newest failure.
    /// </summary>
    internal static Exception KeepFailure(Exception? kept, Exception next) =>
        kept != null && IsTlsFailure(kept) && !IsTlsFailure(next) ? kept : next;

    /// <summary>
    /// Ends a stuck StartTLS flow off the request. The person who signs in has
    /// already got the answer at the limit. The cleanup closes the transport,
    /// frees the write semaphore the stuck flow holds, waits at most five
    /// seconds for the flow, then disposes the connection or counts it as one
    /// that stayed behind. It never throws.
    /// </summary>
    private void StartStuckStartTlsCleanup(LdapConnection connection, Task startTls, string host)
    {
        Interlocked.Increment(ref _pendingStartTlsCleanups);
        _ = Task.Run(() => CleanupStuckStartTlsAsync(connection, startTls, host));
    }

    private async Task CleanupStuckStartTlsAsync(LdapConnection connection, Task startTls, string host)
    {
        try
        {
            if (!CloseTransport(connection))
            {
                // A library member is not where the code expects it, so the
                // transport stays open. Free the write semaphore anyway,
                // because it reaches another member and can still wake the
                // stuck call. The count takes the connection, and the
                // connection goes off the count if its task ever ends.
                ReleaseStuckWriteSemaphore(connection);
                CountStuckStartTls(host, startTls, connection);
                return;
            }

            // Closing the socket alone is not enough. The stuck flow holds the
            // library write semaphore, and the library timeout thread deadlocks
            // on it. Freeing the semaphore lets that timeout finish, which
            // wakes the stuck flow so the call ends.
            ReleaseStuckWriteSemaphore(connection);

            using var wait = new CancellationTokenSource(CleanupWaitMs);
            var finished = await Task.WhenAny(startTls, Task.Delay(Timeout.Infinite, wait.Token)).ConfigureAwait(false);
            if (finished != startTls && !startTls.IsCompleted)
            {
                CountStuckStartTls(host, startTls, connection);
                return;
            }

            try
            {
                await startTls.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The stuck call fails when it ends. That failure is expected
                // and is not an error to log.
            }

            connection.Dispose();
        }
        catch (Exception)
        {
            // The cleanup never throws off the request. A connection that could
            // not be cleaned counts as one that stayed behind.
            CountStuckStartTls(host, startTls, connection);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingStartTlsCleanups);
        }
    }

    private void CountStuckStartTls(string host, Task startTls, LdapConnection connection)
    {
        var count = Interlocked.Increment(ref _stuckStartTlsCount);
        _logger?.LogWarning(
            "[LDAP] The directory server at {Host} took a StartTLS connection and did not answer. {Count} connections have stayed open.",
            host, count);

        // A counted connection can still end later, for example when the
        // server closes it. When its task ends, take it off the count and
        // dispose the connection, and the stop lifts without a restart.
        // Nothing proves that a real server ends the connections, so the
        // answer does not promise it.
        _ = startTls.ContinueWith(ended =>
        {
            Interlocked.Decrement(ref _stuckStartTlsCount);
            try
            {
                connection.Dispose();
            }
            catch (Exception)
            {
                // The connection is already gone. There is nothing to do.
            }

            // The stuck call fails when it ends. Read the exception so the
            // runtime does not raise it as unobserved.
            _ = ended.Exception;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Closes the network transport under an LdapConnection. The library gives
    /// no public way, so this reaches the private Connection object and its
    /// streams and socket by reflection and closes them. It returns false when
    /// a member is not there, as in another library version. It never throws.
    /// </summary>
    private bool CloseTransport(LdapConnection connection)
    {
        var hook = CloseTransportHook;
        if (hook != null)
        {
            return hook(connection);
        }

        try
        {
            var libraryConnection = GetLibraryConnection(connection);
            if (libraryConnection == null)
            {
                return false;
            }

            var type = libraryConnection.GetType();
            foreach (var name in TransportFieldNames)
            {
                var field = type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
                if (field == null)
                {
                    return false;
                }

                (field.GetValue(libraryConnection) as IDisposable)?.Dispose();
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Frees the library write semaphore when a stuck StartTLS flow holds it, so
    /// the library timeout thread can finish and wake the stuck call. Best
    /// effort. It never throws. The cleanup counts the connection when the call
    /// does not end.
    /// </summary>
    private void ReleaseStuckWriteSemaphore(LdapConnection connection)
    {
        var hook = ReleaseSemaphoreHook;
        if (hook != null)
        {
            hook(connection);
            return;
        }

        try
        {
            var libraryConnection = GetLibraryConnection(connection);
            if (libraryConnection == null)
            {
                return;
            }

            var type = libraryConnection.GetType();
            var ownerField = type.GetField(SemaphoreOwnerFieldName, BindingFlags.NonPublic | BindingFlags.Instance);
            if (ownerField?.GetValue(libraryConnection) is int ownerId && ownerId != 0)
            {
                var method = type.GetMethod(FreeSemaphoreMethodName, BindingFlags.NonPublic | BindingFlags.Instance);
                method?.Invoke(libraryConnection, new object[] { ownerId });
            }
        }
        catch (Exception)
        {
            // Best effort. The cleanup counts the connection if it stays stuck.
        }
    }

    /// <summary>
    /// The library Connection object behind an LdapConnection, by reflection.
    /// Null when the private property is not there, as in another version.
    /// </summary>
    private static object? GetLibraryConnection(LdapConnection connection)
    {
        var property = typeof(LdapConnection).GetProperty(ConnectionPropertyName,
            BindingFlags.NonPublic | BindingFlags.Instance);
        return property?.GetValue(connection);
    }

    /// <summary>
    /// Keeps the library from connecting again in plain text for a bind.
    /// Two places of the library do that. The bind connects again when the
    /// connection has ended and the connection object still holds a host,
    /// and it sends the bind on that new connection. The write of a bind
    /// request does the same. Both connect without TLS, because the options
    /// of a StartTLS connection do not say SSL. ForbidReconnect takes the
    /// host away from the library's connection object, so neither can
    /// connect again. It returns true when the host reads null afterwards.
    /// It returns false when the object, the property or the set method is
    /// not there, or when anything throws. It never throws.
    /// </summary>
    private bool ForbidReconnect(LdapConnection connection)
    {
        var hook = ForbidReconnectHook;
        if (hook != null)
        {
            return hook(connection);
        }

        try
        {
            var libraryConnection = GetLibraryConnection(connection);
            if (libraryConnection == null)
            {
                return false;
            }

            var type = libraryConnection.GetType();
            var property = type.GetProperty(HostPropertyName,
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var setMethod = property?.GetSetMethod(nonPublic: true);
            if (property == null || setMethod == null)
            {
                return false;
            }

            setMethod.Invoke(libraryConnection, new object?[] { null });
            return property.GetValue(libraryConnection) == null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // The answer for a connect that no address took. The kept failure
    // is null when the connect limit expired before the first attempt.
    private static LdapDirectoryException MapConnectFailure(LdapSettings settings, Exception? ex) =>
        IsTlsFailure(ex)
            ? new LdapDirectoryException(LdapDirectoryException.Tls,
                $"The secure connection to {settings.Host} failed. If the directory has a certificate that this computer does not trust, see Certificate Validation in the advanced settings.",
                ex)
            : new LdapDirectoryException(LdapDirectoryException.Unreachable,
                $"The directory server at {settings.Host} did not answer. Check the host, the port and the encryption.",
                ex);

    /// <summary>
    /// True when the connection failed in the TLS handshake. A certificate
    /// that does not pass the check ends there, as it does for the HTTP
    /// clients of single sign-on.
    /// </summary>
    private static bool IsTlsFailure(Exception? exception)
    {
        for (Exception? cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException)
            {
                return true;
            }

            if (cause is LdapException ldap && ldap.ResultCode is LdapException.TlsNotSupported
                    or LdapException.SslHandshakeFailed or LdapException.SslProviderNotFound)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Binds with the search account. An empty bind DN is the anonymous
    /// bind (RFC 4511 4.2).
    /// </summary>
    private async Task BindSearchAccountAsync(LdapConnection connection, LdapSettings settings, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OperationTimeoutMs);
        try
        {
            await connection.BindAsync(settings.BindDn, settings.BindPassword, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (LdapException ex) when (ex.ResultCode == LdapException.InvalidCredentials)
        {
            throw new LdapDirectoryException(LdapDirectoryException.SearchAccount,
                "The directory refused the search account. Check the bind DN and the bind password.", ex);
        }
        catch (Exception ex)
        {
            throw new LdapDirectoryException(LdapDirectoryException.Other,
                "The directory server returned an error that Sportarr did not expect.", ex);
        }
    }

    /// <summary>
    /// Searches the base DN for the username. The search asks for the ID
    /// attribute only, in the subtree, at two entries at most.
    /// </summary>
    private async Task<LdapLookup> SearchAsync(LdapConnection connection, LdapSettings settings,
        string username, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OperationTimeoutMs);
        try
        {
            var results = await connection.SearchAsync(settings.BaseDn, LdapConnection.ScopeSub,
                LdapFilter.ForUser(settings.UserFilter, username), [settings.IdAttribute], typesOnly: false,
                SearchConstraints(), timeout.Token);

            var entries = await CollectEntriesAsync(results, MaxSearchEntries, timeout.Token);

            return entries.Count switch
            {
                0 => new LdapLookup.NotFound(),
                1 => LookupOf(entries[0], settings),
                _ => new LdapLookup.Ambiguous(),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LdapDirectoryException(LdapDirectoryException.Search,
                "The directory did not answer the search. Check the base DN and the user filter.", ex);
        }
    }

    /// <summary>
    /// Reads at most maxEntries entries from the search answer. A reference
    /// or a referral is not an entry. With referrals not followed, the
    /// library raises it as an LdapReferralException, and the loop skips
    /// it. Only entries count toward the limit.
    /// </summary>
    internal static async Task<List<LdapEntry>> CollectEntriesAsync(ILdapSearchResults results,
        int maxEntries, CancellationToken ct)
    {
        var entries = new List<LdapEntry>(maxEntries);
        while (entries.Count < maxEntries && await results.HasMoreAsync(ct))
        {
            try
            {
                entries.Add(await results.NextAsync(ct));
            }
            catch (LdapReferralException)
            {
                // Not an entry and never followed. The next read moves past it.
            }
        }

        return entries;
    }

    private LdapSearchConstraints SearchConstraints() => new()
    {
        MaxResults = MaxSearchEntries,
        ServerTimeLimit = SearchTimeLimitSeconds,
        TimeLimit = OperationTimeoutMs,
        ReferralFollowing = false,
    };

    /// <summary>
    /// The lookup of one entry. The ID is the text of the ID attribute.
    /// More than one value is no ID, because the order of the values is
    /// not fixed. An ID that comes from bytes takes the hex form, and a
    /// text value that begins with hex: in any letter case is no ID,
    /// because it could not be told from that form. An ID of more than
    /// 256 characters is no ID.
    /// </summary>
    internal static LdapLookup LookupOf(LdapEntry entry, LdapSettings settings)
    {
        var attribute = FindAttribute(entry, settings.IdAttribute);
        if (attribute == null || attribute.Size() != 1)
        {
            return new LdapLookup.NoId(entry.Dn);
        }

        var bytes = attribute.ByteValue;
        if (bytes == null || bytes.Length == 0)
        {
            return new LdapLookup.NoId(entry.Dn);
        }

        var id = IdOf(attribute.Name, bytes);
        return id == null || id.Length > MaxIdLength
            ? new LdapLookup.NoId(entry.Dn)
            : new LdapLookup.Found(entry.Dn, id);
    }

    /// <summary>
    /// The ID value of one attribute, or null when the value is no ID.
    /// An ID that comes from bytes takes the hex form. It does so when
    /// the attribute is objectGUID in any letter case, when the bytes are
    /// no valid UTF-8 text, or when the text is no text that config.xml
    /// can hold. A text value that begins with hex: in any letter case is
    /// no ID, because it could not be told from the hex form.
    /// </summary>
    private static string? IdOf(string attributeName, byte[] bytes)
    {
        var text = IsUtf8Text(bytes) ? Encoding.UTF8.GetString(bytes) : null;
        if (string.Equals(attributeName, ObjectGuid, StringComparison.OrdinalIgnoreCase) || text == null ||
            !SsoSettingsRules.IsStorableText(text))
        {
            return HexPrefix + Convert.ToHexString(bytes).ToLowerInvariant();
        }

        return text.StartsWith(HexPrefix, StringComparison.OrdinalIgnoreCase) ? null : text;
    }

    /// <summary>
    /// The attribute of the entry with the name of the settings. Attribute
    /// names are case-insensitive in LDAP, and the server may answer with
    /// another letter case than the settings hold.
    /// </summary>
    private static LdapAttribute? FindAttribute(LdapEntry entry, string name)
    {
        if (entry.TryGet(name, out var attribute))
        {
            return attribute;
        }

        foreach (var candidate in entry.GetAttributeSet())
        {
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsUtf8Text(byte[] bytes)
    {
        try
        {
            _ = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
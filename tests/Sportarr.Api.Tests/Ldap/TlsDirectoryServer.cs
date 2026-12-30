using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// A server that speaks TLS and a little LDAP. It listens on 127.0.0.1
/// and takes every connection that arrives. A test sets what it does with
/// a connection: ldaps, starttls or none, whether it closes the socket as
/// soon as the handshake finishes or waits for SignalClose, and the result
/// code of a bind answer. It records the connections, the bytes each one
/// read outside TLS, and the bind requests it read inside or outside TLS.
/// </summary>
internal sealed class TlsDirectoryServer : IAsyncDisposable
{
    private const byte BindRequestOp = 0x60;
    private const byte ExtendedRequestOp = 0x77;
    private const byte UnbindRequestOp = 0x42;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _closeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly X509Certificate2 _certificate;
    private readonly List<TcpClient> _clients = [];
    private readonly List<ConnectionState> _connections = [];
    private readonly List<Task> _handlers = [];
    private readonly object _gate = new();
    private readonly Task _accepting;

    public TlsDirectoryServer(string encryption)
    {
        Encryption = encryption;
        _certificate = MakeCertificate();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = AcceptLoopAsync();
    }

    /// <summary>ldaps, starttls or none. The test sets it at construction.</summary>
    public string Encryption { get; }

    public int Port { get; }

    /// <summary>For starttls: close the socket as soon as the handshake finishes.</summary>
    public bool CloseAfterHandshake { get; set; }

    /// <summary>For starttls: finish the handshake, then wait for SignalClose and end the connection.</summary>
    public bool CloseWhenSignaled { get; set; }

    /// <summary>The result code the server puts in a bind answer. Zero by default.</summary>
    public int BindResult { get; set; }

    /// <summary>
    /// Ends the connection that CloseWhenSignaled holds after its
    /// handshake. A call before the wait and more than one call are safe.
    /// </summary>
    public void SignalClose() => _closeSignal.TrySetResult();

    /// <summary>One connection's record. The bytes it read outside TLS, and the bind requests it read.</summary>
    public sealed record ConnectionLog(IReadOnlyList<byte> PlainBytesOutsideTls, int BindRequestsRead);

    public int ConnectionCount
    {
        get { lock (_gate) return _connections.Count; }
    }

    /// <summary>A snapshot of every connection record, in the order the connections arrived.</summary>
    public IReadOnlyList<ConnectionLog> Connections
    {
        get { lock (_gate) return _connections.Select(state => new ConnectionLog(state.Plain.ToArray(), state.BindRequests)).ToArray(); }
    }

    /// <summary>The bind requests the server read, inside or outside TLS, over every connection.</summary>
    public int BindRequestCount
    {
        get { lock (_gate) return _connections.Sum(state => state.BindRequests); }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var state = new ConnectionState();
            Task handler;
            lock (_gate)
            {
                _connections.Add(state);
                _clients.Add(client);
                handler = Task.Run(() => HandleConnectionAsync(client, state));
                _handlers.Add(handler);
            }
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, ConnectionState state)
    {
        try
        {
            var stream = client.GetStream();
            if (Encryption == LdapSettings.Ldaps)
            {
                // TLS from the first byte. Every byte stays inside TLS.
                using var ssl = new SslStream(stream, false);
                await ssl.AuthenticateAsServerAsync(_certificate);
                await MessageLoopAsync(ssl, state, recordPlain: false);
            }
            else if (Encryption == LdapSettings.StartTls)
            {
                await HandleStartTlsAsync(client, stream, state);
            }
            else
            {
                // None. The server reads every byte outside TLS.
                await MessageLoopAsync(stream, state, recordPlain: true);
            }
        }
        catch (Exception)
        {
            // The connection ended: the client closed, a handshake failed,
            // or the test disposed the server. None of these is an error.
        }
        finally
        {
            try { client.Close(); } catch (Exception) { /* already gone */ }
        }
    }

    private async Task HandleStartTlsAsync(TcpClient client, NetworkStream stream, ConnectionState state)
    {
        // Read one LDAP message from the plain stream and record its
        // bytes, then answer it as an extended response with success.
        var request = await ReadMessageAsync(stream);
        if (request != null)
        {
            lock (_gate) { state.Plain.Write(request.Raw); }
            await WriteExtendedResponseAsync(stream, request.MessageId);
        }

        // The TLS handshake, as the server.
        using var ssl = new SslStream(stream, false);
        await ssl.AuthenticateAsServerAsync(_certificate);

        if (CloseAfterHandshake)
        {
            // The socket closes as soon as the handshake finishes. The
            // finally of the caller closes the client.
            return;
        }

        if (CloseWhenSignaled)
        {
            // The test calls SignalClose after the client finished
            // StartTLS, so the end has a fixed order. Dispose completes
            // the signal too, so a test that never signals cannot hang.
            // The return disposes the TLS stream. The finally of the
            // caller closes the socket.
            await _closeSignal.Task;
            return;
        }

        await MessageLoopAsync(ssl, state, recordPlain: false);
    }

    private async Task MessageLoopAsync(Stream stream, ConnectionState state, bool recordPlain)
    {
        while (true)
        {
            LdapMessage? request;
            try
            {
                request = await ReadMessageAsync(stream);
            }
            catch (Exception)
            {
                // The read failed. The connection is gone.
                break;
            }

            if (request == null)
            {
                // End of stream. The client closed.
                break;
            }

            if (recordPlain)
            {
                lock (_gate) { state.Plain.Write(request.Raw); }
            }

            if (request.Operation == BindRequestOp)
            {
                lock (_gate) { state.BindRequests++; }
                await WriteBindResponseAsync(stream, request.MessageId);
            }
            else if (request.Operation == UnbindRequestOp)
            {
                return;
            }
            else if (request.Operation == ExtendedRequestOp)
            {
                await WriteExtendedResponseAsync(stream, request.MessageId);
            }
            else
            {
                // A search request or another operation. No test in this
                // class reaches one after a bind. End the connection.
                return;
            }
        }
    }

    /// <summary>
    /// Reads one byte, or returns -1 at end of stream.
    /// </summary>
    private static async Task<int> ReadByteAsync(Stream stream)
    {
        var buffer = new byte[1];
        int read = await stream.ReadAsync(buffer);
        return read == 0 ? -1 : buffer[0];
    }

    /// <summary>
    /// Reads one LDAP message: a SEQUENCE with a message ID and an
    /// operation. Returns null at end of stream. The raw bytes of the
    /// whole message come back, so the server can record what it read
    /// outside TLS.
    /// </summary>
    private static async Task<LdapMessage?> ReadMessageAsync(Stream stream)
    {
        int tag = await ReadByteAsync(stream);
        if (tag == -1)
        {
            return null;
        }

        if (tag != 0x30)
        {
            // Not a SEQUENCE. The message is malformed, so end the connection.
            return null;
        }

        var raw = new MemoryStream();
        raw.WriteByte((byte)tag);

        int lenByte = await ReadByteAsync(stream);
        if (lenByte == -1)
        {
            return null;
        }

        raw.WriteByte((byte)lenByte);
        int length;
        if (lenByte < 0x80)
        {
            length = lenByte;
        }
        else if (lenByte == 0x81)
        {
            int b = await ReadByteAsync(stream);
            if (b == -1)
            {
                return null;
            }

            raw.WriteByte((byte)b);
            length = b;
        }
        else if (lenByte == 0x82)
        {
            int b1 = await ReadByteAsync(stream);
            int b2 = await ReadByteAsync(stream);
            if (b1 == -1 || b2 == -1)
            {
                return null;
            }

            raw.WriteByte((byte)b1);
            raw.WriteByte((byte)b2);
            length = (b1 << 8) | b2;
        }
        else
        {
            // A long form the server does not handle.
            return null;
        }

        var body = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(body.AsMemory(offset, length - offset));
            if (read == 0)
            {
                // End of stream in the middle of a message.
                return null;
            }

            offset += read;
        }

        raw.Write(body);
        var rawBytes = raw.ToArray();

        // The body starts with the message ID INTEGER: 02 <n> <n bytes>.
        if (length < 3 || body[0] != 0x02)
        {
            return new LdapMessage(rawBytes, [], length > 0 ? body[0] : (byte)0);
        }

        int idLen = body[1];
        if (2 + idLen > length)
        {
            return new LdapMessage(rawBytes, body, 0);
        }

        var messageId = body[..(2 + idLen)];
        byte operation = 2 + idLen < length ? body[2 + idLen] : (byte)0;
        return new LdapMessage(rawBytes, messageId, operation);
    }

    /// <summary>
    /// A bind response with the test's result code: 30 &lt;length&gt;
    /// &lt;message ID&gt; 61 07 0A 01 &lt;code&gt; 04 00 04 00.
    /// </summary>
    private async Task WriteBindResponseAsync(Stream stream, byte[] messageId)
    {
        var response = new byte[messageId.Length + 11];
        int i = 0;
        response[i++] = 0x30;
        response[i++] = (byte)(messageId.Length + 9);
        messageId.CopyTo(response, i);
        i += messageId.Length;
        response[i++] = 0x61;
        response[i++] = 0x07;
        response[i++] = 0x0A;
        response[i++] = 0x01;
        response[i++] = (byte)BindResult;
        response[i++] = 0x04;
        response[i++] = 0x00;
        response[i++] = 0x04;
        response[i++] = 0x00;
        await stream.WriteAsync(response);
        await stream.FlushAsync();
    }

    /// <summary>
    /// An extended response with success: 30 &lt;length&gt; &lt;message ID&gt;
    /// 78 07 0A 01 00 04 00 04 00.
    /// </summary>
    private async Task WriteExtendedResponseAsync(Stream stream, byte[] messageId)
    {
        var response = new byte[messageId.Length + 11];
        int i = 0;
        response[i++] = 0x30;
        response[i++] = (byte)(messageId.Length + 9);
        messageId.CopyTo(response, i);
        i += messageId.Length;
        response[i++] = 0x78;
        response[i++] = 0x07;
        response[i++] = 0x0A;
        response[i++] = 0x01;
        response[i++] = 0x00;
        response[i++] = 0x04;
        response[i++] = 0x00;
        response[i++] = 0x04;
        response[i++] = 0x00;
        await stream.WriteAsync(response);
        await stream.FlushAsync();
    }

    /// <summary>
    /// A self-signed certificate for CN=localhost. The method exports it as
    /// PFX and loads it again, so the private key works for a server on
    /// every operating system.
    /// </summary>
    private static X509Certificate2 MakeCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var signed = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(signed.Export(X509ContentType.Pfx, "p"), "p",
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();

        // A handler that waits for the signal ends here, so a test that
        // never calls SignalClose cannot hold the dispose.
        _closeSignal.TrySetResult();

        TcpClient[] clients;
        Task[] handlers;
        lock (_gate)
        {
            clients = _clients.ToArray();
            handlers = _handlers.ToArray();
        }

        foreach (var client in clients)
        {
            try { client.Dispose(); } catch (Exception) { /* already gone */ }
        }

        // Closing the clients ends the handlers. Wait a moment for them so
        // a stuck handshake cannot hold the dispose.
        var drained = Task.WhenAll(handlers.Append(_accepting));
        await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(5)));

        _certificate.Dispose();
        _stop.Dispose();
    }

    private sealed class ConnectionState
    {
        public MemoryStream Plain { get; } = new();
        public int BindRequests;
    }

    private sealed record LdapMessage(byte[] Raw, byte[] MessageId, byte Operation);
}
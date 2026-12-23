using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Telemetry;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>One request the loopback server read: method, target, headers, the connection it came on and when (by its clock).</summary>
public sealed record ServedRequest(string Method, string Target, IReadOnlyDictionary<string, string> Headers, int Connection, DateTimeOffset At)
{
    public string Path => Target.Split('?')[0];

    public string? UserAgent => Headers.GetValueOrDefault("User-Agent");
}

/// <summary>How the server answers: normally, never (holds the request open), or headers then a stalled body.</summary>
public enum ServeMode
{
    Normal,
    NeverAnswer,
    StallBody,

    /// <summary>Chunked, with no Content-Length: the body as one chunk, then the body never ends.</summary>
    ChunkedThenStall,

    /// <summary>Announces a Content-Length a million bytes larger than the body it sends, then stalls.</summary>
    AnnounceLargeThenStall,
}

/// <summary>A response the loopback server writes.</summary>
public sealed record ServedResponse(int Status, string Body = "", string? Location = null, ServeMode Mode = ServeMode.Normal, string Charset = "utf-8")
{
    public static ServedResponse Ok(string body) => new(200, body);

    public static ServedResponse Redirect(string location, int status = 302) => new(status, string.Empty, location);
}

/// <summary>
/// A raw HTTP/1.1 server on a loopback port (optionally TLS) with keep-alive, which records every request and
/// connection and can stall before the headers or in the middle of the body.
/// </summary>
public sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<ServedRequest> _requests = new();
    private readonly Func<ServedRequest, ServedResponse> _respond;
    private readonly X509Certificate2? _certificate;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Task _loop;
    private int _connections;

    public LoopbackHttpServer(Func<ServedRequest, ServedResponse> respond, X509Certificate2? certificate = null, TimeProvider? clock = null)
    {
        _respond = respond;
        _certificate = certificate;
        var time = clock ?? TimeProvider.System;
        _clock = time.GetUtcNow;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public IReadOnlyList<ServedRequest> Requests => _requests.ToArray();

    public int Connections => Volatile.Read(ref _connections);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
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
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            var id = Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeConnectionAsync(client, id));
        }
    }

    private async Task ServeConnectionAsync(TcpClient client, int connection)
    {
        using (client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (_certificate is not null)
                {
                    var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                    await tls.AuthenticateAsServerAsync(_certificate);
                    stream = tls;
                }

                await using (stream)
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var head = await ReadHeadAsync(stream, _stop.Token);
                        if (head is null)
                        {
                            return;
                        }

                        var lines = head.Split("\r\n");
                        var requestLine = lines[0].Split(' ');
                        var headers = lines.Skip(1)
                            .Where(l => l.Contains(':', StringComparison.Ordinal))
                            .Select(l => (Key: l[..l.IndexOf(':', StringComparison.Ordinal)], Value: l[(l.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim()))
                            .GroupBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(h => h.Value)), StringComparer.OrdinalIgnoreCase);
                        var request = new ServedRequest(requestLine[0], requestLine[1], headers, connection, _clock());
                        _requests.Enqueue(request);
                        var response = _respond(request);
                        if (response.Mode == ServeMode.NeverAnswer)
                        {
                            await Task.Delay(Timeout.Infinite, _stop.Token);
                        }

                        var body = Encoding.UTF8.GetBytes(response.Body);
                        var length = response.Mode switch
                        {
                            ServeMode.StallBody => body.Length + 1000,
                            ServeMode.AnnounceLargeThenStall => body.Length + 1_000_000,
                            _ => body.Length,
                        };
                        var builder = new StringBuilder()
                            .Append(System.Globalization.CultureInfo.InvariantCulture, $"HTTP/1.1 {response.Status} Status\r\n");
                        if (response.Mode == ServeMode.ChunkedThenStall)
                        {
                            builder.Append("Transfer-Encoding: chunked\r\n");
                            body = [.. Encoding.ASCII.GetBytes(body.Length.ToString("x", System.Globalization.CultureInfo.InvariantCulture) + "\r\n"), .. body, .. "\r\n"u8.ToArray()];
                        }
                        else
                        {
                            builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Content-Length: {length}\r\n");
                        }

                        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Content-Type: text/plain; charset={response.Charset}\r\n");
                        if (response.Location is not null)
                        {
                            builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Location: {response.Location}\r\n");
                        }

                        builder.Append("\r\n");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), _stop.Token);
                        await stream.WriteAsync(body, _stop.Token);
                        await stream.FlushAsync(_stop.Token);
                        if (response.Mode is ServeMode.StallBody or ServeMode.ChunkedThenStall or ServeMode.AnnounceLargeThenStall)
                        {
                            await Task.Delay(Timeout.Infinite, _stop.Token);
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    private static async Task<string?> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, cancellationToken);
            if (read == 0)
            {
                return null;
            }

            bytes.Add(one[0]);
            var count = bytes.Count;
            if (count >= 4 && bytes[count - 4] == '\r' && bytes[count - 3] == '\n' && bytes[count - 2] == '\r' && bytes[count - 1] == '\n')
            {
                return Encoding.ASCII.GetString([.. bytes]).TrimEnd('\r', '\n');
            }
        }
    }

    /// <summary>A self-signed server certificate for <paramref name="host"/>, for the HTTPS case.</summary>
    public static X509Certificate2 SelfSignedCertificate(string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }
}

/// <summary>
/// A resolver with a fixed host-to-address map that counts lookups per host and fails like DNS (host not found) for
/// any host it doesn't know; it never falls back to the system resolver.
/// </summary>
public sealed class StrictHostResolver : TelemetryHostResolver
{
    private readonly Dictionary<string, IPAddress[]> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _lookups = new();
    private Task? _firstLookupGate;

    public StrictHostResolver HoldFirstLookup(Task gate)
    {
        _firstLookupGate = gate;
        return this;
    }

    public StrictHostResolver Map(string host, params string[] addresses)
    {
        _hosts[host] = addresses.Select(IPAddress.Parse).ToArray();
        return this;
    }

    public IReadOnlyList<string> Lookups => _lookups.ToArray();

    public int LookupsOf(string host) => Lookups.Count(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase));

    public override async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        _lookups.Enqueue(host);
        if (Interlocked.Exchange(ref _firstLookupGate, null) is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }

        return _hosts.TryGetValue(host, out var addresses)
            ? addresses
            : throw new SocketException((int)SocketError.HostNotFound);
    }
}

/// <summary>
/// Records every endpoint the fetcher asks it to connect to, then connects to the loopback listener on the same port:
/// the fetcher still decides (and vets) the address; this only stands in for the route to it.
/// </summary>
public sealed class RecordingConnector : ISourceConnector
{
    private readonly ConcurrentQueue<IPEndPoint> _calls = new();

    public IReadOnlyList<IPEndPoint> Calls => _calls.ToArray();

    public async ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        _calls.Enqueue(endpoint);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endpoint.Port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

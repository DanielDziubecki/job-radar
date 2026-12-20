using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using JobRadar.Core.Telemetry;

namespace JobRadar.Api.Tests.Support;

/// <summary>Network stand-ins the telemetry and rating tests share: a fixed resolver, a port-scoped proxy and a counting listener.</summary>
public static class TestNetwork
{
    /// <summary>A non-loopback address of this machine, or a documentation address (TEST-NET-1) when it has none.</summary>
    public static IPAddress NonLoopbackAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
        ?? IPAddress.Parse("192.0.2.1");
}

/// <summary>Answers one host name with fixed addresses (as a hijacked or misconfigured resolver would) and counts lookups.</summary>
public sealed class FixedHostResolver(string fixedHost, params IPAddress[] addresses) : TelemetryHostResolver
{
    private int _lookups;

    public int Lookups => Volatile.Read(ref _lookups);

    public override Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _lookups);
        return string.Equals(host, fixedHost, StringComparison.OrdinalIgnoreCase)
            ? Task.FromResult(addresses)
            : base.ResolveAsync(host, cancellationToken);
    }
}

/// <summary>A proxy that sends only requests for one loopback port to <paramref name="proxy"/> and bypasses the rest.</summary>
public sealed class OnlyPortProxy(Uri proxy, int port) : IWebProxy
{
    public ICredentials? Credentials { get; set; }

    public Uri? GetProxy(Uri destination) => proxy;

    public bool IsBypassed(Uri host) => host.Port != port;
}

/// <summary>A loopback TCP listener standing in for a proxy: it counts connections and closes them.</summary>
public sealed class RecordingTcpProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private int _connections;

    public RecordingTcpProxy()
        : this(IPAddress.Loopback, 0)
    {
    }

    private RecordingTcpProxy(IPAddress address, int port)
    {
        _listener = new TcpListener(address, port);
        _listener.Start();
        var bound = (IPEndPoint)_listener.LocalEndpoint;
        Address = new Uri($"http://{bound.Address}:{bound.Port}");
        _ = Task.Run(AcceptLoopAsync);
    }

    public Uri Address { get; }

    /// <summary>Listens on <paramref name="address"/>:<paramref name="port"/>, or returns null when this machine can't bind it.</summary>
    public static RecordingTcpProxy? TryListenOn(IPAddress address, int port)
    {
        try
        {
            return new RecordingTcpProxy(address, port);
        }
        catch (SocketException)
        {
            return null;
        }
    }

    public int Connections => Volatile.Read(ref _connections);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }
}

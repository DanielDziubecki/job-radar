using System.Net;

namespace JobRadar.Core.Telemetry;

/// <summary>
/// Resolves an exporter endpoint's host name to addresses. The default asks the system resolver; a host
/// (or a test) can register its own. Plain HTTP Langfuse export connects only to the loopback addresses it returns.
/// </summary>
public class TelemetryHostResolver
{
    /// <summary>The addresses <paramref name="host"/> resolves to.</summary>
    public virtual Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);
}

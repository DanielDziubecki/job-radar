using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobRadar.Core.Ingestion;

/// <summary>Opens the TCP connection to an endpoint the fetcher has already vetted. A test can route it elsewhere.</summary>
public interface ISourceConnector
{
    /// <summary>Connects to <paramref name="endpoint"/> and returns the stream.</summary>
    ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken);
}

/// <summary>The default connector: a plain TCP socket to the vetted endpoint.</summary>
public sealed class SocketSourceConnector : ISourceConnector
{
    /// <inheritdoc />
    public async ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>
/// How long one request hop may take (resolution, connect, headers and body), how many redirects are followed and how
/// many body bytes one response may have.
/// </summary>
public sealed record SourceFetchLimits(TimeSpan Timeout, int MaxRedirects, long MaxResponseBytes = SourceFetchLimits.DefaultMaxResponseBytes)
{
    /// <summary>The default body cap: 32 MiB.</summary>
    public const long DefaultMaxResponseBytes = 32L * 1024 * 1024;

    /// <summary>30 seconds per hop, 5 redirects and 32 MiB per response.</summary>
    public static SourceFetchLimits Default { get; } = new(TimeSpan.FromSeconds(30), 5);
}

/// <summary>
/// A source fetch that failed. It carries only a fixed reason code (<see cref="Reasons"/>) and, for
/// <see cref="Reasons.HttpStatus"/>, the status number: never the URL, a header, the body or an inner exception.
/// </summary>
public sealed class SourceFetchFailedException : Exception
{
    /// <summary>Creates the failure for <paramref name="reason"/> and, when there was a response, its status.</summary>
    public SourceFetchFailedException(string reason, int? status = null)
        : base(status is { } code
            ? $"The source fetch failed ({reason}, HTTP status {code})."
            : $"The source fetch failed ({reason}).")
    {
        Reason = reason;
        Status = status;
    }

    /// <summary>The fixed reason code.</summary>
    public string Reason { get; }

    /// <summary>The HTTP status, when the failure is <see cref="Reasons.HttpStatus"/>.</summary>
    public int? Status { get; }

    /// <summary>The fixed reason codes.</summary>
    public static class Reasons
    {
        /// <summary>The host is, or resolves to, an address that is not public.</summary>
        public const string NonPublic = "non_public";

        /// <summary>The URL is not http or https.</summary>
        public const string BadScheme = "bad_scheme";

        /// <summary>The URL carries user info (credentials).</summary>
        public const string Credentials = "credentials";

        /// <summary>A hop took longer than the timeout.</summary>
        public const string Timeout = "timeout";

        /// <summary>More redirects than the limit.</summary>
        public const string RedirectLimit = "redirect_limit";

        /// <summary>The final response was not a success.</summary>
        public const string HttpStatus = "http_status";

        /// <summary>The response body is larger than the cap (announced or read).</summary>
        public const string ResponseTooLarge = "response_too_large";

        /// <summary>Resolution, connection, TLS or reading failed.</summary>
        public const string Transport = "transport";
    }
}

internal interface IPublicSourceFetcher : IDisposable
{
    Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken);
}

/// <summary>
/// The shared HTTP fetcher of one source: one instance per source. Every URL it is given (initial, redirect or next
/// page) must be http(s) without user info; its host is resolved once per hop through the
/// <see cref="TelemetryHostResolver"/> and every returned address must be public, and the connection goes only to those
/// vetted addresses (no proxy, no second resolution). Redirects are followed by hand under the same policy. Every
/// request sends the configured user agent and starts at least 60/RateLimit seconds after the previous one.
/// Failures throw <see cref="SourceFetchFailedException"/>; caller cancellation propagates unchanged. Its requests are
/// marked so automatic HTTP tracing skips them; its own span and log record the source name and outcome only.
/// </summary>
public sealed partial class PublicSourceFetcher : IPublicSourceFetcher
{
    /// <summary>The name of the fetcher's own span.</summary>
    public const string ActivityName = "ingestion.fetch";

    /// <summary>Marks a request as the fetcher's, so automatic HTTP tracing skips it (<see cref="IsFetcherRequest"/>).</summary>
    private static readonly HttpRequestOptionsKey<bool> FetcherRequestKey = new("JobRadar.SourceFetch");

    /// <summary>The addresses vetted for this request's host; the connection goes only to them.</summary>
    private static readonly HttpRequestOptionsKey<IPAddress[]> VettedAddressesKey = new("JobRadar.SourceFetch.Vetted");

    private readonly OfferSourceSettings _settings;
    private readonly TelemetryHostResolver _resolver;
    private readonly ISourceConnector _connector;
    private readonly TimeProvider _time;
    private readonly SourceFetchLimits _limits;
    private readonly ILogger _logger;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _pace = new(1, 1);
    private readonly TimeSpan _spacing;
    private long? _lastDispatch;

    /// <summary>Creates the fetcher of the source with <paramref name="settings"/>.</summary>
    public PublicSourceFetcher(
        OfferSourceSettings settings,
        TelemetryHostResolver resolver,
        TimeProvider time,
        ILogger<PublicSourceFetcher>? logger = null,
        ISourceConnector? connector = null,
        SourceFetchLimits? limits = null)
        : this(settings, resolver, time, logger, connector, limits, certificateValidation: null)
    {
    }

    /// <summary>The same, with a certificate check for tests that serve HTTPS with their own certificate.</summary>
    internal PublicSourceFetcher(
        OfferSourceSettings settings,
        TelemetryHostResolver resolver,
        TimeProvider time,
        ILogger<PublicSourceFetcher>? logger,
        ISourceConnector? connector,
        SourceFetchLimits? limits,
        RemoteCertificateValidationCallback? certificateValidation)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(time);
        if (settings.RateLimit <= 0)
        {
            throw new ArgumentException("The rate limit must be a positive number of requests per minute.", nameof(settings));
        }

        _settings = settings;
        _resolver = resolver;
        _time = time;
        _connector = connector ?? new SocketSourceConnector();
        _limits = limits ?? SourceFetchLimits.Default;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _spacing = TimeSpan.FromMinutes(1) / settings.RateLimit;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            Credentials = null,
            PreAuthenticate = false,
            UseCookies = false,
            ConnectCallback = (context, cancellationToken) => ConnectToVettedAsync(context, cancellationToken),
        };
        if (certificateValidation is not null)
        {
            handler.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = certificateValidation };
        }

        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Whether <paramref name="request"/> was sent by a fetcher (automatic HTTP tracing skips those).</summary>
    public static bool IsFetcherRequest(HttpRequestMessage request) =>
        request is not null && request.Options.TryGetValue(FetcherRequestKey, out var marked) && marked;

    /// <summary>
    /// Fetches <paramref name="uri"/> (one page; call again for the next) and returns the body of the final 2xx
    /// response after following redirects.
    /// </summary>
    public async Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(ActivityName, ActivityKind.Client);
        activity?.SetTag("jobradar.source", _settings.Name);
        try
        {
            var (body, status) = await FetchFollowingRedirectsAsync(uri, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("jobradar.fetch.outcome", "success");
            activity?.SetTag("http.response.status_code", status);
            LogSucceeded(_logger, _settings.Name, status);
            FetchedPages.Fetched();
            return body;
        }
        catch (SourceFetchFailedException failure)
        {
            activity?.SetTag("jobradar.fetch.outcome", failure.Reason);
            if (failure.Status is { } status)
            {
                activity?.SetTag("http.response.status_code", status);
            }

            activity?.SetStatus(ActivityStatusCode.Error, failure.Reason);
            LogFailed(_logger, _settings.Name, failure.Reason, failure.Status);
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.Dispose();
        _pace.Dispose();
    }

    private async Task<(string Body, int Status)> FetchFollowingRedirectsAsync(Uri uri, CancellationToken cancellationToken)
    {
        var current = uri;
        for (var redirects = 0; ; redirects++)
        {
            CheckUrl(current);
            var resolutionStarted = _time.GetTimestamp();
            using var deadline = new CancellationTokenSource(_limits.Timeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                var addresses = await VetHostAsync(current, linked.Token).ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("User-Agent", _settings.UserAgent);
                request.Options.Set(FetcherRequestKey, true);
                request.Options.Set(VettedAddressesKey, addresses);
                var remaining = _limits.Timeout - _time.GetElapsedTime(resolutionStarted);
                linked.Token.ThrowIfCancellationRequested();
                if (remaining <= TimeSpan.Zero)
                {
                    throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Timeout);
                }

                // DNS and HTTP share the hop budget, but waiting for a dispatch slot does not spend it.
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                using var response = await SendPacedAsync(request, deadline, remaining, linked.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    if (redirects >= _limits.MaxRedirects)
                    {
                        throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.RedirectLimit);
                    }

                    // Drained (within the cap) so the connection can serve the next hop to the same host.
                    await ReadBoundedAsync(response.Content, linked.Token).ConfigureAwait(false);
                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                if (status is < 200 or > 299)
                {
                    throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, status);
                }

                var bytes = await ReadBoundedAsync(response.Content, linked.Token).ConfigureAwait(false);
                try
                {
                    // Decoded exactly as the response would be: same charset and byte-order-mark handling.
                    using var buffered = new ByteArrayContent(bytes);
                    foreach (var header in response.Content.Headers)
                    {
                        buffered.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }

                    return (await buffered.ReadAsStringAsync(linked.Token).ConfigureAwait(false), status);
                }
                catch (InvalidOperationException)
                {
                    // Decoding an unsupported charset can include the response header in the inner exception.
                    throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Transport);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Timeout);
            }
            catch (SourceFetchFailedException)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException
                or System.Security.Authentication.AuthenticationException or OperationCanceledException)
            {
                throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Transport);
            }
        }
    }

    /// <summary>
    /// Reads the body up to the cap: an announced Content-Length above it is refused before reading, and reading stops
    /// as soon as more than the cap has arrived.
    /// </summary>
    private async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var cap = _limits.MaxResponseBytes;
        if (content.Headers.ContentLength is { } announced && announced > cap)
        {
            throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.ResponseTooLarge);
        }

        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81_920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.ToArray();
                }

                if (buffer.Length + read > cap)
                {
                    throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.ResponseTooLarge);
                }

                buffer.Write(chunk, 0, read);
            }
        }
    }

    /// <summary>Refuses a URL that is not http(s) or carries user info, before any lookup or connection.</summary>
    private static void CheckUrl(Uri uri)
    {
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.BadScheme);
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Credentials);
        }
    }

    /// <summary>Resolves the host once (an address literal needs no lookup) and refuses it unless every address is public.</summary>
    private async Task<IPAddress[]> VetHostAsync(Uri uri, CancellationToken cancellationToken)
    {
        var host = uri.IdnHost;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await _resolver.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Transport);
        }

        if (!addresses.All(PublicAddress.IsPublic))
        {
            throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.NonPublic);
        }

        return addresses;
    }

    /// <summary>Dispatches at least 60/RateLimit seconds after the previous dispatch of this source.</summary>
    private async Task<HttpResponseMessage> SendPacedAsync(
        HttpRequestMessage request, CancellationTokenSource deadline, TimeSpan remaining, CancellationToken cancellationToken)
    {
        Task<HttpResponseMessage> response;
        await _pace.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (_lastDispatch is { } last)
            {
                var delay = _spacing - _time.GetElapsedTime(last);
                if (delay <= TimeSpan.Zero)
                {
                    break;
                }

                await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            deadline.CancelAfter(remaining);
            _lastDispatch = _time.GetTimestamp();
            response = _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        finally
        {
            _pace.Release();
        }

        return await response.ConfigureAwait(false);
    }

    /// <summary>Connects only to the addresses vetted for the request that opened the connection.</summary>
    private async ValueTask<Stream> ConnectToVettedAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        if (!context.InitialRequestMessage.Options.TryGetValue(VettedAddressesKey, out var addresses) || addresses.Length == 0)
        {
            throw new HttpRequestException("The connection has no vetted address.");
        }

        Exception? last = null;
        foreach (var address in addresses)
        {
            try
            {
                return await _connector.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException exception)
            {
                last = exception;
            }
        }

        throw new HttpRequestException("No vetted address accepted the connection.", last);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Source {Source} fetch succeeded (status {Status})")]
    private static partial void LogSucceeded(ILogger logger, string source, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Source {Source} fetch failed: {Reason} (status {Status})")]
    private static partial void LogFailed(ILogger logger, string source, string reason, int? status);
}

/// <summary>
/// Creates the fetcher of each source; one fetcher per source keeps its pacing its own. <paramref name="connector"/>
/// (default: a plain socket) lets a test route the vetted connections to a local board. The response cap comes from
/// <c>Ingestion:Fetch:MaxResponseBytes</c> when <paramref name="options"/> are given, else the default limits apply.
/// </summary>
public sealed class PublicSourceFetcherFactory(
    TelemetryHostResolver resolver,
    TimeProvider time,
    ILoggerFactory loggers,
    ISourceConnector? connector = null,
    Microsoft.Extensions.Options.IOptions<IngestionOptions>? options = null)
{
    private readonly SourceFetchLimits _limits = options is null
        ? SourceFetchLimits.Default
        : SourceFetchLimits.Default with { MaxResponseBytes = options.Value.Fetch.MaxResponseBytes };

    /// <summary>A new fetcher for the source with <paramref name="settings"/>.</summary>
    public PublicSourceFetcher Create(OfferSourceSettings settings) =>
        new(settings, resolver, time, loggers.CreateLogger<PublicSourceFetcher>(), connector, _limits);
}

/// <summary>Which addresses count as public: globally routable unicast, nothing local, private, reserved or for documentation.</summary>
public static class PublicAddress
{
    private static readonly (IPAddress Network, int Prefix)[] NonPublicV4 =
    [
        (IPAddress.Parse("0.0.0.0"), 8),
        (IPAddress.Parse("10.0.0.0"), 8),
        (IPAddress.Parse("100.64.0.0"), 10),
        (IPAddress.Parse("127.0.0.0"), 8),
        (IPAddress.Parse("169.254.0.0"), 16),
        (IPAddress.Parse("172.16.0.0"), 12),
        (IPAddress.Parse("192.0.0.0"), 24),
        (IPAddress.Parse("192.0.2.0"), 24),
        (IPAddress.Parse("192.88.99.0"), 24),
        (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("198.18.0.0"), 15),
        (IPAddress.Parse("198.51.100.0"), 24),
        (IPAddress.Parse("203.0.113.0"), 24),
        (IPAddress.Parse("224.0.0.0"), 4),
        (IPAddress.Parse("240.0.0.0"), 4),
    ];

    private static readonly (IPAddress Network, int Prefix)[] NonPublicV6 =
    [
        (IPAddress.Parse("2001::"), 23),
        (IPAddress.Parse("2001:db8::"), 32),
        (IPAddress.Parse("2002::"), 16),
        (IPAddress.Parse("3fff::"), 20),
    ];

    private static readonly IPAddress GlobalUnicastV6 = IPAddress.Parse("2000::");

    /// <summary>Whether <paramref name="address"/> is a public address (an IPv4-mapped IPv6 address counts as its IPv4 one).</summary>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => !NonPublicV4.Any(range => InRange(address, range.Network, range.Prefix)),
            AddressFamily.InterNetworkV6 => InRange(address, GlobalUnicastV6, 3)
                && !NonPublicV6.Any(range => InRange(address, range.Network, range.Prefix)),
            _ => false,
        };
    }

    private static bool InRange(IPAddress address, IPAddress network, int prefix)
    {
        var bytes = address.GetAddressBytes();
        var networkBytes = network.GetAddressBytes();
        if (bytes.Length != networkBytes.Length)
        {
            return false;
        }

        for (var i = 0; i < bytes.Length && prefix > 0; i++, prefix -= 8)
        {
            var mask = prefix >= 8 ? 0xFF : (byte)(0xFF << (8 - prefix));
            if ((bytes[i] & mask) != (networkBytes[i] & mask))
            {
                return false;
            }
        }

        return true;
    }
}

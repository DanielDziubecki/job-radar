using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace JobRadar.Api.Tests.Support;

/// <summary>One request the receiver handled: method, path, headers, raw body and the status it answered with.</summary>
public sealed record OtlpRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body, HttpStatusCode Answered)
{
    /// <summary>The body decoded as an OTLP export request (protobuf).</summary>
    public ProtoMessage Payload => ProtoMessage.Parse(Body);
}

/// <summary>
/// A loopback HTTP server that records every request and answers with a fixed status (200 or 503),
/// standing in for Langfuse or an OTLP collector.
/// </summary>
public sealed class OtlpTestReceiver : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<OtlpRequest> _requests = new();
    private readonly Task _loop;
    private readonly Func<string, string, byte[], HttpStatusCode> _responder;

    public OtlpTestReceiver(HttpStatusCode status = HttpStatusCode.OK)
        : this((_, _, _) => status)
    {
    }

    /// <summary>Answers each request with the status <paramref name="responder"/> picks from its method, path and body.</summary>
    public OtlpTestReceiver(Func<string, string, byte[], HttpStatusCode> responder)
    {
        _responder = responder;
        Port = FreeLoopbackPort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        // Also answers requests addressed to "localhost", for endpoints configured by host name.
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    /// <summary>The base URL, e.g. http://127.0.0.1:1234 (no trailing slash).</summary>
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public IReadOnlyCollection<OtlpRequest> Requests => _requests.ToArray();

    public IReadOnlyList<OtlpRequest> On(string path) => Requests.Where(r => r.Path == path).ToList();

    /// <summary>
    /// Waits (up to 15 s) until the recorded requests satisfy <paramref name="condition"/>; exports run on
    /// background threads and can land just after the host has stopped. Returns false on timeout.
    /// </summary>
    public async Task<bool> WaitUntilAsync(Func<IReadOnlyCollection<OtlpRequest>, bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition(Requests))
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        return true;
    }

    /// <summary>A loopback port nothing listens on (for the closed-port case).</summary>
    public static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
        {
        }

        _listener.Close();
    }

    private async Task AcceptLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            using var body = new MemoryStream();
            try
            {
                await context.Request.InputStream.CopyToAsync(body);
            }
            catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException)
            {
                // The exporter gave up on this export (its timeout) or Stop() cut it off: it was never received.
                // Keep accepting, so the exporter's retry and later exports still arrive.
                context.Response.Abort();
                continue;
            }
            var headers = context.Request.Headers.AllKeys
                .OfType<string>()
                .ToDictionary(k => k, k => context.Request.Headers[k] ?? string.Empty, StringComparer.OrdinalIgnoreCase);
            var method = context.Request.HttpMethod;
            var path = context.Request.Url?.AbsolutePath ?? string.Empty;
            var bytes = body.ToArray();
            var status = _responder(method, path, bytes);
            var request = new OtlpRequest(method, path, headers, bytes, status);
            context.Response.StatusCode = (int)status;
            context.Response.Close();
            // Recorded only once answered, so a recorded request is one the exporter got a response to.
            _requests.Enqueue(request);
        }
    }
}

/// <summary>
/// A protobuf message decoded without its schema: fields by number. Enough to walk OTLP export requests
/// (e.g. traces: 1 resource_spans → 2 scope_spans → 2 spans → 5 name).
/// </summary>
public sealed class ProtoMessage
{
    private readonly List<(int Field, ulong Varint, byte[]? Bytes)> _fields;

    private ProtoMessage(List<(int Field, ulong Varint, byte[]? Bytes)> fields) => _fields = fields;

    public static ProtoMessage Parse(byte[] data)
    {
        var fields = new List<(int, ulong, byte[]?)>();
        var position = 0;
        while (position < data.Length)
        {
            var key = ReadVarint(data, ref position);
            var field = (int)(key >> 3);
            switch ((int)(key & 7))
            {
                case 0:
                    fields.Add((field, ReadVarint(data, ref position), null));
                    break;
                case 1:
                    fields.Add((field, BitConverter.ToUInt64(data, position), null));
                    position += 8;
                    break;
                case 2:
                    var length = (int)ReadVarint(data, ref position);
                    fields.Add((field, 0, data[position..(position + length)]));
                    position += length;
                    break;
                case 5:
                    fields.Add((field, BitConverter.ToUInt32(data, position), null));
                    position += 4;
                    break;
                default:
                    throw new FormatException($"Unsupported wire type in field {field}.");
            }
        }

        return new ProtoMessage(fields);
    }

    public IEnumerable<ProtoMessage> Messages(int field) => LengthDelimited(field).Select(Parse);

    public ProtoMessage? Message(int field) => Messages(field).FirstOrDefault();

    public string? Text(int field) => LengthDelimited(field).Select(bytes => Encoding.UTF8.GetString(bytes)).FirstOrDefault();

    public byte[]? Bytes(int field) => LengthDelimited(field).FirstOrDefault();

    public ulong? Varint(int field) => _fields.Where(f => f.Field == field && f.Bytes is null).Select(f => (ulong?)f.Varint).FirstOrDefault();

    private IEnumerable<byte[]> LengthDelimited(int field)
    {
        foreach (var (number, _, bytes) in _fields)
        {
            if (number == field && bytes is { } value)
            {
                yield return value;
            }
        }
    }

    private static ulong ReadVarint(byte[] data, ref int position)
    {
        ulong result = 0;
        for (var shift = 0; ; shift += 7)
        {
            var b = data[position++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
        }
    }
}

/// <summary>Reads OTLP export requests (opentelemetry-proto field numbers).</summary>
public static class Otlp
{
    /// <summary>Span.SpanKind values (opentelemetry-proto).</summary>
    public const ulong SpanKindServer = 2;

    /// <summary>One span with the service.name of its resource and its 32-hex-digit trace id.</summary>
    public sealed record Span(string ServiceName, string Name, ulong Kind, IReadOnlyDictionary<string, string> Attributes, ulong StatusCode, string TraceId);

    /// <summary>One metric name with the service.name of its resource.</summary>
    public sealed record Metric(string ServiceName, string Name);

    /// <summary>One log record: body, attribute values and the service.name of its resource.</summary>
    public sealed record LogRecord(string ServiceName, string Body, IReadOnlyDictionary<string, string> Attributes);

    // ExportTraceServiceRequest.resource_spans=1; ResourceSpans.resource=1, scope_spans=2; ScopeSpans.spans=2;
    // Span.name=5, kind=6, attributes=9, status=15; Status.code=3.
    public static IEnumerable<Span> Spans(IEnumerable<OtlpRequest> requests) =>
        from request in requests
        from resource in request.Payload.Messages(1)
        let service = ServiceName(resource)
        from scope in resource.Messages(2)
        from span in scope.Messages(2)
        select new Span(service, span.Text(5) ?? string.Empty, span.Varint(6) ?? 0, Attributes(span, 9), span.Message(15)?.Varint(3) ?? 0, Convert.ToHexString(span.Bytes(1) ?? []).ToLowerInvariant());

    // ExportMetricsServiceRequest.resource_metrics=1; ResourceMetrics.resource=1, scope_metrics=2; ScopeMetrics.metrics=2; Metric.name=1.
    public static IEnumerable<Metric> Metrics(IEnumerable<OtlpRequest> requests) =>
        from request in requests
        from resource in request.Payload.Messages(1)
        let service = ServiceName(resource)
        from scope in resource.Messages(2)
        from metric in scope.Messages(2)
        select new Metric(service, metric.Text(1) ?? string.Empty);

    // ExportLogsServiceRequest.resource_logs=1; ResourceLogs.resource=1, scope_logs=2; ScopeLogs.log_records=2;
    // LogRecord.body=5 (AnyValue.string_value=1), attributes=6.
    public static IEnumerable<LogRecord> Logs(IEnumerable<OtlpRequest> requests) =>
        from request in requests
        from resource in request.Payload.Messages(1)
        let service = ServiceName(resource)
        from scope in resource.Messages(2)
        from record in scope.Messages(2)
        select new LogRecord(service, record.Message(5)?.Text(1) ?? string.Empty, Attributes(record, 6));

    /// <summary>An attribute value: its text (string, int or bool as text), or the elements of a string array.</summary>
    public sealed record Value(string Text, IReadOnlyList<string>? Elements)
    {
        /// <summary>The text, or every array element.</summary>
        public IEnumerable<string> Texts => Elements ?? [Text];
    }

    /// <summary>One span event: its name and attribute values.</summary>
    public sealed record SpanEvent(string Name, IReadOnlyDictionary<string, Value> Attributes);

    /// <summary>
    /// One span with every text field redaction cares about: name, status code and message, attribute values
    /// (string arrays kept as elements), events and the attributes of its links.
    /// </summary>
    public sealed record DetailedSpan(
        string ServiceName,
        string Name,
        ulong StatusCode,
        string StatusMessage,
        IReadOnlyDictionary<string, Value> Attributes,
        IReadOnlyList<KeyValuePair<string, Value>> AttributeEntries,
        IReadOnlyList<SpanEvent> Events,
        IReadOnlyList<IReadOnlyDictionary<string, Value>> Links)
    {
        /// <summary>Every decoded text value of the span: name, status message, attribute (every repeated entry), event and link attribute values.</summary>
        public IEnumerable<string> AllValues =>
            new[] { Name, StatusMessage }
                .Concat(AttributeEntries.SelectMany(e => e.Value.Texts))
                .Concat(Events.SelectMany(e => e.Attributes.Values.SelectMany(v => v.Texts)))
                .Concat(Links.SelectMany(l => l.Values.SelectMany(v => v.Texts)));
    }

    // Span.name=5, attributes=9, events=11, links=13, status=15; Status.message=2, code=3;
    // Span.Event.name=2, attributes=3; Span.Link.attributes=4.
    public static IEnumerable<DetailedSpan> DetailedSpans(IEnumerable<OtlpRequest> requests) =>
        from request in requests
        from resource in request.Payload.Messages(1)
        let service = ServiceName(resource)
        from scope in resource.Messages(2)
        from span in scope.Messages(2)
        select new DetailedSpan(
            service,
            span.Text(5) ?? string.Empty,
            span.Message(15)?.Varint(3) ?? 0,
            span.Message(15)?.Text(2) ?? string.Empty,
            Values(span, 9),
            Entries(span, 9),
            span.Messages(11).Select(e => new SpanEvent(e.Text(2) ?? string.Empty, Values(e, 3))).ToList(),
            span.Messages(13).Select(l => (IReadOnlyDictionary<string, Value>)Values(l, 4)).ToList());

    /// <summary>OTLP SeverityNumber values (opentelemetry-proto): Error and Fatal.</summary>
    public const ulong SeverityError = 17;

    /// <summary>The first SeverityNumber above Error: Fatal (a Critical log).</summary>
    public const ulong SeverityFatal = 21;

    /// <summary>
    /// One log record with its body and every attribute entry in wire order (repeated keys and string arrays kept),
    /// its severity number and the name of its instrumentation scope (the logger category).
    /// </summary>
    public sealed record DetailedLog(
        string ServiceName,
        string Body,
        IReadOnlyList<KeyValuePair<string, Value>> AttributeEntries,
        ulong SeverityNumber = 0,
        string ScopeName = "")
    {
        /// <summary>The attribute values by key (the last entry wins for a repeated key).</summary>
        public IReadOnlyDictionary<string, Value> Attributes =>
            AttributeEntries.GroupBy(e => e.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal);

        /// <summary>Every decoded text value of the record: body and attribute values (array elements included).</summary>
        public IEnumerable<string> AllValues => AttributeEntries.SelectMany(e => e.Value.Texts).Prepend(Body);
    }

    // ScopeLogs.scope=1 (InstrumentationScope.name=1); LogRecord.severity_number=2, body=5 (AnyValue.string_value=1), attributes=6.
    public static IEnumerable<DetailedLog> DetailedLogs(IEnumerable<OtlpRequest> requests) =>
        from request in requests
        from resource in request.Payload.Messages(1)
        let service = ServiceName(resource)
        from scope in resource.Messages(2)
        let scopeName = scope.Message(1)?.Text(1) ?? string.Empty
        from record in scope.Messages(2)
        select new DetailedLog(service, record.Message(5)?.Text(1) ?? string.Empty, Entries(record, 6), record.Varint(2) ?? 0, scopeName);

    private static Dictionary<string, Value> Values(ProtoMessage owner, int field)
    {
        var values = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var (key, value) in Entries(owner, field))
        {
            values[key] = value;
        }

        return values;
    }

    // KeyValue.key=1, value=2; AnyValue.string_value=1, bool_value=2, int_value=3, double_value=4, array_value=5; ArrayValue.values=1.
    private static List<KeyValuePair<string, Value>> Entries(ProtoMessage owner, int field)
    {
        var entries = new List<KeyValuePair<string, Value>>();
        foreach (var pair in owner.Messages(field))
        {
            var value = pair.Message(2);
            var elements = value?.Message(5)?.Messages(1).Select(element => element.Text(1) ?? string.Empty).ToList();
            var text = value?.Text(1)
                ?? value?.Varint(3)?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? value?.Varint(2)?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? (value?.Varint(4) is { } bits ? BitConverter.Int64BitsToDouble(unchecked((long)bits)).ToString("R", System.Globalization.CultureInfo.InvariantCulture) : null)
                ?? string.Empty;
            entries.Add(new KeyValuePair<string, Value>(pair.Text(1) ?? string.Empty, new Value(text, elements)));
        }

        return entries;
    }

    // Resource.attributes=1; KeyValue.key=1, value=2; AnyValue.string_value=1, int_value=3.
    private static string ServiceName(ProtoMessage resourceGroup) =>
        Attributes(resourceGroup.Message(1), 1).GetValueOrDefault("service.name", string.Empty);

    private static Dictionary<string, string> Attributes(ProtoMessage? owner, int field)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (owner is null)
        {
            return attributes;
        }

        foreach (var pair in owner.Messages(field))
        {
            var value = pair.Message(2);
            attributes[pair.Text(1) ?? string.Empty] =
                value?.Text(1) ?? value?.Varint(3)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }

        return attributes;
    }
}

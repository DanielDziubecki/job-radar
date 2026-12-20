using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Telemetry;

/// <summary>
/// Settings under <c>Telemetry</c>: <c>Telemetry:Langfuse:{PublicKey,SecretKey,Endpoint}</c> and
/// <c>Telemetry:Otlp:Endpoint</c>. Every exporter is optional; <see cref="Resolve"/> decides which are on.
/// </summary>
public sealed class TelemetryOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Telemetry";

    /// <summary>The Langfuse OTLP base endpoint (Cloud, EU region) used when no override is set.</summary>
    public const string DefaultLangfuseEndpoint = "https://cloud.langfuse.com/api/public/otel";

    /// <summary>Langfuse project keys and an optional endpoint override.</summary>
    public LangfuseTelemetryOptions Langfuse { get; set; } = new();

    /// <summary>The generic OTLP exporter (e.g. Grafana).</summary>
    public OtlpTelemetryOptions Otlp { get; set; } = new();

    /// <summary>Binds the <c>Telemetry</c> section of <paramref name="configuration"/>.</summary>
    public static TelemetryOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new TelemetryOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }

    /// <summary>
    /// Validates the settings and decides which exporters are on. Never throws for bad values and never
    /// makes a network call: an invalid exporter is disabled and reported by <see cref="ResolvedTelemetry.LogStatus"/>.
    /// </summary>
    public ResolvedTelemetry Resolve()
    {
        var notes = new List<TelemetryNote>();
        var langfuse = ResolveLangfuse(notes);
        var otlp = ResolveOtlp(notes);
        return new ResolvedTelemetry(langfuse.Endpoint, langfuse.Authorization, otlp, notes);
    }

    private (Uri? Endpoint, string? Authorization) ResolveLangfuse(List<TelemetryNote> notes)
    {
        var publicKey = Langfuse.PublicKey;
        var secretKey = Langfuse.SecretKey;
        if (string.IsNullOrWhiteSpace(publicKey) && string.IsNullOrWhiteSpace(secretKey))
        {
            notes.Add(TelemetryNote.Disabled("Langfuse", "not configured"));
            return (null, null);
        }

        if (string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            notes.Add(TelemetryNote.Incomplete());
            return (null, null);
        }

        var configured = string.IsNullOrWhiteSpace(Langfuse.Endpoint) ? DefaultLangfuseEndpoint : Langfuse.Endpoint;
        var reason = Validate(configured, requireHttpsUnlessLoopback: true, out var endpoint);
        if (reason is not null || endpoint is null)
        {
            notes.Add(TelemetryNote.Invalid("Langfuse", "Telemetry:Langfuse:Endpoint", reason ?? "malformed"));
            return (null, null);
        }

        notes.Add(TelemetryNote.Enabled("Langfuse", endpoint));
        return (endpoint, LangfuseCredentials.BasicAuthorization(publicKey, secretKey));
    }

    private Uri? ResolveOtlp(List<TelemetryNote> notes)
    {
        if (string.IsNullOrWhiteSpace(Otlp.Endpoint))
        {
            notes.Add(TelemetryNote.Disabled("OTLP", "not configured"));
            return null;
        }

        var reason = Validate(Otlp.Endpoint, requireHttpsUnlessLoopback: false, out var endpoint);
        if (reason is not null || endpoint is null)
        {
            notes.Add(TelemetryNote.Invalid("OTLP", "Telemetry:Otlp:Endpoint", reason ?? "malformed"));
            return null;
        }

        notes.Add(TelemetryNote.Enabled("OTLP", endpoint));
        return endpoint;
    }

    /// <summary>Returns null and the cleaned base endpoint (no trailing slash) when valid, otherwise a reason.</summary>
    private static string? Validate(string value, bool requireHttpsUnlessLoopback, out Uri? endpoint)
    {
        endpoint = null;
        var trimmed = value.Trim();
        // On Unix "/path" parses as an absolute file URI; it is still not an endpoint.
        if (trimmed.StartsWith('/') || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return "malformed: not an absolute URI";
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return "unsupported scheme: only http and https are allowed";
        }

        // Uri drops an empty userinfo ("https://@host"), so the raw authority is checked too; an '@' in the path is fine.
        if (uri.UserInfo.Length > 0 || RawAuthority(trimmed).Contains('@', StringComparison.Ordinal))
        {
            return "credentials not allowed in the endpoint";
        }

        if (uri.Query.Length > 0 || trimmed.Contains('?', StringComparison.Ordinal))
        {
            return "query string not allowed in the endpoint";
        }

        if (uri.Fragment.Length > 0 || trimmed.Contains('#', StringComparison.Ordinal))
        {
            return "fragment not allowed in the endpoint";
        }

        if (requireHttpsUnlessLoopback && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            return "HTTPS required for a non-loopback host";
        }

        endpoint = new Uri($"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath.TrimEnd('/')}");
        return null;
    }

    /// <summary>The text between "scheme://" and the first '/', '?' or '#' (or the end).</summary>
    private static string RawAuthority(string absoluteUri)
    {
        var start = absoluteUri.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += 3;
        var end = absoluteUri.IndexOfAny(['/', '?', '#'], start);
        return end < 0 ? absoluteUri[start..] : absoluteUri[start..end];
    }
}

/// <summary>
/// Builds the Langfuse API Basic authorization value from the key pair alone. Shared by the telemetry exporter and
/// the prompt provider, so an invalid <c>Telemetry:Langfuse:Endpoint</c> disables only the exporter, never prompts.
/// </summary>
public static class LangfuseCredentials
{
    /// <summary>The <c>Authorization</c> header value for the Langfuse public API.</summary>
    public static string BasicAuthorization(string publicKey, string secretKey) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{publicKey}:{secretKey}"));
}

/// <summary>Settings under <c>Telemetry:Langfuse</c>.</summary>
public sealed class LangfuseTelemetryOptions
{
    /// <summary>The Langfuse project public key.</summary>
    public string? PublicKey { get; set; }

    /// <summary>The Langfuse project secret key; a secret, never logged.</summary>
    public string? SecretKey { get; set; }

    /// <summary>Optional base endpoint override; defaults to <see cref="TelemetryOptions.DefaultLangfuseEndpoint"/>.</summary>
    public string? Endpoint { get; set; }
}

/// <summary>Settings under <c>Telemetry:Otlp</c>.</summary>
public sealed class OtlpTelemetryOptions
{
    /// <summary>The base OTLP/HTTP endpoint; signals go to <c>/v1/traces</c>, <c>/v1/metrics</c> and <c>/v1/logs</c> below it.</summary>
    public string? Endpoint { get; set; }
}

/// <summary>
/// The outcome of <see cref="TelemetryOptions.Resolve"/>: which exporters are on and where they send.
/// Holds no key in any public member, and <see cref="object.ToString"/> is not overridden to print one.
/// </summary>
public sealed partial class ResolvedTelemetry
{
    private readonly Uri? _langfuseEndpoint;
    private readonly Uri? _otlpEndpoint;
    private readonly IReadOnlyList<TelemetryNote> _notes;

    internal ResolvedTelemetry(Uri? langfuseEndpoint, string? langfuseAuthorization, Uri? otlpEndpoint, IReadOnlyList<TelemetryNote> notes)
    {
        _langfuseEndpoint = langfuseEndpoint;
        LangfuseAuthorization = langfuseAuthorization;
        _otlpEndpoint = otlpEndpoint;
        _notes = notes;
    }

    /// <summary>Whether traces are exported to Langfuse.</summary>
    public bool LangfuseEnabled => _langfuseEndpoint is not null;

    /// <summary>The Langfuse OTLP traces URL, or null when Langfuse export is off.</summary>
    public Uri? LangfuseTracesEndpoint => SignalUri(_langfuseEndpoint, "traces");

    /// <summary>
    /// The Langfuse scores URL (<c>/api/public/scores</c>), or null when Langfuse is off. Derived from the resolved
    /// endpoint: a trailing <c>/api/public/otel</c> is removed before <c>/api/public/scores</c> is appended.
    /// </summary>
    internal Uri? LangfuseScoresEndpoint => ScoresUri(_langfuseEndpoint);

    /// <summary>Whether traces, metrics and logs are exported to the generic OTLP endpoint.</summary>
    public bool OtlpEnabled => _otlpEndpoint is not null;

    /// <summary>The generic OTLP traces URL, or null when off.</summary>
    public Uri? OtlpTracesEndpoint => SignalUri(_otlpEndpoint, "traces");

    /// <summary>The generic OTLP metrics URL, or null when off.</summary>
    public Uri? OtlpMetricsEndpoint => SignalUri(_otlpEndpoint, "metrics");

    /// <summary>The generic OTLP logs URL, or null when off.</summary>
    public Uri? OtlpLogsEndpoint => SignalUri(_otlpEndpoint, "logs");

    /// <summary>The Langfuse <c>Authorization</c> header value; internal so it never reaches a log or a test assertion by accident.</summary>
    internal string? LangfuseAuthorization { get; }

    /// <summary>
    /// Logs one line per exporter: Information when enabled (endpoint as scheme://host:port/path) or not
    /// configured, Warning when disabled by an incomplete or invalid setting. Never logs a key or a raw value.
    /// </summary>
    public void LogStatus(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        foreach (var note in _notes)
        {
            switch (note.Kind)
            {
                case TelemetryNoteKind.Enabled:
                    LogEnabled(logger, note.Exporter, note.Detail);
                    break;
                case TelemetryNoteKind.Disabled:
                    LogDisabled(logger, note.Exporter, note.Detail);
                    break;
                case TelemetryNoteKind.Incomplete:
                    LogIncomplete(logger);
                    break;
                case TelemetryNoteKind.Invalid:
                    LogInvalid(logger, note.Exporter, note.Setting ?? string.Empty, note.Detail);
                    break;
                default:
                    throw new InvalidOperationException("Unknown telemetry note.");
            }
        }
    }

    private static Uri? SignalUri(Uri? endpoint, string signal) =>
        endpoint is null ? null : new Uri($"{endpoint.AbsoluteUri.TrimEnd('/')}/v1/{signal}");

    private static Uri? ScoresUri(Uri? endpoint)
    {
        if (endpoint is null)
        {
            return null;
        }

        const string otelSuffix = "/api/public/otel";
        var path = endpoint.AbsolutePath;
        if (path.EndsWith(otelSuffix, StringComparison.Ordinal))
        {
            path = path[..^otelSuffix.Length];
        }

        return new Uri($"{endpoint.Scheme}://{endpoint.Authority}{path.TrimEnd('/')}/api/public/scores");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Exporter} export is enabled: {Endpoint}")]
    private static partial void LogEnabled(ILogger logger, string exporter, string endpoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Exporter} export is disabled ({Reason})")]
    private static partial void LogDisabled(ILogger logger, string exporter, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Langfuse export is disabled: the Langfuse configuration is incomplete (Telemetry:Langfuse:PublicKey and Telemetry:Langfuse:SecretKey are both required)")]
    private static partial void LogIncomplete(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Exporter} export is disabled: {Setting} is invalid ({Reason})")]
    private static partial void LogInvalid(ILogger logger, string exporter, string setting, string reason);
}

internal enum TelemetryNoteKind
{
    Enabled,
    Disabled,
    Incomplete,
    Invalid,
}

/// <summary>A status line for one exporter; carries only fixed text and sanitized endpoints.</summary>
internal sealed record TelemetryNote(TelemetryNoteKind Kind, string Exporter, string Detail, string? Setting = null)
{
    public static TelemetryNote Enabled(string exporter, Uri endpoint) =>
        new(TelemetryNoteKind.Enabled, exporter, $"{endpoint.Scheme}://{endpoint.Host}:{endpoint.Port}{endpoint.AbsolutePath}");

    public static TelemetryNote Disabled(string exporter, string reason) => new(TelemetryNoteKind.Disabled, exporter, reason);

    public static TelemetryNote Incomplete() => new(TelemetryNoteKind.Incomplete, "Langfuse", string.Empty);

    public static TelemetryNote Invalid(string exporter, string setting, string reason) =>
        new(TelemetryNoteKind.Invalid, exporter, reason, setting);
}

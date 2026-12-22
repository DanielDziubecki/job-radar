using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Grounding;

/// <summary>
/// Posts the grounding eval's overall numbers to Langfuse as NUMERIC scores on the run's <c>grounding-eval</c> trace
/// (#142), best-effort. It uses the resolved Langfuse scores URL, the same Basic credentials and the same direct,
/// loopback-only transport the trace exporter uses. Skipped when Langfuse is off; a null measure is not sent. Every
/// failure is swallowed and logged as one Warning carrying only the status code or the exception type.
/// </summary>
public sealed partial class GroundingEvalScoreSender : IDisposable
{
    /// <summary>The score of the share of claims traceable before removal.</summary>
    public const string TraceableBeforeScore = "grounding-traceable-share-before";

    /// <summary>The score of the share of kept claims traceable after removal.</summary>
    public const string TraceableAfterScore = "grounding-traceable-share-after";

    /// <summary>The score of the mean relevance.</summary>
    public const string RelevanceMeanScore = "grounding-relevance-mean";

    private readonly Uri? _scoresEndpoint;
    private readonly string? _authorization;
    private readonly HttpClient? _httpClient;
    private readonly ILogger<GroundingEvalScoreSender> _logger;

    /// <summary>Builds the client from the resolved telemetry and the shared loopback transport.</summary>
    public GroundingEvalScoreSender(ResolvedTelemetry telemetry, TelemetryHostResolver resolver, ILogger<GroundingEvalScoreSender> logger)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        _logger = logger;
        _scoresEndpoint = telemetry.LangfuseScoresEndpoint;
        _authorization = telemetry.LangfuseAuthorization;
        if (_scoresEndpoint is not null)
        {
            _httpClient = new HttpClient(TelemetryServiceCollectionExtensions.DirectTransport(_scoresEndpoint, resolver), disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(5),
            };
        }
    }

    /// <summary>Sends the overall measures on trace <paramref name="traceId"/>. Never throws.</summary>
    public async Task SendAsync(string traceId, GroundingEvalTotals overall, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(overall);
        if (_scoresEndpoint is null || _httpClient is null || _authorization is null)
        {
            return;
        }

        foreach (var (name, value) in new[]
        {
            (TraceableBeforeScore, overall.TraceableBefore),
            (TraceableAfterScore, overall.TraceableAfter),
            (RelevanceMeanScore, overall.RelevanceMean),
        })
        {
            if (value is { } number)
            {
                await SendOneAsync(traceId, name, number, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient?.Dispose();

    private async Task SendOneAsync(string traceId, string name, double value, CancellationToken cancellationToken)
    {
        using var content = new ByteArrayContent(Body(traceId, name, value));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, _scoresEndpoint) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", _authorization);
        try
        {
            using var response = await _httpClient!.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogScoreNotSent(_logger, name, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogScoreNotSent(_logger, name, exception.GetType().Name);
        }
    }

    private static byte[] Body(string traceId, string name, double value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("traceId", traceId);
            writer.WriteString("name", name);
            writer.WriteNumber("value", value);
            writer.WriteString("dataType", "NUMERIC");
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Langfuse grounding eval score {Score} was not sent ({Reason})")]
    private static partial void LogScoreNotSent(ILogger logger, string score, string reason);
}

/// <summary>Registers <see cref="GroundingEvalScoreSender"/>.</summary>
public static class GroundingEvalScoresServiceCollectionExtensions
{
    /// <summary>Adds the score sender; it needs AddJobRadarTelemetry (the resolved telemetry and host resolver).</summary>
    public static IServiceCollection AddJobRadarGroundingEvalScores(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<GroundingEvalScoreSender>();
        return services;
    }
}

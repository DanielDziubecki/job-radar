using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Digest;

/// <summary>Sends one stored 👍/👎 vote to Langfuse as a <c>user-feedback</c> score, best-effort.</summary>
public interface IFeedbackScoreSender
{
    /// <summary>
    /// Posts the score for <paramref name="digestItemId"/> (1 for up, 0 for down) with <paramref name="offerId"/> in
    /// metadata. Never throws: the database is the source of truth, so a Langfuse failure never fails the vote.
    /// </summary>
    Task SendAsync(long digestItemId, DigestVote vote, long offerId, CancellationToken cancellationToken);
}

/// <summary>
/// The Langfuse score client behind <see cref="IFeedbackScoreSender"/>. It posts to the scores URL derived from the
/// resolved Langfuse endpoint, with the same Basic credentials and the same direct, loopback-only transport the trace
/// exporter uses. The score id is namespaced by environment so environments sharing a project never collide, and the
/// score attaches to the rating request's own exported trace. The send is skipped when Langfuse is off or while
/// the private-data guard is closed. Every failure is swallowed and logged as one Warning carrying only the status
/// code or the exception type, so a Langfuse outage never fails the vote.
/// </summary>
public sealed partial class LangfuseFeedbackScoreSender : IFeedbackScoreSender, IDisposable
{
    private readonly Uri? _scoresEndpoint;
    private readonly string? _authorization;
    private readonly HttpClient? _httpClient;
    private readonly IEnvironmentVariableReader _environment;
    private readonly IHostEnvironment _host;
    private readonly PrivateDataGuard _guard;
    private readonly ILogger<LangfuseFeedbackScoreSender> _logger;

    /// <summary>Builds the client from the resolved telemetry, the environment name and the shared loopback transport.</summary>
    public LangfuseFeedbackScoreSender(
        ResolvedTelemetry telemetry,
        IEnvironmentVariableReader environment,
        IHostEnvironment host,
        TelemetryHostResolver resolver,
        PrivateDataGuard guard,
        ILogger<LangfuseFeedbackScoreSender> logger)
    {
        _environment = environment;
        _host = host;
        _guard = guard;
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

    /// <inheritdoc />
    public async Task SendAsync(long digestItemId, DigestVote vote, long offerId, CancellationToken cancellationToken)
    {
        if (_scoresEndpoint is null || _httpClient is null || _authorization is null)
        {
            return;
        }

        // The vote is stored in every environment, but the score carries private feedback: send it only while the
        // private-data guard is open (#67). A closed guard is a silent skip, not a failure.
        if (!_guard.Evaluate().IsOpen)
        {
            return;
        }

        var activity = Activity.Current;
        if (activity is null)
        {
            LogScoreNotSent(_logger, "no current activity");
            return;
        }

        var id = string.Create(CultureInfo.InvariantCulture, $"{EnvironmentName()}-digest-item-{digestItemId}");
        var body = BuildScoreBody(id, activity.TraceId.ToString(), vote == DigestVote.Up ? 1 : 0, offerId);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, _scoresEndpoint) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", _authorization);
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogScoreNotSent(_logger, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception exception)
        {
            // Best-effort: only the exception type is logged, never its message (which can hold the endpoint or body).
            LogScoreNotSent(_logger, exception.GetType().Name);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient?.Dispose();

    private string EnvironmentName()
    {
        var name = _environment.Read()
            .FirstOrDefault(p => string.Equals(p.Key, PrivateDataGuard.EnvironmentNameVariable, StringComparison.Ordinal)).Value;
        return (string.IsNullOrWhiteSpace(name) ? _host.EnvironmentName : name).Trim().ToLowerInvariant();
    }

    private static byte[] BuildScoreBody(string id, string traceId, int value, long offerId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("id", id);
            writer.WriteString("traceId", traceId);
            writer.WriteString("name", "user-feedback");
            writer.WriteNumber("value", value);
            writer.WriteString("dataType", "NUMERIC");
            writer.WriteStartObject("metadata");
            writer.WriteNumber("offerId", offerId);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Langfuse feedback score was not sent ({Reason})")]
    private static partial void LogScoreNotSent(ILogger logger, string reason);
}

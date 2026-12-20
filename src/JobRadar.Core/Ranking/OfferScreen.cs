using System.Diagnostics;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Ranking;

/// <summary>
/// The outcome of one screening call: a verdict, or a fixed fall-through reason code (the offer goes on to strong
/// ranking). <see cref="CostUsd"/> is the cost the model reported, null when none was reported;
/// <see cref="ResponseReceived"/> is false when the call failed before an answer arrived.
/// </summary>
public sealed record ScreeningResult(ScreeningFit? Fit, string? FallThroughReason, decimal? CostUsd, bool ResponseReceived);

/// <summary>
/// One cheap-model screening call for one offer (<see cref="LlmSteps.Screening"/>): the screening prompt resolved
/// by the run through <see cref="IPromptProvider"/> (Langfuse, or the embedded screening.md fallback),
/// the shared ranking user message, the profile-data marker and a JSON-schema response format (fit enum
/// reject|maybe). Runs the private-data guard before the call, makes exactly one call and never retries. An invalid
/// answer, an <see cref="LlmRequestFailedException"/> or an <see cref="LlmInputTooLargeException"/> falls through to
/// strong ranking with a fixed reason code; <see cref="LlmNotConfiguredException"/> and
/// <see cref="PrivateDataLockedException"/> propagate. The span carries the offer id, the profile version and the
/// outcome code only, never profile, offer or answer text.
/// </summary>
public sealed class OfferScreen(PrivateDataGuard guard)
{
    /// <summary>The name of the span of one offer's screening.</summary>
    public const string SpanName = "ranking.screen";

    /// <summary>The span tag holding the outcome: reject, maybe or a fixed fall-through reason code.</summary>
    public const string OutcomeTag = "jobradar.ranking.screen_outcome";

    /// <summary>The screening system prompt, embedded from <c>Ranking/Prompts/screening.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <summary>
    /// Screens one offer with <paramref name="client"/> and <paramref name="messages"/> (the screening system prompt
    /// and the shared user message); <paramref name="prompt"> is the run's resolved screening prompt, whose name,
    /// version and source tag the span. Returns the verdict or the fall-through reason and the reported cost.
    /// </summary>
    public async Task<ScreeningResult> ScreenAsync(
        IChatClient client, IReadOnlyList<ChatMessage> messages, PromptResolution prompt, long offerId, string profileVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(prompt);
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        activity?.SetTag(RankingJob.OfferIdTag, offerId);
        activity?.SetTag(RankingJob.ProfileVersionTag, profileVersion);
        prompt.SetTags(activity);

        // The request carries the profile: none is sent once the guard has closed.
        guard.EnsureOpen();
        var chatOptions = new ChatOptions { ResponseFormat = ScreeningAnswerParser.ResponseFormat }.WithProfileData();
        ChatResponse response;
        try
        {
            response = await client.GetResponseAsync(messages, chatOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmRequestFailedException)
        {
            return FallThrough(activity, "request_failed");
        }
        catch (LlmInputTooLargeException)
        {
            // Nothing was sent and the same content would be refused again: fall through without retrying.
            return FallThrough(activity, LlmInputTooLargeException.ReasonCode);
        }

        var cost = RankingJob.ReportedCost(response);
        var result = ScreeningAnswerParser.Parse(response.Text);
        var outcome = result.Fit switch
        {
            ScreeningFit.Reject => "reject",
            ScreeningFit.Maybe => "maybe",
            _ => result.FailureReason ?? "invalid",
        };
        activity?.SetTag(OutcomeTag, outcome);
        return new ScreeningResult(result.Fit, result.FailureReason, cost, ResponseReceived: true);
    }

    private static ScreeningResult FallThrough(Activity? activity, string reason)
    {
        activity?.SetTag(OutcomeTag, reason);
        return new ScreeningResult(null, reason, null, ResponseReceived: false);
    }

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Ranking.Prompts.screening.md";
        using var stream = typeof(OfferScreen).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

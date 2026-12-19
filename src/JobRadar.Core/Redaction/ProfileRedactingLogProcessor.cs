using OpenTelemetry;
using OpenTelemetry.Logs;

namespace JobRadar.Core.Redaction;

/// <summary>
/// Runs before the log export processor. Replaces a log record's body, formatted message and string
/// attribute values (<c>{OriginalFormat}</c> included) that carry profile text with <see cref="RedactionMarker"/>.
/// The matcher is read from <paramref name="state"/> for every record, so text added later is redacted from then on.
/// </summary>
public sealed class ProfileRedactingLogProcessor(ProfileRedactionState state) : BaseProcessor<LogRecord>
{
    /// <inheritdoc />
    public override void OnEnd(LogRecord data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var matcher = state.Matcher;
        if (!matcher.IsActive)
        {
            return;
        }

        if (data.Body is { } body && matcher.Matches(body))
        {
            data.Body = RedactionMarker.For(body);
        }

        if (data.FormattedMessage is { } message && matcher.Matches(message))
        {
            data.FormattedMessage = RedactionMarker.For(message);
        }

        if (data.Attributes is not { } attributes)
        {
            return;
        }

        List<KeyValuePair<string, object?>>? rewritten = null;
        for (var i = 0; i < attributes.Count; i++)
        {
            var attribute = attributes[i];
            if (ProfileRedaction.Redact(matcher, attribute.Value, out var redacted))
            {
                rewritten ??= [.. attributes];
                rewritten[i] = new KeyValuePair<string, object?>(attribute.Key, redacted);
            }
        }

        if (rewritten is not null)
        {
            data.Attributes = rewritten;
        }
    }
}

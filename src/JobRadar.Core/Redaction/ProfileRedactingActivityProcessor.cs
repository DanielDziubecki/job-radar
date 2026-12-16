using System.Diagnostics;
using OpenTelemetry;

namespace JobRadar.Core.Redaction;

/// <summary>
/// Runs before the export processors. Replaces a span's name, status description and string tag values
/// (and matched elements of string-array tags) that carry profile text with <see cref="RedactionMarker"/>.
/// A span whose event or link attributes carry profile text is withheld: those attributes can't be
/// rewritten, so the processor clears <see cref="ActivityTraceFlags.Recorded"/> and the export processors
/// after it skip the span.
/// </summary>
public sealed class ProfileRedactingActivityProcessor(ProfileMatcher matcher) : BaseProcessor<Activity>
{
    /// <inheritdoc />
    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!matcher.IsActive)
        {
            return;
        }

        if (EventsOrLinksMatch(data))
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            return;
        }

        if (matcher.Matches(data.DisplayName))
        {
            data.DisplayName = RedactionMarker.For(data.DisplayName);
        }

        if (data.StatusDescription is { } description && matcher.Matches(description))
        {
            data.SetStatus(data.Status, RedactionMarker.For(description));
        }

        var replacements = new List<KeyValuePair<string, object?>>();
        foreach (var tag in data.TagObjects)
        {
            if (ProfileRedaction.Redact(matcher, tag.Value, out var redacted))
            {
                replacements.Add(new KeyValuePair<string, object?>(tag.Key, redacted));
            }
        }

        foreach (var (key, value) in replacements)
        {
            data.SetTag(key, value);
        }
    }

    private bool EventsOrLinksMatch(Activity activity)
    {
        foreach (var activityEvent in activity.Events)
        {
            foreach (var tag in activityEvent.Tags)
            {
                if (ProfileRedaction.Redact(matcher, tag.Value, out _))
                {
                    return true;
                }
            }
        }

        foreach (var link in activity.Links)
        {
            foreach (var tag in link.Tags ?? [])
            {
                if (ProfileRedaction.Redact(matcher, tag.Value, out _))
                {
                    return true;
                }
            }
        }

        return false;
    }
}

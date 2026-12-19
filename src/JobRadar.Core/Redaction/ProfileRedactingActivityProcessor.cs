using System.Diagnostics;
using OpenTelemetry;

namespace JobRadar.Core.Redaction;

/// <summary>
/// Runs before the export processors. Replaces a span's name, status description and string tag values
/// (and matched elements of string-array tags) that carry profile text with <see cref="RedactionMarker"/>.
/// A span whose event or link attributes carry profile text is withheld: those attributes can't be
/// rewritten, so the processor clears <see cref="ActivityTraceFlags.Recorded"/> and the export processors
/// after it skip the span. The matcher is read from <paramref name="state"/> for every span, so text added after the
/// tracer was built (the profile, read lazily by a run) is redacted from then on.
/// </summary>
public sealed class ProfileRedactingActivityProcessor(ProfileRedactionState state) : BaseProcessor<Activity>
{
    /// <inheritdoc />
    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var matcher = state.Matcher;
        if (!matcher.IsActive)
        {
            return;
        }

        if (EventsOrLinksMatch(matcher, data))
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

        RedactTags(matcher, data);
    }

    /// <summary>
    /// Activity.AddTag allows repeated keys, while SetTag only reaches the first occurrence of a key. So when
    /// any tag matches, every tag is removed and added back in its original order, with each matching
    /// occurrence replaced by its own redacted value and every clean occurrence kept as it was.
    /// </summary>
    private static void RedactTags(ProfileMatcher matcher, Activity activity)
    {
        var tags = activity.TagObjects.ToList();
        var anyMatched = false;
        for (var i = 0; i < tags.Count; i++)
        {
            if (ProfileRedaction.Redact(matcher, tags[i].Value, out var redacted))
            {
                tags[i] = new KeyValuePair<string, object?>(tags[i].Key, redacted);
                anyMatched = true;
            }
        }

        if (!anyMatched)
        {
            return;
        }

        foreach (var key in tags.Select(tag => tag.Key).Distinct(StringComparer.Ordinal))
        {
            // SetTag with a null value removes the first occurrence of the key; repeat until none is left.
            while (activity.TagObjects.Any(tag => string.Equals(tag.Key, key, StringComparison.Ordinal)))
            {
                activity.SetTag(key, null);
            }
        }

        foreach (var (key, value) in tags)
        {
            activity.AddTag(key, value);
        }
    }

    private static bool EventsOrLinksMatch(ProfileMatcher matcher, Activity activity)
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

namespace JobRadar.Core.Redaction;

/// <summary>Value-level redaction shared by the span and log processors.</summary>
internal static class ProfileRedaction
{
    /// <summary>
    /// True when <paramref name="value"/> carries profile text: a matching string becomes its marker; a
    /// string array becomes a new array with only the matching elements replaced. Other values never match.
    /// </summary>
    public static bool Redact(ProfileMatcher matcher, object? value, out object? redacted)
    {
        switch (value)
        {
            case string text when matcher.Matches(text):
                redacted = RedactionMarker.For(text);
                return true;
            case string?[] array when array.Any(matcher.Matches):
                redacted = array.Select(element => element is not null && matcher.Matches(element) ? RedactionMarker.For(element) : element).ToArray();
                return true;
            default:
                redacted = value;
                return false;
        }
    }
}

namespace JobRadar.Core.Redaction;

/// <summary>
/// The profile text the telemetry redaction looks for, shared by the span and log processors. It starts empty
/// (nothing is redacted) and is filled later, when a run first reads the profile; once filled it stays filled for
/// the life of the process. The processors read <see cref="Matcher"/> again for every span and log record.
/// </summary>
public sealed class ProfileRedactionState
{
    private readonly Lock _gate = new();
    private readonly List<string> _texts = [];
    private volatile ProfileMatcher _matcher = new(null);

    /// <summary>The current matcher; inactive until non-blank text has been added.</summary>
    public ProfileMatcher Matcher => _matcher;

    /// <summary>Adds <paramref name="text"/> to what is redacted; null or blank text changes nothing.</summary>
    public void Add(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_gate)
        {
            if (_texts.Contains(text, StringComparer.Ordinal))
            {
                return;
            }

            _texts.Add(text);
            _matcher = new ProfileMatcher(string.Join('\n', _texts));
        }
    }
}

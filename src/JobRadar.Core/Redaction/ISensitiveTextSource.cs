namespace JobRadar.Core.Redaction;

/// <summary>
/// Extra private text that must never leave the process in telemetry. Read once, when the redaction state is
/// built with the container; with none registered, or blank text, nothing is added. The profile file itself is not
/// a source: it fills <see cref="ProfileRedactionState"/> when a run first reads it.
/// </summary>
public interface ISensitiveTextSource
{
    /// <summary>The full sensitive text, or null/blank when there is none.</summary>
    string? GetSensitiveText();
}

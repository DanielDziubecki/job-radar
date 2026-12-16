namespace JobRadar.Core.Redaction;

/// <summary>
/// The private text that must never leave the process in telemetry (the profile). Read once, when the
/// tracer and logger providers are built; with none registered, or blank text, nothing is redacted.
/// </summary>
public interface ISensitiveTextSource
{
    /// <summary>The full sensitive text, or null/blank when there is none.</summary>
    string? GetSensitiveText();
}

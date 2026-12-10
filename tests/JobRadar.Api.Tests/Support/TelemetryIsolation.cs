namespace JobRadar.Api.Tests.Support;

/// <summary>
/// Keeps test hosts away from live telemetry settings. A test host adds <see cref="Settings"/> as its last
/// (highest-priority) configuration layer: every telemetry setting is cleared, then the test's own values
/// apply, so nothing from environment variables, user secrets or appsettings turns an exporter on.
/// </summary>
public static class TelemetryIsolation
{
    /// <summary>Every telemetry setting a host reads.</summary>
    public static readonly IReadOnlyList<string> Keys =
    [
        "Telemetry:Langfuse:PublicKey",
        "Telemetry:Langfuse:SecretKey",
        "Telemetry:Langfuse:Endpoint",
        "Telemetry:Otlp:Endpoint",
    ];

    /// <summary>All telemetry settings cleared (empty), then <paramref name="overrides"/> applied on top.</summary>
    public static Dictionary<string, string?> Settings(IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var settings = Keys.ToDictionary(key => key, _ => (string?)string.Empty, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value ?? string.Empty;
        }

        return settings;
    }
}

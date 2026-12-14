namespace JobRadar.Api.Tests.Support;

/// <summary>
/// The telemetry settings a test host runs with. Added as the last configuration layer, it blanks all four
/// telemetry settings, so nothing from appsettings, environment variables or user secrets on the machine
/// (a live collector, a real Langfuse key) reaches a test, and then applies the test's own overrides.
/// </summary>
public static class TelemetryTestSettings
{
    public const string LangfusePublicKey = "Telemetry:Langfuse:PublicKey";
    public const string LangfuseSecretKey = "Telemetry:Langfuse:SecretKey";
    public const string LangfuseEndpoint = "Telemetry:Langfuse:Endpoint";
    public const string OtlpEndpoint = "Telemetry:Otlp:Endpoint";

    /// <summary>Every telemetry setting blank, then <paramref name="overrides"/> on top.</summary>
    public static Dictionary<string, string?> Isolated(IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [LangfusePublicKey] = string.Empty,
            [LangfuseSecretKey] = string.Empty,
            [LangfuseEndpoint] = string.Empty,
            [OtlpEndpoint] = string.Empty,
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        return settings;
    }
}

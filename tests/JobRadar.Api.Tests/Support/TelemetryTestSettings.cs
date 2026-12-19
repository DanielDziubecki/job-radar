namespace JobRadar.Api.Tests.Support;

/// <summary>
/// The telemetry settings a test host runs with. Added as the last configuration layer, it blanks all four
/// telemetry settings, the LLM base URL and model settings and Profile:Path, sets synthetic Auth settings and clears
/// ForwardedHeaders:KnownNetworks, so nothing from appsettings, environment variables or user secrets on the machine
/// (a live collector, a real Langfuse key) reaches a test, and then applies the test's own overrides.
/// </summary>
public static class TelemetryTestSettings
{
    public const string LangfusePublicKey = "Telemetry:Langfuse:PublicKey";
    public const string LangfuseSecretKey = "Telemetry:Langfuse:SecretKey";
    public const string LangfuseEndpoint = "Telemetry:Langfuse:Endpoint";
    public const string OtlpEndpoint = "Telemetry:Otlp:Endpoint";
    public const string LlmBaseUrl = "Llm:BaseUrl";
    public const string LlmExtractionModel = "Llm:Steps:Extraction:Model";
    public const string LlmRankingModel = "Llm:Steps:Ranking:Model";
    public const string LlmEmbeddingModel = "Llm:Embeddings:Model";
    public const string ProfilePath = "Profile:Path";

    /// <summary>Every telemetry setting blank, then <paramref name="overrides"/> on top.</summary>
    public static Dictionary<string, string?> Isolated(IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [LangfusePublicKey] = string.Empty,
            [LangfuseSecretKey] = string.Empty,
            [LangfuseEndpoint] = string.Empty,
            [OtlpEndpoint] = string.Empty,
            [LlmBaseUrl] = string.Empty,
            [LlmExtractionModel] = string.Empty,
            [LlmRankingModel] = string.Empty,
            [LlmEmbeddingModel] = string.Empty,
            [ProfilePath] = string.Empty,
            // Synthetic sign-in settings, so every host starts; tests that need others override them.
            [SyntheticAuth.OwnerEmailSetting] = SyntheticAuth.OwnerEmail,
            [SyntheticAuth.ClientIdSetting] = SyntheticAuth.ClientId,
            [SyntheticAuth.ClientSecretSetting] = SyntheticAuth.ClientCredential,
            [SyntheticAuth.KnownNetworksSetting] = string.Empty,
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        return settings;
    }
}

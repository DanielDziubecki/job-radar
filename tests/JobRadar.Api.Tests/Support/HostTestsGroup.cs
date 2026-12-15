namespace JobRadar.Api.Tests.Support;

/// <summary>
/// Every test class that starts an app host. OpenTelemetry listens to activity sources and diagnostic
/// listeners process-wide, so two hosts running at once would see each other's spans; this collection
/// runs those classes one at a time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostTestsGroup
{
    public const string Name = "Hosts";
}

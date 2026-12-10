namespace JobRadar.Worker.Tests;

/// <summary>
/// Test classes that run worker hosts with heartbeats. The heartbeat span source is process-wide, so a host's
/// tracer would also record another host's heartbeats; these classes therefore run one after another.
/// </summary>
[CollectionDefinition(Name)]
public sealed class WorkerHosts
{
    public const string Name = "Worker hosts";
}

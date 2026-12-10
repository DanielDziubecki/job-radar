namespace JobRadar.Api.Tests.Support;

/// <summary>
/// Test classes that serve HTTP requests through API hosts. Inbound request spans come from a process-wide
/// source, so a host's tracer would also record another host's requests; these classes run one after another.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ApiHosts
{
    public const string Name = "API hosts";
}

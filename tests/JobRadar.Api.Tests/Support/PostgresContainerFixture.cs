using Testcontainers.PostgreSql;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// One pgvector Postgres container shared by a test class. It starts on first use, so tests in
/// the class that don't need it (the fast loop) run without Docker.
/// </summary>
public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(PostgresImage.Name).Build();
    private readonly Lazy<Task> _started;

    public PostgresContainerFixture() => _started = new Lazy<Task>(() => _container.StartAsync());

    public async Task<string> GetConnectionStringAsync()
    {
        await _started.Value;
        return _container.GetConnectionString();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

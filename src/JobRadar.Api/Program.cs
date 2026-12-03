var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// Liveness only: the process is up and serving requests. Says nothing about the database or
// the job sources, so it stays cheap enough to poll.
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

await app.RunAsync();

/// <summary>Entry point, public so tests can host the app with WebApplicationFactory.</summary>
public partial class Program;

namespace JobRadar.Api.Tests.Support;

/// <summary>The pinned Postgres image. Keep it equal to the image in docker-compose.yml.</summary>
public static class PostgresImage
{
    public const string Name = "pgvector/pgvector:0.8.1-pg17";
}

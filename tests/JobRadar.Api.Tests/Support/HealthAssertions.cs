using System.Text.Json;

namespace JobRadar.Api.Tests.Support;

/// <summary>Assertions on the exact shape of the /health body.</summary>
public static class HealthAssertions
{
    /// <summary>
    /// The body is exactly {"status":expectedStatus,"checks":{"database":database,"schema":schema}}; the checks
    /// default to the overall status.
    /// </summary>
    public static void AssertExactBody(string body, string expectedStatus, string? database = null, string? schema = null)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(["checks", "status"], root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(expectedStatus, root.GetProperty("status").GetString());

        var checks = root.GetProperty("checks");
        Assert.Equal(JsonValueKind.Object, checks.ValueKind);
        Assert.Equal(["database", "schema"], checks.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.All(checks.EnumerateObject(), check => Assert.Equal(JsonValueKind.String, check.Value.ValueKind));
        Assert.Equal(database ?? expectedStatus, checks.GetProperty("database").GetString());
        Assert.Equal(schema ?? expectedStatus, checks.GetProperty("schema").GetString());
    }
}

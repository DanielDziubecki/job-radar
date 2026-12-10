using System.Text.Json;

namespace JobRadar.Api.Tests.Support;

/// <summary>Assertions on the exact shape of the /health body.</summary>
public static class HealthAssertions
{
    /// <summary>The body is exactly {"status":expected,"checks":{"database":expected}}.</summary>
    public static void AssertExactBody(string body, string expectedStatus)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(["checks", "status"], root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(expectedStatus, root.GetProperty("status").GetString());

        var checks = root.GetProperty("checks");
        Assert.Equal(JsonValueKind.Object, checks.ValueKind);
        var check = Assert.Single(checks.EnumerateObject());
        Assert.Equal("database", check.Name);
        Assert.Equal(JsonValueKind.String, check.Value.ValueKind);
        Assert.Equal(expectedStatus, check.Value.GetString());
    }
}

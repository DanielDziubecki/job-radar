using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Core.Health;

/// <summary>
/// Serializes a health report as <c>{"status":"…","checks":{"name":"…"}}</c>. Descriptions,
/// exceptions and data are left out on purpose: they can carry connection details.
/// </summary>
public static class HealthReportJson
{
    /// <summary>Returns the JSON body for <paramref name="report"/>.</summary>
    public static string Serialize(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("status", report.Status.ToString());
            writer.WriteStartObject("checks");
            foreach (var (name, entry) in report.Entries)
            {
                writer.WriteString(name, entry.Status.ToString());
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

using System.Globalization;
using JobRadar.Core.Storage;
using Npgsql;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// Cost approvals with a source-filter allowance and counted uses (<c>application_helper_submits</c>), for the pages
/// whose model calls pass the monthly allowance gate (/sources, /filters, #301). The factories of those tests set
/// <see cref="CostApprovals.RailwayEnvironmentSetting"/> to <see cref="Environment"/>. Each call uses one unpooled
/// connection, so the many databases of a test class leave no idle pools behind ("too many clients already").
/// </summary>
public static class SourceFilterAllowanceSeeds
{
    /// <summary>The approval environment the page factories run in.</summary>
    public const string Environment = "staging";

    /// <summary>An allowance no test uses up, seeded by default so checks keep working as before.</summary>
    public const long Ample = 1000;

    /// <summary>Records an approval of <paramref name="environment"/> with the given source-filter allowance.</summary>
    public static async Task SeedApprovalAsync(
        string db, long? sourceFilterCalls, DateTimeOffset? createdAt = null, string environment = Environment, long? helperSubmits = null)
    {
        var approval = new CostApproval(environment, new string('a', 64), 1m, false, "[]", createdAt ?? DateTimeOffset.UtcNow.AddMinutes(-5));
        await using var connection = await OpenAsync(db);
        await using var command = new NpgsqlCommand(
            "INSERT INTO cost_approvals (environment, assumptions_hash, projected_monthly_usd, warning, breakdown, created_at, expires_at, "
            + "application_helper_submits_per_month, source_filter_calls_per_month) VALUES (@e, @h, 1, false, '[]', @c, @x, @helper, @sf)",
            connection);
        command.Parameters.AddWithValue("e", approval.Environment);
        command.Parameters.AddWithValue("h", approval.AssumptionsHash);
        command.Parameters.AddWithValue("c", approval.CreatedAt);
        command.Parameters.AddWithValue("x", approval.ExpiresAt);
        command.Parameters.AddWithValue("helper", (object?)helperSubmits ?? DBNull.Value);
        command.Parameters.AddWithValue("sf", (object?)sourceFilterCalls ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Records <paramref name="count"/> uses of <paramref name="kind"/> counted at <paramref name="at"/> (default: an hour ago).</summary>
    public static async Task SeedUsesAsync(string db, string kind, int count, DateTimeOffset? at = null)
    {
        await using var connection = await OpenAsync(db);
        await using var command = new NpgsqlCommand(
            "INSERT INTO application_helper_submits (submitted_at, kind) SELECT @at, @kind FROM generate_series(1, @n)", connection);
        command.Parameters.AddWithValue("at", (at ?? DateTimeOffset.UtcNow.AddHours(-1)).ToUniversalTime());
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("n", count);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>How many uses of <paramref name="kind"/> are recorded.</summary>
    public static async Task<int> UsesAsync(string db, string kind)
    {
        await using var connection = await OpenAsync(db);
        await using var command = new NpgsqlCommand("SELECT count(*)::int FROM application_helper_submits WHERE kind = @kind", connection);
        command.Parameters.AddWithValue("kind", kind);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<NpgsqlConnection> OpenAsync(string db)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}

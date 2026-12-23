using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Cost;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker;

/// <summary>
/// The <c>cost-project</c> command: projects the worst-case monthly LLM cost of the deployed settings
/// (<see cref="CostProjection"/>) and, at or under the budget, records a <see cref="CostApproval"/> for this environment.
/// Exits 0 with an approval, 2 with none (one reason code logged, naming at most the setting), and 1 on an operational
/// failure, logged with the exception type only.
/// </summary>
internal static partial class CostProjectCommand
{
    public const string Name = "cost-project";

    public const int Approved = 0;

    public const int Failed = 1;

    public const int NotApproved = 2;

    private const string LoggerCategory = "JobRadar.Worker." + nameof(CostProjectCommand);

    public static async Task<int> RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        try
        {
            var configuration = services.GetRequiredService<IConfiguration>();
            var projection = CostProjection.Evaluate(configuration);
            if (projection.Reason is { } reason)
            {
                LogNotApproved(logger, reason, projection.Setting ?? "-");
                return NotApproved;
            }

            if (projection.AssumptionsHash is not { } assumptionsHash)
            {
                throw new InvalidOperationException("An approvable projection has no assumptions hash.");
            }

            var environment = CostApprovals.EnvironmentOf(configuration, services.GetRequiredService<IHostEnvironment>().EnvironmentName);
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow().ToUniversalTime();
            var breakdown = JsonSerializer.Serialize(projection.Steps.Select(s => new { step = s.Step, requests = s.Requests, usd = s.Usd }));
            var approval = new CostApproval(environment, assumptionsHash, projection.MonthlyUsd, projection.Warning, breakdown, now)
            {
                ApplicationHelperSubmitsPerMonth = projection.ApplicationHelperSubmitsPerMonth,
                MarketQuestionsPerMonth = projection.MarketQuestionsPerMonth,
                SourceFilterCallsPerMonth = projection.SourceFilterCallsPerMonth,
            };
            await using (var scope = services.CreateAsyncScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
                context.CostApprovals.Add(approval);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var share = projection.BudgetShare.ToString("P1", CultureInfo.InvariantCulture);
            if (projection.Warning)
            {
                LogApprovedWithWarning(logger, environment, projection.MonthlyUsd, share, approval.ExpiresAt);
            }
            else
            {
                LogApproved(logger, environment, projection.MonthlyUsd, share, approval.ExpiresAt);
            }

            foreach (var step in projection.Steps)
            {
                LogStep(logger, step.Step, step.Requests, step.Usd);
            }

            return Approved;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, exception.GetType().Name);
            return Failed;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cost projection gives no approval: {Reason} ({Setting})")]
    private static partial void LogNotApproved(ILogger logger, string reason, string setting);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cost approval recorded for {Environment}: projected {ProjectedMonthlyUsd} USD a month ({BudgetShare} of the budget), valid until {ExpiresAt}")]
    private static partial void LogApproved(ILogger logger, string environment, decimal projectedMonthlyUsd, string budgetShare, DateTimeOffset expiresAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cost approval recorded for {Environment} above 80% of the budget: projected {ProjectedMonthlyUsd} USD a month ({BudgetShare} of the budget), valid until {ExpiresAt}")]
    private static partial void LogApprovedWithWarning(ILogger logger, string environment, decimal projectedMonthlyUsd, string budgetShare, DateTimeOffset expiresAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cost projection step {Step}: {Requests} requests, {Usd} USD a month")]
    private static partial void LogStep(ILogger logger, string step, long requests, decimal usd);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cost projection failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}

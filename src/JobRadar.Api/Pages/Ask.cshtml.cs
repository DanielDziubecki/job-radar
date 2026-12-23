using System.Globalization;
using JobRadar.Core.Market;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace JobRadar.Api.Pages;

/// <summary>What /ask shows.</summary>
public enum AskPageState
{
    /// <summary>The empty question form (GET).</summary>
    Empty,

    /// <summary>The form with the question again and the answer below it.</summary>
    Answered,

    /// <summary>The form re-rendered with the submitted question and a validation message; nothing was asked.</summary>
    Rejected,

    /// <summary>The form with the question again and a friendly notice: the answer service failed (an LLM error or a timeout).</summary>
    Failed,

    /// <summary>The form with the question again and the allowance notice: no approved question allowance, or the 31-day questions reached it. Nothing was asked.</summary>
    AllowanceUnavailable,
}

/// <summary>
/// GET and POST /ask, owner only (the fallback policy): one market question to <see cref="IMarketQuestionService"/>.
/// The question is posted with the form's antiforgery token, never in a query string, and is validated on the server
/// (1–1,000 characters after trimming). A refused question re-renders the form with 200 and a fixed, localized message; a valid
/// one shows the answer. Before a valid question is asked, the shared usage check (<see cref="UsageAllowance"/>) takes
/// the market question allowance of the newest unexpired cost approval of this environment and counts the questions of
/// the last 31 days: with no allowance, or none left, the form comes back with the allowance notice and no model or
/// embedding call is made; otherwise one market_question use is committed before the first call, so a question that
/// fails still counts. When the service fails (an LLM error or a timeout, anything but the request's own
/// cancellation), the form comes back with 200 and a fixed notice naming only the exception's type. Each POST logs one
/// content-free event (the answer's status, the refusal reason or the exception type, and the length), never the
/// question text or an exception message. Market questions read the offer archive, so no private-data guard applies.
/// </summary>
public sealed partial class AskModel(
    IMarketQuestionService questions,
    OfferDbContext context,
    IConfiguration configuration,
    IHostEnvironment hostEnvironment,
    TimeProvider timeProvider,
    IStringLocalizerFactory localizers,
    ILogger<AskModel> logger) : PageModel
{
    /// <summary>The page's texts: the same resources (Resources/Pages/Ask*.resx) its view reads.</summary>
    private readonly IStringLocalizer texts = localizers.Create("Pages.Ask", typeof(AskModel).Assembly.GetName().Name ?? "JobRadar.Api");

    /// <summary>The most characters a question may hold after trimming.</summary>
    public const int MaxQuestionLength = 1000;

    /// <summary>What the page shows.</summary>
    public AskPageState State { get; private set; }

    /// <summary>The question in the box: empty on GET, the submitted question after a POST. Bound from the form body only, never the query string.</summary>
    [BindProperty]
    [FromForm]
    public string? Question { get; set; }

    /// <summary>The answer the service gave, or null when none was asked.</summary>
    public MarketAnswer? Answer { get; private set; }

    /// <summary>The validation message of a refused question, in the current UI culture.</summary>
    public string? Error { get; private set; }

    /// <summary>The short type name of the exception the service threw, or null when it did not fail.</summary>
    public string? FailureType { get; private set; }

    /// <summary>Why the allowance refused the question (<see cref="UsageAllowance.NoApprovalReason"/> or <see cref="UsageAllowance.AllowanceUsedUpReason"/>), or null.</summary>
    public string? AllowanceReason { get; private set; }

    /// <summary>The length the counter shows (after trimming).</summary>
    public int Length { get; private set; }

    /// <summary>Shows the empty question form.</summary>
    public void OnGet()
    {
        State = AskPageState.Empty;
    }

    /// <summary>Asks the question, or re-renders the form with the reason it was refused.</summary>
    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        var trimmed = (Question ?? string.Empty).Trim();
        Length = trimmed.Length;
        if (trimmed.Length == 0)
        {
            LogQuestionRejected(logger, "blank", Length);
            State = AskPageState.Rejected;
            Error = texts["Blank"];
            return Page();
        }

        if (trimmed.Length > MaxQuestionLength)
        {
            LogQuestionRejected(logger, "too_long", Length);
            State = AskPageState.Rejected;
            Error = texts["TooLong", MaxQuestionLength.ToString("N0", CultureInfo.CurrentCulture)];
            return Page();
        }

        var environment = CostApprovals.EnvironmentOf(configuration, hostEnvironment.EnvironmentName);
        if (await UsageAllowance.TryTakeAsync(
                context, UsageKinds.MarketQuestion, environment, timeProvider.GetUtcNow(),
                CostApprovals.FindMarketQuestionAllowanceAsync, cancellationToken) is { } refusal)
        {
            LogQuestionRejected(logger, refusal, Length);
            AllowanceReason = refusal;
            State = AskPageState.AllowanceUnavailable;
            return Page();
        }

        try
        {
            Answer = await questions.AskAsync(trimmed, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            FailureType = exception.GetType().Name;
            LogQuestionFailed(logger, FailureType, Length);
            State = AskPageState.Failed;
            return Page();
        }

        var status = Answer.Status.ToString();
        LogQuestionAnswered(logger, status, Length);
        State = AskPageState.Answered;
        return Page();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "market question answered: {Status}, length {Length}")]
    private static partial void LogQuestionAnswered(ILogger logger, string status, int length);

    [LoggerMessage(Level = LogLevel.Warning, Message = "market question failed: {ExceptionType}, length {Length}")]
    private static partial void LogQuestionFailed(ILogger logger, string exceptionType, int length);

    [LoggerMessage(Level = LogLevel.Information, Message = "market question rejected: {Reason}, length {Length}")]
    private static partial void LogQuestionRejected(ILogger logger, string reason, int length);
}

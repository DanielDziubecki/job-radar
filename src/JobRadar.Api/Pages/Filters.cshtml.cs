using System.ComponentModel.DataAnnotations;
using System.Globalization;
using JobRadar.Core.Database;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;

namespace JobRadar.Api.Pages;

/// <summary>
/// Owner-only list of the saved filters (<see cref="SourceFilterStore"/>) with the sources that use each. A rename
/// changes only the filter's name; a remove is refused while a source uses the filter. New filters are made on /sources (#293).
/// A sentence edit (#294) is checked first (<see cref="SourceFilterParser.ParseWithoutBoardFieldsAsync"/>, saving nothing),
/// then confirmed statelessly: the filter and every source that uses it get the confirmed criteria, each source with its
/// own board fields (<see cref="BoardFieldsStep"/>), in one transaction. Every source-filter model call takes one use of
/// the monthly allowance first (<see cref="UsageAllowance"/>, kind <see cref="UsageKinds.SourceFilter"/>, #301): a refused check makes no call, and a refused board
/// step saves its source with the confirmed criteria and no board fields.
/// </summary>
public sealed partial class FiltersModel(
    SchemaReadinessHealthCheck schema, OfferDbContext context, SourceFilterParser parser, BoardFieldsStep boardFields,
    IStringLocalizer<FiltersModel> localizer, IConfiguration configuration, IHostEnvironment hostEnvironment, TimeProvider timeProvider,
    ILogger<FiltersModel> logger) : PageModel
{
    /// <summary>The longest sentence, the same limit as a filter on /sources.</summary>
    public const int MaxSentenceLength = SourcesModel.MaxSettingLength;

    private readonly SourceFilterStore _store = new(context);

    /// <summary>The filter whose sentence form is open, or null.</summary>
    public long? EditingSentence { get; private set; }

    /// <summary>The criteria of a successful check of <see cref="Sentence"/>; null otherwise.</summary>
    public SourceCriteria? CheckedCriteria { get; private set; }

    /// <summary>The sources a checked sentence reaches (name and kind), by id.</summary>
    public IReadOnlyList<SourceFilterUser> Reach { get; private set; } = [];

    /// <summary>The board kind of each source in <see cref="Reach"/>, by source id.</summary>
    public IReadOnlyDictionary<long, string> ReachKinds { get; private set; } = new Dictionary<long, string>();

    /// <summary>The fixed message of a refused or failed check or confirm, or null.</summary>
    public string? SentenceError { get; private set; }

    /// <summary>The check could not be done: no model configured, a failed call or an invalid answer.</summary>
    public bool CheckFailed { get; private set; }

    /// <summary>Why the monthly allowance refused a sentence check (<see cref="UsageAllowance"/> reason), or null.</summary>
    public string? AllowanceRefusal { get; private set; }

    /// <summary>The filter whose sentence was just saved, or null.</summary>
    public long? Applied { get; private set; }

    /// <summary>What each source of <see cref="Applied"/> got, by id.</summary>
    public IReadOnlyList<AppliedSource> AppliedSources { get; private set; } = [];

    /// <summary>A source updated by a sentence edit: whether its board fields were worked out, or it has none, or it fell back.</summary>
    public sealed record AppliedSource(long Id, string DisplayName, string Kind, AppliedBoardFields BoardFields);

    public enum AppliedBoardFields
    {
        Added,
        None,
        Failed,

        /// <summary>The monthly allowance refused its board-fields call: saved with the confirmed criteria, no call made.</summary>
        Held,
    }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Sentence { get; set; }

    /// <summary>The sentence the posted criteria were checked for.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? CheckedSentence { get; set; }

    /// <summary>The checked criteria as JSON, carried by the form between the check and the confirm.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Criteria { get; set; }

    public IReadOnlyList<SourceFilterListing> Filters { get; private set; } = [];

    /// <summary>The filter whose rename form is open, or null.</summary>
    public long? Renaming { get; private set; }

    /// <summary>The fixed message of a refused rename, or null.</summary>
    public string? NameError { get; private set; }

    public bool Renamed { get; private set; }
    public bool Removed { get; private set; }

    /// <summary>The filter whose removal was refused, with the sources that use it, from the store.</summary>
    public SourceFilterListing? Refused { get; private set; }

    [BindProperty]
    public long? Id { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Name { get; set; }

    public async Task<IActionResult> OnGetAsync(long? rename, long? edit, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return NotFound();
        }

        Filters = await _store.ListAsync(cancellationToken);
        if (rename is { } id)
        {
            if (Find(id) is not { } filter)
            {
                return NotFound();
            }

            Renaming = id;
            Name = filter.Filter.Name;
        }
        else if (edit is { } editId)
        {
            if (Find(editId) is not { } filter)
            {
                return NotFound();
            }

            EditingSentence = editId;
            Sentence = filter.Filter.Sentence;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostCheckSentenceAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (Id is not { } id)
        {
            return NotFound();
        }

        Filters = await _store.ListAsync(cancellationToken);
        if (Find(id) is not { } listing)
        {
            return NotFound();
        }

        EditingSentence = id;
        var sentence = Sentence ?? string.Empty;
        CheckedSentence = null;
        Criteria = null;
        if (SentenceRefusal(sentence) is { } refusal)
        {
            return SentenceRefused(id, refusal, sentence);
        }

        if (await TakeUseAsync(cancellationToken) is { } allowance)
        {
            LogSentenceCheckRefused(logger, id, allowance, sentence.Length);
            AllowanceRefusal = allowance;
            return Page();
        }

        var language = await new AppSettingsStore(context).GetLanguageAsync(cancellationToken) ?? AppLanguage.Pl;
        var result = await parser.ParseWithoutBoardFieldsAsync(sentence, language, cancellationToken);
        if (!result.Succeeded || result.Criteria is not { } criteria)
        {
            LogSentenceCheckFailed(logger, id, result.FailureReason ?? SourceFilterFailures.AnswerInvalid, sentence.Length);
            CheckFailed = true;
            SentenceError = localizer["CheckFailed"];
            return Page();
        }

        CheckedCriteria = criteria;
        CheckedSentence = sentence;
        Criteria = criteria.ToJson();
        // A retired kind (#365) won't get the new sentence, so it is left out of the impact panel.
        var kinds = await context.OfferSources.AsNoTracking().Where(s => s.FilterId == id).ToDictionaryAsync(s => s.Id, s => s.Kind, cancellationToken);
        ReachKinds = kinds.Where(k => !OfferSource.IsRetiredKind(k.Value)).ToDictionary(k => k.Key, k => k.Value);
        Reach = [.. listing.Sources.Where(s => ReachKinds.ContainsKey(s.Id))];
        LogSentenceChecked(logger, id, sentence.Length, criteria.Criteria.Count, Reach.Count);
        return Page();
    }

    public async Task<IActionResult> OnPostConfirmSentenceAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (Id is not { } id)
        {
            return NotFound();
        }

        if (await _store.FindAsync(id, cancellationToken) is null)
        {
            return NotFound();
        }

        var sentence = Sentence ?? string.Empty;
        SourceCriteria? confirmed = null;
        var refusal = SentenceRefusal(sentence) ?? ConfirmedRefusal(sentence, out confirmed);
        if (refusal is not null || confirmed is null)
        {
            Filters = await _store.ListAsync(cancellationToken);
            EditingSentence = id;
            CheckedSentence = null;
            Criteria = null;
            return SentenceRefused(id, refusal ?? ("invalid_criteria", localizer["UncheckedSentence"]), sentence);
        }

        // The board steps run before anything is written; each falls back to the confirmed criteria on its own. A step
        // that would call the model takes one use first, committed on its own; a refused one makes no call.
        // Rows of a retired kind (#365) keep their filter, criteria and archive key: no use, no model call, no edit.
        var sources = (await context.OfferSources.AsNoTracking().Where(s => s.FilterId == id).OrderBy(s => s.Id).ToListAsync(cancellationToken))
            .Where(s => !OfferSource.IsRetiredKind(s.Kind))
            .ToList();
        var results = new List<(OfferSource Source, BoardFieldsResult Result, bool Held)>();
        foreach (var source in sources)
        {
            var callsModel = confirmed.Criteria.Count > 0 && SourceFilterParser.FieldsOf(source.Kind).Count > 0;
            if (callsModel && await TakeUseAsync(cancellationToken) is { } allowance)
            {
                LogBoardFieldsHeld(logger, id, source.Id, allowance);
                results.Add((source, new BoardFieldsResult(confirmed.WithoutBoardFields(), allowance, 0, 0), true));
                continue;
            }

            results.Add((source, await boardFields.AddAsync(confirmed, source.Kind, cancellationToken), false));
        }

        var sourceStore = new OfferSourceStore(context);
        await using (var transaction = await context.Database.BeginTransactionAsync(cancellationToken))
        {
            if (!await _store.ReplaceSentenceAsync(id, sentence, confirmed.ToJson(), cancellationToken))
            {
                return NotFound();
            }

            foreach (var (source, result, _) in results)
            {
                await sourceStore.EditAsync(
                    source.Id, source.DisplayName, source.Kind, source.Url, sentence, result.Criteria.ToJson(), source.ReadPlan, source.Enabled, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        var applied = new List<AppliedSource>();
        foreach (var (source, result, held) in results)
        {
            var state = held ? AppliedBoardFields.Held : result.FallbackReason switch
            {
                null => AppliedBoardFields.Added,
                BoardFieldsFallbacks.NoBoardFields or BoardFieldsFallbacks.NoCriteria => AppliedBoardFields.None,
                _ => AppliedBoardFields.Failed,
            };
            if (state == AppliedBoardFields.Failed)
            {
                LogBoardFieldsFellBack(logger, id, source.Id, result.FallbackReason!);
            }

            applied.Add(new AppliedSource(source.Id, source.DisplayName, source.Kind, state));
        }

        var fallbacks = applied.Count(a => a.BoardFields == AppliedBoardFields.Failed);
        LogSentenceSaved(logger, id, sentence.Length, confirmed.Criteria.Count, applied.Count, fallbacks);
        Applied = id;
        AppliedSources = applied;
        Sentence = null;
        Filters = await _store.ListAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostRenameAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (Id is not { } id)
        {
            return NotFound();
        }

        var name = Name ?? string.Empty;
        var reason = string.IsNullOrWhiteSpace(name) ? "blank_name" : name.Length > SourceFilter.MaxNameLength ? "name_too_long" : null;
        if (reason is not null)
        {
            Filters = await _store.ListAsync(cancellationToken);
            if (Find(id) is null)
            {
                return NotFound();
            }

            LogRenameRejected(logger, id, reason, name.Length);
            NameError = reason == "blank_name"
                ? localizer["BlankName"]
                : localizer["NameTooLong", SourceFilter.MaxNameLength.ToString("N0", CultureInfo.CurrentCulture)];
            Renaming = id;
            Name = null;
            return Page();
        }

        if (!await _store.RenameAsync(id, name, cancellationToken))
        {
            return NotFound();
        }

        LogRenamed(logger, id, name.Length);
        Renamed = true;
        Name = null;
        Filters = await _store.ListAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (Id is not { } id)
        {
            return NotFound();
        }

        var removal = await _store.RemoveAsync(id, cancellationToken);
        if (removal.Outcome == SourceFilterRemovalOutcome.NotFound)
        {
            return NotFound();
        }

        Filters = await _store.ListAsync(cancellationToken);
        if (removal.Outcome == SourceFilterRemovalOutcome.InUse)
        {
            LogRemoveRefused(logger, id, removal.Sources.Count);
            Refused = Find(id) is { } listing ? listing with { Sources = removal.Sources } : null;
            return Page();
        }

        LogRemoved(logger, id);
        Removed = true;
        return Page();
    }

    /// <summary>The refusal code and message of a blank or too long sentence, or null.</summary>
    private (string Reason, string Message)? SentenceRefusal(string sentence) =>
        string.IsNullOrWhiteSpace(sentence) ? ("blank_sentence", localizer["BlankSentence"])
        : sentence.Length > MaxSentenceLength ? ("sentence_too_long", localizer["SentenceTooLong", MaxSentenceLength.ToString("N0", CultureInfo.CurrentCulture)])
        : null;

    /// <summary>The refusal of a confirm that was not checked for exactly <paramref name="sentence"/>, or null with the criteria.</summary>
    private (string Reason, string Message)? ConfirmedRefusal(string sentence, out SourceCriteria? confirmed)
    {
        confirmed = null;
        if (string.IsNullOrEmpty(Criteria))
        {
            return ("unchecked_sentence", localizer["UncheckedSentence"]);
        }

        if (!string.Equals(CheckedSentence, sentence, StringComparison.Ordinal))
        {
            return ("sentence_changed", localizer["SentenceChanged"]);
        }

        try
        {
            confirmed = SourceCriteria.FromJson(SourceFilter.CanonicalCriteria(Criteria));
            return null;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return ("invalid_criteria", localizer["UncheckedSentence"]);
        }
    }

    private PageResult SentenceRefused(long id, (string Reason, string Message) refusal, string sentence)
    {
        LogSentenceRejected(logger, id, refusal.Reason, sentence.Length);
        SentenceError = refusal.Message;
        Sentence = refusal.Reason == "blank_sentence" ? string.Empty : Sentence;
        return Page();
    }

    /// <summary>Takes one source-filter use before a model call: null once taken, else the refusal reason.</summary>
    private Task<string?> TakeUseAsync(CancellationToken cancellationToken) => UsageAllowance.TryTakeAsync(
        context, UsageKinds.SourceFilter, CostApprovals.EnvironmentOf(configuration, hostEnvironment.EnvironmentName), timeProvider.GetUtcNow(),
        CostApprovals.FindSourceFilterAllowanceAsync, cancellationToken);

    private SourceFilterListing? Find(long id) => Filters.FirstOrDefault(f => f.Filter.Id == id);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter renamed: id {Id}, name length {NameLength}")]
    private static partial void LogRenamed(ILogger logger, long id, int nameLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter rename rejected: id {Id}, {Reason}, name length {NameLength}")]
    private static partial void LogRenameRejected(ILogger logger, long id, string reason, int nameLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter remove refused: id {Id}, used by {SourceCount} sources")]
    private static partial void LogRemoveRefused(ILogger logger, long id, int sourceCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter sentence rejected: id {Id}, {Reason}, sentence length {SentenceLength}")]
    private static partial void LogSentenceRejected(ILogger logger, long id, string reason, int sentenceLength);

    [LoggerMessage(Level = LogLevel.Warning, Message = "filter sentence check failed: id {Id}, {Reason}, sentence length {SentenceLength}")]
    private static partial void LogSentenceCheckFailed(ILogger logger, long id, string reason, int sentenceLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter sentence check refused by the monthly allowance: id {Id}, {Reason}, sentence length {SentenceLength}")]
    private static partial void LogSentenceCheckRefused(ILogger logger, long id, string reason, int sentenceLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter source board fields held by the monthly allowance: id {Id}, source {SourceId}, {Reason}")]
    private static partial void LogBoardFieldsHeld(ILogger logger, long id, long sourceId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter sentence checked: id {Id}, sentence length {SentenceLength}, criteria {CriteriaCount}, sources {SourceCount}")]
    private static partial void LogSentenceChecked(ILogger logger, long id, int sentenceLength, int criteriaCount, int sourceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "filter source board fields fell back: id {Id}, source {SourceId}, {Reason}")]
    private static partial void LogBoardFieldsFellBack(ILogger logger, long id, long sourceId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter sentence saved: id {Id}, sentence length {SentenceLength}, criteria {CriteriaCount}, sources {SourceCount}, board field fallbacks {FallbackCount}")]
    private static partial void LogSentenceSaved(ILogger logger, long id, int sentenceLength, int criteriaCount, int sourceCount, int fallbackCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter removed: id {Id}")]
    private static partial void LogRemoved(ILogger logger, long id);

    private async Task<bool> IsReadyAsync(CancellationToken cancellationToken) =>
        (await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken)).Status == HealthStatus.Healthy;
}

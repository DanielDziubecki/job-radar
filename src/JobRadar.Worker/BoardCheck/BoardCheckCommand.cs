using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Worker.BoardCheck;

/// <summary>
/// The <c>board-check</c> command (#416): runs the real board setup (<see cref="IBoardSetupService"/>, empty criteria) on
/// every address of a JSON data file and prints one row per board: its outcome (<c>plan:&lt;method&gt;</c> or the refusal
/// code), warning codes, offers on the first listing page, whether an offer's full text was read, model calls, USD and
/// <c>ok</c> / <c>MISMATCH</c> against the entry's expected outcomes. It saves nothing. Before each board it compares
/// the spend so far with <c>--max-usd</c> (default 1); at or above it no further board is set up and the rest are
/// listed as not reached, so a run can go over the cap by at most one board's spend. A setup that throws is an
/// <c>error:&lt;type&gt;</c> row and adds no spend to the cap. Only the data file's addresses, fixed codes and numbers are
/// printed. Before the header and any board it checks the board-setup and extraction step models; each blank one is a
/// <c>refused=model_not_configured\tsetting=&lt;setting name&gt;</c> line (the name only, never a value) and no board is
/// set up. Exits 0 when every row is ok, 1 on a mismatch or a board not reached, 2 for bad arguments, a missing or
/// invalid data file, or a blank step model.
/// </summary>
internal static class BoardCheckCommand
{
    public const string Name = "board-check";

    public const int Ok = 0;

    public const int Mismatch = 1;

    public const int Refused = 2;

    /// <summary>The default data file, relative to <see cref="AppContext.BaseDirectory"/> (/app in the worker image).</summary>
    public static readonly string DefaultFile = Path.Combine("BoardCheck", "boards.json");

    private const decimal DefaultMaxUsd = 1m;

    /// <summary>The steps a board setup calls a model for, in the order their missing settings are printed.</summary>
    private static readonly string[] RequiredSteps = [LlmSteps.BoardSetup, LlmSteps.Extraction];

    /// <summary>The parsed command line and data file, or the fixed reason they were refused.</summary>
    internal sealed record Arguments(IReadOnlyList<Entry> Entries, decimal MaxUsd, string? RefusalReason)
    {
        public static Arguments Refuse(string reason) => new([], 0m, reason);
    }

    /// <summary>One board of the data file.</summary>
    internal sealed record Entry(Uri Address, IReadOnlyList<string> Accept, IReadOnlyList<string>? Warnings);

    /// <summary>Parses the arguments after <c>board-check</c> and reads the data file; never throws for bad input.</summary>
    public static Arguments Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? file = null;
        var maxUsd = DefaultMaxUsd;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--file" && i + 1 < args.Length && file is null)
            {
                file = args[++i];
            }
            else if (args[i] == "--max-usd" && i + 1 < args.Length)
            {
                if (!decimal.TryParse(args[++i], NumberStyles.Number, CultureInfo.InvariantCulture, out maxUsd) || maxUsd <= 0m)
                {
                    return Arguments.Refuse("max_usd_invalid");
                }
            }
            else
            {
                return Arguments.Refuse("arguments_invalid");
            }
        }

        var path = file ?? Path.Combine(AppContext.BaseDirectory, DefaultFile);
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Arguments.Refuse("file_missing");
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            {
                return Arguments.Refuse("file_invalid");
            }

            var entries = new List<Entry>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("address", out var address) || address.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(address.GetString(), UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    return Arguments.Refuse("address_invalid");
                }

                if (!element.TryGetProperty("accept", out var accept) || Strings(accept) is not { Count: > 0 } accepted)
                {
                    return Arguments.Refuse("accept_invalid");
                }

                IReadOnlyList<string>? warnings = null;
                if (element.TryGetProperty("warnings", out var expectedWarnings))
                {
                    warnings = Strings(expectedWarnings);
                    if (warnings is null)
                    {
                        return Arguments.Refuse("warnings_invalid");
                    }
                }

                entries.Add(new Entry(uri, accepted, warnings));
            }

            return new Arguments(entries, maxUsd, null);
        }
        catch (JsonException)
        {
            return Arguments.Refuse("file_invalid");
        }
    }

    /// <summary>Checks every entry in file order and writes the table to <paramref name="output"/>.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, Arguments arguments, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        var llm = services.GetRequiredService<LlmOptions>();
        var missing = RequiredSteps.Where(step => llm.StepModel(step) is null).ToList();
        if (missing.Count > 0)
        {
            foreach (var step in missing)
            {
                await output.WriteLineAsync("refused=model_not_configured\tsetting=" + LlmOptions.StepModelSetting(step)).ConfigureAwait(false);
            }

            return Refused;
        }

        var setup = services.GetRequiredService<IBoardSetupService>();
        await output.WriteLineAsync("address\toutcome\twarnings\tfirst_page_offers\toffer_text\tcalls\tusd\tresult").ConfigureAwait(false);
        var spent = 0m;
        var calls = 0;
        var mismatches = 0;
        var checkedBoards = 0;
        var notReached = new List<Uri>();
        foreach (var entry in arguments.Entries)
        {
            if (spent >= arguments.MaxUsd)
            {
                notReached.Add(entry.Address);
                continue;
            }

            checkedBoards++;
            Row row;
            try
            {
                var outcome = await setup.SetUpAsync(entry.Address, new SourceCriteria([]), cancellationToken).ConfigureAwait(false);
                row = RowOf(outcome);
                spent += outcome.SpentUsd;
                calls += outcome.Calls;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                row = new Row("error:" + exception.GetType().Name, [], null, "-", null, null);
            }

            var ok = !row.Outcome.StartsWith("error:", StringComparison.Ordinal) && Matches(entry, row);
            if (!ok)
            {
                mismatches++;
            }

            await output.WriteLineAsync(string.Join('\t',
                entry.Address.AbsoluteUri,
                row.Outcome,
                row.Warnings.Count == 0 ? "-" : string.Join(',', row.Warnings),
                row.FirstPageOffers?.ToString(CultureInfo.InvariantCulture) ?? "-",
                row.OfferText,
                row.Calls?.ToString(CultureInfo.InvariantCulture) ?? "-",
                row.Usd is { } usd ? Usd(usd) : "-",
                ok ? "ok" : "MISMATCH")).ConfigureAwait(false);
        }

        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"total\tboards={checkedBoards}\tcalls={calls}\tusd={Usd(spent)}\tmismatches={mismatches}\tnot_reached={notReached.Count}")).ConfigureAwait(false);
        if (notReached.Count > 0)
        {
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"run cap of {Usd(arguments.MaxUsd)} USD reached; not reached:")).ConfigureAwait(false);
            foreach (var address in notReached)
            {
                await output.WriteLineAsync("not_reached\t" + address.AbsoluteUri).ConfigureAwait(false);
            }
        }

        return mismatches == 0 && notReached.Count == 0 ? Ok : Mismatch;
    }

    private sealed record Row(string Outcome, IReadOnlyList<string> Warnings, int? FirstPageOffers, string OfferText, int? Calls, decimal? Usd);

    private static Row RowOf(BoardSetupOutcome outcome)
    {
        var warnings = outcome.Warnings.Select(w => w.Code).ToList();
        if (outcome.RefusalCode is { } code || outcome.TestRead is not { VerifiedPlan: { } plan } read)
        {
            return new Row(outcome.RefusalCode ?? BoardSetupRefusals.SetupFailed, warnings, null, "-", outcome.Calls, outcome.SpentUsd);
        }

        var offerText = read.OfferPages switch
        {
            OfferPagesStatus.Working => "yes",
            OfferPagesStatus.NotWorking => "no",
            _ => "-",
        };
        return new Row("plan:" + plan.Method, warnings, read.FirstPageOffers, offerText, outcome.Calls, outcome.SpentUsd);
    }

    private static bool Matches(Entry entry, Row row)
    {
        var outcomeOk = entry.Accept.Any(a => a == row.Outcome || (a == "plan" && row.Outcome.StartsWith("plan:", StringComparison.Ordinal)));
        return outcomeOk && (entry.Warnings is null || entry.Warnings.ToHashSet(StringComparer.Ordinal).SetEquals(row.Warnings));
    }

    private static string Usd(decimal usd) => usd.ToString("0.0000", CultureInfo.InvariantCulture);

    private static List<string>? Strings(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                return null;
            }

            values.Add(item.GetString()!);
        }

        return values;
    }
}

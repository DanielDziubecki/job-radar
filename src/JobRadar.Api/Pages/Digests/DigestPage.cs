using System.Globalization;
using JobRadar.Core.Digest;
using JobRadar.Core.Pipeline;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Pages.Digests;

/// <summary>Which item of the top bar's nav the page is.</summary>
public enum DigestNav
{
    /// <summary>Neither.</summary>
    None,

    /// <summary>/digests/latest.</summary>
    Latest,

    /// <summary>/digests and /digests/{id}.</summary>
    Archive,

    /// <summary>/profile, the preferences editor.</summary>
    Profile,

    /// <summary>/cv, the current CV and its upload.</summary>
    Cv,

    /// <summary>/material, the owner's projects and notes.</summary>
    Material,

    /// <summary>/filters, the saved filters.</summary>
    Filters,

    /// <summary>/ask, the market question box.</summary>
    Ask,

    /// <summary>/sources, the managed sources board.</summary>
    Sources,
}

/// <summary>
/// The shared base of the owner's digest pages (owner only through the fallback policy): the reader, the page texts
/// (<c>Resources/Pages/Digests/DigestPageModel</c>, English and Polish), and dates shown in <c>Pipeline:TimeZone</c>, the
/// zone the 07:00 deadline uses, with the request's culture.
/// </summary>
public abstract class DigestPageModel(IDigestReader reader, IOptions<PipelineOptions> pipeline, IStringLocalizer<DigestPageModel> text) : PageModel
{
    /// <summary>The digest reader.</summary>
    protected IDigestReader Reader { get; } = reader;

    /// <summary>The digest pages' own texts in the request's language.</summary>
    public IStringLocalizer Text { get; } = text;

    /// <summary>The IANA id of the zone dates are shown in.</summary>
    public string TimeZoneId => pipeline.Value.TimeZone;

    /// <summary>The nav item this page marks as current.</summary>
    public abstract DigestNav Nav { get; }

    /// <summary><paramref name="utc"/> in <see cref="TimeZoneId"/>.</summary>
    public DateTimeOffset Local(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, pipeline.Value.ResolveTimeZone());

    /// <summary>A long local date, e.g. <c>Saturday, 19 December</c> or <c>sobota, 19 grudnia</c>, split into weekday and day-month.</summary>
    public (string Weekday, string DayMonth) Headline(DateTimeOffset utc)
    {
        var local = Local(utc);
        return (local.ToString("dddd", DigestCountFormat.DisplayCulture), local.ToString("d MMMM", DigestCountFormat.DisplayCulture));
    }

    /// <summary>A short local date with the year, e.g. <c>Sat, 19 Dec 2026</c> or <c>sob., 19 gru 2026</c>.</summary>
    public string ShortDate(DateTimeOffset utc) => Local(utc).ToString("ddd, d MMM yyyy", DigestCountFormat.DisplayCulture);

    /// <summary>A local date without the weekday, e.g. <c>19 Dec 2026</c> or <c>19 gru 2026</c>.</summary>
    public string Date(DateTimeOffset utc) => Local(utc).ToString("d MMM yyyy", DigestCountFormat.DisplayCulture);

    /// <summary>The local time of day, e.g. <c>06:41</c>.</summary>
    public string Time(DateTimeOffset utc) => Local(utc).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>The offer count as words: <c>no offers</c>, <c>1 offer</c>, <c>4 offers</c>; <c>brak ofert</c>, <c>1 oferta</c>, <c>2 oferty</c>, <c>5 ofert</c>.</summary>
    public static string Offers(IStringLocalizer text, int count) => DigestCountFormat.Count(text, "Offers", count);

    /// <summary>The CV version count as words: <c>3 versions</c>, <c>3 wersje</c>.</summary>
    public static string Versions(IStringLocalizer text, int count) => DigestCountFormat.Count(text, "Versions", count);

    /// <summary>The digest count as words: <c>7 digests</c>, <c>7 przeglądów</c>.</summary>
    public static string DigestCount(IStringLocalizer text, int count) => DigestCountFormat.Count(text, "Digests", count);

    /// <summary>The word after a bare offer count (<c>offers</c>, <c>oferty</c>); a count of zero takes the many form.</summary>
    public static string OfferWord(IStringLocalizer text, int count)
    {
        var category = DigestCountFormat.Category(count, CultureInfo.CurrentCulture);
        return text["OfferWord_" + (category == PluralCategory.Zero ? PluralCategory.Many : category)];
    }

    /// <summary>
    /// The salary ranges as the digest file shows them (<see cref="DigestRenderer.SalaryRange"/>), with the period word in
    /// the request's language; <c>Salary not given</c> when there are none.
    /// </summary>
    public string Salary(IReadOnlyList<DigestSalarySnapshot> ranges) => ranges.Count == 0
        ? Text["SalaryNotGiven"]
        : string.Join("; ", ranges.Select(r => DigestRenderer.SalaryRange(r, Text["Period_" + r.Period.ToString()])));

    /// <summary>The gaps line: <c>Missing: a, b</c> or <c>Missing: nothing</c>, in the request's language; gap names as stored.</summary>
    public string Gaps(IReadOnlyList<string> gaps) => gaps.Count == 0
        ? Text["MissingNothing"]
        : Text["MissingList", string.Join(", ", gaps)];
}

/// <summary>Which plural form a count takes.</summary>
public enum PluralCategory
{
    /// <summary>Zero: its own phrase (<c>no offers</c>, <c>brak ofert</c>).</summary>
    Zero,

    /// <summary>One (<c>1 offer</c>, <c>1 oferta</c>).</summary>
    One,

    /// <summary>Polish 2–4 except 12–14, also 22–24 and so on (<c>2 oferty</c>); English has none.</summary>
    Few,

    /// <summary>Every other count (<c>5 ofert</c>, <c>5 offers</c>).</summary>
    Many,
}

/// <summary>The plural rule and the display culture of the digest pages.</summary>
public static class DigestCountFormat
{
    /// <summary>
    /// The culture whose month and weekday names dates show: the request's culture in Polish, the invariant culture
    /// otherwise, so English dates read exactly as before (e.g. <c>Sep</c>, not en-GB's <c>Sept</c>).
    /// </summary>
    public static CultureInfo DisplayCulture => IsPolish(CultureInfo.CurrentCulture) ? CultureInfo.CurrentCulture : CultureInfo.InvariantCulture;

    /// <summary>The plural form <paramref name="count"/> takes in <paramref name="culture"/>.</summary>
    public static PluralCategory Category(int count, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (count == 0)
        {
            return PluralCategory.Zero;
        }

        if (count == 1)
        {
            return PluralCategory.One;
        }

        if (!IsPolish(culture))
        {
            return PluralCategory.Many;
        }

        var (lastDigit, lastTwo) = (count % 10, count % 100);
        return lastDigit is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? PluralCategory.Few : PluralCategory.Many;
    }

    /// <summary>The resource <c>{name}_{category}</c> for <paramref name="count"/>, with the invariant number in <c>{0}</c>.</summary>
    public static string Count(IStringLocalizer text, string name, int count)
    {
        ArgumentNullException.ThrowIfNull(text);
        var category = Category(count, CultureInfo.CurrentCulture);
        return text[name + "_" + category, count.ToString(CultureInfo.InvariantCulture)];
    }

    private static bool IsPolish(CultureInfo culture) => culture.TwoLetterISOLanguageName == "pl";
}

/// <summary>What the shared digest partial renders: the page (for dates), the digest, and whether it is /digests/latest.</summary>
public sealed record DigestPartial(DigestPageModel Page, DigestView Digest, bool IsLatest);

/// <summary>What the nothing-published partial renders: the page texts and the eyebrow label (latest digest or archive).</summary>
public sealed record NothingPublishedPartial(IStringLocalizer Text, string Eyebrow);

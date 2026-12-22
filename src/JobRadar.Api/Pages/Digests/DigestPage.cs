using System.Globalization;
using JobRadar.Core.Digest;
using JobRadar.Core.Pipeline;
using Microsoft.AspNetCore.Mvc.RazorPages;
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

    /// <summary>/ask, the market question box.</summary>
    Ask,

    /// <summary>/sources, the managed sources board.</summary>
    Sources,
}

/// <summary>
/// The shared base of the owner's digest pages (owner only through the fallback policy): the reader, and dates shown
/// in <c>Pipeline:TimeZone</c>, the zone the 07:00 deadline uses.
/// </summary>
public abstract class DigestPageModel(IDigestReader reader, IOptions<PipelineOptions> pipeline) : PageModel
{
    /// <summary>The empty state's lead line on /digests/latest and /digests.</summary>
    public const string NothingPublished = "No digest has been published yet.";

    /// <summary>The digest reader.</summary>
    protected IDigestReader Reader { get; } = reader;

    /// <summary>The IANA id of the zone dates are shown in.</summary>
    public string TimeZoneId => pipeline.Value.TimeZone;

    /// <summary>The nav item this page marks as current.</summary>
    public abstract DigestNav Nav { get; }

    /// <summary><paramref name="utc"/> in <see cref="TimeZoneId"/>.</summary>
    public DateTimeOffset Local(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, pipeline.Value.ResolveTimeZone());

    /// <summary>A long local date, e.g. <c>Saturday, 19 December</c> split into weekday and day-month.</summary>
    public (string Weekday, string DayMonth) Headline(DateTimeOffset utc)
    {
        var local = Local(utc);
        return (local.ToString("dddd", CultureInfo.InvariantCulture), local.ToString("d MMMM", CultureInfo.InvariantCulture));
    }

    /// <summary>A short local date with the year, e.g. <c>Sat, 19 Dec 2026</c>.</summary>
    public string ShortDate(DateTimeOffset utc) => Local(utc).ToString("ddd, d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>The local time of day, e.g. <c>06:41</c>.</summary>
    public string Time(DateTimeOffset utc) => Local(utc).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>The offer count as words: <c>no offers</c>, <c>1 offer</c>, <c>4 offers</c>.</summary>
    public static string Offers(int count) => count switch
    {
        0 => "no offers",
        1 => "1 offer",
        _ => string.Create(CultureInfo.InvariantCulture, $"{count} offers"),
    };
}

/// <summary>What the shared digest partial renders: the page (for dates), the digest, and whether it is /digests/latest.</summary>
public sealed record DigestPartial(DigestPageModel Page, DigestView Digest, bool IsLatest);

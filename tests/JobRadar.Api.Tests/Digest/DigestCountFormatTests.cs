using System.Globalization;
using JobRadar.Api.Pages.Digests;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Tests.Digest;

/// <summary>
/// The digest pages' counts as words, read from the app's real resources: Polish plural forms (1 oferta, 2 oferty,
/// 5 ofert, brak ofert) and the English ones as before. No host, no database.
/// </summary>
public sealed class DigestCountFormatTests
{
    [Theory]
    [InlineData(0, "brak ofert")]
    [InlineData(1, "1 oferta")]
    [InlineData(2, "2 oferty")]
    [InlineData(3, "3 oferty")]
    [InlineData(4, "4 oferty")]
    [InlineData(22, "22 oferty")]
    [InlineData(104, "104 oferty")]
    [InlineData(5, "5 ofert")]
    [InlineData(11, "11 ofert")]
    [InlineData(12, "12 ofert")]
    [InlineData(13, "13 ofert")]
    [InlineData(14, "14 ofert")]
    [InlineData(25, "25 ofert")]
    [InlineData(112, "112 ofert")]
    public void InPolishTheOfferCountUsesThePolishPluralForm(int count, string expected) =>
        Assert.Equal(expected, InCulture("pl-PL", text => DigestPageModel.Offers(text, count)));

    [Theory]
    [InlineData("en-GB", 0, "no offers")]
    [InlineData("en-GB", 1, "1 offer")]
    [InlineData("en-GB", 4, "4 offers")]
    [InlineData("en-GB", 22, "22 offers")]
    [InlineData("", 0, "no offers")]
    [InlineData("", 1, "1 offer")]
    [InlineData("", 4, "4 offers")]
    public void InEnglishAndInvariantTheOfferCountReadsAsBefore(string culture, int count, string expected) =>
        Assert.Equal(expected, InCulture(culture, text => DigestPageModel.Offers(text, count)));

    [Theory]
    [InlineData("pl-PL", 1, "1 wersja")]
    [InlineData("pl-PL", 3, "3 wersje")]
    [InlineData("pl-PL", 5, "5 wersji")]
    [InlineData("pl-PL", 12, "12 wersji")]
    [InlineData("pl-PL", 23, "23 wersje")]
    [InlineData("en-GB", 1, "1 version")]
    [InlineData("en-GB", 3, "3 versions")]
    public void TheCvVersionCountUsesTheLanguagesPluralForm(string culture, int count, string expected) =>
        Assert.Equal(expected, InCulture(culture, text => DigestPageModel.Versions(text, count)));

    [Theory]
    [InlineData("pl-PL", 1, "1 przegląd")]
    [InlineData("pl-PL", 2, "2 przeglądy")]
    [InlineData("pl-PL", 7, "7 przeglądów")]
    [InlineData("pl-PL", 14, "14 przeglądów")]
    [InlineData("en-GB", 1, "1 digest")]
    [InlineData("en-GB", 7, "7 digests")]
    public void TheDigestCountUsesTheLanguagesPluralForm(string culture, int count, string expected) =>
        Assert.Equal(expected, InCulture(culture, text => DigestPageModel.DigestCount(text, count)));

    [Theory]
    [InlineData(0, PluralCategory.Zero)]
    [InlineData(1, PluralCategory.One)]
    [InlineData(2, PluralCategory.Few)]
    [InlineData(24, PluralCategory.Few)]
    [InlineData(102, PluralCategory.Few)]
    [InlineData(12, PluralCategory.Many)]
    [InlineData(21, PluralCategory.Many)]
    [InlineData(111, PluralCategory.Many)]
    public void ThePolishPluralRulePicksOneFewOrMany(int count, PluralCategory expected) =>
        Assert.Equal(expected, DigestCountFormat.Category(count, CultureInfo.GetCultureInfo("pl-PL")));

    [Theory]
    [InlineData(0, PluralCategory.Zero)]
    [InlineData(1, PluralCategory.One)]
    [InlineData(2, PluralCategory.Many)]
    [InlineData(22, PluralCategory.Many)]
    public void TheEnglishPluralRuleHasOnlyOneAndOther(int count, PluralCategory expected) =>
        Assert.Equal(expected, DigestCountFormat.Category(count, CultureInfo.GetCultureInfo("en-GB")));

    /// <summary>Runs <paramref name="format"/> with the app's digest resources under <paramref name="culture"/>.</summary>
    private static string InCulture(string culture, Func<IStringLocalizer, string> format)
    {
        var factory = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance);
        var text = factory.Create(typeof(DigestPageModel));
        var (before, beforeUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            return format(text);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (before, beforeUi);
        }
    }
}

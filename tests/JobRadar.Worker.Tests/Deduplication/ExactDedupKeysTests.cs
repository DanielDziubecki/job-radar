using JobRadar.Core.Deduplication;

namespace JobRadar.Worker.Tests.Deduplication;

/// <summary>The exact deduplication keys: the normalized URL and the company/title/locations key, without a database.</summary>
public sealed class ExactDedupKeysTests
{
    // ---- URL normalization ------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://EXAMPLE.test/offers/1", "https://example.test/offers/1")]
    [InlineData("HTTPS://example.test/offers/1", "https://example.test/offers/1")]
    [InlineData("https://www.example.test/offers/1", "https://example.test/offers/1")]
    [InlineData("http://example.test/offers/1", "https://example.test/offers/1")]
    [InlineData("https://example.test:443/offers/1", "https://example.test/offers/1")]
    [InlineData("http://example.test:80/offers/1", "https://example.test/offers/1")]
    [InlineData("https://example.test/offers/1#apply", "https://example.test/offers/1")]
    [InlineData("https://example.test/offers/1?utm_source=x&utm_medium=y", "https://example.test/offers/1")]
    [InlineData("https://example.test/offers/1/", "https://example.test/offers/1")]
    [InlineData("  https://example.test/offers/1  ", "https://example.test/offers/1")]
    [InlineData("https://www.Example.test/offers/1/?utm_source=x#top", "https://example.test/offers/1")]
    public void EquivalentUrlsNormalizeToTheSameUrl(string url, string expected)
    {
        Assert.Equal(expected, ExactDedupKeys.NormalizeUrl(url));
    }

    [Fact]
    public void NonUtmQueryParametersAreKeptInTheirOrder()
    {
        Assert.Equal(
            "https://example.test/offers?b=2&a=1",
            ExactDedupKeys.NormalizeUrl("https://example.test/offers?b=2&utm_campaign=z&a=1"));
    }

    [Fact]
    public void AnEmptyQuerySegmentIsKeptSoUrlsThatDifferOnlyInSeparatorsStayDistinct()
    {
        var doubled = ExactDedupKeys.NormalizeUrl("https://example.test/offers?a=1&&b=2");
        var single = ExactDedupKeys.NormalizeUrl("https://example.test/offers?a=1&b=2");

        Assert.Equal("https://example.test/offers?a=1&&b=2", doubled);
        Assert.Equal("https://example.test/offers?a=1&b=2", single);
        Assert.NotEqual(doubled, single);
    }

    [Fact]
    public void AUtmParameterIsRemovedWithOneSeparatorAndAnExistingEmptySegmentIsKept()
    {
        Assert.Equal(
            "https://example.test/offers?a=1&&b=2",
            ExactDedupKeys.NormalizeUrl("https://example.test/offers?a=1&utm_source=x&&b=2"));
    }

    [Theory]
    [InlineData("https://example.test/offers/1?utm_x=1&")]
    [InlineData("https://example.test/offers/1?")]
    public void AQueryThatIsEmptyAfterRemovingTrackingGivesNoQuestionMark(string url)
    {
        Assert.Equal("https://example.test/offers/1", ExactDedupKeys.NormalizeUrl(url));
    }

    [Fact]
    public void OnlyTheQueryDelimiterIsRemovedSoAParameterNameStartingWithAQuestionMarkStaysDistinct()
    {
        Assert.Equal("https://example.test/offers??id=1", ExactDedupKeys.NormalizeUrl("https://example.test/offers??id=1"));
        Assert.NotEqual(
            ExactDedupKeys.NormalizeUrl("https://example.test/offers??id=1"),
            ExactDedupKeys.NormalizeUrl("https://example.test/offers?id=1"));
    }

    [Fact]
    public void UrlsWithDifferentUserInfoStayDistinct()
    {
        Assert.NotEqual(
            ExactDedupKeys.NormalizeUrl("https://tenant-a@example.test/offers/1"),
            ExactDedupKeys.NormalizeUrl("https://tenant-b@example.test/offers/1"));
        Assert.NotEqual(
            ExactDedupKeys.NormalizeUrl("https://tenant-a@example.test/offers/1"),
            ExactDedupKeys.NormalizeUrl("https://example.test/offers/1"));
    }

    [Fact]
    public void UserInfoIsKeptWhileTheRestOfTheUrlIsNormalized()
    {
        Assert.Equal(
            "https://tenant-a@example.test/offers/1",
            ExactDedupKeys.NormalizeUrl("http://tenant-a@WWW.Example.test:80/offers/1/?utm_source=x#top"));
    }

    [Fact]
    public void ANonDefaultPortIsKept()
    {
        Assert.Equal("https://example.test:8443/offers/1", ExactDedupKeys.NormalizeUrl("https://example.test:8443/offers/1"));
    }

    [Fact]
    public void AnIpv6HostKeepsItsBracketsSoThePortStaysApartFromTheAddress()
    {
        Assert.Equal("https://[2001:db8::1]:8080/offers/1", ExactDedupKeys.NormalizeUrl("https://[2001:db8::1]:8080/offers/1"));
        Assert.NotEqual(
            ExactDedupKeys.NormalizeUrl("https://[2001:db8::1]:8080/offers/1"),
            ExactDedupKeys.NormalizeUrl("https://[2001:db8::1:8080]/offers/1"));
    }

    [Fact]
    public void ThePathKeepsItsCase()
    {
        Assert.NotEqual(ExactDedupKeys.NormalizeUrl("https://example.test/Offers/1"), ExactDedupKeys.NormalizeUrl("https://example.test/offers/1"));
    }

    [Fact]
    public void DifferentPathsStayDifferent()
    {
        Assert.NotEqual(ExactDedupKeys.NormalizeUrl("https://example.test/offers/1"), ExactDedupKeys.NormalizeUrl("https://example.test/offers/2"));
    }

    // ---- Company/title/locations key --------------------------------------------------------------------

    public static TheoryData<string, string, string[], string, string, string[]> EquivalentTextCases => new()
    {
        { "Acme Sp. z o.o.", "Senior .NET Developer", ["Warszawa"], "ACME SP. Z O.O.", "senior .net developer", ["WARSZAWA"] },
        { "Acme Sp. z o.o.", "Senior .NET Developer", ["Warszawa"], "  acme  sp.  z o.o. ", "Senior\t.NET   Developer ", [" Warszawa "] },
        { "Zażółć Gęślą", "Inżynier", ["Kraków", "Łódź"], "Zazolc Gesla", "Inzynier", ["Krakow", "Lodz"] },
        { "Acme", "Developer", ["Kraków", "Warszawa"], "Acme", "Developer", ["warszawa", "Krakow"] },
        { "Acme", "Developer", ["Warszawa", "Warszawa"], "Acme", "Developer", ["Warszawa"] },
        { "Acme", "Developer", [], "acme", "developer", [] },
        { "ΟΔΟΣ", "Developer", ["Αθήνα"], "οδος", "Developer", ["ΑΘΗΝΑ"] },
        { "Großmann", "Developer", [], "GROSSMANN", "Developer", [] },
        { "Acme", "O\uFB03ce Manager", [], "Acme", "Office Manager", [] },
        { "Acme", "\uFB01nance Analyst", [], "Acme", "FINANCE ANALYST", [] },
        { "Acme", "Developer", ["\u0130stanbul"], "Acme", "Developer", ["istanbul"] },
        { "Acme", "Developer\U0001E944", [], "Acme", "Developer", [] },
    };

    [Fact]
    public void ASupplementaryPlaneNonspacingMarkIsStripped()
    {
        Assert.Equal("developer", ExactDedupKeys.NormalizeText("Developer\U0001E944"));
    }

    [Fact]
    public void SupplementaryPlaneLettersAreFoldedAndOtherSymbolsKeptWholeWithoutLoneSurrogates()
    {
        var normalized = ExactDedupKeys.NormalizeText("\U0001E900\U0001F600");

        Assert.Equal("\U0001E922\U0001F600", normalized);
        for (var i = 0; i < normalized.Length; i++)
        {
            if (char.IsHighSurrogate(normalized[i]))
            {
                Assert.True(i + 1 < normalized.Length && char.IsLowSurrogate(normalized[i + 1]), $"Unpaired high surrogate at {i}.");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(normalized[i]), $"Lone low surrogate at {i}.");
            }
        }
    }

    [Fact]
    public void TextKeysOfBmpTextAreTheSameAsBeforeTheRuneChange()
    {
        Assert.Equal("2c1e563c3102c88a747a759d25b94c11ebd02b8b0f16718e1c36984e6fd74d8c", ExactDedupKeys.TextKey("Acme", "Developer", ["Warszawa"]));
        Assert.Equal("cc8a42c86274113ac9deed4780dda37f83dac9e1e25bceb179155a9d193b1d8e", ExactDedupKeys.TextKey("Gro\u00DFmann", "O\uFB03ce Manager", ["Krak\u00F3w"]));
    }

    [Fact]
    public void TheCaseFoldingTableHeaderDocumentsItsSourceRegenerationAndLicence()
    {
        using var stream = typeof(ExactDedupKeys).Assembly.GetManifestResourceStream("JobRadar.Core.Deduplication.CaseFolding.txt");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var header = string.Join('\n', reader.ReadToEnd().Split('\n').Where(line => line.StartsWith('#')));

        Assert.Contains("15.0.0", header, StringComparison.Ordinal);
        Assert.Contains("unidata_version", header, StringComparison.Ordinal);
        Assert.Matches(@"Python 3\.\d+\.\d+", header);
        Assert.Contains(header.Split('\n'), line => line.Contains("casefold()", StringComparison.Ordinal) && line.Contains("python", StringComparison.Ordinal));
        Assert.Contains("Unicode, Inc.", header, StringComparison.Ordinal);
        Assert.Contains("Copyright", header, StringComparison.Ordinal);
        Assert.Contains("Permission is hereby granted", header, StringComparison.Ordinal);
        Assert.Contains("unicode.org", header, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(EquivalentTextCases))]
    public void EquivalentCompanyTitleAndLocationsGiveTheSameKey(string company1, string title1, string[] locations1, string company2, string title2, string[] locations2)
    {
        var first = ExactDedupKeys.TextKey(company1, title1, locations1);
        var second = ExactDedupKeys.TextKey(company2, title2, locations2);

        Assert.NotNull(first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void TheKeyIsALowercaseSha256Hex()
    {
        var key = ExactDedupKeys.TextKey("Acme", "Developer", ["Warszawa"]);

        Assert.NotNull(key);
        Assert.Matches("^[0-9a-f]{64}$", key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankCompanyGivesNoKey(string? company)
    {
        Assert.Null(ExactDedupKeys.TextKey(company, "Developer", ["Warszawa"]));
    }

    [Fact]
    public void LocationBoundariesAreKept()
    {
        Assert.NotEqual(
            ExactDedupKeys.TextKey("Acme", "Developer", ["Paris, France"]),
            ExactDedupKeys.TextKey("Acme", "Developer", ["Paris", "France"]));
    }

    [Fact]
    public void FieldBoundariesAreKept()
    {
        Assert.NotEqual(
            ExactDedupKeys.TextKey("Acme Senior", "Developer", []),
            ExactDedupKeys.TextKey("Acme", "Senior Developer", []));
    }

    [Fact]
    public void DifferentTitlesGiveDifferentKeys()
    {
        Assert.NotEqual(
            ExactDedupKeys.TextKey("Acme", "Backend Developer", ["Warszawa"]),
            ExactDedupKeys.TextKey("Acme", "Frontend Developer", ["Warszawa"]));
    }

    [Fact]
    public void DisjointLocationsGiveDifferentKeys()
    {
        Assert.NotEqual(
            ExactDedupKeys.TextKey("Acme", "Developer", ["Warszawa"]),
            ExactDedupKeys.TextKey("Acme", "Developer", ["Gdańsk"]));
    }
}

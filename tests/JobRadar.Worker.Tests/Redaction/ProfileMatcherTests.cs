using System.Security.Cryptography;
using System.Text;
using JobRadar.Core.Redaction;

namespace JobRadar.Worker.Tests.Redaction;

/// <summary>The profile matcher and the redaction marker, through their public API.</summary>
public sealed class ProfileMatcherTests
{
    private const string Profile =
        "# Profile of Quillon Barrowmere\n" +
        "Quillon\n" +
        "Builds ledger reconciliation engines for orbital freight brokers\n" +
        "Deal-breakers: night shifts on the lunar relay desk\n" +
        "Rate floor:   B2B\t\t190  PLN/h\n";

    [Fact]
    public void TheWholeProfileTextMatches()
    {
        var matcher = new ProfileMatcher(Profile);

        Assert.True(matcher.Matches(Profile));
    }

    [Theory]
    [InlineData("# Profile of Quillon Barrowmere")]
    [InlineData("Quillon")]
    [InlineData("Builds ledger reconciliation engines for orbital freight brokers")]
    [InlineData("Rate floor:   B2B\t\t190  PLN/h")]
    public void EachNonBlankLineMatchesAsAWholeValue(string line)
    {
        var matcher = new ProfileMatcher(Profile);

        Assert.True(matcher.Matches(line));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void AShortLineMatchesAsAWholeValueWhateverTheProfileLineEnding(string lineEnding)
    {
        var matcher = new ProfileMatcher(string.Join(lineEnding, "# Profile of Quillon Barrowmere", "Quillon", "Kestrel-9", "Deal-breakers: night shifts on the lunar relay desk"));

        Assert.True(matcher.Matches("Quillon"));
        Assert.True(matcher.Matches("Kestrel-9"));
    }

    [Fact]
    public void ALineWithDifferentWhitespaceStillMatchesAsAWholeValue()
    {
        var matcher = new ProfileMatcher(Profile);

        Assert.True(matcher.Matches("  Rate floor: B2B 190 PLN/h "));
    }

    [Fact]
    public void AShortLineInsideOtherTextDoesNotMatch()
    {
        var matcher = new ProfileMatcher(Profile);

        Assert.False(matcher.Matches("Ask Quillon about it"));
    }

    [Fact]
    public void ATwentyCharWindowInsideOtherTextMatches()
    {
        var matcher = new ProfileMatcher(Profile);

        // "reconciliation engin" is 20 chars of one line.
        Assert.True(matcher.Matches("summary: reconciliation engin..."));
    }

    [Fact]
    public void NineteenConsecutiveCharsDoNotMatch()
    {
        var matcher = new ProfileMatcher(Profile);

        // "reconciliation engi" is 19 chars, with no profile text either side.
        Assert.False(matcher.Matches("summary:reconciliation engi..."));
    }

    [Fact]
    public void ALineBreakWrittenAsOneSpaceMatches()
    {
        var matcher = new ProfileMatcher(Profile);

        Assert.True(matcher.Matches("freight brokers Deal-breakers"));
    }

    [Fact]
    public void ALiteralTwentyCharRawWindowThatIsShorterOnceNormalizedMatches()
    {
        var matcher = new ProfileMatcher(Profile);
        const string rawWindow = "Rate floor:   B2B\t\t1";
        Assert.Equal(20, rawWindow.Length);

        Assert.True(matcher.Matches($"x {rawWindow} y"));
    }

    [Fact]
    public void TheSameWindowWithCollapsedWhitespaceDoesNotMatch()
    {
        var matcher = new ProfileMatcher(Profile);

        Assert.False(matcher.Matches("x Rate floor: B2B 1 y"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t ")]
    public void ABlankProfileMatchesNothing(string? profile)
    {
        var matcher = new ProfileMatcher(profile);

        Assert.False(matcher.Matches(Profile));
        Assert.False(matcher.Matches(string.Empty));
        Assert.False(matcher.Matches(" "));
    }

    [Fact]
    public void TheMarkerCarriesTheLengthAndLowercaseSha256OfTheOriginalValue()
    {
        const string value = "Zażółć\tgęślą jaźń";
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

        var marker = RedactionMarker.For(value);

        Assert.Equal($"[REDACTED profile length=17 sha256={expectedHash}]", marker);
    }

    [Fact]
    public void TheMarkerOfAKnownValueIsTheKnownDigest()
    {
        Assert.Equal(
            "[REDACTED profile length=3 sha256=ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad]",
            RedactionMarker.For("abc"));
    }
}

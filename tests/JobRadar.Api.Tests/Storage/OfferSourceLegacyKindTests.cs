using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Storage;

/// <summary>#364: the kinds /sources lists and removes but never edits.</summary>
public sealed class OfferSourceLegacyKindTests
{
    [Theory]
    [InlineData("Rss")]
    [InlineData("rss")]
    [InlineData("JustJoinIt")]
    [InlineData("JUSTJOINIT")]
    [InlineData("NoFluffJobs")]
    [InlineData("nofluffjobs")]
    public void RssJustJoinItAndNoFluffJobsAreLegacyInAnyCase(string kind) => Assert.True(OfferSource.IsLegacyKind(kind));

    [Theory]
    [InlineData("Board")]
    [InlineData("board")]
    [InlineData("Fixture")]
    [InlineData("")]
    [InlineData(null)]
    public void ABoardAnUnknownKindOrNoKindIsNotLegacy(string? kind) => Assert.False(OfferSource.IsLegacyKind(kind));
}

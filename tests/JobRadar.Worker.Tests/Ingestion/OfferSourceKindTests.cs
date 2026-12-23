using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>#365 AC1: JustJoinIt and NoFluffJobs are retired kinds; every other kind, and unknown text, is not.</summary>
public sealed class OfferSourceKindTests
{
    [Theory]
    [InlineData("JustJoinIt")]
    [InlineData("justjoinit")]
    [InlineData("JUSTJOINIT")]
    [InlineData("NoFluffJobs")]
    [InlineData("nofluffjobs")]
    [InlineData("NOFLUFFJOBS")]
    public void JustJoinItAndNoFluffJobsAreRetiredInAnyLetterCase(string kind) =>
        Assert.True(OfferSource.IsRetiredKind(kind));

    [Theory]
    [InlineData("Rss")]
    [InlineData("rss")]
    [InlineData("Board")]
    [InlineData("")]
    [InlineData("Fixture")]
    [InlineData("SomeUnknownKind")]
    public void RssBoardEmptyAndUnknownKindsAreNotRetired(string kind) =>
        Assert.False(OfferSource.IsRetiredKind(kind));
}

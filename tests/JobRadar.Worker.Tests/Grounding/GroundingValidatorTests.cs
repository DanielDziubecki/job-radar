using JobRadar.Core.Grounding;

namespace JobRadar.Worker.Tests.Grounding;

/// <summary>Grounding validation of helper claims against retrieved chunks, without a database or an LLM.</summary>
public sealed class GroundingValidatorTests
{
    [Fact]
    public void ClaimsWithEmptyOrOmittedCitationsAreRemovedAsNoCitation()
    {
        const string json = """
            {"claims":[
              {"text":"I led the Kubernetes migration.","section":"fit","citations":[]},
              {"text":"Mention the event-driven rewrite.","section":"talking_point"}
            ]}
            """;
        var parse = HelperAnswerParser.Parse(json);
        Assert.Null(parse.FailureReason);
        Assert.NotNull(parse.Answer);

        var sources = new[] { new GroundingSource("cv-1", "Led the platform migration to Kubernetes.") };

        var result = GroundingValidator.Validate(parse.Answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(0, result.KeptCount);
        Assert.Equal(2, result.RemovedCount);
        Assert.Equal(2, result.RemovedCounts["no_citation"]);
    }

    [Fact]
    public void AClaimCitingAnUnknownChunkIsRemovedAsUnknownChunk()
    {
        var answer = new HelperAnswer([new GroundedClaim("I led the Kubernetes migration.", ClaimSection.Fit, ["cv-99"])]);
        var sources = new[] { new GroundingSource("cv-1", "Led the platform migration to Kubernetes.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(1, result.RemovedCounts["unknown_chunk"]);
    }

    [Fact]
    public void AClaimCitingAnUnknownChunkNextToAValidOneIsRemovedAsUnknownChunk()
    {
        var answer = new HelperAnswer([new GroundedClaim("I led the Kubernetes migration.", ClaimSection.Fit, ["cv-1", "cv-99"])]);
        var sources = new[] { new GroundingSource("cv-1", "Led the platform migration to Kubernetes.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.RemovedCounts["unknown_chunk"]);
    }

    [Fact]
    public void AClaimWithNoTokenOverlapWithItsOnlyCitedChunkIsRemovedAsNoOverlap()
    {
        var answer = new HelperAnswer([new GroundedClaim("I speak fluent Polish.", ClaimSection.Fit, ["cv-1"])]);
        var sources = new[] { new GroundingSource("cv-1", "Led the platform migration to Kubernetes.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
    }

    [Fact]
    public void AClaimWithNoOverlapWithOneOfTwoCitedChunksIsRemovedAsNoOverlap()
    {
        var answer = new HelperAnswer([new GroundedClaim("I led the Kubernetes migration.", ClaimSection.Fit, ["cv-1", "cv-2"])]);
        var sources = new[]
        {
            new GroundingSource("cv-1", "Led the platform migration to Kubernetes."),
            new GroundingSource("cv-2", "Notes about salary expectations."),
        };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
    }

    [Fact]
    public void AClaimSharingOnlyTokensShorterThanFourCharactersIsRemovedAsNoOverlap()
    {
        var answer = new HelperAnswer([new GroundedClaim("I led the team.", ClaimSection.Fit, ["cv-1"])]);
        var sources = new[] { new GroundingSource("cv-1", "Led the platform migration.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
    }

    [Theory]
    [InlineData("2024𝟓", "2024")]
    [InlineData("𝟐𝟎𝟐", "𝟐𝟎𝟐")]
    public void SupplementaryDigitsRequireAWholeMatchingTokenOfAtLeastFourCharacters(string claimNumber, string sourceNumber)
    {
        var answer = new HelperAnswer([new GroundedClaim($"Project {claimNumber} launched.", ClaimSection.Fit, ["cv-1"])]);
        var sources = new[] { new GroundingSource("cv-1", $"Archive entry: {sourceNumber}.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
    }

    [Theory]
    [InlineData("𝟐𝟎𝟐𝟒", "𝟐𝟎𝟐𝟒")]
    [InlineData("𐐀𐐁𐐂𐐃", "𐐨𐐩𐐪𐐫")]
    public void ASharedFourCharacterSupplementaryTokenGroundsAClaim(string claimReference, string sourceReference)
    {
        var answer = new HelperAnswer([new GroundedClaim($"Project {claimReference} launched.", ClaimSection.Fit, ["cv-1"])]);
        var sources = new[] { new GroundingSource("cv-1", $"Archive entry: {sourceReference}.") };

        var result = GroundingValidator.Validate(answer, sources);

        var kept = Assert.Single(result.KeptAnswer.Claims);
        Assert.Equal($"Project {claimReference} launched.", kept.Text);
        Assert.Equal(["cv-1"], kept.CitedChunkIds);
        Assert.Equal(0, result.RemovedCount);
    }

    [Fact]
    public void GroundedClaimsAreKeptInOrderWithTextSectionAndCitationsUnchanged()
    {
        var answer = new HelperAnswer([
            new GroundedClaim("I led the Kubernetes migration.", ClaimSection.Fit, ["cv-1", "cv-2"]),
            new GroundedClaim("Mention the event-driven rewrite.", ClaimSection.TalkingPoint, ["notes-1"]),
            new GroundedClaim("I shipped the billing service on Azure.", ClaimSection.CoverLetter, ["cv-3"]),
            new GroundedClaim("I mentored four junior engineers.", ClaimSection.CoverLetter, ["cv-4"]),
        ]);
        var sources = new[]
        {
            new GroundingSource("cv-1", "Led the platform migration to kubernetes."),
            new GroundingSource("cv-2", "Migration runbook and on-call notes."),
            new GroundingSource("notes-1", "Prepare the event-driven rewrite story."),
            new GroundingSource("cv-3", "Shipped the billing service on azure."),
            new GroundingSource("cv-4", "Mentored four junior engineers."),
        };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Equal(4, result.TotalCount);
        Assert.Equal(4, result.KeptCount);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(
            [ClaimSection.Fit, ClaimSection.TalkingPoint, ClaimSection.CoverLetter, ClaimSection.CoverLetter],
            result.KeptAnswer.Claims.Select(claim => claim.Section));
        Assert.Equal("I led the Kubernetes migration.", result.KeptAnswer.Claims[0].Text);
        Assert.Equal(["cv-1", "cv-2"], result.KeptAnswer.Claims[0].CitedChunkIds);
        Assert.Equal("I shipped the billing service on Azure.", result.KeptAnswer.Claims[2].Text);
        Assert.Equal(["cv-3"], result.KeptAnswer.Claims[2].CitedChunkIds);
        Assert.Equal("I mentored four junior engineers.", result.KeptAnswer.Claims[3].Text);
        Assert.Equal(["cv-4"], result.KeptAnswer.Claims[3].CitedChunkIds);
    }

    [Fact]
    public void OverlapIsCaseInsensitiveAndKeepsDiacritics()
    {
        var answer = new HelperAnswer([new GroundedClaim("I worked in KRAKÓW.", ClaimSection.Fit, ["cv-1"])]);
        var sources = new[] { new GroundingSource("cv-1", "Office in kraków.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Single(result.KeptAnswer.Claims);
        Assert.Equal(0, result.RemovedCount);
    }

    [Fact]
    public void OverlapDoesNotStripDiacritics()
    {
        var answer = new HelperAnswer([new GroundedClaim("I worked in Krakow.", ClaimSection.Fit, ["cv-1"])]);
        var sources = new[] { new GroundingSource("cv-1", "Office in kraków.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
    }

    [Fact]
    public void OneUngroundedCoverLetterSentenceDropsTheWholeLetterButNotTheFitClaim()
    {
        var answer = new HelperAnswer([
            new GroundedClaim("I led the Kubernetes migration.", ClaimSection.Fit, ["cv-1"]),
            new GroundedClaim("I shipped the billing service.", ClaimSection.CoverLetter, ["cv-2"]),
            new GroundedClaim("I speak fluent Polish.", ClaimSection.CoverLetter, ["cv-3"]),
            new GroundedClaim("I mentored four junior engineers.", ClaimSection.CoverLetter, ["cv-4"]),
        ]);
        var sources = new[]
        {
            new GroundingSource("cv-1", "Led the platform migration to Kubernetes."),
            new GroundingSource("cv-2", "Shipped the billing service on Azure."),
            new GroundingSource("cv-3", "Notes about salary expectations."),
            new GroundingSource("cv-4", "Mentored four junior engineers."),
        };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Single(result.KeptAnswer.Claims);
        Assert.Equal(ClaimSection.Fit, result.KeptAnswer.Claims[0].Section);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(1, result.KeptCount);
        Assert.Equal(3, result.RemovedCount);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
        Assert.Equal(2, result.RemovedCounts["cover_letter_incomplete"]);
    }

    [Theory]
    [InlineData("I led the Kubernetes migration. I also speak fluent Polish.")]
    [InlineData("The team said, “We shipped Kubernetes.” I led a team of 50.")]
    [InlineData("I led the Kubernetes migration! I also speak fluent Polish.")]
    [InlineData("I led the Kubernetes migration? I also speak fluent Polish.")]
    public void ACoverLetterClaimWithMoreThanOneSentenceDropsTheWholeLetter(string text)
    {
        var answer = new HelperAnswer([
            new GroundedClaim(text, ClaimSection.CoverLetter, ["cv-1"]),
            new GroundedClaim("I shipped the billing service.", ClaimSection.CoverLetter, ["cv-2"]),
        ]);
        var sources = new[]
        {
            new GroundingSource("cv-1", "Led the platform migration to Kubernetes."),
            new GroundingSource("cv-2", "Shipped the billing service on Azure."),
        };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.RemovedCount);
        Assert.Equal(1, result.RemovedCounts["multiple_sentences"]);
        Assert.Equal(1, result.RemovedCounts["cover_letter_incomplete"]);
    }

    [Fact]
    public void ACoverLetterClaimWithAnAbbreviationFailsClosedAsMultipleSentences()
    {
        var answer = new HelperAnswer([new GroundedClaim("I used e.g. Kubernetes.", ClaimSection.CoverLetter, ["cv-1"])]);
        var sources = new[] { new GroundingSource("cv-1", "Led the platform migration to Kubernetes.") };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(1, result.RemovedCounts["multiple_sentences"]);
    }

    [Fact]
    public void CountsReportTotalKeptAndRemovedWithPerReasonCountsThatAddUp()
    {
        var answer = new HelperAnswer([
            new GroundedClaim("I led the Kubernetes migration.", ClaimSection.Fit, ["cv-1"]),
            new GroundedClaim("Mention the event-driven rewrite.", ClaimSection.TalkingPoint, []),
            new GroundedClaim("I led the Kubernetes migration.", ClaimSection.TalkingPoint, ["cv-99"]),
            new GroundedClaim("I speak fluent Polish.", ClaimSection.Fit, ["cv-2"]),
            new GroundedClaim("I led the Kubernetes migration. I also speak fluent Polish.", ClaimSection.CoverLetter, ["cv-1"]),
            new GroundedClaim("I shipped the billing service.", ClaimSection.CoverLetter, ["cv-3"]),
        ]);
        var sources = new[]
        {
            new GroundingSource("cv-1", "Led the platform migration to Kubernetes."),
            new GroundingSource("cv-2", "Notes about salary expectations."),
            new GroundingSource("cv-3", "Shipped the billing service on Azure."),
        };

        var result = GroundingValidator.Validate(answer, sources);

        Assert.Equal(6, result.TotalCount);
        Assert.Equal(1, result.KeptCount);
        Assert.Equal(5, result.RemovedCount);
        Assert.Equal(result.TotalCount, result.KeptCount + result.RemovedCount);
        Assert.Equal(result.RemovedCount, result.RemovedCounts.Values.Sum());
        Assert.Equal(1, result.RemovedCounts["no_citation"]);
        Assert.Equal(1, result.RemovedCounts["unknown_chunk"]);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
        Assert.Equal(1, result.RemovedCounts["multiple_sentences"]);
        Assert.Equal(1, result.RemovedCounts["cover_letter_incomplete"]);
        Assert.Single(result.KeptAnswer.Claims);
        Assert.Equal("I led the Kubernetes migration.", result.KeptAnswer.Claims[0].Text);
    }

    [Fact]
    public void AnAnswerWithZeroClaimsGivesAllCountsZeroAndAnEmptyKeptAnswer()
    {
        var parse = HelperAnswerParser.Parse("""{"claims":[]}""");
        Assert.Null(parse.FailureReason);
        Assert.NotNull(parse.Answer);

        var result = GroundingValidator.Validate(parse.Answer, [new GroundingSource("cv-1", "Led the platform migration to Kubernetes.")]);

        Assert.Empty(result.KeptAnswer.Claims);
        Assert.Equal(0, result.TotalCount);
        Assert.Equal(0, result.KeptCount);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(0, result.RemovedCounts.Values.Sum());
    }
}

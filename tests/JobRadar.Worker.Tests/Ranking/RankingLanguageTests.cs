using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Ranking;

/// <summary>The reason-language part of the ranking request and the ranking prompt's rule for it, without a database.</summary>
public sealed class RankingLanguageTests
{
    private static ProfileSnapshot Snapshot() => ProfileSnapshot.FromFile(
        ProfileParser.Parse("## CV summary\nFictional engineer.\n\n## Must-haves\n- Ranking work\n\n## Deal-breakers\n\n## Preferences\n- Quiet teams\n"),
        new string('a', 64));

    [Fact]
    public void TheEmbeddedRankingPromptDescribesSixPartsIncludingTheReasonLanguagePart()
    {
        var prompt = RankingJob.SystemPrompt;

        Assert.Contains("six delimited parts", prompt, StringComparison.Ordinal);
        Assert.Contains(RankingJob.ReasonLanguageStart, prompt, StringComparison.Ordinal);
        Assert.Contains(RankingJob.ReasonLanguageEnd, prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AppLanguage.Pl, "Polish")]
    [InlineData(AppLanguage.En, "English")]
    public void ARankingRequestEndsWithTheReasonLanguagePartAfterThePayload(AppLanguage language, string name)
    {
        var messages = RankingJob.Messages(Snapshot(), new Offer("Synthetic engineer", "https://example.test/1", 0), "synthetic payload", "system", language);

        Assert.EndsWith(
            $"{RankingJob.PayloadEnd}\n{RankingJob.ReasonLanguageStart}\n{name}\n{RankingJob.ReasonLanguageEnd}",
            messages[1].Text,
            StringComparison.Ordinal);
        Assert.Equal("system", messages[0].Text);
    }

    [Fact]
    public void ARequestBuiltWithoutALanguageEndsAtThePayloadAsScreeningRequestsDo()
    {
        var messages = RankingJob.Messages(Snapshot(), new Offer("Synthetic engineer", "https://example.test/1", 0), "synthetic payload", "system");

        Assert.EndsWith($"synthetic payload\n{RankingJob.PayloadEnd}", messages[1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(RankingJob.ReasonLanguageStart, messages[1].Text, StringComparison.Ordinal);
    }
}

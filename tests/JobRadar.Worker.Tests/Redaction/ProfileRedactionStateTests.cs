using JobRadar.Core.Redaction;

namespace JobRadar.Worker.Tests.Redaction;

/// <summary>
/// The redaction state the span and log processors read: text added later (the profile, read by a run) extends what
/// is redacted and never turns an earlier match into a miss.
/// </summary>
public sealed class ProfileRedactionStateTests
{
    // Short lines, so the whole text is under the 20-char window and only a whole-text match catches it.
    private const string ShortMultilineSource = "Orrimbel\nHesk";
    private const string ProfileText = "# Profile of Quillon Barrowmere\nBuilds ledger reconciliation engines\n";

    [Fact]
    public void AShortMultilineSourceStillMatchesAsAWholeAfterTheProfileIsAdded()
    {
        var state = new ProfileRedactionState();
        state.Add(ShortMultilineSource);
        Assert.True(state.Matcher.Matches(ShortMultilineSource));

        state.Add(ProfileText);

        Assert.True(state.Matcher.Matches(ShortMultilineSource));
        Assert.True(state.Matcher.Matches("Orrimbel Hesk"));
    }

    [Fact]
    public void TheAddedProfileMatchesAsAWholeAndByLineNextToAnEarlierSource()
    {
        var state = new ProfileRedactionState();
        state.Add(ShortMultilineSource);

        state.Add(ProfileText);

        Assert.True(state.Matcher.Matches(ProfileText));
        Assert.True(state.Matcher.Matches("# Profile of Quillon Barrowmere"));
        Assert.True(state.Matcher.Matches("Orrimbel"));
    }

    [Fact]
    public void TextJoinedAcrossTwoSourcesIsNotTreatedAsEitherSource()
    {
        var state = new ProfileRedactionState();
        state.Add(ShortMultilineSource);
        state.Add(ProfileText);

        Assert.False(state.Matcher.Matches("Hesk # Profile of"));
    }

    [Fact]
    public void BlankTextLeavesTheStateInactive()
    {
        var state = new ProfileRedactionState();

        state.Add("  \n ");

        Assert.False(state.Matcher.IsActive);
    }
}

using JobRadar.Core.Llm;
using JobRadar.Core.Market;

namespace JobRadar.Worker.Tests.Market;

/// <summary>#237: the embedded market-answer prompt asks for claims in the chosen language and keeps the exact-copy rules.</summary>
public sealed class MarketAnswerPromptTests
{
    private static readonly string Prompt = MarketPrompts.Text(EmbeddedPrompts.MarketAnswer);

    [Fact]
    public void ThePromptNamesTheLanguageFieldAndBothLanguages()
    {
        Assert.Contains("`language`", Prompt, StringComparison.Ordinal);
        Assert.Contains("`pl`", Prompt, StringComparison.Ordinal);
        Assert.Contains("Polish", Prompt, StringComparison.Ordinal);
        Assert.Contains("`en`", Prompt, StringComparison.Ordinal);
        Assert.Contains("English", Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePromptKeepsNumbersCopiedExactlyWithoutADecimalComma()
    {
        Assert.Contains("copied exactly from that result's cells", Prompt, StringComparison.Ordinal);
        Assert.Contains("decimal comma", Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePromptKeepsCitationsCopiedExactlyFromTheEvidence()
    {
        Assert.Contains("copied exactly from `offers`", Prompt, StringComparison.Ordinal);
        Assert.Contains("ids from `sqlResults`", Prompt, StringComparison.Ordinal);
    }
}

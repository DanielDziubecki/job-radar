namespace JobRadar.Core.Market;

/// <summary>Settings under <c>Market</c> for the market-question workflow (#129); every value has a code default.</summary>
public sealed class MarketOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Market";

    /// <summary>The smallest aggregate sample size that is enough to answer; below it the answer is NotEnoughData.</summary>
    public int MinAggregateSampleSize { get; set; } = 3;

    /// <summary>The most reranked offers the answer step receives.</summary>
    public int RerankTopN { get; set; } = 8;
}

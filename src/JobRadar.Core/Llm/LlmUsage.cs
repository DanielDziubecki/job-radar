namespace JobRadar.Core.Llm;

/// <summary>What an LLM client reports about a call's usage on its response.</summary>
public static class LlmUsage
{
    /// <summary>
    /// The key in <c>ChatResponse.AdditionalProperties</c> and <c>GeneratedEmbeddings.AdditionalProperties</c> under
    /// which OpenRouter's reported cost of the call is stored, as a <see cref="double"/> in USD. Absent when the
    /// response reported no cost.
    /// </summary>
    public const string CostKey = "jobradar.cost_usd";
}

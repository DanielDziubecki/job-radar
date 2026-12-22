namespace JobRadar.Core.Market;

/// <summary>The embedded fallback prompts of the market-question workflow, from <c>Market/Prompts/*.md</c> (#129).</summary>
public static class MarketPrompts
{
    private static readonly Dictionary<string, string> Texts = new[] { "market-classify", "market-filters", "market-rerank", "market-answer" }
        .ToDictionary(name => name, Load, StringComparer.Ordinal);

    /// <summary>The embedded text of the market prompt <paramref name="name"/>.</summary>
    public static string Text(string name) =>
        Texts.TryGetValue(name, out var text) ? text : throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown market prompt name.");

    private static string Load(string name)
    {
        var resource = $"JobRadar.Core.Market.Prompts.{name}.md";
        using var stream = typeof(MarketPrompts).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The embedded resource {resource} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

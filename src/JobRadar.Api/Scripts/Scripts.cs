namespace JobRadar.Api.Scripts;

/// <summary>The page scripts (Scripts/*.js), read once from the assembly and inlined by their page (no static-file route to allow anonymously).</summary>
public static class Scripts
{
    private static readonly Lazy<string> Board = new(() => Read("sources-board.js"));

    /// <summary>The /sources list refresh: polls the board fragment while a run is pending.</summary>
    public static string SourcesBoard => Board.Value;

    private static readonly Lazy<string> Check = new(() => Read("sources-check.js"));

    /// <summary>The /sources 'Check filter' script: updates only the check region.</summary>
    public static string SourcesCheck => Check.Value;

    private static readonly Lazy<string> Batch = new(() => Read("sources-batch.js"));

    /// <summary>The /sources batch summary refresh: polls the batch panel until the batch is finished.</summary>
    public static string SourcesBatch => Batch.Value;

    private static string Read(string name)
    {
        using var stream = typeof(Scripts).Assembly.GetManifestResourceStream($"JobRadar.Api.Scripts.{name}")
            ?? throw new InvalidOperationException($"The embedded script {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

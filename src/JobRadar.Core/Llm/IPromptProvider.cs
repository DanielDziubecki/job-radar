using System.Diagnostics;

namespace JobRadar.Core.Llm;

/// <summary>
/// Resolves a named prompt to its text, version and source (D4: Langfuse prompt management with the repo copy as
/// fallback). The text goes to the model only; spans and logs carry the name, version and source, never the text.
/// </summary>
public interface IPromptProvider
{
    /// <summary>
    /// The prompt called <paramref name="name"/> (<c>extraction</c>, <c>ranking</c>, <c>screening</c> or <c>tailoring</c>):
    /// the Langfuse copy when it can be fetched, otherwise the embedded repo copy. Never throws for an unreachable Langfuse.
    /// </summary>
    Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken);
}

/// <summary>
/// One resolved prompt: its <see cref="Text"/> for the model, plus the <see cref="Name"/>, <see cref="Version"/>
/// (the Langfuse integer as text, or <c>embedded</c>) and <see cref="Source"/> (<c>langfuse</c> or <c>embedded</c>)
/// to tag spans with. The text is never a tag.
/// </summary>
public sealed record PromptResolution(string Name, string Text, string Version, string Source)
{
    /// <summary>The span tag holding the prompt name.</summary>
    public const string NameTag = "jobradar.prompt.name";

    /// <summary>The span tag holding the prompt version (the Langfuse integer, or <c>embedded</c>).</summary>
    public const string VersionTag = "jobradar.prompt.version";

    /// <summary>The span tag holding the prompt source (<c>langfuse</c> or <c>embedded</c>).</summary>
    public const string SourceTag = "jobradar.prompt.source";

    /// <summary>The source of a prompt fetched from Langfuse.</summary>
    public const string LangfuseSource = "langfuse";

    /// <summary>The source (and version) of the embedded repo copy.</summary>
    public const string EmbeddedSource = "embedded";

    /// <summary>The embedded repo copy of <paramref name="name"/>.</summary>
    public static PromptResolution Embedded(string name, string text) => new(name, text, EmbeddedSource, EmbeddedSource);

    /// <summary>Tags <paramref name="activity"/> with the name, version and source; never the text.</summary>
    public void SetTags(Activity? activity)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(NameTag, Name);
        activity.SetTag(VersionTag, int.TryParse(Version, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? version
            : Version);
        activity.SetTag(SourceTag, Source);
    }
}

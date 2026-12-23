namespace JobRadar.Api.Styles;

/// <summary>
/// The design tokens, the shared base and the per-feature stylesheets (Styles/*.css), read once from the assembly and
/// inlined by the layout. A new Styles/*.css file is picked up with no change here.
/// </summary>
public static class Stylesheets
{
    private const string Prefix = "JobRadar.Api.Styles.";
    private const string Suffix = ".css";
    private const string Tokens = Prefix + "tokens.css";
    private const string Base = Prefix + "base.css";

    private static readonly Lazy<string> Css = new(() => Compose(
        typeof(Stylesheets).Assembly.GetManifestResourceNames(),
        typeof(Stylesheets).Assembly.GetManifestResourceStream));

    /// <summary>tokens.css, then base.css, then every other embedded Styles/*.css in ordinal name order, joined by newlines.</summary>
    public static string All => Css.Value;

    /// <summary>
    /// Builds the CSS from <paramref name="resourceNames"/>: tokens.css, then base.css, then every other
    /// <c>JobRadar.Api.Styles.*.css</c> resource in ordinal order of its name, each once, joined by "\n".
    /// </summary>
    /// <exception cref="InvalidOperationException">tokens.css or base.css is not among the resources, or a resource can't be opened.</exception>
    public static string Compose(IEnumerable<string> resourceNames, Func<string, Stream?> open)
    {
        ArgumentNullException.ThrowIfNull(resourceNames);
        ArgumentNullException.ThrowIfNull(open);
        var stylesheets = resourceNames
            .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(Suffix, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var required in new[] { Tokens, Base })
        {
            if (!stylesheets.Contains(required))
            {
                throw Missing(required);
            }
        }

        var features = stylesheets.Where(name => name is not Tokens and not Base).Order(StringComparer.Ordinal);
        return string.Join("\n", new[] { Tokens, Base }.Concat(features).Select(name => Read(name, open)));
    }

    private static string Read(string resource, Func<string, Stream?> open)
    {
        using var stream = open(resource) ?? throw Missing(resource);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static InvalidOperationException Missing(string resource) =>
        new($"The embedded stylesheet {resource[Prefix.Length..]} is missing.");
}

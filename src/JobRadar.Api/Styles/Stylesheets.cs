namespace JobRadar.Api.Styles;

/// <summary>The design tokens and the shared stylesheet (Styles/*.css), read once from the assembly and inlined by the layout.</summary>
public static class Stylesheets
{
    private static readonly Lazy<string> Css = new(() => Read("tokens.css") + "\n" + Read("site.css"));

    /// <summary>Both stylesheets, tokens first.</summary>
    public static string All => Css.Value;

    private static string Read(string name)
    {
        using var stream = typeof(Stylesheets).Assembly.GetManifestResourceStream($"JobRadar.Api.Styles.{name}")
            ?? throw new InvalidOperationException($"The embedded stylesheet {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

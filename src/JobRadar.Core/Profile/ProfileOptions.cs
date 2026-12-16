using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace JobRadar.Core.Profile;

/// <summary>Where the profile file is, from <c>Profile:Path</c> and the host environment.</summary>
/// <param name="Path">The resolved full path, or null when nothing is configured.</param>
/// <param name="IsExplicit">True when <c>Profile:Path</c> is set; false for the Development default.</param>
public sealed record ProfileOptions(string? Path, bool IsExplicit)
{
    /// <summary>The setting that holds the profile path.</summary>
    public const string PathSetting = "Profile:Path";

    /// <summary>
    /// A fully qualified <c>Profile:Path</c> is used as is; any other path (relative, or on Windows drive- or
    /// root-relative such as <c>C:profile.md</c> or <c>\profile.md</c>) resolves against the content root, never
    /// the process's current directory. A blank setting means <c>&lt;content root&gt;/private/profile.md</c> in
    /// Development and nothing elsewhere.
    /// </summary>
    public static ProfileOptions Resolve(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var configured = configuration[PathSetting];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            // Whitespace only decides blankness: a filename may legally start or end with a space.
            var path = System.IO.Path.IsPathFullyQualified(configured)
                ? configured
                : FullPathOrConfigured(configured, environment.ContentRootPath);
            return new ProfileOptions(path, IsExplicit: true);
        }

        return environment.IsDevelopment()
            ? new ProfileOptions(System.IO.Path.Combine(environment.ContentRootPath, "private", "profile.md"), IsExplicit: false)
            : new ProfileOptions(null, IsExplicit: false);
    }

    /// <summary>
    /// Resolves <paramref name="configured"/> against <paramref name="contentRoot"/>; a path that cannot be
    /// resolved (e.g. it holds a NUL) is kept combined, so reading it fails later as an unreadable file instead
    /// of while services are resolved.
    /// </summary>
    private static string FullPathOrConfigured(string configured, string contentRoot)
    {
        try
        {
            return System.IO.Path.GetFullPath(configured, contentRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return System.IO.Path.Combine(contentRoot, configured);
        }
    }
}

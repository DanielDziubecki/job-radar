using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace JobRadar.Core.Profile;

/// <summary>Where the profile file is, from <c>Profile:Path</c> and the host environment.</summary>
/// <param name="Path">
/// The resolved full path, or null when nothing is configured. When <see cref="IsRejected"/> is true it is the
/// configured value exactly as written.
/// </param>
/// <param name="IsExplicit">True when <c>Profile:Path</c> is set; false for the Development default.</param>
public sealed record ProfileOptions(string? Path, bool IsExplicit)
{
    /// <summary>The setting that holds the profile path.</summary>
    public const string PathSetting = "Profile:Path";

    /// <summary>
    /// True when the configured path is a form that cannot honor the content-root rule (on Windows a drive-relative
    /// path on another drive, or a root-relative path); the file is then unreadable and never opened.
    /// </summary>
    public bool IsRejected { get; init; }

    /// <summary>
    /// A fully qualified <c>Profile:Path</c> is used as is; a relative path (or on Windows a drive-relative path on
    /// the content root's drive, such as <c>C:profile.md</c>) resolves against the content root, never the
    /// process's current directory. On Windows a drive-relative path on another drive (<c>Q:profile.md</c>) and a
    /// root-relative path (<c>\profile.md</c> or <c>/profile.md</c>) would resolve against a volume root, so they are
    /// rejected and kept as configured (<see cref="IsRejected"/>). A blank setting means <c>&lt;content root&gt;/private/profile.md</c> in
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
            if (System.IO.Path.IsPathFullyQualified(configured))
            {
                return new ProfileOptions(configured, IsExplicit: true);
            }

            if (OperatingSystem.IsWindows() && !HonorsContentRoot(configured, environment.ContentRootPath))
            {
                return new ProfileOptions(configured, IsExplicit: true) { IsRejected = true };
            }

            return new ProfileOptions(FullPathOrConfigured(configured, environment.ContentRootPath), IsExplicit: true);
        }

        return environment.IsDevelopment()
            ? new ProfileOptions(System.IO.Path.Combine(environment.ContentRootPath, "private", "profile.md"), IsExplicit: false)
            : new ProfileOptions(null, IsExplicit: false);
    }

    /// <summary>
    /// On Windows, whether a path that is not fully qualified can resolve against <paramref name="contentRoot"/>:
    /// a plain relative path can, a drive-relative path only on the content root's drive (letters compared
    /// case-insensitively), and a root-relative path never.
    /// </summary>
    private static bool HonorsContentRoot(string configured, string contentRoot)
    {
        if (configured.Length >= 2 && configured[1] == ':' && char.IsAsciiLetter(configured[0]))
        {
            return contentRoot.Length >= 2 && contentRoot[1] == ':'
                && char.ToUpperInvariant(contentRoot[0]) == char.ToUpperInvariant(configured[0]);
        }

        return configured.Length == 0 || (configured[0] != '\\' && configured[0] != '/');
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

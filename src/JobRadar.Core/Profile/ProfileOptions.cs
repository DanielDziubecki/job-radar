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

            var relative = configured;
            if (OperatingSystem.IsWindows())
            {
                if (ContentRootRelativePart(configured, environment.ContentRootPath) is not { } part)
                {
                    return new ProfileOptions(configured, IsExplicit: true) { IsRejected = true };
                }

                relative = part;
            }

            return new ProfileOptions(FullPathOrConfigured(relative, environment.ContentRootPath), IsExplicit: true);
        }

        return environment.IsDevelopment()
            ? new ProfileOptions(System.IO.Path.Combine(environment.ContentRootPath, "private", "profile.md"), IsExplicit: false)
            : new ProfileOptions(null, IsExplicit: false);
    }

    /// <summary>
    /// On Windows, the part of a not fully qualified <paramref name="configured"/> path to resolve against
    /// <paramref name="contentRoot"/>, or null when it cannot honor the content root. A plain relative path is kept
    /// whole; a drive-relative path keeps what follows its drive only when the drive is the content root's (letters
    /// compared case-insensitively, the content root's <c>\\?\</c> or <c>\\.\</c> device prefix skipped); a
    /// root-relative path never resolves. What follows a same-drive prefix must itself be plainly relative: a
    /// remainder that is rooted (e.g. <c>C:D:profile.md</c> leaves <c>D:profile.md</c>) would resolve against another
    /// drive's root, so it is rejected too.
    /// </summary>
    private static string? ContentRootRelativePart(string configured, string contentRoot)
    {
        if (DriveLetter(configured) is { } drive)
        {
            var rest = configured[2..];
            return DriveLetter(WithoutDevicePrefix(contentRoot)) is { } rootDrive
                && char.ToUpperInvariant(rootDrive) == char.ToUpperInvariant(drive)
                && !System.IO.Path.IsPathRooted(rest)
                ? rest
                : null;
        }

        return configured.Length > 0 && (configured[0] == '\\' || configured[0] == '/') ? null : configured;
    }

    /// <summary>The drive letter of a path that starts with <c>X:</c>, or null.</summary>
    private static char? DriveLetter(string path) =>
        path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]) ? path[0] : null;

    /// <summary>A path without a leading DOS device prefix (<c>\\?\</c> or <c>\\.\</c>, either separator).</summary>
    private static string WithoutDevicePrefix(string path) =>
        path.Length >= 4 && IsSeparator(path[0]) && IsSeparator(path[1]) && (path[2] is '?' or '.') && IsSeparator(path[3])
            ? path[4..]
            : path;

    private static bool IsSeparator(char c) => c is '\\' or '/';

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

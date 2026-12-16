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
    /// A relative <c>Profile:Path</c> resolves against the content root, an absolute one is used as is. A blank
    /// setting means <c>&lt;content root&gt;/private/profile.md</c> in Development and nothing elsewhere.
    /// </summary>
    public static ProfileOptions Resolve(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var configured = configuration[PathSetting];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var trimmed = configured.Trim();
            var path = System.IO.Path.IsPathRooted(trimmed)
                ? trimmed
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(environment.ContentRootPath, trimmed));
            return new ProfileOptions(path, IsExplicit: true);
        }

        return environment.IsDevelopment()
            ? new ProfileOptions(System.IO.Path.Combine(environment.ContentRootPath, "private", "profile.md"), IsExplicit: false)
            : new ProfileOptions(null, IsExplicit: false);
    }
}

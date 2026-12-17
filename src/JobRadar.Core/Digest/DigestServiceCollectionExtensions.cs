using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Digest;

/// <summary>Registers the digest options (validated on start) and the digest composer.</summary>
public static class DigestServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="DigestOptions"/> from the <c>Digest</c> section and adds <see cref="IDigestComposer"/>. The
    /// composer needs the <see cref="Storage.OfferDbContext"/> and the profile (<see cref="Profile.IProfileProvider"/>
    /// and <see cref="Profile.ProfileFile"/>), registered by the database and profile registrations. Nothing
    /// schedules it here.
    /// </summary>
    public static IServiceCollection AddJobRadarDigest(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<DigestOptions>, DigestOptionsValidator>();
        services.AddOptions<DigestOptions>()
            .Bind(configuration.GetSection(DigestOptions.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton<IDigestComposer, DigestComposer>();
        return services;
    }
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Digest;

/// <summary>Registers the digest options (validated on start), the digest composer and the feedback recorder.</summary>
public static class DigestServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="DigestOptions"/> from the <c>Digest</c> section, validated on start, and adds
    /// <see cref="TimeProvider"/> unless one is registered. Safe to call more than once.
    /// </summary>
    public static IServiceCollection AddJobRadarDigestOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DigestOptions>, DigestOptionsValidator>());
        services.AddOptions<DigestOptions>()
            .Bind(configuration.GetSection(DigestOptions.SectionName))
            .ValidateOnStart();
        return services;
    }

    /// <summary>
    /// Adds the digest options and <see cref="IDigestComposer"/>. The composer needs the
    /// <see cref="Storage.OfferDbContext"/> and the profile (<see cref="Profile.IProfileProvider"/> and
    /// <see cref="Profile.ProfileFile"/>), registered by the database and profile registrations. Nothing
    /// schedules it here.
    /// </summary>
    public static IServiceCollection AddJobRadarDigest(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddJobRadarDigestOptions(configuration);
        services.TryAddSingleton<IDigestComposer, DigestComposer>();
        return services;
    }

    /// <summary>
    /// Adds the digest options and the scoped <see cref="IDigestFeedbackRecorder"/>, which needs only the
    /// <see cref="Storage.OfferDbContext"/> (no profile).
    /// </summary>
    public static IServiceCollection AddJobRadarDigestFeedback(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddJobRadarDigestOptions(configuration);
        services.TryAddScoped<IDigestFeedbackRecorder, DigestFeedbackRecorder>();
        return services;
    }
}

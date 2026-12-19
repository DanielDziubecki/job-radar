using JobRadar.Core.PrivateData;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Digest;

/// <summary>Registers the digest options (validated on start), the digest composer, the file digest sender and the feedback recorder.</summary>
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
    /// <see cref="Storage.OfferDbContext"/>, registered by the database registration (the profile comes with each run, as
    /// a <see cref="Profile.ProfileSnapshot"/>). Also binds
    /// <see cref="DigestDeliveryOptions"/> from <c>Digest:Delivery</c> and adds <see cref="FileDigestSender"/> as the
    /// <see cref="IDigestSender"/>, and the <see cref="PrivateDataGuard"/> both check (unless registered). The daily
    /// pipeline runs both; nothing here schedules them.
    /// </summary>
    public static IServiceCollection AddJobRadarDigest(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddJobRadarDigestOptions(configuration);
        services.AddJobRadarPrivateDataGuard();
        services.TryAddSingleton<IDigestComposer, DigestComposer>();
        services.AddOptions<DigestDeliveryOptions>()
            .Bind(configuration.GetSection(DigestDeliveryOptions.SectionName));
        services.TryAddSingleton<IDigestSender, FileDigestSender>();
        return services;
    }

    /// <summary>
    /// Adds the scoped <see cref="IDigestReader"/> the owner's digest pages read through, which needs the
    /// <see cref="Storage.OfferDbContext"/>, and the <see cref="PrivateDataGuard"/> it evaluates on every call (unless registered).
    /// </summary>
    public static IServiceCollection AddJobRadarDigestReader(this IServiceCollection services)
    {
        services.AddJobRadarPrivateDataGuard();
        services.TryAddScoped<IDigestReader, DigestReader>();
        return services;
    }

    /// <summary>
    /// Adds the digest options and the scoped <see cref="IDigestFeedbackRecorder"/>, which needs only the
    /// <see cref="Storage.OfferDbContext"/> (no profile), and the <see cref="PrivateDataGuard"/> the feedback endpoint
    /// checks (unless registered).
    /// </summary>
    public static IServiceCollection AddJobRadarDigestFeedback(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddJobRadarDigestOptions(configuration);
        services.AddJobRadarPrivateDataGuard();
        services.TryAddScoped<IDigestFeedbackRecorder, DigestFeedbackRecorder>();
        return services;
    }
}

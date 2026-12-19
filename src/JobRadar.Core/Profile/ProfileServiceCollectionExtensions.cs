using JobRadar.Core.PrivateData;
using JobRadar.Core.Redaction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Profile;

/// <summary>Registers profile loading (docs/PROFILE.md).</summary>
public static class ProfileServiceCollectionExtensions
{
    /// <summary>The span the first profile read of a process emits.</summary>
    public const string LoadSpanName = "profile.load";

    /// <summary>
    /// Adds the private-data guard, the profile file (path from <c>Profile:Path</c>, resolved when the container is
    /// built) and <see cref="IProfileProvider"/>. Nothing is read at startup: the file is read on first use, only
    /// through an open guard, and that read fills the telemetry redaction (<see cref="ProfileRedactionState"/>, when
    /// telemetry is registered). A missing, unreadable or malformed file fails that use with a
    /// <see cref="ProfileLoadException"/>, never startup.
    /// </summary>
    public static IServiceCollection AddJobRadarProfile(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddJobRadarPrivateDataGuard();
        services.TryAddSingleton<IProfileFileReader, ProfileFileReader>();
        services.AddSingleton(provider => ProfileOptions.Resolve(configuration, provider.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton(provider => new ProfileFile(
            provider.GetRequiredService<ProfileOptions>(),
            provider.GetRequiredService<PrivateDataGuard>(),
            provider.GetService<ProfileRedactionState>(),
            provider.GetRequiredService<IProfileFileReader>()));
        services.AddSingleton(provider => new FileProfileProvider(
            provider.GetRequiredService<ProfileFile>(),
            provider.GetRequiredService<ILogger<FileProfileProvider>>()));
        services.AddSingleton<IProfileProvider>(provider => provider.GetRequiredService<FileProfileProvider>());
        return services;
    }
}

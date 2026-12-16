using System.Diagnostics;
using JobRadar.Core.Redaction;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Profile;

/// <summary>Registers profile loading (docs/PROFILE.md).</summary>
public static partial class ProfileServiceCollectionExtensions
{
    /// <summary>The span every start emits for the profile load.</summary>
    public const string LoadSpanName = "profile.load";

    /// <summary>
    /// Adds the profile file (path from <c>Profile:Path</c>, resolved when the container is built), the
    /// redaction source over its raw text, <see cref="IProfileProvider"/> and a hosted service that loads the
    /// profile at startup. A configured file that is missing, unreadable or malformed stops startup with a
    /// <see cref="ProfileLoadException"/>; with nothing configured the host starts and the provider throws.
    /// </summary>
    public static IServiceCollection AddJobRadarProfile(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton(provider => ProfileOptions.Resolve(configuration, provider.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton(provider => new ProfileFile(provider.GetRequiredService<ProfileOptions>()));
        // AddSingleton, not TryAdd: a later registration (a test's own source) wins.
        services.AddSingleton<ISensitiveTextSource>(provider => new ProfileSensitiveTextSource(provider.GetRequiredService<ProfileFile>()));
        services.AddSingleton(provider => new FileProfileProvider(provider.GetRequiredService<ProfileFile>()));
        services.AddSingleton<IProfileProvider>(provider => provider.GetRequiredService<FileProfileProvider>());
        services.AddHostedService(provider => new ProfileLoader(
            provider.GetRequiredService<ProfileFile>(),
            provider.GetRequiredService<FileProfileProvider>(),
            provider.GetRequiredService<ILogger<FileProfileProvider>>()));
        return services;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Profile loaded from {ProfilePath} sha256={ProfileSha256}")]
    private static partial void LogLoaded(ILogger logger, string profilePath, string profileSha256);

    [LoggerMessage(Level = LogLevel.Information, Message = "Profile is not configured")]
    private static partial void LogNotConfigured(ILogger logger);

    /// <summary>
    /// Loads the profile once at startup inside a <c>profile.load</c> span. Only the path, presence and the
    /// file hash are recorded; a failure is rethrown so the host does not start.
    /// </summary>
    private sealed class ProfileLoader(ProfileFile file, FileProfileProvider provider, ILogger logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            using var span = JobRadarActivitySources.ActivitySource.StartActivity(LoadSpanName);
            if (file.Options.Path is { } path)
            {
                span?.SetTag("profile.path", path);
            }

            span?.SetTag("profile.present", file.State == ProfileFileState.Read);
            if (file.Sha256 is { } sha256)
            {
                span?.SetTag("profile.sha256", sha256);
            }

            if (file.State == ProfileFileState.NotConfigured)
            {
                LogNotConfigured(logger);
                return Task.CompletedTask;
            }

            var (_, error) = provider.TryGetProfile();
            if (error is not null)
            {
                span?.SetStatus(ActivityStatusCode.Error, error.Reason);
                throw error;
            }

            LogLoaded(logger, file.Options.Path ?? string.Empty, file.Sha256 ?? string.Empty);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

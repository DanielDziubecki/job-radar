using JobRadar.Core.Redaction;

namespace JobRadar.Core.Profile;

/// <summary>The parsed profile, loaded once per process.</summary>
public interface IProfileProvider
{
    /// <summary>The profile; throws <see cref="ProfileLoadException"/> when it is not configured or cannot be loaded.</summary>
    Profile GetProfile();
}

/// <summary>The <see cref="IProfileProvider"/> over <see cref="ProfileFile"/>; the result (or failure) is cached.</summary>
public sealed class FileProfileProvider : IProfileProvider
{
    /// <summary>The reason for a missing file.</summary>
    public const string NotFoundReason = "file not found";

    /// <summary>The reason for a path that exists but cannot be read.</summary>
    public const string UnreadableReason = "file could not be read";

    /// <summary>The reason for a file that breaks the format.</summary>
    public const string MalformedReason = "file is malformed";

    /// <summary>The reason when no path is set.</summary>
    public const string NotConfiguredReason = "not configured";

    private readonly Lazy<Result> _result;

    /// <summary>Loads from <paramref name="file"/> on first use.</summary>
    public FileProfileProvider(ProfileFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        _result = new Lazy<Result>(() => Load(file), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public Profile GetProfile()
    {
        var result = _result.Value;
        return result.Profile ?? throw result.Error ?? new ProfileLoadException(null, NotConfiguredReason);
    }

    /// <summary>The cached outcome: the profile, or the error it fails with.</summary>
    internal (Profile? Profile, ProfileLoadException? Error) TryGetProfile() => (_result.Value.Profile, _result.Value.Error);

    private static Result Load(ProfileFile file)
    {
        var path = file.Options.Path;
        switch (file.State)
        {
            case ProfileFileState.NotConfigured:
                return new Result(null, new ProfileLoadException(null, NotConfiguredReason));
            case ProfileFileState.NotFound:
                return new Result(null, new ProfileLoadException(path, NotFoundReason));
            case ProfileFileState.Unreadable:
                return new Result(null, new ProfileLoadException(path, UnreadableReason));
            default:
                try
                {
                    return new Result(ProfileParser.Parse(file.Text ?? string.Empty), null);
                }
                catch (ProfileFormatException format)
                {
                    return new Result(null, new ProfileLoadException(path, MalformedReason, format));
                }
        }
    }

    private sealed record Result(Profile? Profile, ProfileLoadException? Error);
}

/// <summary>
/// The raw profile text for redaction (<see cref="ISensitiveTextSource"/>): never parses, logs or throws, and
/// returns null when nothing is configured or the file cannot be read. A malformed file still counts.
/// </summary>
public sealed class ProfileSensitiveTextSource(ProfileFile file) : ISensitiveTextSource
{
    /// <inheritdoc />
    public string? GetSensitiveText() => file.Text;
}

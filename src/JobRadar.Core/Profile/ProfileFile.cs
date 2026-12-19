using System.Security.Cryptography;
using System.Text;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Redaction;

namespace JobRadar.Core.Profile;

/// <summary>What reading the profile file found.</summary>
public enum ProfileFileState
{
    /// <summary>No path is configured, or the Development default file does not exist.</summary>
    NotConfigured,

    /// <summary>The configured file does not exist.</summary>
    NotFound,

    /// <summary>The configured path exists but could not be read (e.g. it is a directory).</summary>
    Unreadable,

    /// <summary>The file was read.</summary>
    Read,
}

/// <summary>Reads the profile file's bytes: the seam tests replace to count reads.</summary>
public interface IProfileFileReader
{
    /// <summary>
    /// Reads at most <see cref="ProfileFile.MaxBytes"/> + 1 bytes of <paramref name="path"/>; throws the usual file
    /// exceptions when it is missing or unreadable.
    /// </summary>
    byte[] ReadBounded(string path);
}

/// <summary>Reads the profile file from disk with <see cref="ProfileFile.ReadBounded(Stream)"/>.</summary>
public sealed class ProfileFileReader : IProfileFileReader
{
    /// <inheritdoc />
    public byte[] ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
        return ProfileFile.ReadBounded(stream);
    }
}

/// <summary>
/// The profile file, read lazily and at most once per process, and only through an open
/// <see cref="PrivateDataGuard"/>: every access checks the guard first and throws
/// <see cref="PrivateDataLockedException"/> while it is closed, even when the file was read earlier. The first read
/// fills the telemetry redaction (<see cref="ProfileRedactionState"/>) with the raw text before anything else sees
/// it. Never logs; apart from the guard, never throws.
/// </summary>
public sealed class ProfileFile
{
    /// <summary>The largest profile file, in raw bytes (BOM included), that is read; a larger one is unreadable.</summary>
    public const int MaxBytes = 262144;

    private readonly Lazy<ProfileFileSnapshot> _snapshot;
    private readonly PrivateDataGuard _guard;

    /// <summary>Reads <paramref name="options"/>' path lazily, through <paramref name="guard"/>.</summary>
    public ProfileFile(ProfileOptions options, PrivateDataGuard guard, ProfileRedactionState? redaction = null, IProfileFileReader? reader = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(guard);
        Options = options;
        _guard = guard;
        var fileReader = reader ?? new ProfileFileReader();
        _snapshot = new Lazy<ProfileFileSnapshot>(
            () =>
            {
                var snapshot = Read(options, fileReader);
                redaction?.Add(snapshot.Text);
                return snapshot;
            },
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The resolved location.</summary>
    public ProfileOptions Options { get; }

    /// <summary>What reading found.</summary>
    public ProfileFileState State => Current.State;

    /// <summary>The file's text (UTF-8, BOM removed), or null unless <see cref="State"/> is <see cref="ProfileFileState.Read"/>.</summary>
    public string? Text => Current.Text;

    /// <summary>The lowercase SHA-256 hex of the file bytes, or null unless read.</summary>
    public string? Sha256 => Current.Sha256;

    /// <summary>
    /// Checks the guard once and returns everything the read found, as one consistent value: throws
    /// <see cref="PrivateDataLockedException"/> while the guard is closed.
    /// </summary>
    public ProfileFileSnapshot Read() => Current;

    /// <summary>Checks the guard only, without reading: throws <see cref="PrivateDataLockedException"/> while it is closed.</summary>
    internal void EnsureAllowed() => _guard.EnsureOpen();

    private ProfileFileSnapshot Current
    {
        get
        {
            _guard.EnsureOpen();
            return _snapshot.Value;
        }
    }

    private static ProfileFileSnapshot Read(ProfileOptions options, IProfileFileReader fileReader)
    {
        if (options.Path is not { } path)
        {
            return new ProfileFileSnapshot(ProfileFileState.NotConfigured, null, null);
        }

        if (options.IsRejected || Directory.Exists(path))
        {
            return new ProfileFileSnapshot(ProfileFileState.Unreadable, null, null);
        }

        byte[] bytes;
        try
        {
            bytes = fileReader.ReadBounded(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ProfileFileSnapshot(options.IsExplicit ? ProfileFileState.NotFound : ProfileFileState.NotConfigured, null, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new ProfileFileSnapshot(ProfileFileState.Unreadable, null, null);
        }

        if (bytes.Length > MaxBytes)
        {
            return new ProfileFileSnapshot(ProfileFileState.Unreadable, null, null);
        }

        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new ProfileFileSnapshot(ProfileFileState.Read, text, hash);
    }

    /// <summary>
    /// Reads at most <see cref="MaxBytes"/> + 1 bytes from <paramref name="stream"/>, whatever length it reports or
    /// however it grows while read, so an oversized input is detected without reading it all. A result longer than
    /// <see cref="MaxBytes"/> means the input is over the limit.
    /// </summary>
    public static byte[] ReadBounded(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = new byte[MaxBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
        }

        return buffer[..total];
    }
}

/// <summary>What one read of the profile file found: the state, and the text and SHA-256 hex when it was read.</summary>
public sealed record ProfileFileSnapshot(ProfileFileState State, string? Text, string? Sha256);

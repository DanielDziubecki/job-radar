using System.Security.Cryptography;
using System.Text;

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

/// <summary>
/// The profile file, read once per process on first use. Never throws and never logs: the redaction source
/// and the provider both build on it.
/// </summary>
public sealed class ProfileFile
{
    /// <summary>The largest profile file, in raw bytes (BOM included), that is read; a larger one is unreadable.</summary>
    public const int MaxBytes = 262144;

    private readonly Lazy<Snapshot> _snapshot;

    /// <summary>Reads <paramref name="options"/>' path lazily.</summary>
    public ProfileFile(ProfileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        _snapshot = new Lazy<Snapshot>(() => Read(options), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The resolved location.</summary>
    public ProfileOptions Options { get; }

    /// <summary>What reading found.</summary>
    public ProfileFileState State => _snapshot.Value.State;

    /// <summary>The file's text (UTF-8, BOM removed), or null unless <see cref="State"/> is <see cref="ProfileFileState.Read"/>.</summary>
    public string? Text => _snapshot.Value.Text;

    /// <summary>The lowercase SHA-256 hex of the file bytes, or null unless read.</summary>
    public string? Sha256 => _snapshot.Value.Sha256;

    private static Snapshot Read(ProfileOptions options)
    {
        if (options.Path is not { } path)
        {
            return new Snapshot(ProfileFileState.NotConfigured, null, null);
        }

        if (options.IsRejected || Directory.Exists(path))
        {
            return new Snapshot(ProfileFileState.Unreadable, null, null);
        }

        byte[] bytes;
        try
        {
            bytes = ReadBounded(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Snapshot(options.IsExplicit ? ProfileFileState.NotFound : ProfileFileState.NotConfigured, null, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new Snapshot(ProfileFileState.Unreadable, null, null);
        }

        if (bytes.Length > MaxBytes)
        {
            return new Snapshot(ProfileFileState.Unreadable, null, null);
        }

        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new Snapshot(ProfileFileState.Read, text, hash);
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

    private static byte[] ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
        return ReadBounded(stream);
    }

    private sealed record Snapshot(ProfileFileState State, string? Text, string? Sha256);
}

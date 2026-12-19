using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using JobRadar.Core.PrivateData;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Digest;

/// <summary>Settings under <c>Digest:Delivery</c>.</summary>
public sealed class DigestDeliveryOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = DigestOptions.SectionName + ":Delivery";

    /// <summary>The full name of the <see cref="Directory"/> setting.</summary>
    public const string DirectorySetting = SectionName + ":" + nameof(Directory);

    /// <summary>The full name of the <see cref="Enabled"/> setting.</summary>
    public const string EnabledSetting = SectionName + ":" + nameof(Enabled);

    /// <summary>
    /// Whether the daily pipeline delivers each digest through the <see cref="IDigestSender"/> (the file sink). Defaults
    /// to false: the digest is published in the app when its transaction commits, the Delivery stage is Skipped and
    /// on-time is measured at that commit.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The pickup directory <see cref="FileDigestSender"/> writes each digest into. Blank passes startup; delivering
    /// then fails naming this setting.
    /// </summary>
    public string? Directory { get; set; }
}

/// <summary>
/// The file sink: writes <see cref="ComposedDigest.HtmlBody"/> to <c>digest-&lt;DigestId&gt;.html</c> in
/// <see cref="DigestDeliveryOptions.Directory"/>. The body goes to a temporary file in the same directory first and
/// is then published under its final name by <see cref="Publish"/>, an operation that fails atomically when the name
/// already exists, so the file appears whole or not at all and an existing digest file is never replaced (the call
/// throws an <see cref="IOException"/> instead), even when several senders publish the same digest at once. The
/// temporary file is removed on every outcome. On Unix both files are owner-only (<see cref="FileMode"/>) from
/// creation; the pickup directory itself must be private to the worker's user and not writable by untrusted users,
/// and its filesystem must support hard links. While the private-data guard is closed it throws
/// <see cref="PrivateDataLockedException"/> and writes nothing.
/// </summary>
public sealed partial class FileDigestSender : IDigestSender
{
    private readonly IOptions<DigestDeliveryOptions> _options;
    private readonly PrivateDataGuard _guard;
    private readonly Action<string, string> _publish;

    /// <summary>A sender that publishes with <see cref="Publish"/>.</summary>
    public FileDigestSender(IOptions<DigestDeliveryOptions> options, PrivateDataGuard guard)
        : this(options, guard, Publish)
    {
    }

    /// <summary>A sender with its own publish step (temporary path, target path), for tests.</summary>
    internal FileDigestSender(IOptions<DigestDeliveryOptions> options, PrivateDataGuard guard, Action<string, string> publish)
    {
        ArgumentNullException.ThrowIfNull(guard);
        _options = options;
        _guard = guard;
        _publish = publish;
    }

    /// <summary>The Unix mode of a digest file: read and write for the owner only.</summary>
    public const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>The file name a digest is written to.</summary>
    public static string FileName(long digestId) => string.Create(CultureInfo.InvariantCulture, $"digest-{digestId}.html");

    /// <inheritdoc />
    public async Task<string> SendAsync(ComposedDigest digest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        _guard.EnsureOpen();
        var directory = _options.Value.Directory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new DigestNotConfiguredException(DigestDeliveryOptions.DirectorySetting);
        }

        // The returned path keeps the configured form, but every filesystem call uses the normalized absolute path,
        // so .NET file APIs (which normalize) and libc (which does not) see the same file.
        var fullDirectory = Path.GetFullPath(directory);
        var fullTarget = Path.Combine(fullDirectory, FileName(digest.DigestId));
        var temporary = Path.Combine(fullDirectory, $".{FileName(digest.DigestId)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var stream = new FileStream(temporary, CreateOptions());
            await using (stream.ConfigureAwait(false))
            {
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(digest.HtmlBody);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            _publish(temporary, fullTarget);
            return Path.Combine(directory, FileName(digest.DigestId));
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>
    /// Gives the written file <paramref name="source"/> the name <paramref name="target"/>, failing atomically with an
    /// <see cref="IOException"/> when <paramref name="target"/> exists. On Unix this is link(2), which never replaces
    /// an existing name; the caller removes <paramref name="source"/> afterwards. Both paths are normalized to absolute
    /// form first, as the .NET file APIs do, because libc resolves <c>..</c> against the real directory tree. There is no copy or rename fallback:
    /// a filesystem without hard links makes the publish fail. On Windows a non-overwriting move is atomic already.
    /// </summary>
    internal static void Publish(string source, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Move(source, target, overwrite: false);
            return;
        }

        if (Link(Path.GetFullPath(source), Path.GetFullPath(target)) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw new IOException(
                string.Create(CultureInfo.InvariantCulture, $"Could not publish the digest file '{target}': {Marshal.GetPInvokeErrorMessage(errno)} (errno {errno})."));
        }
    }

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string created);

    /// <summary>
    /// A new file that must not exist yet, created owner-only on Unix before any byte is written, so neither the
    /// temporary file nor the published digest (the move keeps the mode) is readable by other local users.
    /// </summary>
    private static FileStreamOptions CreateOptions()
    {
        var create = new FileStreamOptions { Mode = System.IO.FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = FileMode;
        }

        return create;
    }
}

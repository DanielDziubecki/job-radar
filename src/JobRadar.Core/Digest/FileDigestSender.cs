using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Digest;

/// <summary>Settings under <c>Digest:Delivery</c>.</summary>
public sealed class DigestDeliveryOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = DigestOptions.SectionName + ":Delivery";

    /// <summary>The full name of the <see cref="Directory"/> setting.</summary>
    public const string DirectorySetting = SectionName + ":" + nameof(Directory);

    /// <summary>
    /// The pickup directory <see cref="FileDigestSender"/> writes each digest into. Blank passes startup; delivering
    /// then fails naming this setting.
    /// </summary>
    public string? Directory { get; set; }
}

/// <summary>
/// The file sink: writes <see cref="ComposedDigest.HtmlBody"/> to <c>digest-&lt;DigestId&gt;.html</c> in
/// <see cref="DigestDeliveryOptions.Directory"/>. The body goes to a temporary file in the same directory first and
/// is then moved into place without overwriting, so the file appears whole or not at all and an existing digest
/// file is never replaced (the call throws instead). The temporary file is removed on any failure. On Unix both files
/// are owner-only (<see cref="FileMode"/>) from creation; the pickup directory itself must be private to the worker's
/// user and not writable by untrusted users.
/// </summary>
public sealed class FileDigestSender(IOptions<DigestDeliveryOptions> options) : IDigestSender
{
    /// <summary>The Unix mode of a digest file: read and write for the owner only.</summary>
    public const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>The file name a digest is written to.</summary>
    public static string FileName(long digestId) => string.Create(CultureInfo.InvariantCulture, $"digest-{digestId}.html");

    /// <inheritdoc />
    public async Task<string> SendAsync(ComposedDigest digest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        var directory = options.Value.Directory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new DigestNotConfiguredException(DigestDeliveryOptions.DirectorySetting);
        }

        var target = Path.Combine(directory, FileName(digest.DigestId));
        var temporary = Path.Combine(directory, $".{FileName(digest.DigestId)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var stream = new FileStream(temporary, CreateOptions());
            await using (stream.ConfigureAwait(false))
            {
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(digest.HtmlBody);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary, target, overwrite: false);
            return target;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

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

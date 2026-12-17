namespace JobRadar.Core.Digest;

/// <summary>
/// Delivers a composed digest. The only implementation today is <see cref="FileDigestSender"/> (a pickup
/// directory); the e-mail sender waits for the product's open question 3.
/// </summary>
public interface IDigestSender
{
    /// <summary>
    /// Delivers <paramref name="digest"/> and returns where it went (for the file sink, the written path). Throws
    /// when it could not be delivered; nothing is delivered partly.
    /// </summary>
    Task<string> SendAsync(ComposedDigest digest, CancellationToken cancellationToken);
}

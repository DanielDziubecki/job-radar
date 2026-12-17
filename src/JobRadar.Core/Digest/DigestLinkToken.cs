using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace JobRadar.Core.Digest;

/// <summary>The vote a digest feedback link carries.</summary>
public enum DigestVote
{
    /// <summary>👍</summary>
    Up = 1,

    /// <summary>👎</summary>
    Down = 2,
}

/// <summary>What a valid token says: the digest item it belongs to and its vote.</summary>
public sealed record DigestLinkClaims(long DigestItemId, DigestVote Vote);

/// <summary>
/// Creates and verifies the signed tokens of the digest's 👍/👎 links. A token is unpadded base64url over a version
/// byte, the <c>digest_items</c> id (8 bytes, big-endian), the vote (1 byte), a random 128-bit nonce and an
/// HMAC-SHA256 of everything before it under <c>Digest:LinkSigningKey</c> (UTF-8). Tokens are not stored: the
/// signature is the proof. Only the canonical spelling of a token verifies.
/// </summary>
public static class DigestLinkToken
{
    private const byte Version = 1;
    private const int NonceLength = 16;
    private const int MacLength = 32;
    private const int PayloadLength = 1 + sizeof(long) + 1 + NonceLength;
    private const int TokenBytes = PayloadLength + MacLength;

    /// <summary>A new token for <paramref name="digestItemId"/> and <paramref name="vote"/>, with a fresh nonce.</summary>
    public static string Create(string signingKey, long digestItemId, DigestVote vote)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signingKey);
        if (!Enum.IsDefined(vote))
        {
            throw new ArgumentOutOfRangeException(nameof(vote));
        }

        var bytes = new byte[TokenBytes];
        bytes[0] = Version;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(1, sizeof(long)), digestItemId);
        bytes[1 + sizeof(long)] = (byte)vote;
        RandomNumberGenerator.Fill(bytes.AsSpan(1 + sizeof(long) + 1, NonceLength));
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), bytes.AsSpan(0, PayloadLength), bytes.AsSpan(PayloadLength));
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>
    /// The claims of <paramref name="token"/> when it is a canonical, untampered token signed with
    /// <paramref name="signingKey"/>; otherwise null. Never throws on the token.
    /// </summary>
    public static DigestLinkClaims? Verify(string? token, string signingKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signingKey);
        if (token is null || token.Length != Base64Url.GetEncodedLength(TokenBytes)
            || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        var bytes = new byte[TokenBytes];
        var status = Base64Url.DecodeFromChars(token, bytes, out _, out var written);
        if (status != OperationStatus.Done || written != TokenBytes
            || !string.Equals(Base64Url.EncodeToString(bytes), token, StringComparison.Ordinal))
        {
            return null;
        }

        Span<byte> expected = stackalloc byte[MacLength];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), bytes.AsSpan(0, PayloadLength), expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, bytes.AsSpan(PayloadLength)))
        {
            return null;
        }

        var vote = (DigestVote)bytes[1 + sizeof(long)];
        if (bytes[0] != Version || !Enum.IsDefined(vote))
        {
            return null;
        }

        return new DigestLinkClaims(BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1, sizeof(long))), vote);
    }
}

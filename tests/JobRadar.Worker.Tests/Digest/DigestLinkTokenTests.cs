using System.Buffers.Text;
using JobRadar.Core.Digest;

namespace JobRadar.Worker.Tests.Digest;

/// <summary>The signed 👍/👎 link tokens: create and verify, never guessable, never accepted when altered.</summary>
public sealed class DigestLinkTokenTests
{
    // Synthetic signing material, built at run time from parts; never a real one.
    private static readonly string Signer = string.Concat(Enumerable.Repeat("synthetic-digest-signing-", 2)) + "test";
    private static readonly string OtherSigner = string.Concat(Enumerable.Repeat("another-synthetic-signing-", 2)) + "test";

    [Theory]
    [InlineData(1L, DigestVote.Up)]
    [InlineData(42L, DigestVote.Down)]
    [InlineData(long.MaxValue, DigestVote.Up)]
    public void ATokenVerifiesToTheDigestItemAndVoteItWasCreatedFor(long digestItemId, DigestVote vote)
    {
        var token = DigestLinkToken.Create(Signer, digestItemId, vote);

        var claims = DigestLinkToken.Verify(token, Signer);

        Assert.Equal(new DigestLinkClaims(digestItemId, vote), claims);
    }

    [Fact]
    public void ATokenIsUnpaddedBase64Url()
    {
        var token = DigestLinkToken.Create(Signer, 7, DigestVote.Up);

        Assert.DoesNotContain('=', token);
        Assert.All(token, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_', $"unexpected character {c}"));
    }

    [Fact]
    public void TwoTokensForTheSameItemAndVoteDifferAndBothVerify()
    {
        var first = DigestLinkToken.Create(Signer, 7, DigestVote.Up);
        var second = DigestLinkToken.Create(Signer, 7, DigestVote.Up);

        Assert.NotEqual(first, second);
        Assert.Equal(new DigestLinkClaims(7, DigestVote.Up), DigestLinkToken.Verify(first, Signer));
        Assert.Equal(new DigestLinkClaims(7, DigestVote.Up), DigestLinkToken.Verify(second, Signer));
    }

    [Fact]
    public void ChangingAnyOneCharacterOfATokenFailsVerification()
    {
        var token = DigestLinkToken.Create(Signer, 7, DigestVote.Up);

        for (var i = 0; i < token.Length; i++)
        {
            foreach (var replacement in new[] { 'A', 'g', '-', '_', '0' })
            {
                if (token[i] == replacement)
                {
                    continue;
                }

                var tampered = string.Concat(token.AsSpan(0, i), replacement.ToString(), token.AsSpan(i + 1));
                Assert.Null(DigestLinkToken.Verify(tampered, Signer));
            }
        }
    }

    [Fact]
    public void AnAlternateSpellingThatDecodesToTheSameBytesFailsVerification()
    {
        var token = DigestLinkToken.Create(Signer, 7, DigestVote.Up);
        // The last character of a 58-byte token carries four unused low bits; setting one spells the same bytes
        // noncanonically, which a lenient decoder would accept.
        var last = token[^1];
        var alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var alternate = token[..^1] + alphabet[alphabet.IndexOf(last, StringComparison.Ordinal) | 1];
        Assert.NotEqual(token, alternate);

        Assert.Null(DigestLinkToken.Verify(alternate, Signer));
    }

    [Fact]
    public void PaddingATokenFailsVerification()
    {
        var token = DigestLinkToken.Create(Signer, 7, DigestVote.Up);

        Assert.Null(DigestLinkToken.Verify(token + "==", Signer));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(40)]
    public void ATruncatedTokenFailsVerification(int removed)
    {
        var token = DigestLinkToken.Create(Signer, 7, DigestVote.Down);

        Assert.Null(DigestLinkToken.Verify(token[..^removed], Signer));
    }

    [Fact]
    public void ATokenVerifiedWithADifferentKeyFails()
    {
        var token = DigestLinkToken.Create(Signer, 7, DigestVote.Down);

        Assert.Null(DigestLinkToken.Verify(token, OtherSigner));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("not a token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void AnArbitraryStringFailsVerification(string candidate)
    {
        Assert.Null(DigestLinkToken.Verify(candidate, Signer));
    }

    [Fact]
    public void ARandomStringOfATokensLengthFailsVerification()
    {
        var token = DigestLinkToken.Create(Signer, 7, DigestVote.Up);
        var random = Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(Base64Url.DecodeFromChars(token).Length));

        Assert.Equal(token.Length, random.Length);
        Assert.Null(DigestLinkToken.Verify(random, Signer));
    }

    [Fact]
    public void ANullTokenFailsVerification()
    {
        Assert.Null(DigestLinkToken.Verify(null, Signer));
    }
}

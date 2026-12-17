using JobRadar.Core.Profile;

namespace JobRadar.Worker.Tests.Profile;

/// <summary>The bounded profile read (<see cref="ProfileFile.ReadBounded"/>): an oversized input is never read whole.</summary>
public sealed class ProfileFileReadTests
{
    [Fact]
    public void AnEndlessStreamIsReadNoFurtherThanOneBytePastTheLimit()
    {
        using var stream = new EndlessCountingStream();

        var bytes = ProfileFile.ReadBounded(stream);

        Assert.Equal(ProfileFile.MaxBytes + 1, bytes.Length);
        Assert.Equal(ProfileFile.MaxBytes + 1, stream.Consumed);
    }

    [Fact]
    public void AStreamWithinTheLimitIsReadWhole()
    {
        var content = new byte[ProfileFile.MaxBytes];
        content.AsSpan().Fill((byte)'\n');
        using var stream = new MemoryStream(content);

        var bytes = ProfileFile.ReadBounded(stream);

        Assert.Equal(content, bytes);
    }

    /// <summary>A stream that never ends (and reports no length), counting every byte handed out.</summary>
    private sealed class EndlessCountingStream : Stream
    {
        public long Consumed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)'z');
            Consumed += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

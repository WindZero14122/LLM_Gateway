using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class UpstreamResponseReaderTests
{
    [Fact]
    public async Task Known_content_length_over_limit_is_rejected_before_reading()
    {
        using var content = new ByteArrayContent(new byte[checked((int)UpstreamResponseReader.MaxResponseBodyBytes + 1)]);

        await Assert.ThrowsAsync<UpstreamResponseTooLargeException>(() =>
            UpstreamResponseReader.ReadUtf8StringAsync(content, CancellationToken.None));
    }

    [Fact]
    public async Task Unknown_content_length_is_bounded_while_streaming()
    {
        using var content = new StreamContent(new NonSeekableRepeatingStream(UpstreamResponseReader.MaxResponseBodyBytes + 1));
        await using var destination = new MemoryStream();

        await Assert.ThrowsAsync<UpstreamResponseTooLargeException>(() =>
            UpstreamResponseReader.CopyToAsync(content, destination, CancellationToken.None));

        Assert.Equal(UpstreamResponseReader.MaxResponseBodyBytes, destination.Length);
    }

    private sealed class NonSeekableRepeatingStream(long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = (int)Math.Min(count, length - _position);
            if (available <= 0)
            {
                return 0;
            }

            Array.Clear(buffer, offset, available);
            _position += available;
            return available;
        }

        public override int Read(Span<byte> buffer)
        {
            var available = (int)Math.Min(buffer.Length, length - _position);
            if (available <= 0)
            {
                return 0;
            }

            buffer[..available].Clear();
            _position += available;
            return available;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

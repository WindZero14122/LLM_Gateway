namespace LLMGateway.Server;

/// <summary>
/// A write-bounded <see cref="MemoryStream"/> that enforces an upper byte cap
/// across sync/async writes and <see cref="SetLength"/> while letting callers
/// supply their own limit-exceeded exception contract.
/// </summary>
internal sealed class BoundedWriteMemoryStream(long maximumBytes, Func<Exception> createLimitExceededException) : MemoryStream
{
    private void EnsureWithinLimit(int writeCount)
    {
        if (writeCount < 0 || Position + writeCount > maximumBytes)
        {
            throw createLimitExceededException();
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        EnsureWithinLimit(count);
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureWithinLimit(buffer.Length);
        base.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        EnsureWithinLimit(count);
        return base.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureWithinLimit(buffer.Length);
        return base.WriteAsync(buffer, cancellationToken);
    }

    public override void SetLength(long value)
    {
        if (value > maximumBytes)
        {
            throw createLimitExceededException();
        }

        base.SetLength(value);
    }
}

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Limits bytes before SSE or JSON parsing, including unterminated lines and chunked responses.
/// Disposing the replacement body releases the original HTTP content and its stream.
/// </summary>
internal sealed class ProviderResponseStream(Stream source, HttpContent owner, bool rejectEof) : Stream
{
    internal const int MaxBytes = 1024 * 1024;
    private int _remaining = MaxBytes;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await source.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining + 1)], cancellationToken);
        if (count == 0 && !buffer.IsEmpty && rejectEof)
        {
            throw new IOException("Assistant stream ended before the terminal event.");
        }

        _remaining -= count;
        return _remaining >= 0 ? count : throw new IOException("Assistant response exceeded the byte limit.");
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            owner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

using Microsoft.AspNetCore.Http.Metadata;

namespace SupportPilot.Gateway;

/// <summary>
/// Enforces an endpoint's <see cref="IRequestSizeLimitMetadata"/>. Kestrel already does this through
/// its max-request-body-size feature; this middleware also covers servers without that feature (such
/// as TestServer). A declared Content-Length over the limit gets 413 before the body is read, and a
/// body without one fails with 413 as soon as it passes the limit.
/// </summary>
public sealed class RequestBodySizeLimitMiddleware(RequestDelegate next)
{
    public const string TooLargeTitle = "The request body is too large.";

    public Task InvokeAsync(HttpContext context)
    {
        var limit = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;
        if (limit is not { } maxBytes)
        {
            return next(context);
        }

        if (context.Request.ContentLength > maxBytes)
        {
            return Results.Problem(title: TooLargeTitle, statusCode: StatusCodes.Status413PayloadTooLarge)
                .ExecuteAsync(context);
        }

        context.Request.Body = new LimitedReadStream(context.Request.Body, maxBytes);
        return next(context);
    }

    private sealed class LimitedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _bytesRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Count(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Count(int read)
        {
            _bytesRead += read;
            if (_bytesRead > maxBytes)
            {
                throw new BadHttpRequestException(TooLargeTitle, StatusCodes.Status413PayloadTooLarge);
            }

            return read;
        }
    }
}

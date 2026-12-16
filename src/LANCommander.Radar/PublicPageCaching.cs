using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace LANCommander.Radar;

/// <summary>Marks a page as part of the public site, for <see cref="PublicPageCaching"/>.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class PublicPageAttribute : Attribute;

/// <summary>
/// Makes the public pages cacheable. Blazor renders every page with an antiforgery token in its
/// persisted state, so each response sets an antiforgery cookie and <c>Cache-Control: no-store</c>,
/// and the output cache won't keep a response that sets a cookie. The public pages have no forms
/// that post, so for signed-out GETs both are dropped (and a short public max-age set) just before
/// the first byte is written, which is before the output cache looks at the headers. Must run
/// after <c>UseOutputCache</c>, so its stream sits inside the cache's.
/// </summary>
public sealed class PublicPageCaching(RequestDelegate next, IOptions<SiteOptions> site)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return next(context);

        if (context.GetEndpoint()?.Metadata.GetMetadata<PublicPageAttribute>() is null || context.User.Identity?.IsAuthenticated == true)
            return next(context);

        return InvokeCoreAsync(context);
    }

    private async Task InvokeCoreAsync(HttpContext context)
    {
        var original = context.Response.Body;
        var seconds = site.Value.CacheSeconds;

        await using var stream = new HeaderCleaningStream(original, () =>
        {
            var headers = context.Response.Headers;

            headers.Remove(HeaderNames.SetCookie);
            headers.Remove(HeaderNames.Pragma);
            headers.CacheControl = seconds > 0 && context.Response.StatusCode == StatusCodes.Status200OK
                ? $"public, max-age={seconds}"
                : "no-cache";

            // Pages come in the browser's language once there are translations (SiteLocalization).
            if (SiteLocalization.Cultures.Count > 1)
                headers.Append(HeaderNames.Vary, HeaderNames.AcceptLanguage);
        });

        context.Response.Body = stream;

        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = original;
        }
    }

    /// <summary>Calls <c>beforeFirstWrite</c> once, before anything is written or flushed.</summary>
    private sealed class HeaderCleaningStream(Stream inner, Action beforeFirstWrite) : Stream
    {
        private bool _started;

        private void Start()
        {
            if (_started)
                return;

            _started = true;
            beforeFirstWrite();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
            Start();
            inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Start();
            return inner.FlushAsync(cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Start();
            inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Start();
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Start();
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

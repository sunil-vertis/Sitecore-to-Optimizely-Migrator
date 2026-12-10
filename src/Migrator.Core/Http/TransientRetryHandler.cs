using System.Net;
using System.Net.Http.Headers;

namespace Migrator.Core.Http;

/// <summary>
/// Retries requests that failed for a passing reason, so one hiccup does not fail an item:
/// <list type="bullet">
/// <item>429 Too Many Requests and 503 Service Unavailable, for every method (the server did not process the
/// request), honouring Retry-After;</item>
/// <item>500/502/504 and network errors or request timeouts, for GET/HEAD/PUT/DELETE/PATCH only. A POST (create,
/// upload, publish) is not retried on those, because it may have been processed and would run twice.</item>
/// </list>
/// A cancellation by the user is never retried.
/// </summary>
public sealed class TransientRetryHandler : DelegatingHandler
{
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;

    public TransientRetryHandler(HttpMessageHandler inner, int maxRetries = 4, TimeSpan? baseDelay = null, TimeSpan? maxDelay = null)
        : base(inner)
    {
        _maxRetries = maxRetries;
        _baseDelay = baseDelay ?? TimeSpan.FromSeconds(1);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>Number of retries made (for logs and tests).</summary>
    public int Retries { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // The body is read once so the request can be sent again.
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var contentHeaders = request.Content?.Headers.ToList();

        for (var attempt = 0; ; attempt++)
        {
            var current = attempt == 0 ? request : Clone(request, body, contentHeaders);
            if (attempt == 0 && body is not null)
                current.Content = WithBody(body, contentHeaders);

            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(current, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                       && attempt < _maxRetries
                                       && IsIdempotent(request.Method)
                                       && ex is HttpRequestException or TaskCanceledException or IOException)
            {
                Retries++;
                await Task.Delay(Backoff(attempt), cancellationToken);
                continue;
            }

            if (attempt >= _maxRetries || !ShouldRetry(response.StatusCode, request.Method))
                return response;

            var wait = RetryAfter(response) ?? Backoff(attempt);
            response.Dispose();
            Retries++;
            await Task.Delay(wait > _maxDelay ? _maxDelay : wait, cancellationToken);
        }
    }

    internal static bool ShouldRetry(HttpStatusCode status, HttpMethod method) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
        || (IsIdempotent(method) && status is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout);

    private static bool IsIdempotent(HttpMethod method) =>
        method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Put
        || method == HttpMethod.Delete || method == HttpMethod.Patch || method == HttpMethod.Options;

    private TimeSpan Backoff(int attempt)
    {
        var ms = _baseDelay.TotalMilliseconds * Math.Pow(2, attempt) + Random.Shared.Next(0, 250);
        return TimeSpan.FromMilliseconds(Math.Min(ms, _maxDelay.TotalMilliseconds));
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
            return delta;
        if (header?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
        return null;
    }

    private static HttpRequestMessage Clone(
        HttpRequestMessage request, byte[]? body, List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version };
        foreach (var header in request.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in request.Options)
            ((IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;
        if (body is not null)
            clone.Content = WithBody(body, contentHeaders);
        return clone;
    }

    private static ByteArrayContent WithBody(byte[] body, List<KeyValuePair<string, IEnumerable<string>>>? headers)
    {
        var content = new ByteArrayContent(body);
        if (headers is not null)
            foreach (var header in headers)
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return content;
    }
}

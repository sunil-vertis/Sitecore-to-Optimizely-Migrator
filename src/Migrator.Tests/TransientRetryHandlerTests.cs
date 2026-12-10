using System.Net;
using Migrator.Core.Http;
using Xunit;

namespace Migrator.Tests;

/// <summary>Temporary HTTP failures are retried; a POST that may have been processed is not sent twice.</summary>
public sealed class TransientRetryHandlerTests
{
    private sealed class Scripted(params object[] steps) : HttpMessageHandler
    {
        public List<string?> Bodies { get; } = [];
        private int _i;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            var step = steps[Math.Min(_i++, steps.Length - 1)];
            if (step is Exception ex)
                throw ex;
            var response = new HttpResponseMessage((HttpStatusCode)step);
            if ((HttpStatusCode)step == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        }
    }

    private static HttpClient Client(Scripted inner) =>
        new(new TransientRetryHandler(inner, baseDelay: TimeSpan.FromMilliseconds(1))) { BaseAddress = new Uri("https://example.test/") };

    [Fact]
    public async Task Rate_limited_POST_is_sent_again_with_the_same_body()
    {
        var inner = new Scripted(429, 200);
        var response = await Client(inner).PostAsync("content", new StringContent("{\"a\":1}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["{\"a\":1}", "{\"a\":1}"], inner.Bodies);
    }

    [Fact]
    public async Task GET_is_retried_after_a_server_error_and_a_network_error()
    {
        var inner = new Scripted(502, new HttpRequestException("reset"), 200);
        var response = await Client(inner).GetAsync("content/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Bodies.Count);
    }

    [Fact]
    public async Task POST_is_not_retried_after_a_server_error()
    {
        var inner = new Scripted(500, 200);
        var response = await Client(inner).PostAsync("content", new StringContent("x"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Single(inner.Bodies);
    }

    [Fact]
    public async Task Gives_up_after_the_retry_limit()
    {
        var inner = new Scripted(503);
        var response = await Client(inner).GetAsync("x");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(5, inner.Bodies.Count); // first try + 4 retries
    }
}

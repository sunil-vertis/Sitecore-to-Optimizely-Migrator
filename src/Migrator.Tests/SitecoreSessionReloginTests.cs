using System.Net;
using Migrator.Core.Models;
using Migrator.Sitecore;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// The SSC login session expires on the CM during a long run (Features: 403 Forbidden after 3 hours).
/// The client logs in again once and retries the request instead of failing the run.
/// </summary>
public sealed class SitecoreSessionReloginTests
{
    private sealed class FakeCm : HttpMessageHandler
    {
        public int Logins;
        public int ItemCalls;
        /// <summary>Item calls answered with this status while the session is "expired".</summary>
        public HttpStatusCode ExpiredStatus = HttpStatusCode.Forbidden;
        public bool SessionValid;
        public bool LoginFails;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/auth/login", StringComparison.OrdinalIgnoreCase))
            {
                Logins++;
                SessionValid = !LoginFails;
                return Task.FromResult(new HttpResponseMessage(LoginFails ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
                    { Content = new StringContent("{}") });
            }

            ItemCalls++;
            return Task.FromResult(SessionValid
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") }
                : new HttpResponseMessage(ExpiredStatus) { Content = new StringContent("") });
        }
    }

    private static SitecoreItemServiceClient Client(FakeCm cm, SitecoreAuthMode mode = SitecoreAuthMode.Basic) =>
        new(new HttpClient(cm) { BaseAddress = new Uri("https://cm.test/") }, new SitecoreConnectionSettings
        {
            BaseUrl = "https://cm.test",
            AuthMode = mode,
            Transport = SitecoreTransport.ItemService,
            Username = @"sitecore\migrator",
            Password = "x",
            ApiKey = "{00000000-0000-0000-0000-000000000001}"
        });

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Expired_session_logs_in_again_and_retries(HttpStatusCode expired)
    {
        var cm = new FakeCm { ExpiredStatus = expired };
        var client = Client(cm);

        Assert.Empty(await client.GetChildrenAsync(Guid.NewGuid()));
        Assert.Equal(1, cm.Logins);

        cm.SessionValid = false; // session times out on the CM
        Assert.Empty(await client.GetChildrenAsync(Guid.NewGuid()));

        Assert.Equal(2, cm.Logins);
        Assert.Equal(3, cm.ItemCalls); // first call, the 403, the retry
    }

    [Fact]
    public async Task Concurrent_requests_on_an_expired_session_log_in_once()
    {
        var cm = new FakeCm();
        var client = Client(cm);
        await client.GetChildrenAsync(Guid.NewGuid());

        cm.SessionValid = false;
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.GetChildrenAsync(Guid.NewGuid())));

        Assert.Equal(2, cm.Logins);
    }

    [Fact]
    public async Task Failed_login_again_stops_with_a_clear_message()
    {
        var cm = new FakeCm();
        var client = Client(cm);
        await client.GetChildrenAsync(Guid.NewGuid());

        cm.SessionValid = false;
        cm.LoginFails = true;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetChildrenAsync(Guid.NewGuid()));
        Assert.Contains("logging in again failed", ex.Message);
    }

    [Fact]
    public async Task Api_key_only_mode_does_not_log_in()
    {
        var cm = new FakeCm { SessionValid = false };
        var client = Client(cm, SitecoreAuthMode.ApiKey);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetChildrenAsync(Guid.NewGuid()));
        Assert.Equal(0, cm.Logins);
        Assert.Equal(1, cm.ItemCalls);
    }
}

using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Migrator.Core.Models;
using Migrator.Optimizely;
using Xunit;

namespace Migrator.Tests;

/// <summary>An update makes a new version from the latest one: mapped fields change, CMS-only values (styles) stay.</summary>
public sealed class UpdateKeepsCmsValuesTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public string? PostedBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/content/k1/versions"))
                return Json("""{"items":[{"key":"k1","contentType":"MainHeading","displayName":"Old","properties":{"text":{"value":"old text"},"barcolor":{"value":"#fff"},"BarVisible":{"value":true},"removedProp":{"value":"x"}},"composition":{"displaySettings":{"displayTemplate":"Wide"}}}],"pageIndex":0,"pageSize":1}""");
            if (request.Method == HttpMethod.Get && path.EndsWith("/contenttypes/MainHeading"))
                return Json("""{"key":"MainHeading","properties":{"text":{"type":"string"},"barcolor":{"type":"string"},"barVisible":{"type":"boolean"}}}""");
            if (request.Method == HttpMethod.Post && path.EndsWith("/content/k1/versions"))
            {
                PostedBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return Json("{}", HttpStatusCode.Created);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string s, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task Mapped_fields_change_and_styles_and_composition_are_kept()
    {
        var handler = new Handler();
        var client = new OptimizelyCmsClient(new HttpClient(handler) { BaseAddress = new Uri("https://cms.test/v1/") },
            new OptimizelyConnectionSettings { ClientId = "id", ClientSecret = "secret" });
        typeof(OptimizelyCmsClient).GetField("_accessToken", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, "token");
        typeof(OptimizelyCmsClient).GetField("_tokenExpiresAt", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, DateTimeOffset.UtcNow.AddHours(1));

        await client.UpdateContentAsync("k1", "en", "New", new Dictionary<string, object?> { ["text"] = "new text" });

        using var doc = JsonDocument.Parse(handler.PostedBody!);
        var props = doc.RootElement.GetProperty("properties");
        Assert.Equal("new text", props.GetProperty("text").GetProperty("value").GetString());
        Assert.Equal("#fff", props.GetProperty("barcolor").GetProperty("value").GetString());
        Assert.True(props.GetProperty("BarVisible").GetProperty("value").GetBoolean());
        Assert.False(props.TryGetProperty("removedProp", out _));
        Assert.Equal("Wide", doc.RootElement.GetProperty("composition").GetProperty("displaySettings").GetProperty("displayTemplate").GetString());
        Assert.Equal("New", doc.RootElement.GetProperty("displayName").GetString());
    }
}

using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class SensitiveNamesTests
{
    private static readonly HashSet<string> Defaults = new HttpOptions().MaskedFields;

    [Theory]
    [InlineData("password")]
    [InlineData("Password")]
    [InlineData("user_password")]
    [InlineData("newPassword")]
    [InlineData("accessToken")]
    [InlineData("access-token")]
    [InlineData("X-Auth-Token")]
    [InlineData("client_secret")]
    [InlineData("ApiKey")]
    [InlineData("cardNumber")]
    [InlineData("userPin")]
    [InlineData("pin")]
    [InlineData("CVV")]
    [InlineData("ConnectionString")]
    public void Sensitive_names_match(string name) => Assert.True(SensitiveNames.IsSensitive(name, Defaults));

    [Theory]
    [InlineData("shipping")]
    [InlineData("mapping")]
    [InlineData("username")]
    [InlineData("email")]
    [InlineData("description")]
    [InlineData("session")]
    public void Ordinary_names_do_not_match(string name) => Assert.False(SensitiveNames.IsSensitive(name, Defaults));

    [Fact]
    public void Entries_can_be_removed_and_added()
    {
        var options = new HttpOptions();
        options.MaskedFields.Remove("pin");
        options.MaskedFields.Add("nationalId");

        Assert.False(SensitiveNames.IsSensitive("pin", options.MaskedFields));
        Assert.True(SensitiveNames.IsSensitive("national_id", options.MaskedFields));
    }

    [Fact]
    public void Query_string_values_are_masked_and_the_rest_kept()
    {
        var url = "https://app.example.com/reset?token=abc123&page=2&api_key=k#top";
        Assert.Equal("https://app.example.com/reset?token=***&page=2&api_key=***#top",
            SensitiveNames.MaskQuery(url, Defaults));
        Assert.Equal("https://app.example.com/", SensitiveNames.MaskQuery("https://app.example.com/", Defaults));
    }

    [Fact]
    public void Nested_json_fields_are_masked_by_partial_name()
    {
        const string body = "{\"user\":{\"newPassword\":\"p\",\"name\":\"n\"},\"refresh_token\":\"r\",\"shipping\":\"s\"}";
        var masked = BodyCapture.Process(body, body.Length, "application/json", new HttpOptions())!;

        Assert.Contains("\"newPassword\":\"***\"", masked);
        Assert.Contains("\"refresh_token\":\"***\"", masked);
        Assert.Contains("\"shipping\":\"s\"", masked);
        Assert.Contains("\"name\":\"n\"", masked);
    }

    [Fact]
    public async Task Sensitive_headers_and_referer_query_values_are_masked()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, ctx => ctx.Response.WriteAsync("ok"));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/page");
        request.Headers.Add("X-Api-Key", "mq_live_secret");
        request.Headers.Add("X-Auth-Token", "t0k3n");
        request.Headers.Add("Referer", "https://app.example.com/login?next=%2F&access_token=abc");
        request.Headers.Add("X-Request-Id", "r1");
        await host.Client.SendAsync(request);

        var evt = await host.Sink.FirstAsync();
        Assert.Equal("***", Assert.Single(evt.Headers["X-Api-Key"]));
        Assert.Equal("***", Assert.Single(evt.Headers["X-Auth-Token"]));
        Assert.Equal("https://app.example.com/login?next=%2F&access_token=***", Assert.Single(evt.Headers["Referer"]));
        Assert.Equal("r1", Assert.Single(evt.Headers["X-Request-Id"]));
    }
}

using System.Text;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class BodyMaskingTests
{
    private static readonly HttpOptions Options = new() { MaxBodyBytes = 64 };

    [Fact]
    public void Masks_before_truncating_so_a_secret_past_the_cut_never_leaks()
    {
        // The secret sits inside the kept prefix but the JSON ends far beyond MaxBodyBytes: truncating
        // first would cut the JSON, make it unparseable, and send the raw prefix unmasked.
        var body = "{\"password\":\"hunter2\",\"note\":\"" + new string('x', 5000) + "\"}";

        var result = BodyCapture.Process(body, Encoding.UTF8.GetByteCount(body), "application/json", Options)!;

        Assert.DoesNotContain("hunter2", result);
        Assert.True(Encoding.UTF8.GetByteCount(result) <= Options.MaxBodyBytes);
    }

    [Fact]
    public void Masks_nested_json_fields_case_insensitively()
    {
        var options = new HttpOptions { MaxBodyBytes = 4096 };
        var body = "{\"user\":{\"Password\":\"p1\",\"items\":[{\"password\":\"p2\"}]},\"name\":\"ok\"}";

        var result = BodyCapture.Process(body, body.Length, "application/json; charset=utf-8", options)!;

        Assert.DoesNotContain("p1", result);
        Assert.DoesNotContain("p2", result);
        Assert.Contains("\"name\":\"ok\"", result);
    }

    [Fact]
    public void Masks_form_urlencoded_fields()
    {
        var options = new HttpOptions { MaxBodyBytes = 4096 };
        const string body = "user=dev%40example.com&Password=s%3Dcret&remember=1";

        var result = BodyCapture.Process(body, body.Length, "application/x-www-form-urlencoded", options);

        Assert.Equal("user=dev%40example.com&Password=***&remember=1", result);
    }

    [Fact]
    public void Declared_json_that_does_not_parse_is_not_sent()
    {
        const string body = "{\"password\":\"hunter2\""; // truncated / malformed

        var result = BodyCapture.Process(body, body.Length, "application/json", Options);

        Assert.Equal(BodyCapture.UnmaskableMarker, result);
    }

    [Fact]
    public void Body_larger_than_the_masking_limit_is_not_sent()
    {
        var result = BodyCapture.Process("{}", BodyCapture.MaskReadLimitBytes + 1L, "application/json", Options);

        Assert.StartsWith("[body omitted: ", result);
    }

    [Fact]
    public void Plain_text_is_truncated_on_a_character_boundary()
    {
        var body = new string('ə', 100); // 2 bytes per char in UTF-8

        var result = BodyCapture.Process(body, Encoding.UTF8.GetByteCount(body), "text/plain", Options)!;

        Assert.Equal(32, result.Length);
    }

    [Fact]
    public async Task Large_login_request_body_is_masked_end_to_end()
    {
        await using var host = await HttpCaptureHost.StartAsync(o => o.MaxBodyBytes = 1024,
            ctx => ctx.Response.WriteAsync("ok"));

        var body = "{\"email\":\"dev@example.com\",\"password\":\"hunter2\",\"padding\":\"" +
                   new string('x', 5000) + "\"}";
        await host.Client.PostAsync("/login", new StringContent(body, Encoding.UTF8, "application/json"));

        var evt = await host.Sink.FirstAsync();
        Assert.DoesNotContain("hunter2", evt.RequestBody);
        Assert.Contains("dev@example.com", evt.RequestBody);
    }
}

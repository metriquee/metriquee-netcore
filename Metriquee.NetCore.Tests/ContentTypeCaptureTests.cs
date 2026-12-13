using System.Net.Http.Headers;
using System.Text;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class ContentTypeCaptureTests
{
    [Theory]
    [InlineData("application/json", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("application/problem+json", true)]
    [InlineData("text/plain", true)]
    [InlineData("TEXT/HTML", true)]
    [InlineData("application/xml", true)]
    [InlineData("application/atom+xml", true)]
    [InlineData("application/x-www-form-urlencoded", true)]
    [InlineData("application/pdf", false)]
    [InlineData("image/png", false)]
    [InlineData("application/octet-stream", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Default_list_captures_only_text_types(string? contentType, bool captured)
    {
        Assert.Equal(captured, BodyCapture.IsCapturedContentType(contentType, new HttpOptions()));
    }

    [Fact]
    public void Captured_list_can_be_changed()
    {
        var options = new HttpOptions();
        options.CapturedContentTypes.Add("application/pdf");
        options.CapturedContentTypes.Remove("text/*");

        Assert.True(BodyCapture.IsCapturedContentType("application/pdf", options));
        Assert.False(BodyCapture.IsCapturedContentType("text/plain", options));
    }

    [Fact]
    public async Task Binary_request_body_is_not_read_and_recorded_as_a_marker()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, ctx => ctx.Response.WriteAsync("ok"));

        var content = new ByteArrayContent(new byte[2048]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        await host.Client.PostAsync("/upload", content);

        var evt = await host.Sink.FirstAsync();
        Assert.Equal("[binary: application/pdf, 2 KB]", evt.RequestBody);
    }

    [Fact]
    public async Task Binary_response_is_recorded_with_its_size()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, async ctx =>
        {
            ctx.Response.ContentType = "image/png";
            await ctx.Response.Body.WriteAsync(new byte[3000]); // no Content-Length: size comes from the byte count
        });

        await host.Client.GetAsync("/logo.png");

        var evt = await host.Sink.FirstAsync();
        Assert.Equal("[binary: image/png, 2.9 KB]", evt.ResponseBody);
    }

    [Fact]
    public async Task Body_without_content_type_is_not_captured()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, async ctx =>
        {
            await ctx.Response.Body.WriteAsync("raw"u8.ToArray());
        });

        var content = new ByteArrayContent(Encoding.UTF8.GetBytes("{\"a\":1}"));
        await host.Client.PostAsync("/x", content);

        var evt = await host.Sink.FirstAsync();
        Assert.Null(evt.RequestBody);
        Assert.Null(evt.ResponseBody);
    }

    [Fact]
    public async Task Json_response_is_captured()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"ok\":true}");
        });

        await host.Client.GetAsync("/x");

        var evt = await host.Sink.FirstAsync();
        Assert.Equal("{\"ok\":true}", evt.ResponseBody);
    }
}

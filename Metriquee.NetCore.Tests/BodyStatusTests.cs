using System.Net.Http.Headers;
using System.Text;
using Metriquee.NetCore.Internal;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class BodyStatusTests
{
    [Fact]
    public async Task A_cut_body_is_marked_truncated_and_the_real_sizes_are_sent()
    {
        var big = "{\"note\":\"" + new string('x', 5000) + "\"}";
        await using var host = await HttpCaptureHost.StartAsync(o =>
        {
            o.ShouldCaptureRequestBody = true;
            o.ShouldCaptureResponseBody = true;
            o.MaxBodyBytes = 1000;
        }, async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(big); // no Content-Length
        });

        await host.Client.PostAsync("/x", new StringContent(big, Encoding.UTF8, "application/json"));

        var evt = await host.Sink.FirstAsync();
        Assert.Equal(BodyCapture.StatusTruncated, evt.RequestBodyStatus);
        Assert.Equal(BodyCapture.StatusTruncated, evt.ResponseBodyStatus);
        Assert.Equal(big.Length, evt.RequestSizeBytes);
        Assert.Equal(big.Length, evt.ResponseSizeBytes);
        Assert.Equal("application/json", evt.RequestContentType);
        Assert.Equal("application/json", evt.ResponseContentType);
    }

    [Fact]
    public async Task Binary_and_whole_bodies_get_their_status()
    {
        await using var host = await HttpCaptureHost.StartAsync(o =>
        {
            o.ShouldCaptureRequestBody = true;
            o.ShouldCaptureResponseBody = true;
        }, async ctx =>
        {
            ctx.Response.ContentType = "text/plain";
            await ctx.Response.WriteAsync("ok");
        });

        var content = new ByteArrayContent(new byte[2048]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        await host.Client.PostAsync("/upload", content);

        var evt = await host.Sink.FirstAsync();
        Assert.Equal(BodyCapture.StatusBinary, evt.RequestBodyStatus);
        Assert.Equal(BodyCapture.StatusFull, evt.ResponseBodyStatus);
        Assert.Equal(2048, evt.RequestSizeBytes);
        Assert.Equal(2, evt.ResponseSizeBytes);
    }

    [Fact]
    public async Task Sizes_are_reported_without_body_capture()
    {
        await using var host = await HttpCaptureHost.StartAsync(o =>
        {
            o.ShouldCaptureRequestBody = false;
            o.ShouldCaptureResponseBody = false;
        }, async ctx =>
        {
            ctx.Response.ContentType = "text/plain";
            await ctx.Response.WriteAsync(new string('a', 300));
        });

        await host.Client.GetAsync("/x");

        var evt = await host.Sink.FirstAsync();
        Assert.Null(evt.ResponseBody);
        Assert.Null(evt.ResponseBodyStatus);
        Assert.Equal(300, evt.ResponseSizeBytes);
    }

    [Fact]
    public async Task Duration_is_sent_in_milliseconds_with_one_decimal()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, ctx => ctx.Response.WriteAsync("ok"));
        await host.Client.GetAsync("/fast");

        var evt = await host.Sink.FirstAsync();
        Assert.Equal(Math.Round(evt.DurationMs, 1), evt.DurationMs);
        Assert.InRange(evt.DurationMs, 0, 5_000);
    }
}

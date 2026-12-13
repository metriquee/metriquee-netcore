using System.Text;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class BodyLimitOptionsTests
{
    [Fact]
    public void Default_is_32_KB()
    {
        Assert.Equal(32 * 1024, new HttpOptions().MaxBodyBytes);
    }

    [Fact]
    public void Values_above_128_KB_are_lowered_to_128_KB()
    {
        Assert.Equal(128 * 1024, new HttpOptions { MaxBodyBytes = 10 * 1024 * 1024 }.MaxBodyBytes);
        Assert.Equal(64 * 1024, new HttpOptions { MaxBodyBytes = 64 * 1024 }.MaxBodyBytes);
    }

    [Fact]
    public async Task Request_and_response_are_each_capped_separately()
    {
        await using var host = await HttpCaptureHost.StartAsync(o => o.MaxBodyBytes = 1000, async ctx =>
        {
            ctx.Response.ContentType = "text/plain";
            await ctx.Response.WriteAsync(new string('r', 5000));
        });

        await host.Client.PostAsync("/x", new StringContent(new string('q', 5000), Encoding.UTF8, "text/plain"));

        var evt = await host.Sink.FirstAsync();
        Assert.Equal(1000, evt.RequestBody!.Length);
        Assert.Equal(1000, evt.ResponseBody!.Length);
    }
}

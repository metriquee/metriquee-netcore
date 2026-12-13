using System.Net.Http.Headers;
using System.Text;
using Metriquee.NetCore.Internal;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class RequestBodyLimitTests
{
    // The handler echoes how many bytes it received, proving capture never eats the app's body.
    private static async Task CountBody(HttpContext ctx)
    {
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms);
        await ctx.Response.WriteAsync(ms.Length.ToString());
    }

    [Fact]
    public async Task Large_upload_with_length_is_not_read_and_app_gets_whole_body()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, CountBody);

        var payload = new string('a', 3 * 1024 * 1024);
        var resp = await host.Client.PostAsync("/import", new StringContent(payload, Encoding.UTF8, "text/plain"));

        Assert.Equal((3 * 1024 * 1024).ToString(), await resp.Content.ReadAsStringAsync());
        var evt = await host.Sink.FirstAsync();
        Assert.Equal("[body omitted: 3 MB]", evt.RequestBody);
    }

    [Fact]
    public async Task Large_chunked_upload_is_cut_off_at_the_limit()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, CountBody);

        var bytes = Encoding.UTF8.GetBytes(new string('a', 2 * 1024 * 1024));
        var content = new StreamContent(new NonSeekableStream(bytes)); // no Content-Length → chunked
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        var resp = await host.Client.PostAsync("/import", content);

        Assert.Equal(bytes.Length.ToString(), await resp.Content.ReadAsStringAsync());
        var evt = await host.Sink.FirstAsync();
        Assert.Equal(BodyCapture.OmittedOverLimitMarker, evt.RequestBody);
    }

    [Fact]
    public async Task Small_body_is_captured_and_still_readable_by_the_app()
    {
        await using var host = await HttpCaptureHost.StartAsync(_ => { }, CountBody);

        var resp = await host.Client.PostAsync("/x", new StringContent("{\"a\":1}", Encoding.UTF8, "application/json"));

        Assert.Equal("7", await resp.Content.ReadAsStringAsync());
        var evt = await host.Sink.FirstAsync();
        Assert.Equal("{\"a\":1}", evt.RequestBody);
    }

    [Fact]
    public async Task Multipart_records_parts_without_file_contents_and_masks_fields()
    {
        await using var host = await HttpCaptureHost.StartAsync(o => o.MaxBodyBytes = 4096, CountBody);

        var form = new MultipartFormDataContent("boundary42");
        form.Add(new StringContent("hunter2"), "password");
        form.Add(new StringContent("Quarterly"), "title");
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("SECRET-FILE-CONTENT" + new string('z', 2000)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "report.pdf");

        await host.Client.PostAsync("/upload", form);

        var evt = await host.Sink.FirstAsync();
        var body = evt.RequestBody!;
        Assert.StartsWith("[multipart/form-data", body);
        Assert.Contains("name=\"password\" = ***", body);
        Assert.Contains("name=\"title\" = ***", body);
        Assert.Contains("filename=\"report.pdf\"; content-type=application/pdf; size=2 KB", body);
        Assert.DoesNotContain("hunter2", body);
        Assert.DoesNotContain("Quarterly", body);
        Assert.DoesNotContain("SECRET-FILE-CONTENT", body);
    }

    [Fact]
    public async Task Large_multipart_upload_stops_reading_at_the_limit()
    {
        await using var host = await HttpCaptureHost.StartAsync(o => o.MaxBodyBytes = 4096, CountBody);

        var form = new MultipartFormDataContent("b");
        var file = new ByteArrayContent(new byte[3 * 1024 * 1024]);
        file.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        form.Add(file, "video", "clip.mp4");
        form.Add(new StringContent("x"), "after");

        var resp = await host.Client.PostAsync("/upload", form);

        Assert.True(long.Parse(await resp.Content.ReadAsStringAsync()) > 3 * 1024 * 1024);
        var evt = await host.Sink.FirstAsync();
        Assert.Contains("filename=\"clip.mp4\"; content-type=video/mp4; size=over", evt.RequestBody);
        Assert.Contains("further parts not read", evt.RequestBody);
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

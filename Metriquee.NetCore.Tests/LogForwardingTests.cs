using System.Diagnostics;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Extensions;
using Metriquee.NetCore.Logging;
using Metriquee.NetCore.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class LogForwardingTests
{
    private static async Task<(IHost Host, RecordingSink Sink)> StartAsync(Action<MetriqueeOptions>? configure = null,
        bool connected = true)
    {
        var sink = new RecordingSink();
        var host = new HostBuilder()
            .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning)) // the console's own filter
            .ConfigureServices(services =>
            {
                services.AddSingleton<IIngestSink>(sink);
                services.AddMetriquee(o =>
                {
                    if (connected) o.Sender.ConnectionString = "http://mq_test_key@localhost:1/ingest";
                    o.Metrics.IsEnabled = false;
                    o.Health.IsEnabled = false;
                    configure?.Invoke(o);
                });
            })
            .Build();
        await host.StartAsync();
        return (host, sink);
    }

    [Fact]
    public async Task Information_entries_are_sent_even_when_the_console_filter_is_higher()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Orders.Service");

        logger.LogInformation("Order {OrderId} placed by {Customer}", 42, "Acme");
        logger.LogDebug("not sent by default");

        var evt = Assert.Single(sink.Logs);
        Assert.Equal("Information", evt.Level);
        Assert.Equal("Orders.Service", evt.Category);
        Assert.Equal("Order 42 placed by Acme", evt.Message);
        Assert.Equal("Order {OrderId} placed by {Customer}", evt.MessageTemplate);
        Assert.Equal("42", evt.Properties!["OrderId"]);
        Assert.Equal("Acme", evt.Properties!["Customer"]);
        await host.StopAsync();
    }

    [Fact]
    public async Task Microsoft_and_System_categories_need_warning_by_default()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        var factory = host.Services.GetRequiredService<ILoggerFactory>();

        factory.CreateLogger("Microsoft.AspNetCore.Routing").LogInformation("routing noise");
        factory.CreateLogger("System.Net.Http.HttpClient.Default").LogInformation("http noise");
        factory.CreateLogger("Microsoft.AspNetCore.Server").LogWarning("worth sending");
        factory.CreateLogger("MicrosoftLike.App").LogInformation("not a Microsoft category");

        Assert.Equal(["worth sending", "not a Microsoft category"], sink.Logs.Select(l => l.Message));
        await host.StopAsync();
    }

    [Fact]
    public async Task The_sdks_own_categories_are_never_sent()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        var factory = host.Services.GetRequiredService<ILoggerFactory>();

        factory.CreateLogger("Metriquee.NetCore.Sinks.SenderIngestSink").LogError("sender failed");
        factory.CreateLogger("Metriquee.Http").LogError("HTTP GET / responded 500");
        factory.CreateLogger("Metriquee.Sample.Api.Orders").LogInformation("an app category");

        Assert.Equal(["an app category"], sink.Logs.Select(l => l.Message));
        await host.StopAsync();
    }

    [Fact]
    public async Task Sensitive_properties_are_masked_in_properties_and_message()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Auth");

        logger.LogInformation("Login {Email} with {Password}", "a@b.c", "hunter2");

        var evt = Assert.Single(sink.Logs);
        Assert.Equal("***", evt.Properties!["Password"]);
        Assert.Equal("Login a@b.c with ***", evt.Message);
        Assert.DoesNotContain("hunter2", evt.Message);
        await host.StopAsync();
    }

    [Fact]
    public async Task Scopes_exceptions_and_the_trace_are_attached()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Jobs");

        using var activity = new Activity("test").Start();
        using (logger.BeginScope(new Dictionary<string, object?> { ["JobId"] = "j-7" }))
            logger.LogError(new InvalidOperationException("boom"), "Job failed");

        var evt = Assert.Single(sink.Logs);
        Assert.Equal("j-7", evt.Properties!["JobId"]);
        Assert.Equal("System.InvalidOperationException", evt.ExceptionType);
        Assert.Contains("boom", evt.Exception);
        Assert.Equal(activity.TraceId.ToString(), evt.TraceId);
        await host.StopAsync();
    }

    [Fact]
    public async Task Nothing_is_sent_without_a_connection_string_or_when_disabled()
    {
        var (host, sink) = await StartAsync(connected: false);
        using (host)
        {
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App").LogError("x");
            Assert.Empty(sink.Logs);
            await host.StopAsync();
        }

        var (host2, sink2) = await StartAsync(o => o.Logs.IsEnabled = false);
        using (host2)
        {
            host2.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App").LogError("x");
            Assert.Empty(sink2.Logs);
            await host2.StopAsync();
        }
    }

    [Fact]
    public void Level_rules_use_the_longest_matching_prefix()
    {
        var rules = new LogLevelRules([
            ("", LogLevel.Warning), ("Orders", LogLevel.Debug), ("Orders.Noisy", LogLevel.Error)
        ]);

        Assert.True(rules.Allows("Orders.Service", LogLevel.Debug));
        Assert.False(rules.Allows("Orders.Noisy.Thing", LogLevel.Warning));
        Assert.False(rules.Allows("Billing", LogLevel.Information));
        Assert.True(rules.Allows("Billing", LogLevel.Warning));
    }
}

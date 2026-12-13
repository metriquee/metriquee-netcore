using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Extensions;
using Metriquee.NetCore.Logging;
using Metriquee.NetCore.Options;
using Metriquee.NetCore.Sinks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class ConsoleLoggingTests
{
    [Fact]
    public void A_line_has_time_level_category_and_the_rendered_message()
    {
        var text = Format(LogLevel.Warning, "Order {OrderId} for {Customer} took {Elapsed:0.0} ms {{literal}}",
            42, "ada", 12.345);

        Assert.Matches(@"^\[\d\d:\d\d:\d\d WRN\] Shop\.Orders Order 42 for ada took 12\.3 ms \{literal\}\r?\n$", text);
    }

    [Fact]
    public void Exceptions_follow_the_line_and_colours_are_off_with_theme_none()
    {
        Exception ex;
        try
        {
            throw new InvalidOperationException("boom");
        }
        catch (Exception e)
        {
            ex = e;
        }

        var text = Format(LogLevel.Error, "Failed", exception: ex);
        Assert.Contains("System.InvalidOperationException: boom", text);
        Assert.DoesNotContain((char)27, text); // no colour codes (a char check: string search would ignore ESC)
    }

    [Fact]
    public void Dark_theme_colours_values_by_type()
    {
        var text = Format(LogLevel.Information, "{Name} {Count}", ConsoleTheme.Dark, null, "x", 3);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))) return;
        Assert.Contains("\u001b[36mx\u001b[0m", text);
        Assert.Contains("\u001b[35m3\u001b[0m", text);
    }

    [Fact]
    public async Task AddMetriquee_uses_the_formatter_and_stays_idle_without_a_connection_string()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new FakeEnv());
        services.AddMetriquee(o => o.Console.ShowTraceId = false);
        await using var sp = services.BuildServiceProvider();

        Assert.Equal(MetriqueeConsoleFormatter.FormatterName,
            sp.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.FormatterName);
        Assert.IsType<SenderIngestSink>(sp.GetRequiredService<IIngestSink>());
        Assert.Single(sp.GetServices<ILoggerProvider>().OfType<ConsoleLoggerProvider>());
    }

    [Fact]
    public async Task Without_a_connection_string_events_are_not_queued()
    {
        var sink = new SenderIngestSink(new ThrowingFactory(),
            Microsoft.Extensions.Options.Options.Create(new MetriqueeOptions()), NullLogger<SenderIngestSink>.Instance);
        await sink.StartAsync(CancellationToken.None);
        await sink.TrackMetricsAsync(new Models.MetricsEvent { Timestamp = DateTimeOffset.UtcNow });
        Assert.Equal(0, sink.QueuedCount);
        await sink.StopAsync(CancellationToken.None);
    }

    private static string Format(LogLevel level, string template, params object?[] args) =>
        Format(level, template, ConsoleTheme.None, null, args);

    private static string Format(LogLevel level, string template, Exception? exception) =>
        Format(level, template, ConsoleTheme.None, exception);

    private static string Format(LogLevel level, string template, ConsoleTheme theme, Exception? exception,
        params object?[] args)
    {
        var options = new MetriqueeOptions { Console = new ConsoleOptions { Theme = theme, ShowTraceId = false } };
        var formatter = new MetriqueeConsoleFormatter(new StaticMonitor(options));
        var state = new FormattedLogValuesShim(template, args);
        var entry = new LogEntry<FormattedLogValuesShim>(level, "Contoso.Shop.Orders", default, state, exception,
            (s, _) => s.ToString());
        using var writer = new StringWriter();
        formatter.Write(in entry, null, writer);
        return writer.ToString();
    }

    // The shape ILogger.Log produces for message templates: positional values plus {OriginalFormat}.
    private sealed class FormattedLogValuesShim(string template, object?[] args)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly List<KeyValuePair<string, object?>> _values =
            args.Select((a, i) => new KeyValuePair<string, object?>("p" + i, a))
                .Append(new KeyValuePair<string, object?>("{OriginalFormat}", template)).ToList();

        public KeyValuePair<string, object?> this[int index] => _values[index];
        public int Count => _values.Count;
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _values.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public override string ToString() => template;
    }

    private sealed class StaticMonitor(MetriqueeOptions value) : IOptionsMonitor<MetriqueeOptions>
    {
        public MetriqueeOptions CurrentValue => value;
        public MetriqueeOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MetriqueeOptions, string?> listener) => null;
    }

    private sealed class ThrowingFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no sends expected");
    }

    private sealed class FakeEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}

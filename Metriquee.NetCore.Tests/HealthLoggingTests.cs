using Metriquee.NetCore.Options;
using Metriquee.NetCore.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class HealthLoggingTests
{
    [Fact]
    public void A_failing_check_logs_once_when_it_fails_and_once_when_it_recovers()
    {
        var logger = new ListLogger();
        var service = new HealthPublisherHostedService(new RecordingSink(),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new MetriqueeOptions()), logger);

        service.LogIfChanged("db", "Healthy", null, null);
        var boom = new InvalidOperationException("connection refused");
        for (var i = 0; i < 5; i++) service.LogIfChanged("db", "Unhealthy", "connection refused", boom);
        service.LogIfChanged("db", "Healthy", null, null);
        service.LogIfChanged("db", "Healthy", null, null);

        Assert.Equal([LogLevel.Warning, LogLevel.Information], logger.Entries.Select(e => e.Level));
        Assert.Contains("connection refused", logger.Entries[0].Message);
        Assert.Contains("recovered", logger.Entries[1].Message);
        Assert.All(logger.Entries, e => Assert.Null(e.Exception));
    }

    private sealed class ListLogger : ILogger<HealthPublisherHostedService>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        // Debug is off, as in a default production setup.
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}

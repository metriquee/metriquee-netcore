using System.Reflection;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Logging;
using Metriquee.NetCore.Middleware;
using Metriquee.NetCore.Options;
using Metriquee.NetCore.Services;
using Metriquee.NetCore.Sinks;
using Metriquee.NetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Extensions;

public static class MetriqueeExtensions
{
    public static IServiceCollection AddMetriquee(
        this IServiceCollection services,
        Action<MetriqueeOptions>? configure = null)
    {
        services.AddOptions<MetriqueeOptions>()
            .Validate(o => !o.Sender.IsConfigured ||
                           SenderConnectionString.TryParse(o.Sender.ConnectionString, out _, out _),
                "Sender.ConnectionString is invalid (expected scheme://<apiKey>@host[/path]).")
            // Auto-fill resource tags left blank after the user's configure runs. Only fills empties,
            // so an explicit opts.Resource.* always wins.
            .PostConfigure<IHostEnvironment>((o, hostEnv) =>
            {
                if (string.IsNullOrWhiteSpace(o.Resource.Environment))
                    o.Resource.Environment = hostEnv.EnvironmentName;
                if (string.IsNullOrWhiteSpace(o.Resource.Host))
                    o.Resource.Host = System.Environment.MachineName;
                if (string.IsNullOrWhiteSpace(o.Resource.Release))
                    o.Resource.Release = DefaultRelease();
            })
            .ValidateOnStart();
        var probe = new MetriqueeOptions();
        if (configure is not null)
        {
            services.Configure(configure);

            // Run the lambda once on a throwaway options instance to discover the registered
            // checker types, then register each enabled one in DI as scoped (so a check can
            // depend on scoped services such as a DbContext). The hosted service reads the real
            // names/intervals later from IOptions<MetriqueeOptions>.
            configure(probe);
            foreach (var checker in probe.Health.Checkers.Where(c => c.IsEnabled))
                services.TryAddScoped(checker.CheckerType);
        }

        services.TryAddSingleton<RequestCounters>();
        // IMetriquee: manual capture and the request's user and tags (read from the current HttpContext).
        services.AddHttpContextAccessor();
        services.TryAddSingleton<EventPipeline>();
        services.TryAddSingleton<IMetriquee, MetriqueeService>();
        // One named client from IHttpClientFactory (pooled handlers, DNS changes picked up). Its timeout
        // comes from Batch.RequestTimeoutSeconds; a timeout is a temporary failure the sender retries.
        services.AddHttpClient(SenderIngestSink.HttpClientName)
            .ConfigureHttpClient((sp, client) => client.Timeout = TimeSpan.FromSeconds(Math.Max(1,
                sp.GetRequiredService<IOptions<MetriqueeOptions>>().Value.Batch.RequestTimeoutSeconds)));

        // Telemetry (HTTP, exceptions, metrics, health) goes only to the platform, and only when
        // Sender.ConnectionString is set; the sender is idle otherwise. A custom IIngestSink registered
        // before AddMetriquee wins (tests use one).
        services.TryAddSingleton<SenderIngestSink>(sp => ActivatorUtilities.CreateInstance<SenderIngestSink>(sp));
        services.TryAddSingleton<IIngestSink>(sp => sp.GetRequiredService<SenderIngestSink>());
        services.AddHostedService(sp => sp.GetRequiredService<SenderIngestSink>());

        // The app's own ILogger output: the Metriquee console formatter.
        services.AddMetriqueeConsole(probe.Console);

        // The app's ILogger entries to the platform (after the console setup, which may clear providers).
        // This provider receives every level from the logging system; which levels are sent is decided by
        // the per-app rules from the dashboard, not by Logging:LogLevel (that stays for the console).
        services.TryAddSingleton<LogForwarder>();
        services.AddLogging(logging => logging.AddFilter<MetriqueeLoggerProvider>(null, LogLevel.Trace));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, MetriqueeLoggerProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, LogForwarderAttacher>());
        // The per-app rules: read from the platform at start and every 60 s, no restart needed.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RemoteLogLevelsService>());

        // OpenTelemetry tracing: spans over OTLP to the platform (W3C trace context).
        services.AddMetriqueeTracing(probe.Tracing);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MetricsCollectorHostedService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, HealthPublisherHostedService>());

        return services;
    }

    private static void AddMetriqueeConsole(this IServiceCollection services, ConsoleOptions console)
    {
        services.AddLogging(logging =>
        {
            if (console.Enabled && console.ReplaceDefaultLogger) logging.ClearProviders();
            logging.AddConsole();
            logging.AddConsoleFormatter<MetriqueeConsoleFormatter, ConsoleFormatterOptions>();
        });

        // Chosen at runtime, so Console.Enabled from appsettings is honoured too.
        services.AddSingleton<IConfigureOptions<ConsoleLoggerOptions>>(sp =>
            new ConfigureOptions<ConsoleLoggerOptions>(o =>
            {
                if (sp.GetRequiredService<IOptions<MetriqueeOptions>>().Value.Console.Enabled)
                    o.FormatterName = MetriqueeConsoleFormatter.FormatterName;
            }));
    }

    public static IApplicationBuilder UseMetriquee(this IApplicationBuilder app)
    {
        app.UseMiddleware<HttpLoggingMiddleware>();
        app.UseMiddleware<ExceptionLoggingMiddleware>();
        return app;
    }

    // Best-effort release/version of the host app: prefer the informational version (e.g. SemVer with
    // git hash), fall back to the assembly version, then empty.
    private static string DefaultRelease()
    {
        var asm = Assembly.GetEntryAssembly();
        return asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? asm?.GetName().Version?.ToString()
               ?? string.Empty;
    }
}
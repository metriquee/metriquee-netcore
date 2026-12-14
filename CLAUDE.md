# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build & Pack Commands

```bash
# Build
dotnet build Metriquee.sln

# Local package check (never pushed by hand; releases are CI-only, see RELEASE.MD)
dotnet pack Metriquee.NetCore/Metriquee.NetCore.csproj -c Release -p:Version=0.0.0-local -o ./artifacts
```

Releases: push a `v*` tag; CI packs with the tag as the version and publishes through nuget.org
Trusted Publishing (no API key). The csproj has no `<Version>` and does not pack on build.

Tests: `dotnet test Metriquee.sln` (`Metriquee.NetCore.Tests`, xUnit; HTTP capture is exercised through an in-memory TestServer host). The tracing tests run in a non-parallel collection, because ActivitySource listeners are process-wide.

## Architecture

This is a .NET 10 NuGet package library (`Metriquee.NetCore`) that provides ASP.NET Core middleware for automatic application monitoring. It tracks HTTP requests, exceptions, runtime metrics (CPU, memory, GC, thread pool), and health status. It is **not** a runnable application — it's consumed by other ASP.NET Core apps.

### Consumer integration point

Consumers call two extension methods in `Extensions/MetriqueeExtensions.cs`:
- `services.AddMetriquee(opts => ...)` — registers services, options, and background hosted services
- `app.UseMetriquee()` — adds the middleware to the pipeline

### Sink abstraction

All collected telemetry flows through `IIngestSink` (in `Abstractions/`), which has five track methods: `TrackHttpAsync`, `TrackExceptionAsync`, `TrackMetricsAsync`, `TrackHealthAsync`, `TrackLogAsync`. The only implementation is `Sinks/SenderIngestSink`, which sends to the platform when `Sender.ConnectionString` is set and is idle otherwise. Tests replace it with a recording sink.

### Console logs

`Logging/MetriqueeConsoleFormatter` is a `ConsoleFormatter` for the app's own `ILogger` output (coloured, Serilog-like, one line per entry; `ConsoleOptions`). `AddMetriquee` registers it and, with `Console.ReplaceDefaultLogger`, clears the host's default providers. `HttpLoggingMiddleware` writes one `Metriquee.Http` line per request. `Logging/MetriqueeLoggerProvider` sends the app's `ILogger` entries to the platform through `Logging/LogForwarder` (attached to the sink when the host starts, so the provider never depends on the sink); `LogLevelRules` decides which levels are sent (the per-app rules from the dashboard, read by `Logging/RemoteLogLevelsService` from `GET {ingest}/api/logs/config` at start and every 60 s, with ETag; the last known rules stay when that fails), and the SDK's own `Metriquee.*` categories never are.

### Data flow

1. **HTTP & Exceptions** — `Middleware/HttpLoggingMiddleware` and `Middleware/ExceptionLoggingMiddleware` intercept every request. They capture request/response bodies (via a `TeeStream` that writes to both the original stream and a memory buffer), measure duration, and catch unhandled exceptions. Both events go through `Internal/EventPipeline` (runs `MetriqueeOptions.BeforeSend`, which may change or drop them) to `IIngestSink`. `Http.SampleRate` drops a share of requests (5xx and requests with a sent exception are always kept; kept ones carry `SampleRate` so the platform weighs them 1/rate).
   `IMetriquee` (`Abstractions/IMetriquee.cs`, implemented by `Services/MetriqueeService`) adds `CaptureException` (handled exceptions, `Handled = true`) and the per-request `SetUser` / `SetTag`, kept in `Internal/RequestScope` in `HttpContext.Items` and sent with the request's HTTP and exception events. A sent exception is marked in `Exception.Data`, so capture + rethrow sends it once.
2. **Metrics** — `Services/MetricsCollectorHostedService` runs as a `BackgroundService` on a periodic timer. It reads process CPU, working set, managed heap, GC generation counts, thread pool stats, and requests-per-second (from `Internal/RequestCounters`, which the middleware increments).
3. **Health** — `Services/HealthPublisherHostedService` runs as a `BackgroundService`. When custom checks are registered (`opts.Health.AddChecker<T>(name, intervalSeconds, isEnabled)`), it runs each `IMetriqueeChecker` (in `Checks/`) on its own interval inside a fresh DI scope, keeps the latest result per check name in memory, and publishes them together as one `HealthEvent` (`Category "custom"`, overall `Status` = worst of all checks) every `Health.IntervalSeconds`. A throwing check is recorded as `Unhealthy`. When no checks are registered it falls back to publishing a single `Healthy` `self` status. Checks return a `MetriqueeCheckResult` (`Healthy`/`Degraded`/`Unhealthy` helpers). Checker types are registered in DI as scoped by `AddMetriquee` (discovered by running the `configure` lambda once on a probe `MetriqueeOptions`).
4. **Traces** — `Tracing/MetriqueeTracing` sets up the official OpenTelemetry .NET SDK (`TracingOptions`): ASP.NET Core and HttpClient instrumentation, `Tracing.Sources`, a parent-based ratio sampler, and an OTLP/HTTP protobuf exporter to `{ingest}/v1/traces` with `X-Api-Key`, created when the tracer provider starts (a no-op processor without a connection string). Excluded paths and calls to Metriquee itself are filtered out. Spans and HTTP events share the W3C trace id of `Activity.Current`.

### Configuration

`Options/MetriqueeOptions` is the root config object (the sender sink requires `Sender.ConnectionString`). It composes:
- `HttpOptions` — toggle HTTP logging, body capture predicates, max body size, excluded paths, sensitive headers, masked JSON fields
- `ExceptionOptions` — toggle exception logging, stack trace limits, excluded exception types
- `MetricsOptions` — toggle and interval
- `HealthOptions` — toggle and interval
- `LogsOptions` — send `ILogger` entries to the platform on/off
- `TracingOptions` — OpenTelemetry tracing on/off, sample rate, the app's `ActivitySource` names, HttpClient spans, service name
- `ConsoleOptions` — console formatter on/off, replace default providers, theme, timestamp format, trace id
- `BatchOptions` — batch size, payload limit, flush interval, queue limit, request timeout (used by the sender sink: `MaxBatchSize` triggers a flush, `FlushIntervalSeconds` drives the periodic send, `MaxPayloadSizeMb` splits oversized batches, `MaxQueueSize` bounds the in-memory queue, oldest dropped and counted). `SenderIngestSink` retries temporary failures with backoff and a circuit breaker; see its class comment

### Key conventions

- All models (`Models/`) and internal services are `internal sealed record` / `internal sealed class`
- Public API surface is limited to: `MetriqueeOptions` and its sub-option records (including `TracingOptions`), the two extension methods, `IMetriquee` / `MetriqueeUser` / `MetriqueeEvent` (`BeforeSend`), and the custom-check API in `Checks/` (`IMetriqueeChecker`, `MetriqueeCheckResult`, `MetriqueeHealthStatus`)
- Uses C# primary constructors and file-scoped namespaces throughout
- `IIngestSink` is registered with `TryAddSingleton`, so a custom sink registered before `AddMetriquee` wins

## Security Note

Never put publish credentials in tracked files. The NuGet key that was once in `RELEASE.MD` (still in
git history) no longer exists; publishing uses Trusted Publishing only.

# Metriquee.NetCore

**.NET 10 · ASP.NET Core · MIT**

Drop-in middleware that automatically monitors your ASP.NET Core app:

- **HTTP requests** — path, method, status, duration, headers, optional bodies
- **Exceptions** — unhandled exceptions with inner chain and stack trace
- **Runtime metrics** — CPU, memory, GC, thread pool, requests/sec
- **Health** — periodic status, plus your own custom health checks

Collected data flows to a **sink**: `ILogger` (default), a remote ingest API over HTTP, or both.

## Install

```bash
dotnet add package Metriquee.NetCore
```

## Quick start

Two lines — logs everything to `ILogger`:

```csharp
using Metriquee.NetCore.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddMetriquee();   // 1. register

var app = builder.Build();
app.UseMetriquee();                // 2. add middleware
app.Run();
```

## Send to an ingest API

Enable the sender sink and paste the **connection string** you got when you registered the app in the
Metriquee dashboard:

```csharp
builder.Services.AddMetriquee(opts =>
{
    opts.Sender.EnableLoggerSink = false;   // turn off local logging
    opts.Sender.EnableSenderSink = true;    // turn on HTTP transport
    opts.Sender.ConnectionString = "https://mq_live_abc123@ingest.example.com";
});
```

| `EnableLoggerSink` | `EnableSenderSink` | Result |
|--------------------|--------------------|--------|
| `true` (default)   | `false` (default)  | Logger only |
| `false`            | `true`             | Sender only |
| `true`             | `true`             | Both |
| `false`            | `false`            | No-op |

## Custom health checks

Implement `IMetriqueeChecker`; each check runs on its own interval and appears in the dashboard with
its status, last-run time, and message. Checkers are resolved from a fresh DI scope per run (inject
scoped services like a `DbContext`), and a throwing check is reported as `Unhealthy` without affecting
the others.

```csharp
using Metriquee.NetCore.Checks;

public sealed class DatabaseHealthCheck(MyDbContext db) : IMetriqueeChecker
{
    public async Task<MetriqueeCheckResult> CheckHealthAsync(CancellationToken ct = default)
        => await db.Database.CanConnectAsync(ct)
            ? MetriqueeCheckResult.Healthy("Database reachable")
            : MetriqueeCheckResult.Unhealthy("Cannot reach database");
}
```

```csharp
builder.Services.AddMetriquee(opts =>
{
    opts.Health.AddChecker<DatabaseHealthCheck>("database", 30);             // runs every 30s
    opts.Health.AddChecker<RedisHealthCheck>("redis", 15, isEnabled: false); // registered but off
});
```

## Configuration

All settings live on `MetriqueeOptions`, passed to `AddMetriquee(opts => ...)` or bound from config.

**Sender** — `opts.Sender`

| Property | Default | Description |
|----------|---------|-------------|
| `EnableLoggerSink` | `true`  | Write events to `ILogger` |
| `EnableSenderSink` | `false` | Send events to the ingest API over HTTP |
| `ConnectionString` | `""`    | Combined `scheme://<apiKey>@host` — endpoint + key (required for sender) |

**Resource tags** — `opts.Resource`

Stamped onto every batch so telemetry can be filtered by deployment environment and release in the
dashboard. All three auto-default when left blank — set `Release` per deploy for meaningful
release/regression tracking.

| Property | Default | Description |
|----------|---------|-------------|
| `Environment` | `IHostEnvironment.EnvironmentName` (e.g. `Production`) | Deployment environment |
| `Release` | entry assembly informational version | Running app version, e.g. `1.4.2` |
| `Host` | machine name | Host / instance identifier |

```csharp
builder.Services.AddMetriquee(opts =>
{
    opts.Resource.Environment = "Production";
    opts.Resource.Release     = "1.4.2";   // e.g. your CI build / git tag
});
```

**HTTP** — `opts.Http`

| Property | Default | Description |
|----------|---------|-------------|
| `IsEnabled` | `true` | Enable HTTP logging |
| `ShouldCaptureRequestBody` / `ShouldCaptureResponseBody` | `false` | Capture bodies |
| `MaxBodyBytes` | `32768` (32 KB) | Max stored bytes per body, request and response separately (rest truncated after masking). Capped at 128 KB: larger values are lowered |
| `CapturedContentTypes` | `application/json`, `*+json`, `text/*`, `application/xml`, `*+xml`, `application/x-www-form-urlencoded` | Only bodies of these types are captured; others are recorded as `[binary: <type>, <size>]`, bodies without a Content-Type are skipped |
| `ExcludedPaths` | empty | Path prefixes to skip (case-insensitive) |
| `SensitiveHeaders` | `Authorization, Cookie, Set-Cookie, X-Api-Key, Proxy-Authorization` | Header values replaced with `***` (a header whose name matches `MaskedFields` is masked too) |
| `MaskedFields` | `password, passwd, pwd, secret, token, access_token, refresh_token, apikey, api_key, authorization, cardnumber, cvv, cvc, pin, iban, ssn, otp, privatekey, clientsecret, connectionstring` | Values replaced with `***` in JSON (any depth) and form bodies, and in the query string of `Referer`. Case and separators are ignored and matching is partial (`user_password`, `accessToken`); entries of three letters or fewer must be a whole word (`userPin` matches `pin`, `shipping` does not). Use `Add`/`Remove` to change the list |

**Exceptions** — `opts.Exceptions`

| Property | Default | Description |
|----------|---------|-------------|
| `IsEnabled` | `true` | Enable exception tracking |
| `IncludeStackTrace` | `true` | Include stack traces |
| `MaxStackTraceLines` | `100` | Truncate stack traces past this |
| `ExcludedExceptions` | empty | Exception type full names to skip |

**Metrics / Health / Batch**

| Property | Default | Description |
|----------|---------|-------------|
| `Metrics.IntervalSeconds` | `30` | Seconds between metrics samples |
| `Health.IntervalSeconds` | `60` | Seconds between health publishes |
| `Batch.MaxBatchSize` | `100` | Events before an automatic flush (sender) |
| `Batch.MaxPayloadSizeMb` | `2` | Split batches larger than this (max `10`: the platform rejects larger requests; bigger values are lowered to 10) |
| `Batch.FlushIntervalSeconds` | `5` | Seconds between periodic flushes |
| `Batch.CompressPayload` | `true` | Send batches gzip-compressed (the size limits apply to the uncompressed JSON) |
| `Batch.RequestTimeoutSeconds` | `10` | Timeout of one request to the ingest API (a timeout is retried) |
| `Batch.MaxQueueSize` | `10000` | Events kept in memory while waiting to be sent; when full the oldest are dropped and the count is shown on the app's overview |

### Via appsettings.json

```json
{
  "Metriquee": {
    "Sender":     { "EnableSenderSink": true, "ConnectionString": "https://mq_live_abc123@ingest.example.com" },
    "Http":       { "ShouldCaptureRequestBody": true, "MaxBodyBytes": 32768, "MaskedFields": ["password", "secret"] },
    "Exceptions": { "MaxStackTraceLines": 100 },
    "Metrics":    { "IntervalSeconds": 30 },
    "Health":     { "IntervalSeconds": 60 }
  }
}
```

```csharp
builder.Services.AddMetriquee();
builder.Services.Configure<Metriquee.NetCore.Options.MetriqueeOptions>(
    builder.Configuration.GetSection("Metriquee"));
```

## Notes

- **Privacy** — sensitive headers and masked fields become `***` before anything is recorded.
  Bodies are captured only when enabled; the whole body is masked first and only then truncated to
  `MaxBodyBytes`. A body larger than 1 MB, or a declared JSON body that does not parse (so it cannot
  be masked), is not sent: a short `[body omitted: …]` note is recorded instead.
  Request bodies are never read past 1 MB (a larger declared `Content-Length` is not read at all),
  and the application still receives the full body. For `multipart/form-data` only part names, file
  names, content types and sizes are recorded; field values are masked and file contents are skipped.
- **Sizes and body status** — every HTTP event carries the real request and response size (the
  declared `Content-Length`, else the bytes counted on the stream) and, for captured bodies, a status:
  `full`, `truncated` (cut at `MaxBodyBytes`), `binary` (content type not captured), `too_large` or
  `unmaskable` (not sent). The dashboard shows it next to the body.
- **Delivery** — events wait in a bounded in-memory queue (`Batch.MaxQueueSize`). Temporary failures
  (network, timeout, 408, 429, 5xx) are retried with exponential backoff and jitter, honouring
  `Retry-After`; when the ingest API stays unreachable, sending pauses (30 seconds, doubling up to
  5 minutes) and the batch is kept. Other rejections (400, 401, 413) are not retried; a rejected key
  is logged once. When the queue is full the oldest events are dropped, and the number dropped is sent
  with the next batch so the app's overview shows it. The queue is flushed on shutdown; nothing is
  written to disk.
- **Trace ID** — taken from `Activity.Current` (falls back to `HttpContext.TraceIdentifier`) so HTTP
  and exception events correlate.

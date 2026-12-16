# Metriquee.NetCore

**.NET 10 · ASP.NET Core · Apache-2.0**

Drop-in middleware that automatically monitors your ASP.NET Core app:

- **HTTP requests** — path and the route template that handled it (`/orders/{id}`), method, status, duration, headers, optional bodies
- **Exceptions** — unhandled exceptions with inner chain and stack trace
- **Runtime metrics** — CPU, memory, GC, thread pool, requests/sec
- **Health** — periodic status, plus your own custom health checks
- **Traces** — OpenTelemetry spans for requests, outgoing `HttpClient` calls and your own `ActivitySource`s (W3C `traceparent`), shown as a waterfall

Collected data flows to a **sink**: `ILogger` (default), a remote ingest API over HTTP, or both.

## Install

```bash
dotnet add package Metriquee.NetCore
```

## Quick start

Two lines: coloured console logs at once, and telemetry to Metriquee once a connection string is set
(next section):

```csharp
using Metriquee.NetCore.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddMetriquee();   // 1. register

var app = builder.Build();
app.UseMetriquee();                // 2. add middleware
app.Run();
```

## Send to an ingest API

Paste the **connection string** you got when you registered the app in the Metriquee dashboard.
Telemetry (HTTP requests, exceptions, logs, metrics, health) is sent as soon as it is set; without it
nothing leaves the app.

```csharp
builder.Services.AddMetriquee(opts =>
{
    opts.Sender.ConnectionString = "https://mq_live_abc123@metriquee.example.com/ingest";
});
```

## Console logs

`AddMetriquee` also formats the app's own `ILogger` output: one coloured line per entry, with the
message's values highlighted, the trace id of the current request, and exceptions laid out below the
line. Each request gets one line (`HTTP GET /orders responded 200 in 12 ms`, category
`Metriquee.Http`; 4xx as Warning, 5xx as Error).

```
[12:04:31 INF] Hosting.Lifetime Now listening on: http://localhost:5000
[12:04:33 INF] Metriquee.Http HTTP GET /orders responded 200 in 12 ms (trace 4bf92f3577b34da6a3ce929d0e0e4736)
[12:04:35 WRN] Orders.Service Order 42 for ada is late (trace 1c0f…)
```

Level filters are the standard `Logging:LogLevel` settings (e.g. `"Metriquee.Http": "Warning"`).

## Logs to the platform

With a connection string set, the app's `ILogger` entries also go to Metriquee (the app's **Logs**
page): level, category, message, structured values and scope values as properties, the exception and
the trace id, so a request's logs are one click away from the request. Values whose name is sensitive
(`Http.MaskedFields`, e.g. `password`) are masked in the properties and in the message.

Which levels are sent is set per app in the dashboard, not in `appsettings.json`: by default
`Information` and above, and `Warning` and above for `Microsoft.*` and `System.*`. The console keeps
its own `Logging:LogLevel` filters. Change the rules on the app's **Settings** page (category prefix →
minimum level, or `None` to send nothing): the SDK reads them when it starts and again every 60
seconds, so a change applies without a restart. If the platform cannot be reached it keeps the last
rules it read. The SDK's own entries (`Metriquee.*`) are never sent. Turn sending off with
`opts.Logs.IsEnabled = false`.

## Manual capture, user and tags (`IMetriquee`)

Inject `IMetriquee` wherever you need it:

```csharp
app.MapPost("/orders", async (OrderRequest req, IMetriquee metriquee, ClaimsPrincipal user) =>
{
    // Sent with this request's HTTP event and with any of its exceptions.
    metriquee.SetUser(new MetriqueeUser(user.FindFirstValue("sub"), user.FindFirstValue("email")));
    metriquee.SetTag("tenant", req.Tenant);

    try
    {
        await payments.ChargeAsync(req);
    }
    catch (PaymentDeclinedException ex)
    {
        // A handled exception: shown on the Exceptions page, marked "handled".
        metriquee.CaptureException(ex, new Dictionary<string, string> { ["provider"] = "stripe" });
        return Results.UnprocessableEntity();
    }

    return Results.Ok();
});
```

- `SetUser` and `SetTag` apply to the current request only; outside a request they do nothing.
- `CaptureException` also works outside a request (background jobs); an exception captured and then rethrown is sent once.
- Limits: 50 tags per event, keys up to 64 characters, values up to 200 (longer values are cut).

`BeforeSend` sees every HTTP and exception event before it is queued; change it, or return `false` to drop it:

```csharp
builder.Services.AddMetriquee(opts =>
{
    opts.BeforeSend = evt =>
    {
        if (evt.Path?.StartsWith("/internal") == true) return false;
        evt.Headers?.Remove("X-Customer-Id");
        return true;
    };
    // Send a quarter of the requests; 5xx responses and requests with an exception are always sent.
    // The dashboard counts each sent request as 1 / 0.25 = 4, so totals and rates stay right.
    opts.Http.SampleRate = 0.25;
});
```

## Distributed tracing (OpenTelemetry)

`AddMetriquee` sets up the official [OpenTelemetry .NET](https://opentelemetry.io/docs/languages/dotnet/) SDK:
a span for each incoming request and each outgoing `HttpClient` call, propagated with the W3C `traceparent`
header, exported over OTLP to the same ingest endpoint and key. The trace page shows the spans as a
waterfall next to the trace's requests and exceptions, which carry the same trace id.

Add spans of your own with an `ActivitySource` and name it in `Tracing.Sources`:

```csharp
static readonly ActivitySource Checkout = new("Shop.Checkout");

builder.Services.AddMetriquee(opts =>
{
    opts.Tracing.Sources.Add("Shop.Checkout");   // wildcards work: "Shop.*"
    opts.Tracing.SampleRate = 0.2;               // record 1 in 5 new traces
});

using (var span = Checkout.StartActivity("charge card"))
{
    span?.SetTag("payment.provider", "stripe");
    await payments.ChargeAsync(order);
}
```

- A request that arrives with a `traceparent` follows the caller's sampling decision, so traces are never cut in half.
- Requests on `Http.ExcludedPaths` and the SDK's own calls to Metriquee are not traced.
- An app that already configures OpenTelemetry keeps its exporters and instrumentation; Metriquee adds its own
  OTLP exporter to the same tracer provider. A sampler the app sets after `AddMetriquee` replaces Metriquee's.
- Other languages can send spans with their own official OpenTelemetry SDK to `<ingest URL>/v1/traces`
  with `X-Api-Key: <ingest key>` (OTLP/HTTP, protobuf or JSON).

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
| `ConnectionString` | `""` | Combined `scheme://<apiKey>@host[:port][/path]`: endpoint and key. Telemetry is sent only when it is set |

**Console** — `opts.Console`

| Property | Default | Description |
|----------|---------|-------------|
| `Enabled` | `true` | Format console logs with the Metriquee formatter |
| `ReplaceDefaultLogger` | `true` | Remove the host's default providers (console, debug, event source, event log) so this console is the only output; `false` keeps them and only changes the console format. Read from the `AddMetriquee` lambda |
| `Theme` | `Dark` | `Dark`, `Light` or `None` (no colours; also when `NO_COLOR` is set) |
| `TimestampFormat` | `HH:mm:ss` | Time at the start of each line |
| `ShowTraceId` | `true` | Append the current trace id to lines logged inside a request |

**Logs** — `opts.Logs`

| Property | Default | Description |
|----------|---------|-------------|
| `IsEnabled` | `true` | Send the app's `ILogger` entries to the platform (levels are set per app in the dashboard) |

**Tracing** — `opts.Tracing`

| Property | Default | Description |
|----------|---------|-------------|
| `IsEnabled` | `true` | Set up OpenTelemetry tracing. Read from the `AddMetriquee` lambda |
| `SampleRate` | `1` | Share of new traces recorded (0 to 1); an incoming `traceparent` decides for its trace |
| `Sources` | empty | Your `ActivitySource` names to record (`"Shop.*"` works). Read from the `AddMetriquee` lambda |
| `HttpClientSpans` | `true` | Spans for outgoing `HttpClient` calls. Read from the `AddMetriquee` lambda |
| `ServiceName` | entry assembly name | OpenTelemetry `service.name`; `Resource.Release`, `Environment` and `Host` become `service.version`, `deployment.environment.name` and `host.name` |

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
    "Sender":     { "ConnectionString": "https://mq_live_abc123@metriquee.example.com/ingest" },
    "Console":    { "Theme": "Dark", "ShowTraceId": true },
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

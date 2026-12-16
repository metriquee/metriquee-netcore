# Metriquee.NetCore

**.NET 10 · ASP.NET Core · Apache-2.0**

The ASP.NET Core SDK for [Metriquee](https://github.com/metriquee/metriquee-self-hosted), the self-hosted
telemetry platform. Two lines in `Program.cs` give you:

- **Coloured console logs** for your app's own `ILogger` output, with one line per HTTP request.
- **Telemetry in your Metriquee dashboard**: HTTP requests (with the route template, `/orders/{id}`),
  exceptions, your logs, runtime metrics, health checks and OpenTelemetry traces.

Sensitive values (passwords, tokens, card numbers, `Authorization` headers…) are masked inside your app,
before anything is written or sent.

## Contents

- [Quick start](#quick-start)
- [How it works: two flows](#how-it-works-two-flows)
- [Console logs](#console-logs)
- [Logs on the platform and their levels](#logs-on-the-platform-and-their-levels)
- [Manual capture, user and tags (`IMetriquee`)](#manual-capture-user-and-tags-imetriquee)
- [Distributed tracing (OpenTelemetry)](#distributed-tracing-opentelemetry)
- [Custom health checks](#custom-health-checks)
- [Settings](#settings)
- [When the platform cannot be reached](#when-the-platform-cannot-be-reached)
- [Privacy and limits](#privacy-and-limits)
- [Troubleshooting](#troubleshooting)

## Quick start

**1. Install** (the package targets `net10.0`):

```bash
dotnet add package Metriquee.NetCore
```

**2. Register and add the middleware:**

```csharp
using Metriquee.NetCore.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMetriquee(opts =>
{
    opts.Sender.ConnectionString = builder.Configuration["Metriquee:Sender:ConnectionString"] ?? "";
});

var app = builder.Build();

app.UseExceptionHandler("/error"); // if you have one: before UseMetriquee
app.UseMetriquee();                // early, before auth, routing and your endpoints

app.MapGet("/", () => "Hello");
app.Run();
```

**3. Set the connection string.** In the dashboard, **Register app** shows it once:
`https://<ingest key>@metriquee.example.com/ingest`. Keep it out of source control: an environment
variable, user secrets or your secret store.

```bash
# environment variable (double underscore = section separator)
export Metriquee__Sender__ConnectionString="https://mq_live_abc123@metriquee.example.com/ingest"
```

Run the app: the console shows coloured lines at once, and the app's **Overview** page in the dashboard
fills within a few seconds. Without a connection string the console logs still work and nothing leaves
the app.

`UseMetriquee` goes after `UseExceptionHandler` / `UseDeveloperExceptionPage` and before everything
else, so it sees every request and every unhandled exception before a handler turns it into a response.

## How it works: two flows

```
                ┌─────────────────────────── your app ───────────────────────────┐
 HTTP request → │ UseMetriquee ─ request, exception ─┐                           │
                │ IMetriquee   ─ handled exception ──┤                           │
                │ metrics, health (background) ──────┼─► queue ─► sender ────────┼─► Metriquee ingest
                │ OpenTelemetry spans ───────────────┼──────────► OTLP exporter ─┼─► (/ingest, /ingest/v1/traces)
                │                                    │                           │
                │ ILogger entries ───────────────────┴─► platform (level rules) ─┤
                │                 └──────────────────────► coloured console ─────┼─► stdout
                └────────────────────────────────────────────────────────────────┘
```

1. **Telemetry to the platform.** HTTP requests, exceptions, metrics, health, traces and your `ILogger`
   entries go to Metriquee in gzip-compressed batches, **only when `Sender.ConnectionString` is set**.
   Nothing else turns it on and there is no separate "sink" to choose.
2. **Console.** Every `ILogger` entry of the app goes to a coloured, one-line-per-entry console
   (`MetriqueeConsoleFormatter`), with or without a connection string. By default it replaces the host's
   own console, debug and event log providers, so you do not get each line twice.

The two flows filter independently: the console uses the standard `Logging:LogLevel` settings, the
platform uses the per-app levels set in the dashboard ([below](#logs-on-the-platform-and-their-levels)).

## Console logs

```
[12:04:31 INF] Hosting.Lifetime Now listening on: http://localhost:5000
[12:04:33 INF] Metriquee.Http HTTP GET /orders responded 200 in 12 ms (trace 4bf92f3577b34da6a3ce929d0e0e4736)
[12:04:35 WRN] Orders.Service Order 42 for ada is late (trace 1c0f…)
```

- Level colours, the message's values highlighted, exceptions laid out below the line.
- The trace id of the current request at the end of the line (`Console.ShowTraceId`).
- One `Metriquee.Http` line per request: 2xx and 3xx as Information, 4xx as Warning, 5xx as Error.
  Quieten it like any category: `"Logging": { "LogLevel": { "Metriquee.Http": "Warning" } }`.
- `Console.Theme`: `Dark` (default), `Light` or `None`. Setting the `NO_COLOR` environment variable
  also turns colours off (useful when a log collector reads stdout).
- `Console.ReplaceDefaultLogger = false` keeps the host's other providers and only changes the console
  format; `Console.Enabled = false` leaves the console exactly as the host set it up.

## Logs on the platform and their levels

With a connection string set, the app's `ILogger` entries also appear on the app's **Logs** page:
level, category, message, structured values and scope values as properties, the exception and the
trace id, so a request's logs are one click away from the request. Values whose name is sensitive
(`Http.MaskedFields`, e.g. `password`) are masked in the properties and in the message.

**Which levels are sent is set in the dashboard, per app, not in `appsettings.json`.** Open the app's
**Settings** page and edit the rules (category prefix → minimum level, `None` sends nothing). Defaults:

| Category | Minimum level sent |
|---|---|
| everything | `Information` |
| `Microsoft.*`, `System.*` | `Warning` |

The SDK reads the rules when it starts and again every 60 seconds, so a change applies without a
restart or a deploy. If the platform cannot be reached it keeps the last rules it read. The SDK's own
entries (`Metriquee.*`, including the per-request `Metriquee.Http` line) are never sent: the request
itself is already on the Requests page. Turn log sending off with `opts.Logs.IsEnabled = false`.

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
- `CaptureException` also works outside a request (background jobs). An exception captured and then
  rethrown is sent once.
- Limits: 50 tags per event, keys up to 64 characters, values up to 200 (longer values are cut).

### Change or drop events (`BeforeSend`) and sample requests

`BeforeSend` sees every HTTP and exception event before it is queued; change it, or return `false` to
drop it. If it throws, the event is sent unchanged and a warning is logged.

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

`AddMetriquee` sets up the official [OpenTelemetry .NET](https://opentelemetry.io/docs/languages/dotnet/)
SDK: a span for each incoming request and each outgoing `HttpClient` call, propagated with the W3C
`traceparent` header, exported over OTLP to the same ingest endpoint and key. The trace page shows the
spans as a waterfall next to the trace's requests and exceptions, which carry the same trace id.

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

- A request that arrives with a `traceparent` follows the caller's sampling decision, so traces are
  never cut in half.
- Requests on `Http.ExcludedPaths` and the SDK's own calls to Metriquee are not traced.
- An app that already configures OpenTelemetry keeps its exporters and instrumentation; Metriquee adds
  its own OTLP exporter to the same tracer provider. A sampler the app sets after `AddMetriquee`
  replaces Metriquee's.
- Other languages can send spans with their own official OpenTelemetry SDK to `<ingest URL>/v1/traces`
  with `X-Api-Key: <ingest key>` (OTLP/HTTP, protobuf or JSON).

## Custom health checks

Implement `IMetriqueeChecker`; each check runs on its own interval and appears in the dashboard with its
status, last-run time and message. Checkers are resolved from a fresh DI scope per run (inject scoped
services like a `DbContext`). A throwing check is reported as `Unhealthy` without affecting the others.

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
    opts.Health.AddChecker<DatabaseHealthCheck>("database", 30);             // runs every 30 s
    opts.Health.AddChecker<RedisHealthCheck>("redis", 15, isEnabled: false); // registered but off
});
```

The console logs a check only when its status changes: one Warning when it fails, one Information when
it recovers (the exception's stack only at `Debug`). The platform gets every result. Checkers are
registered from the `AddMetriquee` lambda, not from `appsettings.json`.

## Settings

All settings live on `MetriqueeOptions`. Set them in the `AddMetriquee(opts => …)` lambda, or bind a
configuration section:

```csharp
builder.Services.AddMetriquee();
builder.Services.Configure<Metriquee.NetCore.Options.MetriqueeOptions>(
    builder.Configuration.GetSection("Metriquee"));
```

```json
{
  "Metriquee": {
    "Sender":     { "ConnectionString": "https://mq_live_abc123@metriquee.example.com/ingest" },
    "Console":    { "Theme": "Dark", "ShowTraceId": true },
    "Http":       { "ShouldCaptureRequestBody": true, "MaxBodyBytes": 32768, "ExcludedPaths": ["/health"] },
    "Tracing":    { "SampleRate": 0.5 },
    "Exceptions": { "MaxStackTraceLines": 100 },
    "Metrics":    { "IntervalSeconds": 30 },
    "Health":     { "IntervalSeconds": 60 }
  }
}
```

Settings marked **lambda only** are read when `AddMetriquee` runs, so set them in its lambda; a
configuration section does not change them.

### Sender — `opts.Sender`

| Setting | Default | What it does |
|---|---|---|
| `ConnectionString` | `""` | `scheme://<ingest key>@host[:port][/path]`: endpoint and key in one. Telemetry is sent only when it is set. A malformed value stops the app at start |

### Console — `opts.Console`

| Setting | Default | What it does |
|---|---|---|
| `Enabled` | `true` | Format console output with the Metriquee formatter |
| `ReplaceDefaultLogger` | `true` | Remove the host's default providers (console, debug, event source, event log) so this console is the only output; `false` keeps them. **Lambda only** |
| `Theme` | `Dark` | `Dark`, `Light` or `None` (no colours; also when `NO_COLOR` is set) |
| `TimestampFormat` | `HH:mm:ss` | Time at the start of each line |
| `ShowTraceId` | `true` | Append the current trace id to lines logged inside a request |

### Logs — `opts.Logs`

| Setting | Default | What it does |
|---|---|---|
| `IsEnabled` | `true` | Send the app's `ILogger` entries to the platform. Levels are set per app in the dashboard |

### HTTP — `opts.Http`

| Setting | Default | What it does |
|---|---|---|
| `IsEnabled` | `true` | Record HTTP requests |
| `SampleRate` | `1` | Share of requests sent (0 to 1). 5xx and requests with an exception are always sent; the dashboard weighs the rest by 1 / rate |
| `ShouldCaptureRequestBody` | `false` | Record request bodies (masked first) |
| `ShouldCaptureResponseBody` | `false` | Record response bodies (masked first) |
| `MaxBodyBytes` | `32768` (32 KB) | Bytes kept per body, request and response separately; the rest is cut after masking. At most 128 KB: larger values are lowered |
| `CapturedContentTypes` | `application/json`, `*+json`, `text/*`, `application/xml`, `*+xml`, `application/x-www-form-urlencoded` | Only bodies of these types are recorded; others become `[binary: <type>, <size>]`, bodies without a `Content-Type` are skipped |
| `ExcludedPaths` | empty | Path prefixes not recorded or traced (case-insensitive), e.g. `/health` |
| `SensitiveHeaders` | `Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`, `Proxy-Authorization` | Header values replaced with `***` (a header whose name matches `MaskedFields` is masked too) |
| `MaskedFields` | `password`, `passwd`, `pwd`, `secret`, `token`, `access_token`, `refresh_token`, `apikey`, `api_key`, `authorization`, `cardnumber`, `cvv`, `cvc`, `pin`, `iban`, `ssn`, `otp`, `privatekey`, `clientsecret`, `connectionstring` | Values replaced with `***` in JSON (any depth), form bodies, log properties and messages, and the query string of `Referer`. Case and separators are ignored and matching is partial (`user_password`, `accessToken`); entries of three letters or fewer must be a whole word (`userPin` matches `pin`, `shipping` does not). Use `Add` / `Remove` to change the list |

### Exceptions — `opts.Exceptions`

| Setting | Default | What it does |
|---|---|---|
| `IsEnabled` | `true` | Record unhandled exceptions |
| `IncludeStackTrace` | `true` | Include stack traces |
| `MaxStackTraceLines` | `100` | Cut stack traces after this many lines |
| `ExcludedExceptions` | empty | Exception type full names not recorded (e.g. `System.OperationCanceledException`) |

### Tracing — `opts.Tracing`

| Setting | Default | What it does |
|---|---|---|
| `IsEnabled` | `true` | Set up OpenTelemetry tracing. **Lambda only** |
| `SampleRate` | `1` | Share of new traces recorded (0 to 1); an incoming `traceparent` decides for its own trace |
| `Sources` | empty | Your `ActivitySource` names to record (`"Shop.*"` works). **Lambda only** |
| `HttpClientSpans` | `true` | Spans for outgoing `HttpClient` calls. **Lambda only** |
| `ServiceName` | entry assembly name | OpenTelemetry `service.name` |

### Resource tags — `opts.Resource`

Stamped onto every batch (and onto spans as `deployment.environment.name`, `service.version` and
`host.name`), so the dashboard can filter by environment and release. Left blank, they fill themselves.

| Setting | Default | What it does |
|---|---|---|
| `Environment` | `IHostEnvironment.EnvironmentName` (e.g. `Production`) | Deployment environment |
| `Release` | entry assembly informational version | Running app version, e.g. `1.4.2`. Set it per deploy (CI build number or git tag) for release tracking |
| `Host` | machine name | Host or instance name |

### Metrics, health and batching

| Setting | Default | What it does |
|---|---|---|
| `Metrics.IsEnabled` | `true` | Collect runtime metrics (CPU, memory, GC, thread pool, requests/s) |
| `Metrics.IntervalSeconds` | `30` | Seconds between samples |
| `Health.IsEnabled` | `true` | Publish health (your checks, or a single `self: Healthy` without checks) |
| `Health.IntervalSeconds` | `60` | Seconds between health publishes |
| `Batch.MaxBatchSize` | `100` | Events that trigger a send before the interval |
| `Batch.FlushIntervalSeconds` | `5` | Seconds between periodic sends |
| `Batch.MaxPayloadSizeMb` | `2` | Larger batches are split. At most `10` (the platform rejects larger requests): larger values are lowered |
| `Batch.CompressPayload` | `true` | Send batches gzip-compressed (the size limits apply to the uncompressed JSON) |
| `Batch.RequestTimeoutSeconds` | `10` | Timeout of one request to the ingest API; a timeout is retried |
| `Batch.MaxQueueSize` | `10000` | Events kept in memory while waiting to be sent; see the next section |

## When the platform cannot be reached

The SDK never blocks or fails a request because Metriquee is down. Events go into a bounded in-memory
queue and one background loop sends them:

| Situation | What the SDK does |
|---|---|
| Network error, timeout, HTTP 408, 429 or 5xx | Retries the batch up to 3 times with exponential backoff and jitter, honouring `Retry-After` |
| Still failing after the retries | Pauses sending for 30 seconds, doubling up to 5 minutes while it keeps failing, and keeps the unsent batch. Logs one Warning per pause: `Metriquee ingest unreachable; pausing sends …` |
| Platform back | Sends the kept batches in order and logs `Metriquee ingest reachable again; sending resumed` |
| Queue full (`Batch.MaxQueueSize`) | Drops the oldest events. The number dropped is sent with the next batch and shown on the app's **Overview** |
| HTTP 401 (key rejected) | Logs one Error (`… rejected the ingest key (401). Check Sender.ConnectionString …`) and drops batches until the key is fixed; not retried |
| HTTP 400 or 413 | Logs a Warning and drops that batch; not retried |
| App shutdown | Flushes the queue once |
| Log-level rules cannot be read | Keeps the last rules it read (the defaults until the first successful read) |

Nothing is written to disk, so events still queued when the process is killed are lost.

## Privacy and limits

- Sensitive headers and masked fields become `***` before anything is recorded, in bodies, headers,
  the `Referer` query string and log properties and messages.
- Bodies are recorded only when enabled. The whole body is masked first and only then cut to
  `MaxBodyBytes`. A body larger than 1 MB, or a declared JSON body that does not parse (so it cannot be
  masked), is not sent: a short `[body omitted: …]` note is recorded instead.
- Request bodies are never read past 1 MB (a larger declared `Content-Length` is not read at all), and
  the application still receives the full body. For `multipart/form-data` only part names, file names,
  content types and sizes are recorded; field values are masked and file contents are skipped.
- Every HTTP event carries the real request and response size and, for recorded bodies, a status:
  `full`, `truncated`, `binary`, `too_large` or `unmaskable`. The dashboard shows it next to the body.
- HTTP events, exceptions, logs and spans share the W3C trace id of `Activity.Current`
  (`HttpContext.TraceIdentifier` as a fallback), so they link to each other in the dashboard.

## Troubleshooting

**Nothing arrives in the dashboard.**
1. Is the connection string set where the app reads it? Without one the SDK only writes to the console.
2. Look for `Metriquee` lines in the app's console: `unreachable` means the app cannot reach the ingest
   URL, `rejected the ingest key (401)` means the key is wrong or was deleted in the dashboard.
3. From the app's machine or container: `curl -i https://metriquee.example.com/ingest/health/ready`
   should answer `200`. Inside Docker, `localhost` is the container itself: use the host's address or
   the service name on the shared network.
4. Data is processed asynchronously; give it a few seconds, and check **System status** in the dashboard.

**The app stops at start with `Sender.ConnectionString is invalid`.** The value must look like
`https://<ingest key>@host/ingest`. Copy it again from the dashboard; a key with special characters
must stay exactly as shown.

**Every console line appears twice, or in two formats.** Another console provider is still registered:
another logging library, or `Console.ReplaceDefaultLogger = false`. Keep the default (`true`) or remove
the other provider.

**Console output is full of `[32m`-style codes.** The output is not a terminal (a file or a log
collector). Set `NO_COLOR=1` or `opts.Console.Theme = ConsoleTheme.None`.

**Some logs are missing on the Logs page.** Their level is below the app's rules on the **Settings**
page, or they are `Metriquee.*` entries (never sent). Rules apply within 60 seconds.
`Logging:LogLevel` in `appsettings.json` filters only the console, not what is sent.

**My own spans do not show up.** Add the `ActivitySource` name to `Tracing.Sources` in the
`AddMetriquee` lambda (not in `appsettings.json`), and check `Tracing.SampleRate`.

**A request is missing.** Its path is in `Http.ExcludedPaths`, `Http.SampleRate` is below 1, or
`BeforeSend` returned `false` for it.

**A body shows `[body omitted: …]` or `[binary: …]`.** It was larger than 1 MB, was declared JSON but did
not parse, or its content type is not in `Http.CapturedContentTypes`.

## License

[Apache-2.0](LICENSE). Contributions: [CONTRIBUTING.md](CONTRIBUTING.md). Security issues:
[SECURITY.md](SECURITY.md).

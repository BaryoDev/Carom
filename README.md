# Carom 🎱

**A lean, fast, and safe resilience library for .NET**

[![NuGet](https://img.shields.io/nuget/v/Carom.svg)](https://www.nuget.org/packages/Carom/)
[![License](https://img.shields.io/badge/license-MPL--2.0-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-netstandard2.0%20%7C%20net8.0%20%7C%20net10.0-512BD4)](https://dotnet.microsoft.com/)

Carom is a zero-dependency resilience library that enforces best practices by default. Named after the billiards shot where the ball bounces before reaching its target, Carom helps your code gracefully handle failures.

Runs on .NET 10 and .NET 8. The core packages target `netstandard2.0`, so .NET Framework and older .NET are supported too; the ASP.NET Core, EF Core and OpenTelemetry packages target `net8.0;net10.0`. Tests run on both runtimes in CI.

## 🎯 Why Carom?

- **Zero Dependencies** (core packages)
- **Zero Allocations** (0 bytes on the successful hot path, test-enforced)
- **Safe by Default** (mandatory decorrelated jitter)
- **Tiny Footprint** (27.5KB core, 59.5KB extensions)
- **Fully Composable** (all patterns work together)

## 📦 Packages

Sizes are the Release-built assemblies. Tests fail if the core grows past 28KB or the extensions past 60KB.

| Package | Size | Purpose |
|---------|------|---------|
| **Carom** | 27.5KB | Core retry + timeout |
| **Carom.Extensions** | 59.5KB | Circuit Breaker, Fallback, Bulkhead, Rate Limiting |
| **Carom.Http** | 27KB | HTTP integration (retry, Retry-After, safe resends, breaker per host) |
| **Carom.DependencyInjection** | 21.5KB | Named resilience pipelines for `IServiceCollection` |
| **Carom.AspNetCore** | 8.5KB | ASP.NET Core health checks |
| **Carom.EntityFramework** | 9.5KB | EF Core retry |
| **Carom.Telemetry.OpenTelemetry** | 9.5KB | OpenTelemetry metrics for retries, circuit opens and rejections, after one `CaromTelemetry.Subscribe()` call |

## 🚀 Quick Start

### Installation

```bash
dotnet add package Carom
dotnet add package Carom.Extensions
```

### Basic Usage

<!-- sample: basic-usage -->
```csharp
using Carom;
using Retry = Carom.Carom;

// Simple retry with exponential backoff
var result = await Retry.ShotAsync(() => api.CallAsync(), retries: 3);

// With timeout
var bounce = Bounce.Times(5).WithTimeout(TimeSpan.FromSeconds(30));
var data = await Retry.ShotAsync(() => apiClient.FetchAsync(), bounce);
```

The class `Carom` shares its name with the namespace, so with `using Carom;` at the top of a
file a bare `Carom.ShotAsync` does not resolve. The alias above fixes that, and
`global::Carom.Carom.ShotAsync` works too. The class keeps its name.

### Per-try timeout and Retry-After

`WithTimeout` bounds the whole call. To bound each try as well, use `CaromAttemptTimeoutExtensions`
from `Carom.Extensions`: a try that runs out is cancelled and fails with a
`TimeoutRejectedException`, which is retried like any other failure. The overall timeout and
cancellation still end the call. It needs a `Func<CancellationToken, Task>` action. An action
that ignores its token keeps running after its try times out, so the next try can overlap it;
pass the token on to whatever the action calls.

<!-- sample: attempt-timeout -->
```csharp
using Carom.Extensions;

// Each try gets 2 seconds, the whole call gets 10
var bounce = Bounce.Times(3).WithTimeout(TimeSpan.FromSeconds(10));

var data = await CaromAttemptTimeoutExtensions.ShotAsync(
    ct => apiClient.FetchAsync(ct), bounce, attemptTimeout: TimeSpan.FromSeconds(2));
```

`WithDelayHint` lets the failure name the wait before the next retry, such as a server's
`Retry-After`. The hint replaces the computed jitter for that retry, is clamped to
`MaxDelay`, and is still cut short by the overall timeout and by cancellation. Return null
to keep the computed backoff. The hint applies to retries after an exception only, not to
`WhenResult` retries.

<!-- sample: delay-hint -->
```csharp
// Wait the Retry-After the server sent, up to MaxDelay
var bounce = Bounce.Times(3)
    .WithMaxDelay(TimeSpan.FromSeconds(60))
    .WithDelayHint(ex => ex is RateLimitedException limited ? limited.RetryAfter : null);

var data = await Retry.ShotAsync(() => apiClient.FetchAsync(), bounce);
```

These samples are compiled by `tests/Carom.ReadmeSamples.Tests`, which also fails when the
README text drifts from the compiled copy.

### Circuit Breaker

```csharp
using Carom.Extensions;

var cushion = Cushion.ForService("payment-api")
    .OpenAfter(failures: 5, trackingLast: 10)
    .WithinLast(TimeSpan.FromMinutes(1))
    .When(ex => ex is HttpRequestException)
    .HalfOpenAfter(TimeSpan.FromSeconds(30));

var bounce = Bounce.Times(2).WithTimeout(TimeSpan.FromSeconds(5));

var payment = await CaromCushionExtensions.ShotAsync(
    ct => paymentApi.Charge(ct),
    cushion,
    bounce);
```

The `ct` reaches the call, so the Bounce timeout stops it instead of leaving it running.
`cushion.ExecuteAsync` and `Execute` guard a call with no retry, `Cushion.Reset(key)` closes a
breaker, `Cushion.MaxBreakers` sizes the store, and `WithClock` drives half-open in tests.
See [docs/circuit-breaker.md](docs/circuit-breaker.md).

The circuit opens as soon as 5 failures are recorded. `trackingLast` bounds how far back
failures are counted, and `WithinLast` expires them by age, so an old incident cannot
combine with a fresh failure to trip the breaker. `When` decides which exceptions count
as the dependency's fault: without it, a bug in your own calling code would open the
circuit on a healthy service. The default counts everything except cancellation, but a
`Bounce.WithTimeout` timeout (`TimeoutRejectedException`) counts as a failure, so a hanging
dependency opens the breaker. Retries run inside the breaker, so one logical call
records one outcome no matter how many attempts it took.

### HTTP handler

`CaromHttpHandler` retries 502, 503, 504, 408, 429 and `HttpRequestException`. Options:

```csharp
var handler = new CaromHttpHandler(Bounce.Times(3).WithMaxDelay(TimeSpan.FromSeconds(30)))
{
    // Hand back the last 503 with its body instead of throwing TransientHttpException.
    ReturnLastResponse = true,
    // One breaker per host, made once per host. Past MaxCushionHosts (default 100) a new host
    // runs without a breaker and is not remembered. A request can also run without a breaker while
    // other hosts are claiming slots or a factory is failing.
    CushionForHost = host => Cushion.ForService("http:" + host).OpenAfter(5, 10).HalfOpenAfter(TimeSpan.FromSeconds(30)),
};

// A POST is sent once unless the request is marked, or carries a non-empty Idempotency-Key header.
// An explicit AllowResend on the request wins: false stops a resend after a status or a timeout,
// even with the key or RetryNonIdempotentRequests set. It does not stop a GET from being retried,
// or a POST from being sent again after a connect failure (nothing reached the server).
request.Options.Set(CaromHttpHandler.AllowResend, true);
```

- `Retry-After` (seconds or HTTP-date) names the wait before the next try, clamped to `MaxDelay` and
  still cut by the overall timeout. It replaces any `WithDelayHint` on the Bounce you pass in.
- `ReturnLastResponse` defaults to false, so the handler still throws when the tries run out. Every
  response that is retried is disposed before the next try. The overall timeout cuts a
  `Retry-After` wait: the held response is then disposed and `TimeoutRejectedException` is thrown.
- An open breaker throws `CircuitOpenException`, which is not an `HttpRequestException`.
- On net8.0 a connect or name-resolution failure is resent even for a POST (nothing reached the
  server) when the body can be sent again: a `ByteArrayContent` (including `StringContent`), a
  `JsonContent`, or a `MultipartContent` whose parts all can. A `StreamContent` is not resent. A TLS
  failure is not retried.
  The netstandard2.0 build has no `HttpRequestError` and keeps the old rule: every
  `HttpRequestException` is retried, and a POST is sent once. The typed `AllowResend` key is
  net8.0 only (the package ships netstandard2.0 and net8.0); on netstandard2.0 set `request.Properties[CaromHttpHandler.AllowResendOptionName]`.
- A request that can be retried needs a body that can be sent again. A body that is exactly a
  `ByteArrayContent`, a `StringContent` or a `FormUrlEncodedContent` (on net8.0 also a
  `ReadOnlyMemoryContent`), or a `MultipartContent` or `MultipartFormDataContent` made only of
  those, is sent again as it is. Any other body, a subclass of those types included, is loaded into
  the content's own buffer first, up to `MaxRetryBufferBytes` (default 1 MiB, from 0 to
  `int.MaxValue`). A body with a declared length over the bound is sent once. One with no declared
  length that turns out to be over it fails the call.
- The wait for that load ends when the caller's token is cancelled or the Bounce timeout runs out,
  and the time it took comes out of the Bounce timeout. What a content does on the caller's thread
  before its first wait cannot be cut short, but its time comes out of the Bounce timeout as well.
  If the load is still running when the wait ends, the handler disposes the request content. That
  ends the read for a stream that stops when it is disposed, and any later use of the content
  throws `ObjectDisposedException` instead of sending part of a body. The handler does not send
  that content again, also when its `Dispose` threw and the read ended well later. A load that
  finished in time leaves the content as it is, and a token that is already cancelled starts no
  read.
- A content that is still loading is not loaded a second time. A second send of it waits for the
  same read, and fails if that read is given up. That holds for two threads that send one content
  at the same moment too.
- A stream that ignores `Dispose` keeps its read after the call has ended. That read runs until the
  stream ends or fails. It holds a buffer for up to `MaxRetryBufferBytes` of body plus one copy
  buffer of about 128 KiB. The bound counts the bytes of the body, not the memory that holds them:
  on .NET 8 the buffer grows by doubling, so for a body of unknown length it can be larger than
  the bytes read (measured: 1,280 KiB for 720 to 960 KiB of body under the default 1 MiB bound). A
  declared `Content-Length` within the bound is allocated whole before the first byte arrives, and
  nothing caps how many such reads can be left. Do not read such a stream again while that read
  runs, through a new content either: the two reads split the body between them, and the handler
  cannot see that.
- Known limit: one case can still send a short body. It needs all three of these: the stream
  ignores `Dispose`, the caller rewinds it into a new `StreamContent` while the old read is still
  waiting, and the upload is chunked (no `Content-Length`). The request then goes out with part of
  the body and the server can answer 200. A stream that stops when it is disposed, such as
  `FileStream` or `NetworkStream`, is not affected: the resend throws `ObjectDisposedException`.
- `Carom.Http` now depends on `Carom.Extensions` for `Cushion`.

### Fallback

```csharp
var config = await new Func<Task<AppConfig>>(() => configService.LoadAsync())
    .PocketAsync(AppConfig.Default);
```

### Bulkhead

```csharp
var dbCompartment = Compartment.ForResource("database")
    .WithMaxConcurrency(10)
    .Build();

var query = await CaromCompartmentExtensions.ShotAsync(
    () => db.QueryAsync(sql), 
    dbCompartment);
```

### Rate Limiting

```csharp
var apiThrottle = Throttle.ForService("external-api")
    .WithRate(100, TimeSpan.FromSeconds(1))
    .WithBurst(20)
    .Build();

var apiResult = await CaromThrottleExtensions.ShotAsync(
    () => apiClient.CallAsync(), 
    apiThrottle);
```

## 🎓 Patterns

| Pattern | Class | Purpose |
|---------|-------|---------|
| **Retry** | `Carom` | Exponential backoff with jitter |
| **Timeout** | `Bounce.WithTimeout()` | Operation timeout |
| **Circuit Breaker** | `Cushion` | Prevent cascade failures |
| **Fallback** | `Pocket/PocketAsync` | Graceful degradation |
| **Bulkhead** | `Compartment` | Concurrency control |
| **Rate Limiting** | `Throttle` | Token bucket algorithm |

## Documentation

- [Security Policy](docs/SECURITY.md)
- [Changelog](CHANGELOG.md)

## 🤝 Contributing

Contributions welcome! Please read [CONTRIBUTING.md](CONTRIBUTING.md) first.

## 📄 License

MPL-2.0 - see [LICENSE](LICENSE) for details.

## 🙏 Acknowledgments

Built with the [Baryo.Dev](https://github.com/BaryoDev) philosophy: zero dependencies, minimal allocations, safe by default.

---

**Made with ❤️ by Baryo.Dev**

## 📊 Performance

Speed is not the pitch. Per successful call, both Carom and Polly cost nanoseconds, invisible next to the network or database call being wrapped. What Carom offers is small, allocation-free, dependency-free resilience for hosts where the standard stack is too much: .NET Framework and netstandard2.0 services, size-constrained deployments, and libraries that should not impose a dependency graph.

The claims we do make are measured (Apple M1, .NET 8, against Polly 8.4.2) and enforced by `tests/Carom.Tests/PublishedClaimsTests.cs`:

- **Zero allocations on the successful hot path**: Carom 0 B per call. Polly v8 allocates 24 B per call, the Polly v7 API 248 B.
- **Small on disk**: Carom.dll is 27.5 KB and Carom.Extensions.dll 59.5 KB. Polly.Core.dll (net8.0) is 237 KB.
- **Zero package dependencies on every target**: Polly.Core has none on net8.0 but needs four packages on netstandard2.0 and five on .NET Framework.

Details and methodology in [docs/BENCHMARKS.md](docs/BENCHMARKS.md).

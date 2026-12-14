# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Fixed - Carom.Extensions

- `CaromAttemptTimeoutExtensions.ShotAsync` accepted an attempt timeout under 1 ms. The runtime
  drops the fraction of a millisecond, so every try was cancelled at once and the call ended in
  `TimeoutRejectedException` after the retries. It now throws `ArgumentOutOfRangeException` up
  front, the rule `Bounce.WithTimeout` and `AddTimeout` already follow.

## [2.3.0] - 2026-12-14

### Fixed - Carom

- A result predicate (`WhenResult`, `shouldRetryResult`) that throws was taken for a failed
  attempt, so `Carom.Shot` and `Carom.ShotAsync` ran an action that had already succeeded again,
  up to the retry count, before the predicate's exception reached the caller. The action now runs
  once and the predicate's exception goes to the caller as it is.
- A retry predicate (`When`, `shouldBounce`) that throws replaced the exception the action threw.
  It now counts as "do not retry", and the caller gets the action's exception. This also applies
  where the predicate is handed on to core: `CaromHttpHandler`, the `Carom.Extensions` `Shot`
  overloads and `AddRetry` in `Carom.DependencyInjection`.

### Fixed - Carom.Extensions

- `CaromCompartmentExtensions.ShotAsync` with a `Bounce` that has a timeout: a call that timed out
  while it waited in the bulkhead queue kept its queue place, took the slot when one came free and
  ran its action, after the caller had been given `TimeoutRejectedException`. The timeout now ends
  the queue wait. The queue place is given back and the action is not started.
- A bulkhead call whose token was cancelled while it was queued could still be handed the slot,
  when the release came in the same moment as the cancellation, and then ran its action. It now
  gives the slot back and throws `OperationCanceledException` without starting the action.
- `CaromMasseExtensions.ShotWithHedgingAsync`: an attempt that ended in an
  `OperationCanceledException` of its own, such as an `HttpClient` timeout, was dropped when it
  finished after the last hedge had been launched. With every attempt ending that way the caller
  got `InvalidOperationException` ("Hedging completed with no attempts"). Such an attempt now
  counts as a failed attempt wherever it finishes: one failure is thrown as it is, several come in
  an `AggregateException`. A call where one attempt failed and another was dropped used to throw
  the one failure alone, and now throws the `AggregateException` with both. A call where one
  attempt returned a result `ShouldHedge` rejects and the last attempt ended in its own
  cancellation used to return that result, and now throws the cancellation, as any other exception
  already did. A `ShouldHedge` delegate that throws `OperationCanceledException` now comes in the
  `AggregateException` too. Cancelling the caller's token still throws the cancellation, and the
  losers a winning attempt cancels are still not reported.
- `ShotWithHedgingAsync`: a `Masse.When` predicate that throws was recorded as a failed attempt.
  The successful result was dropped, the remaining hedges went out, and the caller got an
  `AggregateException` that blamed the dependency. The call now ends with the predicate's
  exception, no further attempt starts, and the attempts still running are cancelled.

### Changed - Carom

- `Bounce.WithTimeout`, `Bounce<T>.WithTimeout` and the `timeout` parameter of `Carom.ShotAsync`
  throw `ArgumentOutOfRangeException` for a timeout shorter than 1 millisecond or longer than
  `int.MaxValue` milliseconds, counted in whole milliseconds. Those values were accepted before
  and failed later. The runtime drops the fraction of a millisecond, so a timeout under 1 ms was a
  timeout of zero: it raced the action and ended about one fast call in fifteen with
  `TimeoutRejectedException` (measured, .NET 8). A timeout past the timer's limit, such as
  `TimeSpan.MaxValue`, made every `ShotAsync` call throw `ArgumentOutOfRangeException` for a
  parameter named `delay`. A timeout between `int.MaxValue` and 4,294,967,294 milliseconds (about
  25 to 49.7 days) worked on .NET 8 and is rejected too, because older runtimes do not take it.
  Zero and negative values were already rejected. The rule and the messages are the ones
  `ResiliencePipelineBuilder.AddTimeout` has had since 2.2.0.
- `Carom.dll` is 28,160 bytes in Release, up from 27,648, so the README says 27.5KB where it said
  27KB. The tested bound stays at 28KB. `Carom.Extensions.dll` is 60,928 bytes, the 59.5KB the
  README already states.

### Changed - Carom.DependencyInjection

- `ResiliencePipelineBuilder.AddFallback` throws `ArgumentNullException` for a null fallback
  function. It was accepted, and the first failing call threw `NullReferenceException`. A null
  fallback value is still valid.
- `AddCircuitBreaker(key, Cushion)`, `AddBulkhead(key, Compartment)` and `AddRateLimit(key,
  Throttle)` throw `ArgumentException` for a configuration that was never built, which is the
  default value of the struct. It was accepted, and every call through the pipeline threw
  `ArgumentNullException` for a parameter named `key`.
- `ResiliencePipeline.ExecuteAsync(Func<Task<T>>)` and `ExecuteAsync(Func<Task>)` throw
  `ArgumentNullException` for a null action, as the overloads with a token do. They threw
  `NullReferenceException` from inside the pipeline, where a retry strategy retried it.
- `AddFallback` on the asynchronous path: the fallback now answers for an
  `OperationCanceledException` that is not the caller's, such as the `TimeoutRejectedException`
  of a `Bounce` timeout in a retry added after it, or an `HttpClient` timeout. `ExecuteAsync`
  rethrew every `OperationCanceledException`, while the synchronous `Execute` and `PocketAsync`
  gave the fallback. A call whose own token is cancelled still throws the cancellation, and a
  fallback added after `AddTimeout` still lets the `TimeoutException` through, as one added
  after `AddRetry` with a `Bounce` timeout lets the `TimeoutRejectedException` through.

### Documentation - Carom.DependencyInjection

- The key argument of `AddCircuitBreaker(key, Cushion)`, `AddBulkhead(key, Compartment)` and
  `AddRateLimit(key, Throttle)` is not used: the state is kept under the key the configuration
  was built with. The XML docs said it was the key. They now say what happens.
- `AddCircuitBreaker` documents that its order with `AddTimeout` decides whether a dependency
  that hangs opens the circuit: a breaker added before the timeout counts the `TimeoutException`,
  one added after it does not.
- `AddRetry(Bounce)` documents that a `Bounce` with a timeout works for `ExecuteAsync` only and
  makes the synchronous `Execute` throw `InvalidOperationException`, as `Carom.Shot` does.
- `Execute<T>` documents that an action returning a `Task` is run as a synchronous call, so the
  strategies see only the call that returns the task.
- The README size for `Carom.DependencyInjection` is 24.5KB (25,088 bytes in Release). It said
  21.5KB, and the 2.2.0 build was already 24KB.

## [2.2.0] - 2026-12-08

### Added - Carom.Http

- `CaromHttpHandler.ReturnLastResponse` (default false): when the tries run out on a transient
  status, hand back the last response with its body instead of throwing `TransientHttpException`.
  Every response that is retried is disposed before the next try.
- `Retry-After` (delta seconds and HTTP-date) goes through `Bounce.WithDelayHint`, so it is clamped
  to `MaxDelay` and cut by the overall timeout and cancellation. A negative or unparseable value is
  no hint. It replaces any delay hint on the Bounce given to the handler.
- `CaromHttpHandler.AllowResend` (a `HttpRequestOptionsKey<bool>`, net8.0) and
  `AllowResendOptionName` (the key for `request.Properties` on netstandard2.0): a request marked
  true is safe to resend. A request with a non-empty `Idempotency-Key` header counts as marked. An
  explicit false on the request wins over the header and over `RetryNonIdempotentRequests`, for a
  resend after a status or a timeout. It does not stop an idempotent method from being retried or a
  connect-failure resend on net8.0.
  `RetryNonIdempotentRequests` is unchanged.
- `CaromHttpHandler.CushionForHost` and `MaxCushionHosts` (default 100): a `Cushion` per request
  host, made once per host. A host past the bound runs without a breaker and is not remembered.
  A response returned by `ReturnLastResponse`, or a 503 on a request sent once, counts as a failure.
- net8.0 target for `Carom.Http`. On it, `HttpRequestError.SecureConnectionError` is no longer
  retried, and a connect or name-resolution failure on a POST is resent when the body is absent, a
  `ByteArrayContent` (including `StringContent`), a `JsonContent`, or a `MultipartContent` whose
  parts all qualify. Other bodies, such as `StreamContent`, are not resent. The netstandard2.0
  build keeps the old rule.
- `TransientHttpException` passes its status to `HttpRequestException.StatusCode` on net8.0.
- A request with a relative `RequestUri` passes through the handler, with no breaker.

### Fixed - Carom.Http

- `CaromHttpHandler` waited for a request body to load into its retry buffer with no token and
  before the `Bounce` timeout started, so a slow or never-ending body held the call past the
  caller's token, `HttpClient.Timeout` and `Bounce.WithTimeout`. The wait now ends when the token
  is cancelled or the Bounce timeout runs out, and the time the body took comes out of that
  timeout. What a content does on the caller's thread before its first wait cannot be cut short,
  but its time comes out of that timeout as well. A token that is already cancelled starts no
  read.
- When that wait ends while the body is still being read, the handler disposes the request
  content. `HttpContent.LoadIntoBufferAsync` has no token to pass to the stream on netstandard2.0
  or net8.0, so disposing is what ends the read, for a stream that stops when it is disposed. Any
  later use of the content throws `ObjectDisposedException`. The handler does not send that
  content again, also when its `Dispose` threw and the read ended well later. A body that loaded
  in time is left as it is. A stream that ignores `Dispose` keeps its read until the stream ends
  or fails. That read holds a buffer for up to `MaxRetryBufferBytes` of body plus one copy buffer
  of about 128 KiB. The bound counts the bytes of the body, not the memory that holds them: on
  .NET 8 the buffer grows by doubling, so for a body of unknown length it can be larger than the
  bytes read (measured: 1,280 KiB for 720 to 960 KiB of body under the default 1 MiB bound). A
  declared `Content-Length` within the bound is allocated whole before the first byte arrives, and
  nothing caps how many such reads can be left. Do not read such a stream again while that read
  runs, through a new content either: the two reads split the body between them, and the handler
  cannot see that.
- Known limit, not fixed: one case can still send a short body. It needs all three of these: the
  stream ignores `Dispose`, the caller rewinds it into a new `StreamContent` while the old read is
  still waiting, and the upload is chunked (no `Content-Length`). The request then goes out with
  part of the body and the server can answer 200. A stream that stops when it is disposed, such as
  `FileStream` or `NetworkStream`, is not affected.
- A content whose body is still being loaded is not loaded a second time. A second send of it
  through the handler waits for the read that is under way, and fails if that read is given up.
  That holds for two threads that send one content at the same moment too.
- A body read error was reported as "exceeded MaxRetryBufferBytes". Only a body over the bound
  gets that message now. Any other failure reaches the caller as it was thrown. On netstandard2.0
  a content that throws a bare `HttpRequestException` of its own is still reported as too big,
  because that build cannot tell the two apart.
- A response that arrived after the caller's token or the `Bounce` timeout had given up on its
  attempt was not disposed when its status was not a transient one, or when the request was sent
  once with no breaker. Every such response is disposed now.

### Changed - Carom.Http

- `Carom.Http` now references `Carom.Extensions`, which it needs for `Cushion`.
- `CaromHttpHandler.MaxRetryBufferBytes` throws `ArgumentOutOfRangeException` for a value below 0
  or above `int.MaxValue`. Those values were accepted before and failed later: a value above
  `int.MaxValue` failed every request that had a body, and a negative one failed every body of
  unknown length. Zero is still valid and buffers no body.
- A request body that is exactly a `ByteArrayContent`, a `StringContent` or a
  `FormUrlEncodedContent` (on net8.0 also a `ReadOnlyMemoryContent`), or a `MultipartContent` or
  `MultipartFormDataContent` made only of those, is no longer copied into a retry buffer. Each
  attempt writes it from the caller's own content, so a retried request writes it once per attempt
  where it wrote it once in all before. A subclass of those types is buffered as before.

### Changed - Carom.DependencyInjection

- `ResiliencePipelineBuilder.AddTimeout` throws `ArgumentOutOfRangeException` for a timeout that
  is zero, negative (`Timeout.InfiniteTimeSpan` included), shorter than 1 millisecond or longer
  than `int.MaxValue` milliseconds, counted in whole milliseconds. Zero and negative values get
  the rule and the message `Bounce.WithTimeout` has. These values used to be accepted and then
  failed calls. Zero, the infinite value and the negative values between them threw
  `TimeoutException` on each call, in most cases after running the action. Other negative
  values threw `ArgumentOutOfRangeException` on each call. A positive value under 1 millisecond
  failed each synchronous call with `TimeoutException`, and some async calls. A value over the
  limit threw `ArgumentOutOfRangeException` on each synchronous call.
  Who is affected: code that passes such a value, for example `Timeout.InfiniteTimeSpan` from
  configuration to mean no timeout, now fails when the pipeline is built. Leave `AddTimeout`
  out for no timeout. A timeout between about 25 and 49.7 days worked for async calls on
  .NET 8 and is now rejected too, because the same pipeline could not serve a synchronous call.
- A pipeline with `AddTimeout` no longer waits for the action once the timeout has passed or the
  caller's token is cancelled. See the first entry under Fixed.
  Who is affected: async callers that counted on `ExecuteAsync` not returning until the action
  had finished or unwound. The action can still be running when the call throws. This reaches
  a bulkhead added before the timeout: it frees its slot when the call ends, so more actions
  than its limit can run at once (five under a limit of one, in five calls with a 50 ms timeout
  and a 500 ms action). Add the timeout first and the bulkhead after it to keep the limit.
- A pipeline with `AddTimeout` does not start the action when the caller's token is already
  cancelled. The call throws `TaskCanceledException`. A pipeline with a retry before the timeout
  already did not start it, and throws the retry's `OperationCanceledException` as before.
  Who is affected: callers that pass a cancelled token to `ExecuteAsync`. The action used to
  run, and an action that ignored the token returned its result.
- With `AddTimeout`, a call ended by the caller's token throws `TaskCanceledException`, the type
  an action that honours its token with `Task.Delay` or `HttpClient` throws. An action that
  throws another `OperationCanceledException` of its own, or a retry added before the timeout,
  can still get there first, as before.
  Who is affected: nobody who catches `OperationCanceledException` or, for such an action,
  `TaskCanceledException`. The `CancellationToken` on the exception is the caller's when the
  timeout ends the call and the pipeline's internal one when the action does.

### Fixed - Carom.DependencyInjection

- `AddTimeout` did not time out an async action that takes no token or ignores the one it gets.
  The call waited for the action however long it ran, forever for one that hangs. It now fails
  with `TimeoutException` at the timeout. The action is abandoned, not stopped, the way
  `Carom.ShotAsync` abandons one under `Bounce.WithTimeout`: it keeps running in the background
  to its own end, its side effects still happen, its result is dropped, and an exception it
  throws later is observed and discarded. A retry added before the timeout can start the next
  try while the abandoned one is still running. Cancelling the caller's token ends such a call
  in the same way. The caller is resumed on a thread pool thread, as before, so the end of the
  call needs a free pool thread to reach it.
- A fallback added with `AddFallback<int>` swallowed the failure of a void action run through
  the same pipeline (`Execute(Action)` and both void `ExecuteAsync` overloads), because void
  actions ran as `int` inside the pipeline. The caller saw a normal return and a retry added
  before the fallback never retried. A fallback now applies only to an action whose result
  type is exactly its own. The failure of a void action reaches the caller.

### Fixed - Carom.Extensions

- A `Cushion` trip predicate (`When`) that threw during the half-open probe left the breaker in
  HalfOpen, and every later call got `CircuitOpenException` until `Cushion.Reset` or eviction.
  On a closed circuit its exception replaced the caller's and no failure was recorded. A
  predicate that throws is now treated as if no predicate were set for that exception: the
  default decides (everything counts except cancellation, a `Bounce.WithTimeout` timeout
  counts), the probe always leaves HalfOpen, and the caller gets its own exception, not the
  predicate's.
- `Cushion.Execute` and `ExecuteAsync` could throw `InvalidOperationException` ("Invalid circuit
  state: Closed") when another caller's probe closed the circuit in the middle of the call. A
  call now decides once: it runs if the circuit is closed and gets `CircuitOpenException`
  otherwise.

## [2.1.0] - 2026-11-14

### Added

- `CaromAttemptTimeoutExtensions.ShotAsync` in `Carom.Extensions`: a timeout for each try. A try
  that runs out is cancelled and fails with a `TimeoutRejectedException`, which is retried. The
  overall `WithTimeout` and cancellation still win. An action that ignores its token keeps
  running after its try times out, so the next try can overlap it. It lives in the add-on package
  so the core stays under its published size bound.
- `Bounce.WithDelayHint(Func<Exception, TimeSpan?>)` (also on `Bounce<T>`; honoured by `Shot` and
  `ShotAsync`): names the delay before the next retry, such as a server's `Retry-After`. It
  replaces the computed jitter for that retry, is clamped to `MaxDelay`, and is still cut short
  by the overall timeout and cancellation. A null result keeps the computed backoff. It applies
  to retries after an exception only, not to `WhenResult` retries.
- `tests/Carom.ReadmeSamples.Tests` compiles the README samples and fails when the README text
  drifts from the compiled copy.
- `Cushion` breaker overloads that take `Func<CancellationToken, Task<T>>`, so a `Bounce.WithTimeout` cancels the guarded call.
- Public `Cushion.Execute` and `Cushion.ExecuteAsync`, `Cushion.MaxBreakers`, `Cushion.Reset(key)` and `CushionBuilder.WithClock`.
- `docs/circuit-breaker.md`, including the one-key-one-settings rule and eviction.

### Changed

- Source break in `Carom.Extensions`: `CaromCushionExtensions.ShotAsync` gained overloads that
  take `Func<CancellationToken, Task<T>>`. A method group that has both an `M()` and an
  `M(CancellationToken)` overload, passed as the action, is now ambiguous and no longer
  compiles, as it already was for `Carom.ShotAsync`. Pass a lambda (`() => M()` or
  `ct => M(ct)`) or cast the method group. Lambdas, existing binaries and every other call
  shape are unaffected.
- The default `Cushion` failure predicate now counts `TimeoutRejectedException` as a failure.
  It derives from `OperationCanceledException`, which the default ignored, so a hanging
  dependency behind `Bounce.WithTimeout` never opened the breaker. Breakers with the default
  predicate that never opened on Bounce timeouts now will. Other cancellation is still ignored.

### Fixed

- The README Basic Usage sample (`using Carom;` then `Carom.ShotAsync`) did not compile from a
  file with the using at the top, because the namespace `Carom` hides the class. The sample
  now uses a `using Retry = Carom.Carom;` alias. The class is not renamed.
- `CaromHttpHandler` sent POST and PATCH, and requests with a declared body over
  `MaxRetryBufferBytes`, straight to the inner handler, so `Bounce.WithTimeout` was silently
  dropped for them. They still skip retries, but the timeout now applies.
- The `Carom.DependencyInjection` retry strategy retried `CircuitOpenException` with backoff
  when it wrapped a circuit breaker. It now fails fast, like the Extensions path.
- `JitterStrategy.CalculateDelay` returned NaN for a zero base delay with more than 1023
  retries and jitter off, which threw `ArgumentException` from inside the catch block. The
  exponent is now capped.
- The publish workflow only runs from `master`.
- `LICENSE` now holds the canonical MPL-2.0 text, so GitHub detects the licence.

## [2.0.1] - 2026-09-29

Five defects found in a second audit, each reproduced against 2.0.0 before it was
fixed. The new tests fail on the 2.0.0 source and pass here. No public API changes.

### Fixed - Carom.Http

- `CaromHttpHandler` copied `Retries`, `BaseDelay` and `DisableJitter` out of its
  `Bounce` and dropped the rest. `WithTimeout`, `WithMaxDelay` and `When` were
  silently ignored: a 200 ms timeout against a 2 s server returned 200 OK after
  2 s, and a 10 ms max delay on a 2 s base delay waited 4 s. The handler now
  passes the whole `Bounce`, and the timeout cancels the send itself. With no
  `When` predicate the transient-error classifier still applies

### Fixed - Carom.Extensions

- A caller that cancelled while queued for a bulkhead slot got
  `CompartmentFullException` and raised `OnBulkheadRejected`, so telemetry
  counted a rejection that never happened. It now gets
  `OperationCanceledException`, and its queue place is freed

### Fixed - Carom.DependencyInjection

- The retry strategy handed the action the caller's token, not the attempt token,
  so a `Bounce` timeout ended the call but left the action running with a token
  that never fired
- The timeout strategy reported any `OperationCanceledException` as a
  `TimeoutException`, including one the action raised for its own reasons, such as
  an inner HttpClient timeout. Only its own deadline becomes a `TimeoutException` now

### Fixed - Carom.EntityFramework

- `SaveChangesWithRetryAsync(Bounce)` handed `SaveChangesAsync` the caller's token, so
  a `Bounce` timeout threw `TimeoutRejectedException` while the save kept running, and
  could still commit after the caller was told it timed out. The save now gets the
  attempt token and is cancelled with it

### Docs

- README package sizes were stale (the core said 21.5 KB, it is 25.5 KB), the
  Carom.DependencyInjection row was missing, and the OpenTelemetry row still said
  Carom does not emit on its own. The size tests allowed 40 KB and 100 KB, so they
  could not catch the drift. They now fail past 28 KB core and 60 KB extensions

## [2.0.0] - 2026-09-03

An adversarial audit of the retry, timeout, circuit breaker and bulkhead paths
found twelve defects. Fixing them turned up four more: two from writing tests for
three packages that had none, and two from the fixes themselves. All sixteen are
closed here.

Every one was reproduced against the built assemblies and run head to head
against Polly v8, the Polly v7 API and System.Threading.RateLimiting. The
published suite was green throughout, so each sat in a blind spot the tests did
not reach.

The release also makes the OpenTelemetry package emit for the first time and
makes Carom.DependencyInjection publishable, neither of which was an audit
finding.

### Breaking - Carom

- A negative `WithDelay` now throws `ArgumentOutOfRangeException` at
  configuration time. It used to reach `Thread.Sleep`/`Task.Delay` from inside
  the catch block, so the timer's exception replaced the caller's real one and
  no retry happened at all
- A non-positive `WithTimeout` now throws `ArgumentOutOfRangeException`.
  `TimeSpan.Zero` used to race the operation and was enforced 22 times in 200
  identical runs
- `OperationCanceledException` is never retried, and a `shouldBounce` predicate
  can only narrow what gets retried, never widen it to include cancellation.
  A cancelled operation used to be retried four times through every extension
  entry point, because they all supply a predicate that returned true for it
- `TimeoutRejectedException` is exempt from that rule and stays retryable, so an
  outer retry around an inner timeout still works. A Shot's own timeout still
  ends that call rather than feeding its own loop
- Passing a `Bounce` that carries a `Timeout` to a synchronous `Shot` overload
  now throws `InvalidOperationException` naming the fix, instead of silently
  dropping the timeout. The sync path has no cancellation mechanism and never
  applied it. Rejecting a nonsense timeout at configuration time while quietly
  ignoring a valid one was the inconsistency; enforcing it on the sync path was
  considered and rejected, because that means running the work on a task and
  waiting on it, the exact pattern that stopped firing under load in the DI
  package (#36)

### Breaking - Carom.Extensions

- `CushionBuilder.OpenAfter(int failures, int within)` is now
  `OpenAfter(int failures, int trackingLast)`. The old name read as a duration
  and was a call count
- The circuit opens as soon as `failures` failures are recorded. It used to
  require the window to be full first, so `OpenAfter(3, within: 5)` needed five
  failures, not three, and a hard-down low-traffic dependency kept being called
- Failures older than the sampling duration stop counting, one minute by
  default. The window had no time dimension at all, so failures from a resolved
  incident sat in the buffer until enough traffic flushed them
- Retries now run inside the breaker, so one logical call records one outcome.
  Retry used to wrap the breaker, so a single call with the default retry count
  wrote four entries and could open a circuit sized for five separate failures
- `CushionStore` rejects a registration that disagrees with the entry already
  holding the key on `FailureThreshold`, `SamplingWindow`, `HalfOpenDelay` or
  `SamplingDuration`. It used to compare `SamplingWindow` alone, so a lenient
  call site silently repurposed a circuit a strict one had registered

### Fixed - Carom

- A hook subscriber that throws no longer breaks the path it observes. Raises
  happen inside catch blocks, so an unguarded subscriber replaced the caller's
  exception and skipped the retry entirely: a throwing `OnRetry` turned four
  attempts into one and surfaced the subscriber's exception instead of the real
  failure. That is the same shape as the negative-delay defect fixed elsewhere in
  this release, so the guard lives in one place, `CaromHooks.Invoke`, rather than
  at each of the twelve raise sites

### Removed - packaging

- `publish.sh` is deleted. It updated `<Version>` in two of the seven project
  files, used `PackageVersion` where the workflow uses `Version`, and its
  `sed -i ''` only runs on macOS, so running it produced five packages at stale
  versions. The publish workflow is the one path

### Added - Carom

- `CaromHooks` gives the library four signals a consumer can subscribe to: retry,
  circuit opened, bulkhead rejected, rate limit rejected. Each carries a
  `readonly struct` payload so a later field is additive and nothing boxes. The
  delegate is read into a local and null-checked before anything is computed, so
  an unsubscribed hot path costs nothing: gated at 0 bytes over 10,000 retrying
  calls, alongside the existing 0 bytes over 10,000 successful ones

- `Bounce.WithMaxDelay(TimeSpan)` and the same on `Bounce<T>` make the retry
  delay ceiling configurable. It was a hardcoded 30 seconds in `JitterStrategy`,
  documented nowhere, so a longer backoff was impossible and a latency-sensitive
  path could not lower it. The default is unchanged at 30 seconds, including for
  `default(Bounce)`. A non-positive maximum is rejected; a base delay above the
  maximum is clamped rather than rejected, because cross-field rejection in a
  fluent immutable builder depends on the order the methods are called (#35)
- `ShotAsync` overloads taking `Func<CancellationToken, Task<T>>` and
  `Func<CancellationToken, Task>`. Without them a timeout could stop the caller
  waiting but never stop the work, and no caller could fix that from outside.
  The existing overloads still work and their XML docs now say they abandon the
  operation on timeout

### Added - Carom.Extensions

- `CushionBuilder.When(Func<Exception, bool>)` decides which exceptions count as
  the dependency's fault. Without it every exception counted, so a bug in the
  calling code opened the circuit on a healthy service
- `CushionBuilder.WithinLast(TimeSpan)` sets the sampling duration

### Added - Carom.Telemetry.OpenTelemetry

- `CaromTelemetry.Subscribe()` and `Unsubscribe()` wire the meters to those
  hooks. Until now the package emitted nothing at all: `CaromTelemetry` appeared
  exactly once in the source tree, its own declaration, while its instruments sat
  unreferenced (#39). Subscribing twice records once. Instrument and meter names
  are unchanged.
- The core keeps zero package dependencies. The seam lives in `Carom` and the
  telemetry package subscribes to it, rather than the core calling the package,
  because the dependency only points one way. `DiagnosticSource` would have been
  the conventional answer and is a NuGet reference, which the core does not take

### Added - packaging

- All seven packages ship a NuGet icon. Every one showed the grey placeholder in
  the gallery before (#37). The mark is a rendered nine ball: an ivory sphere,
  a gold stripe with elliptical edges so it reads tilted rather than flat, and
  the 9 drawn as geometry rather than text, because nothing embeds a font in a
  shipped SVG. `assets/logo.svg` is the source, `assets/logo.png` the 128px
  render that packs. It is a documented exception to the flat house style, like
  the Mapsicle and Verdict marks, and was checked at the size that decides a
  package icon: at 32px the silhouette held on a dark listing but disappeared on
  a white one until a rim was added. The mark exists in three cuts because detail
  that helps at 128 hurts at 16: `logo.svg` carries the shading and highlight and
  is what packs, `logo-flat.svg` drops both for 32 to 64, and `logo-micro.svg`
  squares the band and enlarges the numeral for 16 to 24. Verified by packing the
  core and inspecting the nupkg: the icon element is present, the PNG is 128x128,
  and the dependency group is still empty so the zero-dependency gate is
  unaffected

### Changed - Carom.Telemetry.OpenTelemetry

- The package description promised "automatic metrics, traces, and activity
  tracking for all Carom resilience patterns". Nothing is automatic:
  `CaromTelemetry` appears exactly once in the whole source tree, its own
  declaration, and no core, extension, HTTP, DI, ASP.NET Core or EF path ever
  calls its Record methods or `StartActivity`. The instruments work when called,
  which is now tested. The description and the README row say what the package
  actually does instead. Wiring the hooks into the core paths is filed
  separately; it needs a seam that does not make the core depend on the
  telemetry package, which is a larger design job than this release

### Changed - docs

- The README's performance claims (175,000x startup, 15x hot path, 4.8x async)
  and the separate, contradictory set in `docs/BENCHMARKS.md` (3,750x, 2x, 2x)
  are removed rather than corrected. Neither was gated and measurement supported
  neither. What remains is what a test defends: zero allocations on the
  successful hot path, the measured assembly sizes, and per-target dependency
  counts
- `tests/Carom.Tests/PublishedClaimsTests.cs` gates those claims, so a published
  number cannot go stale unnoticed again

### Fixed - Carom.DependencyInjection

- The timeout strategy stopped firing under thread pool pressure. A 50 ms
  timeout over a 200 ms operation would throw nothing and return the result
  after the full 200 ms. Reproduced ten times against an unmodified checkout by
  running two full suites concurrently, and zero times in nine single-suite runs
  of the same commit. The strategy now takes a monotonic timestamp before the
  work starts and throws `TimeoutException` on any completing path that overran
  the budget, whichever way the wait behaved. `ExecuteAsync` had the same hole
  for an action that ignores its cancellation token and got the same backstop.
  The underlying mechanism was never identified, so this guarantees the
  observable contract rather than explaining the cause, and the code says so.
  It does not stop the abandoned work, only guarantees the caller is told

### Fixed - Carom.EntityFramework

- `TimeoutRejectedException` is now retried. The transient classifier decided
  what to retry by lowercasing the message and looking for "timeout", but
  Carom's own timeout reads "Operation timed out after Nms", which does not
  contain that substring. So the one exception this release explicitly keeps
  retryable was classified permanent by Carom's own EF package and never
  retried. It is now matched by type before the message fallback, which is
  otherwise unchanged so nothing that used to retry stopped.
  `DbUpdateConcurrencyException` is deliberately not transient: replaying the
  same stale original values hits the same conflict and can mask a lost update.
  Only the parameter overload was affected; the Bounce overload never consulted
  this classifier and was already correct

### Fixed - Carom.Extensions

- `CompartmentStore` validates a conflicting registration on the lost-`GetOrAdd`
  race as well as the sequential path. Under a concurrent first touch, 16 of 50
  conflicting registrations were accepted silently, so a bulkhead sized for one
  could run at fifty. This is the bug `ThrottleStore` had already fixed
- All three stores now share one conflict rule in `StoreConflictHelper` and call
  it on both registration paths. The rule existed in three copies and was
  enforced fully in one

### Fixed - packaging

- `publish.yml` packed six projects by name and omitted
  `Carom.DependencyInjection`, so it was built, tested and never shipped while CI
  asserted a seven-package set. It packs the solution now and repeats CI's
  package-set assertion on the path that actually publishes (#33)

### Fixed - review follow-ups

- The `Bounce` overloads on the Cushion, Compartment and Throttle extensions
  unpacked selected fields by hand, so `MaxDelay` and the synchronous timeout
  guard, both added in this release, never reached core through them. Measured:
  a 50 ms `WithMaxDelay` took 5,615 ms through the extension against 170 ms
  through core, and a `Bounce` carrying a timeout threw on core but was accepted
  silently on all three extension paths. They now pass the whole `Bounce`
  through, so a future field cannot drift the same way. This was the defect
  class the release exists to fix, reintroduced by the release itself
- `Carom.DependencyInjection`'s timeout reported `TaskCanceledException` instead
  of `TimeoutException` when a saturated pool cancelled the queued task before
  the action started. Found only once the pressure test was made to wait for
  actual pressure rather than merely queueing blockers
- `WithinLast(TimeSpan.MaxValue)` could overflow the conversion to timestamp
  units and yield a negative duration on pre-.NET 9 runtimes, so fresh failures
  were discarded and the circuit never opened. The conversion now saturates
- The extensions size gate passed silently when it could not find the assembly,
  and `docs/BENCHMARKS.md` stated the measured sizes as though the test asserted
  them exactly rather than as upper bounds

### Fixed - tests

- Nine tests asserted on wall-clock timing and failed intermittently under load.
  Where a clock could drive the behaviour it now does, using the injectable
  `Func<long>` seam; where the behaviour is genuinely concurrent, the timing
  assertions were replaced with load-independent invariants such as peak
  concurrency never exceeding the limit and every permit being returned.
  `RateLimiter_EnforcesApiQuota` was not merely flaky but wrong: it asserted at
  least one request was throttled, which fails a correct limiter whenever the
  loop runs longer than a second, because refill legitimately admits all of them
- Four upper-bound assertions on synchronous fail-fast paths are still
  wall-clock bounded. Removing those needs an injectable delay hook on the retry
  loop, the analogue of the existing timestamp seam

## [1.7.0] - 2026-08-28

### Added
- `Carom.AspNetCore`, `Carom.EntityFramework` and `Carom.Telemetry.OpenTelemetry`
  target `net8.0;net10.0`. The core packages stay `netstandard2.0` and already
  run on .NET 10. Tests run on both runtimes in CI
- `Carom.EntityFramework` references EF Core 8.0.30 on net8.0 and EF Core
  10.0.0 on net10.0

### Changed
- Dependency floors with known vulnerabilities raised: EF Core 8.0.0 pulled
  Microsoft.Extensions.Caching.Memory 8.0.0 (GHSA-qj66-m88j-hmgj, high) and
  OpenTelemetry.Api 1.7.0 carried GHSA-g94r-2vxg-569j (moderate, patched in
  1.15.3)

## [1.6.0] - 2026-08-28

### Fixed - Carom.Extensions
- The `Bounce` overloads of `Shot`/`ShotAsync` now apply the same fail-fast
  default as the `retries:` overloads: a `CircuitOpenException`,
  `ThrottledException` or `CompartmentFullException` is no longer retried with
  full backoff. `Bounce.Times(3)` against an open circuit used to pay the whole
  jittered backoff on every rejected call. A caller-supplied predicate still
  wins. The async `Bounce` overloads also honor `Bounce.WithTimeout`, which
  they previously dropped
- `Compartment.QueueDepth` now does what its documentation always said: up to
  `QueueDepth` callers wait for a slot, anything past the bound is shed
  immediately. It was stored, validated and never read; depth 10 behaved
  exactly like depth 0
- `Masse` hedging honors `HedgeDelay` between attempts. A completed but
  unsatisfactory result used to shortcut the wait, launching every remaining
  attempt as fast as the loop could go (4 attempts in 12ms against a 500ms
  delay). When every attempt succeeds but none satisfies `ShouldHedge`, the
  last result is returned instead of an `AggregateException` with zero inner
  exceptions
- Circuit half-open timing and token-bucket refill read a monotonic clock
  (`Stopwatch.GetTimestamp`) instead of `DateTime.UtcNow`. A backwards NTP
  step used to extend the open period by the size of the step and stall the
  bucket entirely; a forwards jump refilled the whole burst at once
- `ThrottleStore` rejects a second registration whose `TimeWindow` disagrees
  with the existing one, matching what it already did for the other settings
- `Throttle.WithRate` validates its arguments instead of silently building a
  limiter that always throws

### Fixed - Carom.Http
- `CaromHttpHandler` buffers the request body so a retry actually resends it;
  a retried `StreamContent` used to go out empty

### Changed - Carom
- `Bounce.WithTimeout` documents that the timeout is honored only on the
  async path; the synchronous `Shot` overloads have no cancellation mechanism
  and ignore it

## [1.5.0] - 2026-07-13

### Fixed - Carom Core
- Timeout expiring during a retry backoff delay now throws `TimeoutRejectedException`
  instead of leaking a raw `TaskCanceledException`
- Operations abandoned after a timeout now have their eventual fault observed,
  preventing `UnobservedTaskException` (the operation itself still runs to
  completion; it cannot be cancelled without a token-accepting delegate)
- Decorrelated jitter now honors the 30-second cap when `baseDelay` exceeds 30s
  (previously the min/max range inverted and delays could exceed the cap)

### Fixed - Carom.Extensions
- `RingBuffer`'s high-contention fallback read now takes the same lock as
  writers; it previously used a separate lock object and synchronized with
  nothing, allowing inconsistent circuit-breaker failure counts during
  failure storms
- LRU eviction in `CushionStore`/`ThrottleStore`/`CompartmentStore` no longer
  evicts entries touched after the eviction scan started (evicting a hot entry
  silently reset circuit breakers and refilled token buckets)
- `CompartmentStore` eviction no longer disposes a `CompartmentState` whose
  semaphore still has active holders

### Added - Carom.Extensions
- `Cushion.GetState(serviceKey)`: read-only circuit state lookup for
  monitoring/health checks (returns `null` if the circuit has never been used)

### Fixed - Carom.AspNetCore
- `AddCaromCircuitBreaker` health check now reports the actual circuit state
  (Open → failure status, HalfOpen → Degraded, Closed → Healthy); it was
  previously hardcoded to always return Healthy

### Changed - Carom.Http
- `CaromHttpHandler` no longer retries non-idempotent requests (POST, PATCH)
  by default, preventing duplicate side effects and corrupted re-sent stream
  bodies; opt in via `RetryNonIdempotentRequests = true`

## [1.4.0] - 2025-12-28

### Added - Carom.Extensions
- **Rate Limiting ("Throttle")**: Control operation rate to prevent overwhelming services
  - Token bucket algorithm with lock-free operations
  - Configurable rate limits and burst sizes
  - Automatic token refill over time
  - `ThrottledException` for rate limit rejections
  - <20ns token check overhead

## [1.3.0] - 2025-12-28

### Added - Carom.Extensions
- **Bulkhead ("Compartment")**: Isolate resources to prevent cascading failures
  - `SemaphoreSlim`-based concurrency control
  - Configurable max concurrency and queue depth
  - Automatic slot release (even on exceptions)
  - `CompartmentFullException` for rejection scenarios
  - <50ns overhead when semaphore available

### Added - Carom Core
- **Timeout Enhancement**: Set maximum duration for operations
  - `Bounce.WithTimeout(TimeSpan)` fluent API
  - `timeout` parameter in `ShotAsync` methods
  - Creates linked `CancellationTokenSource` only when timeout specified
  - Zero allocations when timeout not used
  - `TimeoutRejectedException` for timeout scenarios

## [1.2.0] - 2025-12-28

### Added
- **Fallback ("Safety Pocket")**: Return safe defaults on failure
  - Extension methods for inline values and functions
  - Async variants with proper cancellation handling
  - Composable with retry via `ShotWithPocket`
  - Zero allocations on success path
  - Exception-aware fallback functions

## [1.1.0] - 2025-12-28

### Added
- **Circuit Breaker ("Cushion")**: Passive circuit breaker pattern with zero background threads
  - Lock-free state management via `Interlocked` operations
  - Sliding window failure tracking (call-based, not time-based)
  - Automatic transitions: Closed → Open → HalfOpen → Closed
  - Zero allocations on hot path when circuit closed
  - Performance: <10ns overhead in closed state
- New package: `Carom.Extensions` for advanced resilience patterns
- Comprehensive unit tests with >90% coverage
- Benchmarks proving performance parity with Polly

### Breaking Changes
- None (new package, no API changes to core)

## [1.0.0] - 2025-12-27

### Added
- Initial release of Carom resilience library
- Core retry logic with decorrelated jitter (safe by default)
- `Bounce` configuration struct for fluent API
- HTTP handler integration via `Carom.Http`
- Zero external dependencies

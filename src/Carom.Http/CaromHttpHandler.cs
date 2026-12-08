// Copyright (c) BaryoDev. All rights reserved.
// Licensed under the MPL-2.0 license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Carom.Extensions;

namespace Carom.Http
{
    /// <summary>
    /// A DelegatingHandler that automatically retries HTTP requests on transient failures.
    /// Uses Carom's decorrelated jitter for retry delays.
    /// </summary>
    public class CaromHttpHandler : DelegatingHandler
    {
        private readonly Bounce _config;

        /// <summary>
        /// The HTTP status code for "Too Many Requests" (429).
        /// </summary>
        private const int TooManyRequestsStatusCode = 429;

        /// <summary>
        /// Creates a new CaromHttpHandler with default settings (3 retries, 100ms base delay).
        /// </summary>
        public CaromHttpHandler() : this(Bounce.Times(3))
        {
        }

        /// <summary>
        /// Creates a new CaromHttpHandler with the specified bounce configuration.
        /// </summary>
        /// <param name="config">The retry configuration.</param>
        public CaromHttpHandler(Bounce config)
        {
            _config = config;
        }

        /// <summary>
        /// Creates a new CaromHttpHandler with the specified number of retries.
        /// </summary>
        /// <param name="retries">The number of retry attempts.</param>
        public CaromHttpHandler(int retries) : this(Bounce.Times(retries))
        {
        }

        /// <summary>
        /// Creates a new CaromHttpHandler with an inner handler and default settings.
        /// </summary>
        /// <param name="innerHandler">The inner handler.</param>
        public CaromHttpHandler(HttpMessageHandler innerHandler) : this()
        {
            InnerHandler = innerHandler;
        }

        /// <summary>
        /// Creates a new CaromHttpHandler with an inner handler and bounce configuration.
        /// </summary>
        /// <param name="innerHandler">The inner handler.</param>
        /// <param name="config">The retry configuration.</param>
        public CaromHttpHandler(HttpMessageHandler innerHandler, Bounce config) : this(config)
        {
            InnerHandler = innerHandler;
        }

        /// <summary>
        /// Whether to retry non-idempotent requests (POST, PATCH).
        /// Defaults to false: if the server processed a POST but the response was lost
        /// (a common cause of 502/504 under failover), a retry would duplicate the
        /// side effect. Retrying also re-serializes the same HttpContent instance,
        /// which silently sends an empty body for non-rewindable stream content.
        /// Enable only when requests are idempotent (e.g., carry an idempotency key). An explicit
        /// <see cref="AllowResend"/> value on a request overrides this flag.
        /// </summary>
        public bool RetryNonIdempotentRequests { get; set; }

        /// <summary>
        /// The largest request body, in bytes, that will be buffered so a retry can re-send it.
        /// Defaults to 1 MiB. A body larger than this is sent once, without retries. Must be
        /// between 0 and <see cref="int.MaxValue"/>. Zero buffers no body.
        /// </summary>
        /// <remarks>
        /// A retried request re-sends the same message, so its body has to be replayable, and making
        /// a forward-only body replayable means holding it in memory. Without a bound that is the
        /// whole upload, on the way to a request that may well succeed on the first attempt.
        ///
        /// Over the bound the request is sent once rather than refused. Retry is an optimisation and
        /// a large body is a reason to skip it, not a reason to fail the call.
        ///
        /// A body that is exactly a <see cref="ByteArrayContent"/>, a <see cref="StringContent"/> or a
        /// <see cref="FormUrlEncodedContent"/> (on net8.0 also a <c>ReadOnlyMemoryContent</c>), or a
        /// <see cref="MultipartContent"/> or <see cref="MultipartFormDataContent"/> made only of
        /// those, is sent again as it is and is not copied. Any other body, a subclass of those
        /// types included, is loaded into its own buffer with
        /// <see cref="HttpContent.LoadIntoBufferAsync(long)"/>, so the request keeps the caller's
        /// content.
        ///
        /// That call takes no token, so the handler stops waiting for it when the caller's token is
        /// cancelled or the Bounce timeout runs out. What a content does on the caller's thread
        /// before its first wait cannot be cut short, but its time comes out of the Bounce timeout
        /// as well. If the load is still running when the wait ends, the handler disposes the
        /// content. That ends the read for a stream that stops when it is disposed, and any later
        /// use of the content throws <see cref="ObjectDisposedException"/> instead of sending part
        /// of a body. The handler does not send that content again, also when its Dispose threw and
        /// the read ended well later. A load that finished in time leaves the content as it is. A
        /// token that is already cancelled starts no read. A content that is still loading is not
        /// loaded a second time: a second send of it waits for the same read, and fails if that
        /// read is given up.
        ///
        /// A stream that ignores Dispose keeps its read. That read runs until the stream ends or
        /// fails. It holds a buffer for up to this many bytes of body plus one copy buffer of about
        /// 128 KiB. The bound counts the bytes of the body, not the memory that holds them: on
        /// .NET 8 the buffer grows by doubling, so for a body of unknown length it can be larger
        /// than the bytes read (measured: 1,280 KiB for 720 to 960 KiB of body under the default
        /// 1 MiB bound). A declared Content-Length within the bound is allocated whole before the
        /// first byte arrives, and nothing caps how many such reads can be left. Do not read such
        /// a stream again while that read runs, through a new content either: the two reads split
        /// the body between them, and the handler cannot see that.
        /// </remarks>
        public long MaxRetryBufferBytes
        {
            get => _maxRetryBufferBytes;
            set
            {
                if (value < 0 || value > int.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value), "MaxRetryBufferBytes must be between 0 and int.MaxValue");
                }

                _maxRetryBufferBytes = value;
            }
        }

        private long _maxRetryBufferBytes = 1024 * 1024;

        /// <summary>
        /// The name of the request option that marks one request as safe to resend. Set it to true
        /// to let a POST or PATCH be retried when this handler's <see cref="RetryNonIdempotentRequests"/>
        /// is off. On net8.0 and later use the typed key <see cref="AllowResend"/>; on netstandard2.0
        /// set <c>request.Properties[CaromHttpHandler.AllowResendOptionName] = true</c>.
        /// </summary>
        public const string AllowResendOptionName = "Carom.Http.AllowResend";

#if NET5_0_OR_GREATER
        /// <summary>
        /// A request option the caller sets to true to say this request is safe to resend, for
        /// example <c>request.Options.Set(CaromHttpHandler.AllowResend, true)</c>. A request that
        /// carries a non-empty <c>Idempotency-Key</c> header is treated the same way. An explicit
        /// value on the request wins: false stops a resend after a status or a timeout, even when the
        /// header is present or <see cref="RetryNonIdempotentRequests"/> is on, because the most
        /// specific setting wins. It does not stop an idempotent method (GET, PUT and so on) from being
        /// retried, and it does not stop a POST from being sent again after a connect or
        /// name-resolution failure on net8.0, because nothing reached the server.
        /// </summary>
        public static readonly HttpRequestOptionsKey<bool> AllowResend =
            new HttpRequestOptionsKey<bool>(AllowResendOptionName);
#endif

        /// <summary>
        /// When the tries run out on a transient status (502, 503, 504, 408, 429), hand back the
        /// last response, body readable, instead of throwing <see cref="TransientHttpException"/>.
        /// Defaults to false, which keeps the old behaviour: the response is disposed and the
        /// exception is thrown. Every response that is retried is disposed before the next try, and
        /// only the returned one is left for the caller to dispose. The overall timeout cuts a
        /// Retry-After wait: the held response is then disposed and
        /// <see cref="TimeoutRejectedException"/> is thrown.
        /// </summary>
        public bool ReturnLastResponse { get; set; }

        /// <summary>
        /// Gives a circuit breaker per request host. The function receives <c>RequestUri.Host</c> and
        /// returns the <see cref="Cushion"/> for it, so a down provider stops being called while the
        /// others carry on. It is called once per host and the result is kept. Give each host its own
        /// service key (for example <c>"http:" + host</c>), because a Cushion's state is stored by key.
        /// The breaker wraps the whole retry chain, so one call records one outcome, and a response
        /// handed back by <see cref="ReturnLastResponse"/> still counts as a failure. Null (the
        /// default) means no breaker.
        /// </summary>
        public Func<string, Cushion>? CushionForHost { get; set; }

        /// <summary>
        /// The most hosts <see cref="CushionForHost"/> is asked about. Defaults to 100. A host that
        /// arrives after the bound is reached is sent without a breaker and is not remembered, so the
        /// table never grows past the bound. A request can also run without a breaker while other hosts
        /// are claiming slots or a factory is failing. Must be at least 1.
        /// </summary>
        public int MaxCushionHosts
        {
            get => _maxCushionHosts;
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value), "MaxCushionHosts must be at least 1");
                _maxCushionHosts = value;
            }
        }

        private int _maxCushionHosts = 100;
        private readonly ConcurrentDictionary<string, Lazy<Cushion>> _cushions =
            new ConcurrentDictionary<string, Lazy<Cushion>>(StringComparer.OrdinalIgnoreCase);
        private int _cushionSlots;

        // Test seam for reading an HTTP-date Retry-After against a fixed time.
        internal Func<DateTimeOffset>? Clock { get; set; }

        // Test seam for the time the body took to buffer, in Stopwatch ticks.
        internal Func<long>? Timestamp { get; set; }

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var cushion = CushionFor(request);

            if (!CanResend(request))
            {
#if NET8_0_OR_GREATER
                // A connect or name-resolution failure means nothing reached the server, so even a
                // POST can go again. The body is not buffered here, so only content that can be
                // serialized more than once is resent; anything else fails as if the tries ran out.
                if (IsReplayable(request.Content))
                {
                    var user = _config.ShouldBounce;
                    var connectOnly = _config
                        .When(ex => IsConnectFailure(ex) && (user == null || user(ex)))
                        .WithDelayHint(RetryAfterOf);
                    return await RunAsync(request, connectOnly, returnResponse: true, cushion, cancellationToken)
                        .ConfigureAwait(false);
                }
#endif
                // Sent once, no retries, but the Bounce timeout still applies.
                return await SendSingleAsync(request, cushion, cancellationToken).ConfigureAwait(false);
            }

            // Buffered before the first attempt, because every attempt re-sends this same request and
            // a forward-only body is already consumed by the time the second one runs. The failure
            // without this is silent rather than loud: no exception, the retry simply sends an empty
            // body and the server answers it. Measured before fixing, with a forward-only stream:
            // two calls, bodies ["payload", ""].
            //
            // Bounded, and a body over the bound is sent once rather than refused. Without a bound
            // an upload of any size would be held whole in memory on the way to a request that may
            // well succeed first time. Retry is an optimisation; a large body is a reason to skip
            // it, not a reason to fail the call.
            if (request.Content != null)
            {
                var limit = MaxRetryBufferBytes;

                if (request.Content.Headers.ContentLength > limit)
                {
                    // Known to be too big, and nothing has touched the body yet, so it can still be
                    // sent exactly once. Retry is an optimisation; a large upload is a reason to skip
                    // it rather than to fail the call.
                    return await SendSingleAsync(request, cushion, cancellationToken).ConfigureAwait(false);
                }

                // A body that is already in memory can be sent again as it is. Anything else is
                // loaded into the content's own buffer, so the request keeps the caller's content.
                if (!IsInMemory(request.Content))
                {
                    return await SendBufferedAsync(request, limit, cushion, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            return await RunAsync(request, Retrying(), ReturnLastResponse, cushion, cancellationToken)
                .ConfigureAwait(false);
        }

        // Pass the whole Bounce so every field, present and future, reaches core. The
        // attempt token carries the Bounce timeout, so a timeout cancels the send itself.
        // The hint replaces any WithDelayHint on the configured Bounce.
        private Bounce Retrying() =>
            (_config.ShouldBounce == null ? _config.When(IsTransientException) : _config)
                .WithDelayHint(RetryAfterOf);

        // Buffers the body, then sends with what the read left of the Bounce timeout. Kept out of
        // SendAsync so a request with nothing to buffer carries none of this across its awaits.
        private async Task<HttpResponseMessage> SendBufferedAsync(
            HttpRequestMessage request, long limit, Cushion? cushion, CancellationToken cancellationToken)
        {
            // Core checks the token before it runs anything. So does this, before it touches the body.
            cancellationToken.ThrowIfCancellationRequested();

            // Unknown length, or known and within the bound. LoadIntoBufferAsync partially
            // consumes the stream before it throws on overflow, so there is no falling back
            // to an unbuffered send from here: the body is already damaged. Saying so is
            // better than sending a truncated one.
            var started = Now();
            try
            {
                await BufferAsync(request.Content!, limit, started, cancellationToken, out var loading)
                    .ConfigureAwait(false);

                // This send may have waited on a read that another send then gave up on. The read
                // can still end well, for a stream that ignores Dispose, but the content is gone.
                if (loading != null && Volatile.Read(ref loading.GivenUp))
                {
                    throw Disposed(request.Content!);
                }
            }
            catch (HttpRequestException ex) when (IsOverTheBound(ex))
            {
                throw new HttpRequestException(
                    $"The request body exceeded MaxRetryBufferBytes ({limit}) and its "
                    + "length was not declared, so it could not be buffered for retry and cannot now "
                    + "be sent unbuffered. Raise MaxRetryBufferBytes, set Content-Length, or use a "
                    + "handler without retry for this request.",
                    ex);
            }

            // The Bounce timeout covers the whole call, so the time the body took comes out of it.
            // With under a millisecond left the timer would be set to zero and the request sent
            // with no time to be answered, so that counts as none left.
            var effective = Retrying();
            TimeSpan? left = null;
            if (_config.Timeout is TimeSpan timeout)
            {
                var rest = LeftOf(timeout, started);
                if (rest < TimeSpan.FromMilliseconds(1))
                {
                    throw new TimeoutRejectedException(timeout);
                }

                left = rest;
                effective = effective.WithTimeout(rest);
            }

            try
            {
                return await RunAsync(request, effective, ReturnLastResponse, cushion, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutRejectedException ex) when (left == ex.Timeout)
            {
                // Report the timeout that was configured, not what the body left of it.
                throw new TimeoutRejectedException(_config.Timeout!.Value);
            }
        }

        // One attempt, no retries, but the Bounce timeout still applies.
        private Task<HttpResponseMessage> SendSingleAsync(
            HttpRequestMessage request, Cushion? cushion, CancellationToken cancellationToken)
        {
            var once = Bounce.Times(0);
            if (_config.Timeout is TimeSpan timeout) once = once.WithTimeout(timeout);

            if (cushion is Cushion)
            {
                // Through the breaker, so a 503 counts as a failure. The response is still returned.
                return RunAsync(request, once, returnResponse: true, cushion, cancellationToken);
            }

            // No retry and no breaker, so the response is the result whatever its status. Only a
            // token or a timeout makes core give up on an attempt, and only then can a response
            // arrive after the call has ended.
            return cancellationToken.CanBeCanceled || _config.Timeout != null
                ? SendWatchedAsync(request, once, cancellationToken)
                : SendUnwatchedAsync(request, once);
        }

        private Task<HttpResponseMessage> SendUnwatchedAsync(HttpRequestMessage request, Bounce once) =>
            Carom.ShotAsync(token => base.SendAsync(request, token), once);

        // Keeps hold of the attempt, so a response that arrives after the call gave up is disposed.
        private Task<HttpResponseMessage> SendWatchedAsync(
            HttpRequestMessage request, Bounce once, CancellationToken cancellationToken)
        {
            Task<HttpResponseMessage>? sent = null;
            var call = Carom.ShotAsync(token => sent = base.SendAsync(request, token), once, cancellationToken);

            if (sent != null && call.Status != TaskStatus.RanToCompletion)
            {
                // The timeout or the caller can give up on the attempt while it is still running.
                // Nobody is left to take its response then, so it is disposed when it arrives. A
                // call that ends well has handed its response to the caller, and this never runs.
                _ = call.ContinueWith(
                    static (_, attempt) => DisposeWhenItArrives((Task<HttpResponseMessage>)attempt!),
                    sent,
                    CancellationToken.None,
                    TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            return call;
        }

        private static void DisposeWhenItArrives(Task<HttpResponseMessage> attempt)
        {
            _ = attempt.ContinueWith(
                static late => late.Result?.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private long Now() => Timestamp is Func<long> seam ? seam() : Stopwatch.GetTimestamp();

        // What is left of a timeout that has been running since the given timestamp.
        private TimeSpan LeftOf(TimeSpan timeout, long started) =>
            timeout - TimeSpan.FromSeconds((Now() - started) / (double)Stopwatch.Frequency);

        // Contents whose load has not finished. Keyed weakly, so an entry goes with its content.
        private static readonly ConditionalWeakTable<HttpContent, Loading> Loads =
            new ConditionalWeakTable<HttpContent, Loading>();

        private sealed class Loading
        {
            public Task? Read;
            public bool GivenUp;
        }

        // Loads the body into the content's own buffer, so every attempt can send it and the
        // request keeps the caller's content. LoadIntoBufferAsync takes no token on these targets,
        // so a read that does not finish at once is raced against the caller's token and the Bounce
        // timeout.
        private Task BufferAsync(
            HttpContent content, long limit, long started, CancellationToken cancellationToken, out Loading? loading)
        {
            Task load;

            // One send at a time looks for a read of this content and starts one. The read starts
            // inside LoadIntoBufferAsync, which runs the content's serializer up to its first wait
            // before it returns, so two threads could otherwise both find no read and both start
            // one. The lock is on the content, so it costs no allocation and sends of other
            // contents never meet on it. It is held for that synchronous part only, never across
            // a wait.
            lock (content)
            {
                if (Loads.TryGetValue(content, out loading) && Volatile.Read(ref loading.GivenUp))
                {
                    // Given up is for good, whether that read is still running or has ended since.
                    // Disposing the content is what stops a later use of it, but a stream whose
                    // Dispose throws stops that half way and leaves the content usable.
                    throw Disposed(content);
                }

                if (loading != null && Volatile.Read(ref loading.Read) is Task running && !running.IsCompleted)
                {
                    // An earlier send is still loading this content. A second load would read the
                    // same stream at the same time and each would get part of the body, so this
                    // send waits for the first one.
                    load = running;
                }
                else
                {
                    load = content.LoadIntoBufferAsync(limit);
                    if (load.IsCompleted)
                    {
                        loading = null;
                        return load;
                    }

                    loading ??= Loads.GetOrCreateValue(content);
                    Volatile.Write(ref loading.Read, load);
                }
            }

            if (!cancellationToken.CanBeCanceled && _config.Timeout == null)
            {
                // Nothing could cut the wait short.
                return load;
            }

            return RaceAsync(content, load, loading, started, cancellationToken);
        }

        private static ObjectDisposedException Disposed(HttpContent content) =>
            new ObjectDisposedException(
                content.GetType().FullName,
                "The request content was disposed when the read of its body was given up.");

        private async Task RaceAsync(
            HttpContent content, Task load, Loading loading, long started, CancellationToken cancellationToken)
        {
            // Core looks at the failure of a read it gives up on. It never sees a read it did not
            // start to wait for, when the token is cancelled first, so that is looked at here.
            _ = load.ContinueWith(
                static abandoned => _ = abandoned.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            // The wait gets what is left of the Bounce timeout, not all of it. LoadIntoBufferAsync
            // runs the content's serializer on the caller's thread up to its first wait, and only
            // then is there a read to wait for, so that time has already gone. Under a millisecond
            // counts as none left, as it does for the send.
            var once = Bounce.Times(0);
            TimeSpan? left = null;
            if (_config.Timeout is TimeSpan timeout)
            {
                var rest = LeftOf(timeout, started);
                if (rest < TimeSpan.FromMilliseconds(1))
                {
                    if (!load.IsCompleted)
                    {
                        GiveUp(content, loading);
                    }

                    throw new TimeoutRejectedException(timeout);
                }

                left = rest;
                once = once.WithTimeout(rest);
            }

            try
            {
                await Carom.ShotAsync(() => load, once, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                if (!load.IsCompleted)
                {
                    GiveUp(content, loading);
                }

                if (ex is TimeoutRejectedException cut && left == cut.Timeout)
                {
                    // Report the timeout that was configured, not what the serializer left of it.
                    throw new TimeoutRejectedException(_config.Timeout!.Value);
                }

                throw;
            }
        }

        // The wait is over and the read is not. Left alone it would go on reading the caller's
        // stream, and a second send of the same body would share the stream with it and could put
        // half a body on the wire. Disposing the content ends the read for a stream that stops when
        // it is disposed, and makes every later use of the content throw. A load that had finished
        // is never given up.
        private static void GiveUp(HttpContent content, Loading loading)
        {
            Volatile.Write(ref loading.GivenUp, true);

            try
            {
                content.Dispose();
            }
            catch (Exception)
            {
                // The call ends with its cancellation whatever Dispose does.
            }
        }

        // LoadIntoBufferAsync reports a body over the bound with an HttpRequestException of its
        // own, which has no inner exception. A read error from the stream arrives wrapped, with
        // the cause inside, and is not a size problem. netstandard2.0 has no HttpRequestError, so
        // there a content that throws a bare HttpRequestException itself still reads as too big.
        private static bool IsOverTheBound(HttpRequestException ex)
        {
#if NET8_0_OR_GREATER
            return ex.InnerException == null && ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded;
#else
            return ex.InnerException == null && ex.GetType() == typeof(HttpRequestException);
#endif
        }

        // A body held in memory with a known length, which writes the same bytes every time it is
        // asked, so it can be sent again without a copy. Only the framework's own types count. A
        // subclass can write once or stream, so it is buffered like any other body. JsonContent is
        // left out too: it has no length until it is buffered.
        internal static bool IsInMemory(HttpContent content)
        {
            var type = content.GetType();
            if (type == typeof(ByteArrayContent)
                || type == typeof(StringContent)
                || type == typeof(FormUrlEncodedContent)
#if NET8_0_OR_GREATER
                || type == typeof(ReadOnlyMemoryContent)
#endif
                )
            {
                return true;
            }

            if (type == typeof(MultipartContent) || type == typeof(MultipartFormDataContent))
            {
                foreach (var part in (MultipartContent)content)
                {
                    if (!IsInMemory(part))
                    {
                        return false;
                    }
                }

                return true;
            }

            return false;
        }

        // Runs the tries. A transient status becomes a TransientHttpException so the retry loop and
        // the breaker see a failure. With returnResponse the response is kept (not disposed) on that
        // exception and handed back once the tries are over; a response that is followed by another
        // try is disposed when that try starts.
        private async Task<HttpResponseMessage> RunAsync(
            HttpRequestMessage request,
            Bounce bounce,
            bool returnResponse,
            Cushion? cushion,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage? held = null;
            var handedBack = false;
            var closed = false;
            var gate = new object();
            try
            {
                Func<CancellationToken, Task<HttpResponseMessage>> attempt = async token =>
                {
                    var previous = held;
                    held = null;
                    previous?.Dispose();

                    var response = await base.SendAsync(request, token).ConfigureAwait(false);
                    var transient = IsTransientError(response.StatusCode);

                    // The gate is for a response that may outlive its attempt. A transient one
                    // does when it can be handed back. Any other one does when the attempt can be
                    // abandoned, and only an attempt whose token can be cancelled can be.
                    var guarded = transient ? returnResponse : token.CanBeCanceled;
                    var kept = false;
                    if (guarded)
                    {
                        // An attempt the timeout abandoned can finish after RunAsync has cleaned
                        // up. Then nobody is left to take the response, so it is disposed here,
                        // whatever its status. One that lands just before the cleanup is held, and
                        // the cleanup disposes it unless it was handed back.
                        lock (gate)
                        {
                            if (!closed)
                            {
                                held = response;
                                kept = true;
                            }
                        }
                    }

                    if (!transient)
                    {
                        if (guarded && !kept)
                        {
                            response.Dispose();
                        }

                        return response;
                    }

                    var failure = new TransientHttpException(
                        $"Transient HTTP error: {response.StatusCode}", response.StatusCode)
                    {
                        RetryAfter = ReadRetryAfter(response)
                    };

                    if (kept)
                    {
                        failure.Response = response;
                    }
                    else
                    {
                        response.Dispose();
                    }

                    throw failure;
                };

                var result = cushion is Cushion breaker
                    ? await breaker.ExecuteAsync(
                        () => Carom.ShotAsync(attempt, bounce, cancellationToken)).ConfigureAwait(false)
                    : await Carom.ShotAsync(attempt, bounce, cancellationToken).ConfigureAwait(false);

                // The caller has it now, so the cleanup below leaves it alone.
                handedBack = true;
                return result;
            }
            catch (TransientHttpException ex) when (held != null && ReferenceEquals(ex.Response, held))
            {
                handedBack = true;
                var last = held;
                held = null;
                return last;
            }
            finally
            {
                HttpResponseMessage? leftover;
                lock (gate)
                {
                    closed = true;
                    leftover = handedBack ? null : held;
                    held = null;
                }

                leftover?.Dispose();
            }
        }

        private Cushion? CushionFor(HttpRequestMessage request)
        {
            var factory = CushionForHost;
            var uri = request.RequestUri;
            if (factory == null || uri == null || !uri.IsAbsoluteUri)
            {
                return null;
            }

            var host = uri.Host;
            if (string.IsNullOrEmpty(host))
            {
                return null;
            }

            if (_cushions.TryGetValue(host, out var known))
            {
                return ValueOf(host, known);
            }

            // Reserve a slot before the factory runs, so the bound holds under parallel first
            // requests. No lock: the count only goes up by Interlocked, and a loser gives it back.
            if (Interlocked.Increment(ref _cushionSlots) > _maxCushionHosts)
            {
                // Past the bound: this host runs without a breaker, and nothing is stored.
                Interlocked.Decrement(ref _cushionSlots);
                return null;
            }

            var fresh = new Lazy<Cushion>(() => factory(host), LazyThreadSafetyMode.ExecutionAndPublication);
            var entry = _cushions.GetOrAdd(host, fresh);
            if (!ReferenceEquals(entry, fresh))
            {
                // Another thread's entry won, so its slot is the one in use.
                Interlocked.Decrement(ref _cushionSlots);
            }

            return ValueOf(host, entry);
        }

        // Runs the factory (once, through the Lazy). If it throws, nothing stays stored and the
        // slot is released, so the next request calls the factory again.
        private Cushion ValueOf(string host, Lazy<Cushion> entry)
        {
            try
            {
                return entry.Value;
            }
            catch
            {
                var pair = new KeyValuePair<string, Lazy<Cushion>>(host, entry);
                if (((ICollection<KeyValuePair<string, Lazy<Cushion>>>)_cushions).Remove(pair))
                {
                    Interlocked.Decrement(ref _cushionSlots);
                }

                throw;
            }
        }

        private bool CanResend(HttpRequestMessage request)
        {
            if (IsIdempotent(request.Method))
            {
                return true;
            }

            // The most specific setting wins: an explicit AllowResend on the request, either way,
            // beats the Idempotency-Key header and the handler-wide flag.
            if (TryReadResendMark(request, out var marked))
            {
                return marked;
            }

            return RetryNonIdempotentRequests || HasIdempotencyKey(request);
        }

        private static bool HasIdempotencyKey(HttpRequestMessage request)
        {
            if (!request.Headers.TryGetValues("Idempotency-Key", out var values))
            {
                return false;
            }

            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryReadResendMark(HttpRequestMessage request, out bool marked)
        {
#if NET5_0_OR_GREATER
            return request.Options.TryGetValue(AllowResend, out marked);
#else
            if (request.Properties.TryGetValue(AllowResendOptionName, out var value) && value is bool allowed)
            {
                marked = allowed;
                return true;
            }

            marked = false;
            return false;
#endif
        }

#if NET8_0_OR_GREATER
        // Content that serializes from memory every time it is asked, so it can be sent again
        // without buffering it first. JsonContent serializes its value on every send. A multipart
        // body is replayable when every part is, at any depth. StreamContent is not.
        private static bool IsReplayable(HttpContent? content)
        {
            if (content == null || content is ByteArrayContent || content is System.Net.Http.Json.JsonContent)
            {
                return true;
            }

            if (content is MultipartContent multipart)
            {
                foreach (var part in multipart)
                {
                    if (!IsReplayable(part))
                    {
                        return false;
                    }
                }

                return true;
            }

            return false;
        }
#endif

        private static TimeSpan? RetryAfterOf(Exception ex) => (ex as TransientHttpException)?.RetryAfter;

        // Retry-After as a wait from now: delta seconds, or an HTTP-date read against the handler's
        // clock. A negative or missing value is no hint.
        internal TimeSpan? ReadRetryAfter(HttpResponseMessage response)
        {
            var header = response.Headers.RetryAfter;
            if (header == null)
            {
                return null;
            }

            TimeSpan wait;
            if (header.Delta is TimeSpan delta)
            {
                wait = delta;
            }
            else if (header.Date is DateTimeOffset date)
            {
                wait = date - (Clock ?? (() => DateTimeOffset.UtcNow))();
            }
            else
            {
                return null;
            }

            return wait < TimeSpan.Zero ? (TimeSpan?)null : wait;
        }

        /// <summary>
        /// Determines if an HTTP method is idempotent per RFC 9110 and therefore safe to retry.
        /// </summary>
        private static bool IsIdempotent(HttpMethod method)
        {
            return method == HttpMethod.Get
                || method == HttpMethod.Head
                || method == HttpMethod.Options
                || method == HttpMethod.Put
                || method == HttpMethod.Delete
                || method == HttpMethod.Trace;
        }

        /// <summary>
        /// Determines if an exception represents a transient failure that should be retried.
        /// </summary>
        /// <param name="ex">The exception to check.</param>
        /// <returns>True if the exception is transient and should be retried.</returns>
        private static bool IsTransientException(Exception ex)
        {
            if (ex is TransientHttpException)
            {
                return true;
            }

            if (ex is HttpRequestException request)
            {
#if NET8_0_OR_GREATER
                // A TLS failure will fail the same way next time.
                return request.HttpRequestError != HttpRequestError.SecureConnectionError;
#else
                return true;
#endif
            }

            return false;
        }

#if NET8_0_OR_GREATER
        // The request never reached the server, so it is safe to send again whatever the method.
        // A TransientHttpException always carries HttpRequestError.Unknown, so it never matches.
        private static bool IsConnectFailure(Exception ex)
        {
            return ex is HttpRequestException request
                && (request.HttpRequestError == HttpRequestError.ConnectionError
                    || request.HttpRequestError == HttpRequestError.NameResolutionError);
        }
#endif

        /// <summary>
        /// Determines if an HTTP status code represents a transient error that should be retried.
        /// </summary>
        /// <param name="statusCode">The HTTP status code.</param>
        /// <returns>True if the status code is transient and should be retried.</returns>
        private static bool IsTransientError(HttpStatusCode statusCode)
        {
            return statusCode switch
            {
                HttpStatusCode.ServiceUnavailable => true,  // 503
                HttpStatusCode.RequestTimeout => true,       // 408
                (HttpStatusCode)TooManyRequestsStatusCode => true, // 429
                HttpStatusCode.GatewayTimeout => true,       // 504
                HttpStatusCode.BadGateway => true,           // 502
                _ => false
            };
        }
    }

    /// <summary>
    /// Exception thrown when a transient HTTP error is encountered.
    /// </summary>
    public class TransientHttpException : HttpRequestException
    {
        /// <summary>
        /// The HTTP status code that caused this exception.
        /// </summary>
#if NET5_0_OR_GREATER
        public new HttpStatusCode StatusCode { get; }
#else
        public HttpStatusCode StatusCode { get; }
#endif

        // The Retry-After the response carried, as a wait from when it arrived. Null for none.
        internal TimeSpan? RetryAfter { get; set; }

        // The undisposed response, set only when the handler hands the last response back.
        internal HttpResponseMessage? Response { get; set; }

        /// <summary>
        /// Creates a new TransientHttpException.
        /// </summary>
        /// <param name="message">The error message.</param>
        /// <param name="statusCode">The HTTP status code.</param>
        public TransientHttpException(string message, HttpStatusCode statusCode)
#if NET5_0_OR_GREATER
            : base(message, null, statusCode)
#else
            : base(message)
#endif
        {
            StatusCode = statusCode;
        }
    }
}

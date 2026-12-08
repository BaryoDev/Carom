using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Carom.Extensions;
using Xunit;

namespace Carom.Http.Tests;

/// <summary>
/// The handler hands back the last response, honours Retry-After, tells safe resends from unsafe
/// ones and can carry a breaker per host (BaryoDev/Carom#47).
/// </summary>
public class CaromHttpHandlerFeatureTests
{
    private static readonly Uri Url = new("http://carom.test/thing");

    /// <summary>A response that records whether it was disposed.</summary>
    private sealed class TrackedResponse : HttpResponseMessage
    {
        private readonly TaskCompletionSource<bool> _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Disposed { get; private set; }

        /// <summary>Completes when the response is disposed.</summary>
        public Task Gone => _gone.Task;

        public TrackedResponse(HttpStatusCode status, string body) : base(status)
        {
            Content = new StringContent(body);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            _gone.TrySetResult(true);
            base.Dispose(disposing);
        }
    }

    /// <summary>Answers from a script: a status, or an exception, per call.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<int, HttpRequestMessage, Task<HttpResponseMessage>> _script;
        private int _calls;

        public ScriptedHandler(Func<int, HttpRequestMessage, Task<HttpResponseMessage>> script) => _script = script;

        public int Calls => Volatile.Read(ref _calls);
        public List<TrackedResponse> Responses { get; } = new();
        public List<long> Ticks { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _calls);
            lock (Ticks) Ticks.Add(Stopwatch.GetTimestamp());
            return _script(n, request);
        }

        public static ScriptedHandler Statuses(Func<int, HttpStatusCode> status) =>
            new((n, _) => Task.FromResult<HttpResponseMessage>(new TrackedResponse(status(n), $"body {n}")));
    }

    private static Bounce Quick(int retries) => Bounce.Times(retries).WithDelay(TimeSpan.Zero);

    private static HttpRequestMessage Get() => new(HttpMethod.Get, Url);

    private static HttpRequestMessage Post(string body = "payload") =>
        new(HttpMethod.Post, Url) { Content = new StringContent(body) };

    private static async Task<HttpResponseMessage> Send(CaromHttpHandler handler, HttpRequestMessage request)
    {
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        return await invoker.SendAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task Two_503s_then_a_200_is_one_success_after_three_calls()
    {
        var inner = ScriptedHandler.Statuses(n => n <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3));

        var response = await Send(handler, Get());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task Tries_spent_with_the_option_on_hands_back_the_last_503_with_its_body()
    {
        var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.ServiceUnavailable);
        var handler = new CaromHttpHandler(inner, Quick(2)) { ReturnLastResponse = true };

        var response = await Send(handler, Get());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(3, inner.Calls);
        Assert.Equal("body 3", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Tries_spent_with_the_option_off_still_throws()
    {
        var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.ServiceUnavailable);
        var handler = new CaromHttpHandler(inner, Quick(2));

        var ex = await Assert.ThrowsAsync<TransientHttpException>(() => Send(handler, Get()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task A_retried_response_is_disposed_and_only_the_returned_one_is_not()
    {
        var all = new List<TrackedResponse>();
        var spy = new ScriptedHandler((n, _) =>
        {
            var r = new TrackedResponse(HttpStatusCode.ServiceUnavailable, $"body {n}");
            lock (all) all.Add(r);
            return Task.FromResult<HttpResponseMessage>(r);
        });
        var handler = new CaromHttpHandler(spy, Quick(2)) { ReturnLastResponse = true };

        var response = await Send(handler, Get());

        Assert.Equal(3, all.Count);
        Assert.True(all[0].Disposed);
        Assert.True(all[1].Disposed);
        Assert.False(all[2].Disposed);
        Assert.Same(all[2], response);
    }

    [Fact]
    public async Task With_the_option_off_every_transient_response_is_disposed()
    {
        var all = new List<TrackedResponse>();
        var spy = new ScriptedHandler((n, _) =>
        {
            var r = new TrackedResponse(HttpStatusCode.ServiceUnavailable, "x");
            lock (all) all.Add(r);
            return Task.FromResult<HttpResponseMessage>(r);
        });
        var handler = new CaromHttpHandler(spy, Quick(2));

        await Assert.ThrowsAsync<TransientHttpException>(() => Send(handler, Get()));

        Assert.Equal(3, all.Count);
        Assert.All(all, r => Assert.True(r.Disposed));
    }

    [Fact]
    public async Task A_response_that_arrives_after_the_timeout_gave_up_is_disposed()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        var inner = new ScriptedHandler((_, _) => late.Task);
        var handler = new CaromHttpHandler(inner, Quick(0).WithTimeout(TimeSpan.FromMilliseconds(100)))
        {
            ReturnLastResponse = true
        };

        await Assert.ThrowsAsync<TimeoutRejectedException>(() => Send(handler, Get()));

        var response = new TrackedResponse(HttpStatusCode.ServiceUnavailable, "late");
        late.SetResult(response);

        // The abandoned attempt resumes off the test's sync context, so wait for it.
        var first = await Task.WhenAny(response.Gone, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(response.Gone, first);
    }

    // A forward-only body is not resendable, so a POST that carries one takes the send-once path.
    private static HttpRequestMessage PostStream() => new(HttpMethod.Post, Url)
    {
        Content = new StreamContent(new ForwardOnlyStream(Encoding.UTF8.GetBytes("payload")))
    };

    // The same as above for a response that is not a transient status, and for the send-once
    // path. The caller's token gives up on the attempt here, which core treats exactly as it
    // treats the timeout, and it needs no timer. Measured before the fix with an inner handler
    // that ignores its token: the late response was never disposed.
    [Theory]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.ServiceUnavailable)]
    public async Task Any_response_that_arrives_after_the_call_was_given_up_is_disposed(
        bool sentOnce, HttpStatusCode status)
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedHandler((_, _) =>
        {
            sent.TrySetResult(true);
            return late.Task;
        });
        var handler = new CaromHttpHandler(inner, Quick(0));
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        using var cts = new CancellationTokenSource();

        var call = invoker.SendAsync(sentOnce ? PostStream() : Get(), cts.Token);
        Assert.Same(sent.Task, await Task.WhenAny(sent.Task, Task.Delay(TimeSpan.FromSeconds(30))));
        cts.Cancel();

        // The inner send ignores its token and is only answered below, so a handler that went on
        // waiting for it would never end this call.
        Assert.Same(call, await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(30))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        var response = new TrackedResponse(status, "late");
        late.SetResult(response);

        var first = await Task.WhenAny(response.Gone, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.Same(response.Gone, first);
    }

    // The control for the test above: a response that is in time is the caller's, body readable.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_response_that_arrives_in_time_is_handed_back_undisposed(bool sentOnce)
    {
        var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(0).WithTimeout(TimeSpan.FromSeconds(60)));

        var response = await Send(handler, sentOnce ? PostStream() : Get());

        var tracked = Assert.IsType<TrackedResponse>(response);
        Assert.False(tracked.Disposed);
        Assert.Equal("body 1", await response.Content.ReadAsStringAsync());
    }

    private static readonly AsyncLocal<object?> Watched = new();

    // A request that is sent once with no breaker has nothing to retry and nothing to count, so
    // a 503 is a plain result: nothing is thrown and caught on the way to the caller. Run with a
    // token that can be cancelled and with one that cannot, because the handler keeps hold of the
    // attempt only in the first case.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_503_on_a_request_sent_once_with_no_breaker_throws_nothing_on_the_way(bool liveToken)
    {
        var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.ServiceUnavailable);
        var handler = new CaromHttpHandler(inner, Quick(0));
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        using var cts = new CancellationTokenSource();
        var token = liveToken ? cts.Token : CancellationToken.None;

        // First-chance exceptions are raised on the thread that throws, so the marker picks out
        // the ones thrown inside this test's own calls and ignores tests running beside it.
        var mine = new object();
        var thrown = 0;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> count = (_, _) =>
        {
            if (ReferenceEquals(Watched.Value, mine)) Interlocked.Increment(ref thrown);
        };
        AppDomain.CurrentDomain.FirstChanceException += count;
        try
        {
            Watched.Value = mine;

            var response = await invoker.SendAsync(PostStream(), token);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.False(Assert.IsType<TrackedResponse>(response).Disposed);
            Assert.Equal("body 1", await response.Content.ReadAsStringAsync());
            Assert.Equal(0, Volatile.Read(ref thrown));

            // The control: the same status on the retry path does throw, so the counter can see it.
            await Assert.ThrowsAsync<TransientHttpException>(() => invoker.SendAsync(Get(), token));
            Assert.True(Volatile.Read(ref thrown) > 0);
        }
        finally
        {
            Watched.Value = null;
            AppDomain.CurrentDomain.FirstChanceException -= count;
        }
    }

    [Fact]
    public async Task A_post_that_timed_out_is_not_resent_unless_marked()
    {
        var calls = 0;
        var slow = new SlowInner(() => Interlocked.Increment(ref calls));
        var handler = new CaromHttpHandler(slow, Quick(3).WithTimeout(TimeSpan.FromMilliseconds(150)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(handler, Post()));

        Assert.Equal(1, calls);
    }

    private sealed class SlowInner : HttpMessageHandler
    {
        private readonly Action _onCall;
        public SlowInner(Action onCall) => _onCall = onCall;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            _onCall();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_post_with_a_503_is_not_resent_by_default()
    {
        var inner = ScriptedHandler.Statuses(n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3));

        var response = await Send(handler, Post());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task A_post_marked_with_the_request_option_is_resent()
    {
        var inner = ScriptedHandler.Statuses(n => n <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = Post();
        request.Options.Set(CaromHttpHandler.AllowResend, true);

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task A_post_carrying_an_idempotency_key_is_resent()
    {
        var inner = ScriptedHandler.Statuses(n => n <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = Post();
        request.Headers.Add("Idempotency-Key", "abc-123");

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task The_handler_wide_flag_still_resends_a_post()
    {
        var inner = ScriptedHandler.Statuses(n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3)) { RetryNonIdempotentRequests = true };

        var response = await Send(handler, Post());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError)]
    [InlineData(HttpRequestError.NameResolutionError)]
    public async Task A_connect_failure_on_a_post_is_resent(HttpRequestError error)
    {
        var inner = new ScriptedHandler((n, _) => n == 1
            ? throw new HttpRequestException(error, "refused")
            : Task.FromResult<HttpResponseMessage>(new HttpResponseMessage(HttpStatusCode.OK)));
        var handler = new CaromHttpHandler(inner, Quick(3));

        var response = await Send(handler, Post());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task Other_request_errors_on_a_post_are_not_resent()
    {
        var inner = new ScriptedHandler((n, _) =>
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "dropped mid-exchange"));
        var handler = new CaromHttpHandler(inner, Quick(3));

        await Assert.ThrowsAsync<HttpRequestException>(() => Send(handler, Post()));

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task A_tls_failure_is_not_retried()
    {
        var inner = new ScriptedHandler((n, _) =>
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "bad certificate"));
        var handler = new CaromHttpHandler(inner, Quick(3));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Send(handler, Get()));

        Assert.Equal(HttpRequestError.SecureConnectionError, ex.HttpRequestError);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task A_marked_post_does_not_retry_a_tls_failure_either()
    {
        var inner = new ScriptedHandler((n, _) =>
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "bad certificate"));
        var handler = new CaromHttpHandler(inner, Quick(3)) { RetryNonIdempotentRequests = true };

        await Assert.ThrowsAsync<HttpRequestException>(() => Send(handler, Post()));

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Any_other_request_error_on_a_get_keeps_the_old_rule_and_is_retried()
    {
        var inner = new ScriptedHandler((n, _) => n == 1
            ? throw new HttpRequestException(HttpRequestError.Unknown, "reset")
            : Task.FromResult<HttpResponseMessage>(new HttpResponseMessage(HttpStatusCode.OK)));
        var handler = new CaromHttpHandler(inner, Quick(3));

        var response = await Send(handler, Get());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    private sealed class ForwardOnlyStream : Stream
    {
        private readonly MemoryStream _inner;
        public ForwardOnlyStream(byte[] data) => _inner = new MemoryStream(data);
        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => _inner.Read(b, o, c);
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Unbuffered_content_is_not_resent_after_a_connect_failure()
    {
        var inner = new ScriptedHandler((n, _) => n == 1
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")
            : Task.FromResult<HttpResponseMessage>(new HttpResponseMessage(HttpStatusCode.OK)));
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = new HttpRequestMessage(HttpMethod.Post, Url)
        {
            Content = new StreamContent(new ForwardOnlyStream(Encoding.UTF8.GetBytes("payload")))
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Send(handler, request));

        Assert.Equal(HttpRequestError.ConnectionError, ex.HttpRequestError);
        Assert.Equal(1, inner.Calls);
    }

    private static Cushion Breaker(string host) =>
        Cushion.ForService($"carom-http-{host}-{Guid.NewGuid():N}")
            .OpenAfter(2, 2)
            .HalfOpenAfter(TimeSpan.FromHours(1));

    private static ScriptedHandler HostScript() => new((n, req) =>
        Task.FromResult<HttpResponseMessage>(new TrackedResponse(
            req.RequestUri!.Host == "down.test" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, "x")));

    [Fact]
    public async Task The_breaker_opens_for_one_host_and_not_another()
    {
        var inner = HostScript();
        var handler = new CaromHttpHandler(inner, Quick(0)) { CushionForHost = Breaker };
        var down = new Uri("http://down.test/x");
        var up = new Uri("http://up.test/x");

        await Assert.ThrowsAsync<TransientHttpException>(() => Send(handler, new HttpRequestMessage(HttpMethod.Get, down)));
        await Assert.ThrowsAsync<TransientHttpException>(() => Send(handler, new HttpRequestMessage(HttpMethod.Get, down)));
        Assert.Equal(2, inner.Calls);

        await Assert.ThrowsAsync<CircuitOpenException>(() => Send(handler, new HttpRequestMessage(HttpMethod.Get, down)));
        Assert.Equal(2, inner.Calls);

        var response = await Send(handler, new HttpRequestMessage(HttpMethod.Get, up));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task A_returned_503_still_counts_as_a_failure_for_the_breaker()
    {
        var inner = HostScript();
        var handler = new CaromHttpHandler(inner, Quick(0)) { CushionForHost = Breaker, ReturnLastResponse = true };
        var down = new Uri("http://down.test/x");

        var first = await Send(handler, new HttpRequestMessage(HttpMethod.Get, down));
        var second = await Send(handler, new HttpRequestMessage(HttpMethod.Get, down));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        await Assert.ThrowsAsync<CircuitOpenException>(() => Send(handler, new HttpRequestMessage(HttpMethod.Get, down)));
    }

    [Fact]
    public async Task A_503_on_a_request_sent_once_still_counts_as_a_failure_for_the_breaker()
    {
        var inner = HostScript();
        var handler = new CaromHttpHandler(inner, Quick(3)) { CushionForHost = Breaker };
        var down = new Uri("http://down.test/x");

        // A forward-only body is not resendable, so this request takes the send-once path.
        Func<HttpRequestMessage> post = () => new HttpRequestMessage(HttpMethod.Post, down)
        {
            Content = new StreamContent(new ForwardOnlyStream(Encoding.UTF8.GetBytes("x")))
        };
        var first = await Send(handler, post());
        var second = await Send(handler, post());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Equal(2, inner.Calls);
        await Assert.ThrowsAsync<CircuitOpenException>(() => Send(handler, post()));
    }

    [Fact]
    public async Task The_factory_runs_once_per_host()
    {
        var inner = HostScript();
        var made = new List<string>();
        var handler = new CaromHttpHandler(inner, Quick(0))
        {
            CushionForHost = host =>
            {
                made.Add(host);
                return Breaker(host);
            }
        };
        var down = new Uri("http://down.test/x");

        // Two failures open the breaker; the factory is not asked again for the same host.
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => Send(handler, new HttpRequestMessage(HttpMethod.Get, down)));
        }

        Assert.Equal(new[] { "down.test" }, made);
    }

    [Fact]
    public async Task A_host_past_the_bound_gets_no_breaker_and_is_not_remembered()
    {
        var inner = HostScript();
        var made = new List<string>();
        var handler = new CaromHttpHandler(inner, Quick(0))
        {
            MaxCushionHosts = 1,
            CushionForHost = host =>
            {
                made.Add(host);
                return Breaker(host);
            }
        };
        var other = new Uri("http://down.test/x");

        await Send(handler, new HttpRequestMessage(HttpMethod.Get, new Uri("http://up.test/x")));
        for (var i = 0; i < 4; i++)
        {
            // No breaker for this host, so every call reaches the server and none is rejected.
            await Assert.ThrowsAsync<TransientHttpException>(() => Send(handler, new HttpRequestMessage(HttpMethod.Get, other)));
        }

        Assert.Equal(5, inner.Calls);
        Assert.Equal(new[] { "up.test" }, made);
    }

    [Fact]
    public void Max_cushion_hosts_must_be_positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaromHttpHandler { MaxCushionHosts = 0 });
    }

    private static HttpResponseMessage WithRetryAfter(RetryConditionHeaderValue value)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = value;
        return response;
    }

    [Fact]
    public void Retry_after_in_seconds_reads_as_that_wait()
    {
        var handler = new CaromHttpHandler();

        var wait = handler.ReadRetryAfter(WithRetryAfter(new RetryConditionHeaderValue(TimeSpan.FromSeconds(2))));

        Assert.Equal(TimeSpan.FromSeconds(2), wait);
    }

    [Fact]
    public void Retry_after_as_an_http_date_is_read_against_the_handler_clock()
    {
        var now = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var handler = new CaromHttpHandler { Clock = () => now };

        var future = handler.ReadRetryAfter(WithRetryAfter(new RetryConditionHeaderValue(now.AddSeconds(2))));
        var past = handler.ReadRetryAfter(WithRetryAfter(new RetryConditionHeaderValue(now.AddSeconds(-2))));

        Assert.Equal(TimeSpan.FromSeconds(2), future);
        Assert.Null(past);
    }

    [Fact]
    public void A_missing_or_unparseable_retry_after_is_no_hint()
    {
        var handler = new CaromHttpHandler();
        var garbage = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        garbage.Headers.TryAddWithoutValidation("Retry-After", "soon");

        Assert.Null(handler.ReadRetryAfter(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        Assert.Null(handler.ReadRetryAfter(garbage));
    }

    private static ScriptedHandler RetryAfterThenOk(string value) => new((n, _) =>
    {
        HttpResponseMessage response = n == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            : new HttpResponseMessage(HttpStatusCode.OK);
        if (n == 1) response.Headers.TryAddWithoutValidation("Retry-After", value);
        return Task.FromResult(response);
    });

    private static TimeSpan Gap(ScriptedHandler inner)
    {
        lock (inner.Ticks)
        {
            return TimeSpan.FromSeconds((inner.Ticks[1] - inner.Ticks[0]) / (double)Stopwatch.Frequency);
        }
    }

    [Fact]
    public async Task A_retry_after_of_two_seconds_is_waited()
    {
        var inner = RetryAfterThenOk("2");
        var handler = new CaromHttpHandler(inner, Quick(1));

        var response = await Send(handler, Get());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The computed backoff is zero here, so any wait comes from the header.
        Assert.True(Gap(inner) >= TimeSpan.FromMilliseconds(1900), $"waited {Gap(inner)}");
    }

    [Fact]
    public async Task A_retry_after_past_max_delay_is_clamped()
    {
        var inner = RetryAfterThenOk("3600");
        var handler = new CaromHttpHandler(inner, Quick(1).WithMaxDelay(TimeSpan.FromMilliseconds(200)));

        var response = await Send(handler, Get());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var gap = Gap(inner);
        Assert.True(gap >= TimeSpan.FromMilliseconds(150), $"waited {gap}");
        Assert.True(gap < TimeSpan.FromSeconds(10), $"waited {gap}");
    }

    [Fact]
    public async Task A_relative_request_uri_passes_through_with_no_breaker_factory()
    {
        var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(0));

        var response = await Send(handler, new HttpRequestMessage(HttpMethod.Get, new Uri("/rel", UriKind.Relative)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    private static HttpRequestException Refused() => new(HttpRequestError.ConnectionError, "refused");

    private static ScriptedHandler ConnectFailureThenOk(List<byte[]>? bodies = null) => new(async (n, req) =>
    {
        if (bodies != null && req.Content != null)
        {
            var bytes = await req.Content.ReadAsByteArrayAsync();
            lock (bodies) bodies.Add(bytes);
        }

        return n == 1 ? throw Refused() : new HttpResponseMessage(HttpStatusCode.OK);
    });

    [Fact]
    public async Task The_callers_predicate_can_veto_a_connect_failure_resend()
    {
        var inner = ConnectFailureThenOk();
        var handler = new CaromHttpHandler(inner, Quick(3).When(ex => false));

        await Assert.ThrowsAsync<HttpRequestException>(() => Send(handler, Post()));

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task The_callers_predicate_can_allow_a_connect_failure_resend()
    {
        var inner = ConnectFailureThenOk();
        var handler = new CaromHttpHandler(inner, Quick(3).When(ex => true));

        var response = await Send(handler, Post());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_json_post_is_resent_after_a_connect_failure_with_the_same_body()
    {
        var bodies = new List<byte[]>();
        var inner = ConnectFailureThenOk(bodies);
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = JsonContent.Create(new { name = "x", n = 3 }) };

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(2, bodies.Count);
        Assert.NotEmpty(bodies[0]);
        Assert.Equal(bodies[0], bodies[1]);
    }

    [Fact]
    public async Task A_multipart_post_of_replayable_parts_is_resent()
    {
        var bodies = new List<byte[]>();
        var inner = ConnectFailureThenOk(bodies);
        var handler = new CaromHttpHandler(inner, Quick(3));
        var form = new MultipartFormDataContent("b") { { new StringContent("v"), "field" } };
        var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = form };

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(bodies[0], bodies[1]);
    }

    [Fact]
    public async Task A_multipart_post_with_a_stream_part_is_not_resent()
    {
        var inner = ConnectFailureThenOk();
        var handler = new CaromHttpHandler(inner, Quick(3));
        var form = new MultipartFormDataContent
        {
            { new StringContent("v"), "field" },
            { new StreamContent(new ForwardOnlyStream(Encoding.UTF8.GetBytes("payload"))), "file", "f.txt" }
        };
        var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = form };

        await Assert.ThrowsAsync<HttpRequestException>(() => Send(handler, request));

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task A_nested_multipart_with_a_stream_part_is_not_resent()
    {
        var inner = ConnectFailureThenOk();
        var handler = new CaromHttpHandler(inner, Quick(3));
        var nested = new MultipartContent("mixed")
        {
            new StreamContent(new ForwardOnlyStream(Encoding.UTF8.GetBytes("payload")))
        };
        var outer = new MultipartContent("mixed") { new StringContent("v"), nested };
        var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = outer };

        await Assert.ThrowsAsync<HttpRequestException>(() => Send(handler, request));

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Parallel_first_requests_for_many_hosts_call_the_factory_only_up_to_the_bound()
    {
        var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.OK);
        var made = 0;
        var handler = new CaromHttpHandler(inner, Quick(0))
        {
            MaxCushionHosts = 10,
            CushionForHost = host =>
            {
                Interlocked.Increment(ref made);
                return Breaker(host);
            }
        };

        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
        {
            var uri = new Uri($"http://host{i}.test/x");
            (await Send(handler, new HttpRequestMessage(HttpMethod.Get, uri))).Dispose();
        })));

        Assert.Equal(10, Volatile.Read(ref made));
        Assert.Equal(200, inner.Calls);
    }

    [Fact]
    public async Task A_factory_that_throws_once_is_called_again_and_the_next_request_gets_a_breaker()
    {
        var inner = HostScript();
        var made = 0;
        var handler = new CaromHttpHandler(inner, Quick(0))
        {
            MaxCushionHosts = 1,
            CushionForHost = host =>
            {
                if (Interlocked.Increment(ref made) == 1) throw new InvalidOperationException("factory failed");
                return Breaker(host);
            }
        };
        var down = new Uri("http://down.test/x");
        HttpRequestMessage Down() => new(HttpMethod.Get, down);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(handler, Down()));
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<TransientHttpException>(() => Send(handler, Down()));
        }

        // Two failures open the breaker, so a breaker was made and kept for this host.
        await Assert.ThrowsAsync<CircuitOpenException>(() => Send(handler, Down()));
        Assert.Equal(2, made);
    }

    [Fact]
    public async Task An_empty_idempotency_key_does_not_make_a_post_resendable()
    {
        var inner = ScriptedHandler.Statuses(n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = Post();
        request.Headers.TryAddWithoutValidation("Idempotency-Key", "");

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task An_explicit_false_on_the_request_beats_the_idempotency_key()
    {
        var inner = ScriptedHandler.Statuses(n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = Post();
        request.Headers.Add("Idempotency-Key", "k");
        request.Options.Set(CaromHttpHandler.AllowResend, false);

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task An_explicit_false_on_the_request_beats_the_handler_wide_flag()
    {
        var inner = ScriptedHandler.Statuses(n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3)) { RetryNonIdempotentRequests = true };
        var request = Post();
        request.Options.Set(CaromHttpHandler.AllowResend, false);

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task The_transient_exception_carries_its_status_as_an_http_request_exception()
    {
        var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.ServiceUnavailable);
        var handler = new CaromHttpHandler(inner, Quick(1));
        HttpStatusCode? seen = null;

        try
        {
            await Send(handler, Get());
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            seen = e.StatusCode;
        }

        Assert.Equal(HttpStatusCode.ServiceUnavailable, seen);
    }

    [Fact]
    public async Task An_explicit_false_does_not_stop_a_connect_failure_resend()
    {
        var inner = ConnectFailureThenOk();
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = Post();
        request.Options.Set(CaromHttpHandler.AllowResend, false);

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_whitespace_idempotency_key_does_not_make_a_post_resendable()
    {
        var inner = ScriptedHandler.Statuses(n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var handler = new CaromHttpHandler(inner, Quick(3));
        var request = Post();
        request.Headers.TryAddWithoutValidation("Idempotency-Key", "   ");

        var response = await Send(handler, request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Threads_racing_on_one_new_host_do_not_leak_slots()
    {
        // Several first requests for host a pass the lookup together; the losers must give their
        // slot back. With a bound of 2, a leak shows up as host b being refused a breaker.
        for (var round = 0; round < 20; round++)
        {
            var inner = ScriptedHandler.Statuses(_ => HttpStatusCode.OK);
            var madeFor = new List<string>();
            var handler = new CaromHttpHandler(inner, Quick(0))
            {
                MaxCushionHosts = 2,
                CushionForHost = host =>
                {
                    lock (madeFor) madeFor.Add(host);
                    return Breaker(host);
                }
            };
            using var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
            {
                gate.Wait();
                (await Send(handler, new HttpRequestMessage(HttpMethod.Get, new Uri("http://a.test/x")))).Dispose();
            })).ToArray();
            gate.Set();
            await Task.WhenAll(tasks);

            (await Send(handler, new HttpRequestMessage(HttpMethod.Get, new Uri("http://b.test/x")))).Dispose();

            Assert.Equal(new[] { "a.test", "b.test" }, madeFor);
        }
    }
}

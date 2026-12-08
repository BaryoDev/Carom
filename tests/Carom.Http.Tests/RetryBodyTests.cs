using System.Diagnostics;
using System.Net;
using System.Text;
using Xunit;
using Carom.Http;

namespace Carom.Http.Tests;

/// <summary>
/// A retried request has to send the same body every time.
/// </summary>
/// <remarks>
/// The handler re-sends one <see cref="HttpRequestMessage"/> for every attempt. A body backed by a
/// forward-only stream is consumed by the first attempt, and the failure that follows is silent: no
/// exception, the retry simply sends nothing and the server answers an empty request.
///
/// Measured before the fix, with a forward-only stream: two calls, bodies <c>["payload", ""]</c>.
/// </remarks>
public class RetryBodyTests
{
    /// <summary>
    /// Records what each attempt actually received.
    /// </summary>
    /// <remarks>
    /// Writes the body the way the transport does. Two other approaches were tried first and each
    /// measured the test rather than the code: <c>ReadAsStringAsync</c> buffers, so a forward-only
    /// body became rewindable and the unfixed handler looked correct; <c>ReadAsStreamAsync</c>
    /// returns one cached stream, so reading it here consumed the buffer the fix installs and the
    /// fixed handler looked broken.
    /// </remarks>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly int _failFirst;
        private int _calls;

        public RecordingHandler(int failFirst) => _failFirst = failFirst;

        public int Calls => _calls;
        public List<string?> Bodies { get; } = new();
        public List<string?> ContentTypes { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _calls++;

            if (request.Content is null)
            {
                Bodies.Add(null);
            }
            else
            {
                // CopyToAsync, because that is what the transport does when it writes the body to the
                // wire. ReadAsStringAsync buffers, which would make a forward-only body rewindable and
                // hide the defect; ReadAsStreamAsync hands back one cached stream, so reading it here
                // drains the very buffer the fix creates. Both were tried and both measured the
                // harness rather than the handler.
                using var sink = new MemoryStream();
                await request.Content.CopyToAsync(sink, cancellationToken).ConfigureAwait(false);
                Bodies.Add(Encoding.UTF8.GetString(sink.ToArray()));
                ContentTypes.Add(request.Content.Headers.ContentType?.ToString());
            }

            return new HttpResponseMessage(
                _calls <= _failFirst ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        }
    }

    /// <summary>A stream that cannot be rewound, which is what makes the body unrepeatable.</summary>
    private sealed class ForwardOnlyStream : Stream
    {
        private readonly MemoryStream _inner;
        public ForwardOnlyStream(byte[] data) => _inner = new MemoryStream(data);
        public Action? OnRead { get; init; }
        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] b, int o, int c)
        {
            OnRead?.Invoke();
            return _inner.Read(b, o, c);
        }

        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    /// <summary>A body in memory that counts how often it is asked to write itself.</summary>
    private sealed class CountingContent : ByteArrayContent
    {
        public CountingContent(string body) : base(Encoding.UTF8.GetBytes(body)) { }

        public int Written { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Written++;
            return base.SerializeToStreamAsync(stream, context);
        }
    }

    /// <summary>
    /// A body that never arrives. Nothing ends the read: the handler has no token to give it.
    /// </summary>
    private sealed class StalledStream : Stream
    {
        public TaskCompletionSource<bool> ReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException("async only");
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => Stall();
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => new(Stall());
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();

        private async Task<int> Stall()
        {
            ReadStarted.TrySetResult(true);
            await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
            return 0;
        }
    }

    /// <summary>A server that never answers. The send ends only when its token is cancelled.</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>A body whose read fails, as a file on a bad disk would.</summary>
    private sealed class FailingStream : Stream
    {
        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => throw new IOException("disk read failed");
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    // No test waits this long unless the handler hangs. A fixed handler ends each call as soon as
    // its token or timeout fires, so the margin is the whole 30 seconds.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static async Task Within(Task task) =>
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(Guard)));

    private static StreamContent ForwardOnly(string body) =>
        new(new ForwardOnlyStream(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public async Task A_retried_put_sends_the_same_forward_only_body_every_time()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner });

        var response = await client.PutAsync("http://localhost/thing", ForwardOnly("payload"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
    }

    [Fact]
    public async Task The_body_survives_more_than_one_retry()
    {
        var inner = new RecordingHandler(failFirst: 2);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner });

        await client.PutAsync("http://localhost/thing", ForwardOnly("payload"));

        Assert.Equal(3, inner.Calls);
        Assert.All(inner.Bodies, b => Assert.Equal("payload", b));
    }

    /// <summary>
    /// The positive control. Without it, every assertion above is satisfied by a handler that never
    /// retries at all, since one attempt trivially sends the right body once.
    /// </summary>
    [Fact]
    public async Task A_request_that_succeeds_first_time_is_sent_once()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner });

        await client.PutAsync("http://localhost/thing", ForwardOnly("payload"));

        Assert.Equal(1, inner.Calls);
        Assert.Equal(new[] { "payload" }, inner.Bodies);
    }

    /// <summary>
    /// POST is not retried unless asked for, so its body is never at risk by default.
    /// </summary>
    [Fact]
    public async Task A_post_is_not_retried_by_default()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner });

        var response = await client.PostAsync("http://localhost/thing", ForwardOnly("payload"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    /// <summary>
    /// A body over the buffer bound is sent once rather than refused.
    /// </summary>
    /// <remarks>
    /// Making a forward-only body replayable means holding it in memory, so an unbounded upload
    /// would be buffered whole on the way to a request that may succeed first time. Over the bound
    /// the retry is skipped, which is what would have happened before any buffering existed.
    /// Refusing the call instead would turn a memory concern into an outage.
    /// </remarks>
    [Fact]
    public async Task A_body_over_the_buffer_bound_is_sent_once_and_not_retried()
    {
        var inner = new RecordingHandler(failFirst: 1);
        var handler = new CaromHttpHandler { InnerHandler = inner, MaxRetryBufferBytes = 8 };
        using var client = new HttpClient(handler);

        // StringContent declares Content-Length, so the handler can tell it is oversize before
        // touching the body and send it once intact. A forward-only body with no declared length
        // cannot be checked in advance; that case is covered below.
        const string body = "a body comfortably over eight bytes";
        var response = await client.PutAsync("http://localhost/thing", new StringContent(body));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, inner.Calls);

        // The body matters as much as the count. Skipping the retry is only correct if the one
        // request that does go out carries the whole body; asserting the count alone would pass on
        // an empty or truncated send, which is the defect this file exists to catch.
        Assert.Equal(new[] { body }, inner.Bodies);
    }

    /// <summary>
    /// An oversize body of unknown length reports why rather than sending a truncated one.
    /// </summary>
    /// <remarks>
    /// LoadIntoBufferAsync partially consumes the stream before throwing on overflow, so there is no
    /// unbuffered send to fall back to: the body is already damaged. Discovered by testing the
    /// fallback, which failed with "The stream was already consumed."
    /// </remarks>
    [Fact]
    public async Task An_oversize_body_of_unknown_length_reports_why()
    {
        var inner = new RecordingHandler(failFirst: 1);
        var handler = new CaromHttpHandler { InnerHandler = inner, MaxRetryBufferBytes = 8 };
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PutAsync("http://localhost/thing", ForwardOnly("a body comfortably over eight bytes")));

        Assert.Contains("MaxRetryBufferBytes", ex.Message);
    }

    /// <summary>
    /// The control for the bound: a body under it still retries.
    /// </summary>
    /// <remarks>
    /// Without this, the test above is satisfied by a handler that never retries anything.
    /// </remarks>
    [Fact]
    public async Task A_body_under_the_buffer_bound_still_retries()
    {
        var inner = new RecordingHandler(failFirst: 1);
        var handler = new CaromHttpHandler { InnerHandler = inner, MaxRetryBufferBytes = 1024 };
        using var client = new HttpClient(handler);

        await client.PutAsync("http://localhost/thing", ForwardOnly("payload"));

        Assert.Equal(2, inner.Calls);
        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
    }

    [Fact]
    public async Task A_post_that_opts_in_keeps_its_body_across_retries()
    {
        var inner = new RecordingHandler(failFirst: 1);
        var handler = new CaromHttpHandler { InnerHandler = inner, RetryNonIdempotentRequests = true };
        using var client = new HttpClient(handler);

        await client.PostAsync("http://localhost/thing", ForwardOnly("payload"));

        Assert.Equal(2, inner.Calls);
        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
    }

    /// <summary>
    /// The wait for the body ends when the caller cancels, so the call ends too.
    /// </summary>
    /// <remarks>
    /// Measured before the fix: the call was still running 3 seconds after the caller cancelled.
    /// </remarks>
    [Fact]
    public async Task Buffering_the_body_stops_when_the_caller_cancels()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var cts = new CancellationTokenSource();
        var body = new StalledStream();

        var call = client.PutAsync("http://localhost/thing", new StreamContent(body), cts.Token);
        await Within(body.ReadStarted.Task);
        cts.Cancel();

        await Within(call);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// HttpClient.Timeout cancels the token the handler is given, so it ends the wait too.
    /// </summary>
    [Fact]
    public async Task Buffering_the_body_stops_at_the_http_client_timeout()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner })
        {
            Timeout = TimeSpan.FromMilliseconds(200)
        };

        var call = client.PutAsync(
            "http://localhost/thing", new StreamContent(new StalledStream()));

        await Within(call);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// The Bounce timeout covers the wait for the body.
    /// </summary>
    [Fact]
    public async Task Buffering_the_body_stops_at_the_bounce_timeout()
    {
        var inner = new RecordingHandler(failFirst: 0);
        var timeout = TimeSpan.FromMilliseconds(200);
        using var client = new HttpClient(new CaromHttpHandler(inner, Bounce.Times(2).WithTimeout(timeout)))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var call = client.PutAsync(
            "http://localhost/thing", new StreamContent(new StalledStream()));

        // Any cancellation will do. Nothing but the Bounce timeout can end this call, and a
        // runner that stalls past 200 ms gets a plain OperationCanceledException from core.
        await Within(call);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// The Bounce timeout is one budget for the read and the send. A body that used it all up, or
    /// left less than a millisecond of it, leaves nothing for the send, so the request is not sent.
    /// </summary>
    /// <remarks>
    /// The handler's clock is moved by the read, so no real time passes and nothing here waits.
    /// The last two rows are there because a remainder under a millisecond sets a zero timer.
    /// Measured with one tick left and the request sent anyway: 1 call in 3000 ended in a plain
    /// OperationCanceledException.
    /// </remarks>
    [Theory]
    [InlineData(0.0)]
    [InlineData(0.001)]
    [InlineData(0.5)]
    public async Task Time_spent_buffering_the_body_comes_out_of_the_bounce_timeout(double millisecondsLeft)
    {
        long now = 0;
        var afterTheRead = 60 * Stopwatch.Frequency - (long)(millisecondsLeft * Stopwatch.Frequency / 1000);
        var inner = new RecordingHandler(failFirst: 0);
        var timeout = TimeSpan.FromSeconds(60);
        var handler = new CaromHttpHandler(inner, Bounce.Times(2).WithTimeout(timeout))
        {
            Timestamp = () => Volatile.Read(ref now)
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var body = new ForwardOnlyStream(Encoding.UTF8.GetBytes("payload"))
        {
            OnRead = () => Volatile.Write(ref now, afterTheRead)
        };

        var ex = await Assert.ThrowsAsync<TimeoutRejectedException>(() =>
            client.PutAsync("http://localhost/thing", new StreamContent(body)));

        Assert.Equal(timeout, ex.Timeout);
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// The send gets what the body left of the timeout, and the exception still names the timeout
    /// that was configured.
    /// </summary>
    /// <remarks>
    /// On the handler's clock the read takes all but one second of a 60 second timeout, so the
    /// send against a server that never answers is cut after one second. With a full timeout for
    /// the send the call would run for 60 seconds and the guard would fail it. The exact exception
    /// type is the point here, so it is asserted, and the second of real time is there so that only
    /// a runner stalled for longer than that could turn it into a plain cancellation.
    /// </remarks>
    [Fact]
    public async Task A_send_cut_short_after_a_slow_body_reports_the_configured_timeout()
    {
        long now = 0;
        var inner = new HangingHandler();
        var timeout = TimeSpan.FromSeconds(60);
        var handler = new CaromHttpHandler(inner, Bounce.Times(2).WithTimeout(timeout))
        {
            Timestamp = () => Volatile.Read(ref now)
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var body = new ForwardOnlyStream(Encoding.UTF8.GetBytes("payload"))
        {
            OnRead = () => Volatile.Write(ref now, 59 * Stopwatch.Frequency)
        };

        var call = client.PutAsync("http://localhost/thing", new StreamContent(body));

        await Within(call);
        var ex = await Assert.ThrowsAsync<TimeoutRejectedException>(() => call);
        Assert.Equal(timeout, ex.Timeout);
        Assert.Equal(1, inner.Calls);
    }

    /// <summary>
    /// Only a body that is too big is reported as too big.
    /// </summary>
    /// <remarks>
    /// Measured before the fix: a stream that threw on its first read was reported as "exceeded
    /// MaxRetryBufferBytes (1048576)", for a body that never produced a byte.
    /// </remarks>
    [Fact]
    public async Task A_body_read_error_is_not_reported_as_a_size_overflow()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PutAsync("http://localhost/thing", new StreamContent(new FailingStream())));

        Assert.DoesNotContain("MaxRetryBufferBytes", ex.Message);
        var cause = Assert.IsType<IOException>(ex.InnerException);
        Assert.Equal("disk read failed", cause.Message);
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// The bound is inclusive: a body of exactly that many bytes is buffered and retried.
    /// </summary>
    [Fact]
    public async Task A_body_exactly_at_the_buffer_bound_still_retries()
    {
        var inner = new RecordingHandler(failFirst: 1);
        var handler = new CaromHttpHandler { InnerHandler = inner, MaxRetryBufferBytes = 8 };
        using var client = new HttpClient(handler);

        await client.PutAsync("http://localhost/thing", ForwardOnly("12345678"));

        Assert.Equal(new[] { "12345678", "12345678" }, inner.Bodies);
    }

    /// <summary>
    /// A bound that cannot work is refused when it is set, not on every request after.
    /// </summary>
    /// <remarks>
    /// Measured before the fix: long.MaxValue failed every request that had a body with
    /// ArgumentOutOfRangeException, and -1 failed every body of unknown length with "exceeded
    /// MaxRetryBufferBytes (-1)".
    /// </remarks>
    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    [InlineData(int.MaxValue + 1L)]
    [InlineData(long.MaxValue)]
    public void Max_retry_buffer_bytes_must_be_between_zero_and_int_max(long value)
    {
        var handler = new CaromHttpHandler();

        Assert.Throws<ArgumentOutOfRangeException>(() => handler.MaxRetryBufferBytes = value);

        Assert.Equal(1024 * 1024, handler.MaxRetryBufferBytes);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData((long)int.MaxValue)]
    public void Max_retry_buffer_bytes_accepts_both_ends_of_the_range(long value)
    {
        var handler = new CaromHttpHandler { MaxRetryBufferBytes = value };

        Assert.Equal(value, handler.MaxRetryBufferBytes);
    }

    /// <summary>
    /// Zero stays a valid bound and means no body is buffered: a body with a declared length is
    /// sent once, and a body of unknown length cannot be sent.
    /// </summary>
    [Fact]
    public async Task A_bound_of_zero_buffers_no_body()
    {
        var inner = new RecordingHandler(failFirst: 1);
        var handler = new CaromHttpHandler { InnerHandler = inner, MaxRetryBufferBytes = 0 };
        using var client = new HttpClient(handler);

        var response = await client.PutAsync("http://localhost/thing", new StringContent("payload"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(new[] { "payload" }, inner.Bodies);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PutAsync("http://localhost/thing", ForwardOnly("payload")));

        Assert.Contains("MaxRetryBufferBytes (0)", ex.Message);
        Assert.Equal(1, inner.Calls);
    }

    /// <summary>
    /// A buffered body carries its content headers on every attempt.
    /// </summary>
    [Fact]
    public async Task A_buffered_body_keeps_its_content_headers_on_every_attempt()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var client = new HttpClient(new CaromHttpHandler { InnerHandler = inner });
        var content = ForwardOnly("payload");
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-thing");

        await client.PutAsync("http://localhost/thing", content);

        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
        Assert.Equal(new[] { "application/x-thing", "application/x-thing" }, inner.ContentTypes);
    }

    /// <summary>
    /// Buffering happens inside the caller's own content. The request keeps that instance, and
    /// the caller can still read it and see its length after the send.
    /// </summary>
    [Fact]
    public async Task A_buffered_stream_body_stays_the_callers_content_and_can_be_read_again()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        var content = ForwardOnly("payload");
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = content };

        await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(2, inner.Calls);
        Assert.Same(content, request.Content);
        Assert.Equal(7, content.Headers.ContentLength);
        Assert.Equal("payload", await content.ReadAsStringAsync());
    }

    /// <summary>
    /// A body that is already in memory is not copied. Every attempt writes it from the caller's
    /// own content.
    /// </summary>
    /// <remarks>
    /// Measured before: the content wrote itself once, into its buffer, and both attempts were
    /// sent from that.
    /// </remarks>
    [Fact]
    public async Task A_body_already_in_memory_is_sent_again_as_it_is()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        var content = new CountingContent("payload");
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = content };

        await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
        Assert.Same(content, request.Content);
        Assert.Equal(2, content.Written);
    }

    /// <summary>
    /// A JSON body has no length until it is buffered, so it still goes through the buffer and is
    /// still held to the bound.
    /// </summary>
    [Fact]
    public async Task A_json_body_over_the_buffer_bound_still_reports_why()
    {
        var inner = new RecordingHandler(failFirst: 1);
        var handler = new CaromHttpHandler { InnerHandler = inner, MaxRetryBufferBytes = 8 };
        using var client = new HttpClient(handler);
        var content = System.Net.Http.Json.JsonContent.Create(new { text = "a body comfortably over eight bytes" });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PutAsync("http://localhost/thing", content));

        Assert.Contains("MaxRetryBufferBytes", ex.Message);
        Assert.Equal(0, inner.Calls);
    }
}

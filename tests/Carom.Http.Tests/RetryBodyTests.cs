using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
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

        /// <summary>Runs after an attempt's body has been read, with the attempt's number.</summary>
        public Action<int>? AfterRead { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Two sends of one content can reach this at the same time, so the count and the
            // lists are kept safe for that.
            var call = Interlocked.Increment(ref _calls);

            if (request.Content is null)
            {
                lock (Bodies) Bodies.Add(null);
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
                lock (Bodies)
                {
                    Bodies.Add(Encoding.UTF8.GetString(sink.ToArray()));
                    ContentTypes.Add(request.Content.Headers.ContentType?.ToString());
                }

                AfterRead?.Invoke(call);
            }

            return new HttpResponseMessage(
                call <= _failFirst ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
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

    /// <summary>A subclass of an in-memory content that counts how often it is asked to write itself.</summary>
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

    /// <summary>A subclass of an in-memory content that writes its bytes the first time only.</summary>
    private sealed class WriteOnceContent : ByteArrayContent
    {
        private bool _written;
        public WriteOnceContent(string body) : base(Encoding.UTF8.GetBytes(body)) { }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            if (_written) return Task.CompletedTask;
            _written = true;
            return base.SerializeToStreamAsync(stream, context);
        }
    }

    private sealed class StringSubclass : StringContent
    {
        public StringSubclass(string body) : base(body) { }
    }

    private sealed class MultipartSubclass : MultipartContent
    {
    }

    /// <summary>
    /// A body that never arrives. Nothing ends the read: the handler has no token to give it, and
    /// the stream records Dispose but does not act on it.
    /// </summary>
    private sealed class StalledStream : Stream
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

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

    /// <summary>
    /// A seekable body whose first read waits until the test lets it go. It counts its reads.
    /// </summary>
    private sealed class GatedStream : Stream
    {
        private readonly MemoryStream _inner;
        private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public GatedStream(string body) => _inner = new MemoryStream(Encoding.UTF8.GetBytes(body));

        public int Reads => Volatile.Read(ref _reads);
        public bool Disposed { get; private set; }
        public void Release() => _gate.TrySetResult(true);

        /// <summary>Thrown by Dispose, as a stream that fails to close would.</summary>
        public Exception? DisposeError { get; init; }

        /// <summary>Completes when a read has reported the end of the body.</summary>
        public TaskCompletionSource<bool> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanSeek => true;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException("async only");
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => Next(b.AsMemory(o, c));
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => new(Next(b));
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => _inner.Seek(o, s);
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing && DisposeError != null) throw DisposeError;
            base.Dispose(disposing);
        }

        private async Task<int> Next(Memory<byte> into)
        {
            Interlocked.Increment(ref _reads);
            await _gate.Task.ConfigureAwait(false);
            var read = _inner.Read(into.Span);
            if (read == 0) Ended.TrySetResult(true);
            return read;
        }
    }

    /// <summary>
    /// A content whose serializer blocks its caller until the test lets it go, then writes the
    /// body. It counts how often it is asked to write itself.
    /// </summary>
    private sealed class BlockingContent : HttpContent
    {
        private readonly byte[] _body;
        private int _calls;

        public BlockingContent(string body) => _body = Encoding.UTF8.GetBytes(body);

        public int Calls => Volatile.Read(ref _calls);
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim EnteredAgain { get; } = new();
        public ManualResetEventSlim Gate { get; } = new();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            if (Interlocked.Increment(ref _calls) == 1) Entered.Set(); else EnteredAgain.Set();
            Gate.Wait();
            stream.Write(_body, 0, _body.Length);
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>
    /// A body whose first read runs a step and then waits until the test makes it fail.
    /// </summary>
    private sealed class DoomedStream : Stream
    {
        private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _onFirstRead;

        public DoomedStream(Action onFirstRead) => _onFirstRead = onFirstRead;

        public void Fail(Exception error) => _read.TrySetException(error);

        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException("async only");
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => Next();
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => new(Next());
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();

        private Task<int> Next()
        {
            Interlocked.Exchange(ref _onFirstRead, null)?.Invoke();
            return _read.Task;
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
    /// A body that is already in memory is not copied. Every attempt writes the caller's own bytes,
    /// so a change made to them between two attempts shows in the second.
    /// </summary>
    /// <remarks>
    /// Measured before: the bytes were copied into a buffer before the first attempt, and both
    /// attempts were sent from the copy.
    /// </remarks>
    [Fact]
    public async Task A_body_already_in_memory_is_sent_again_as_it_is()
    {
        var bytes = Encoding.UTF8.GetBytes("payload");
        var inner = new RecordingHandler(failFirst: 1)
        {
            AfterRead = attempt => { if (attempt == 1) bytes[0] = (byte)'P'; }
        };
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        var content = new ByteArrayContent(bytes);
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = content };

        await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(new[] { "payload", "Payload" }, inner.Bodies);
        Assert.Same(content, request.Content);
    }

    public static TheoryData<string, bool> Contents => new()
    {
        { "ByteArrayContent", true },
        { "StringContent", true },
        { "FormUrlEncodedContent", true },
        { "ReadOnlyMemoryContent", true },
        { "MultipartContent of those", true },
        { "MultipartFormDataContent of those", true },
        { "multipart inside a multipart", true },
        { "ByteArrayContent subclass", false },
        { "StringContent subclass", false },
        { "MultipartContent subclass", false },
        { "StreamContent", false },
        { "JsonContent", false },
        { "multipart with a stream part", false },
        { "multipart with a subclass part", false },
        { "multipart inside a multipart, with a stream part", false },
    };

    private static HttpContent Make(string kind) => kind switch
    {
        "ByteArrayContent" => new ByteArrayContent(new byte[] { 1, 2, 3 }),
        "StringContent" => new StringContent("payload"),
        "FormUrlEncodedContent" => new FormUrlEncodedContent(new Dictionary<string, string> { ["a"] = "b" }),
        "ReadOnlyMemoryContent" => new ReadOnlyMemoryContent(new byte[] { 1, 2, 3 }),
        "MultipartContent of those" => new MultipartContent("mixed", "b") { new StringContent("one"), new ByteArrayContent(new byte[] { 2 }) },
        "MultipartFormDataContent of those" => new MultipartFormDataContent("b") { { new StringContent("one"), "a" } },
        "multipart inside a multipart" => new MultipartContent("mixed", "b") { new MultipartContent("mixed", "c") { new StringContent("one") } },
        "ByteArrayContent subclass" => new CountingContent("payload"),
        "StringContent subclass" => new StringSubclass("payload"),
        "MultipartContent subclass" => new MultipartSubclass { new StringContent("one") },
        "StreamContent" => new StreamContent(new MemoryStream(new byte[] { 1, 2, 3 })),
        "JsonContent" => JsonContent.Create(new { a = 1 }),
        "multipart with a stream part" => new MultipartFormDataContent("b") { { new StringContent("one"), "a" }, { ForwardOnly("payload"), "f" } },
        "multipart with a subclass part" => new MultipartContent("mixed", "b") { new StringContent("one"), new CountingContent("payload") },
        "multipart inside a multipart, with a stream part" => new MultipartContent("mixed", "b") { new MultipartContent("mixed", "c") { ForwardOnly("payload") } },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>
    /// Only the framework's own in-memory contents are sent again without a buffer. A subclass can
    /// write once or stream, so it is buffered, and so is a multipart that holds anything else.
    /// </summary>
    [Theory]
    [MemberData(nameof(Contents))]
    public void Only_the_frameworks_own_in_memory_contents_skip_the_buffer(string kind, bool inMemory)
    {
        using var content = Make(kind);

        Assert.Equal(inMemory, CaromHttpHandler.IsInMemory(content));
    }

    /// <summary>
    /// A subclass of an in-memory content is buffered, so it is asked to write itself once and
    /// every attempt carries the body.
    /// </summary>
    /// <remarks>
    /// Measured before, with a subclass that writes only the first time it is asked: bodies
    /// <c>["payload", ""]</c>, and the server answered the empty one.
    /// </remarks>
    [Fact]
    public async Task A_subclass_of_an_in_memory_content_is_buffered_like_any_other_body()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        var once = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = new WriteOnceContent("payload") };

        await invoker.SendAsync(once, CancellationToken.None);

        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);

        var again = new RecordingHandler(failFirst: 1);
        using var second = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = again });
        var counting = new CountingContent("payload");
        await second.SendAsync(
            new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = counting },
            CancellationToken.None);

        Assert.Equal(new[] { "payload", "payload" }, again.Bodies);
        Assert.Equal(1, counting.Written);
    }

    /// <summary>
    /// A multipart body with a stream part cannot be written twice, so the whole of it is buffered
    /// and both attempts carry the same bytes.
    /// </summary>
    [Fact]
    public async Task A_multipart_body_with_a_stream_part_is_sent_whole_on_every_attempt()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        var content = new MultipartFormDataContent("boundary")
        {
            { new StringContent("one"), "a" },
            { ForwardOnly("payload"), "file" },
        };
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = content };

        await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(2, inner.Calls);
        Assert.Contains("payload", inner.Bodies[0]);
        Assert.Equal(inner.Bodies[0], inner.Bodies[1]);
    }

    /// <summary>
    /// When the wait for a body is given up while it is still being read, the content is disposed.
    /// Sending it again throws. It never goes out with part of a body.
    /// </summary>
    /// <remarks>
    /// The stream here ignores Dispose, so its read is still running when the content is sent
    /// again. Measured before, with a seekable stream and a second send while the first read was
    /// still waiting: the two reads split the stream, and a chunked request reached the server with
    /// 131,072 of 262,144 bytes and was answered 200.
    /// </remarks>
    [Fact]
    public async Task A_body_read_that_was_given_up_disposes_the_content_and_a_resend_throws()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        using var cts = new CancellationTokenSource();
        var body = new StalledStream();
        var content = new StreamContent(body);
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = content };

        var call = invoker.SendAsync(request, cts.Token);
        await Within(body.ReadStarted.Task);
        cts.Cancel();
        await Within(call);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.True(body.Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.SendAsync(request, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = content },
            CancellationToken.None));
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// A body that loads in time is left as it is, also when the wait for it could have been cut.
    /// </summary>
    [Fact]
    public async Task A_body_that_loads_in_time_is_not_disposed()
    {
        var inner = new RecordingHandler(failFirst: 1);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        using var cts = new CancellationTokenSource();
        var body = new GatedStream("payload");
        var content = new StreamContent(body);
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = content };

        var call = invoker.SendAsync(request, cts.Token);
        body.Release();
        await Within(call);
        await call;

        Assert.False(body.Disposed);
        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
        Assert.Equal("payload", await content.ReadAsStringAsync());
    }

    /// <summary>
    /// A content that is still being loaded is not loaded a second time. A second send waits for
    /// the read that is under way, and both go out with the whole body.
    /// </summary>
    /// <remarks>
    /// Measured before: the second send rewound the stream and started its own read beside the
    /// first one, 2 reads where there is 1 now.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_send_while_the_body_is_still_loading_waits_for_the_same_read(bool liveToken)
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        using var cts = new CancellationTokenSource();
        var body = new GatedStream("payload");
        var content = new StreamContent(body);
        HttpRequestMessage Request() => new(HttpMethod.Put, "http://localhost/thing") { Content = content };

        var first = invoker.SendAsync(Request(), cts.Token);
        var second = invoker.SendAsync(Request(), liveToken ? cts.Token : CancellationToken.None);

        // Each send runs on this thread up to its first wait, so both are waiting by now.
        Assert.Equal(1, body.Reads);

        body.Release();
        await Within(Task.WhenAll(first, second));
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second).StatusCode);
        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
        Assert.False(body.Disposed);
    }

    /// <summary>
    /// A content whose read was given up is never sent again, also when disposing it failed and
    /// the read then ended well.
    /// </summary>
    /// <remarks>
    /// StreamContent disposes its stream before it marks itself disposed, so a stream whose
    /// Dispose throws leaves the content usable. Measured before, once the read had finished: the
    /// second send went out with the whole body and was answered 200.
    /// </remarks>
    [Fact]
    public async Task A_content_whose_read_was_given_up_stays_unusable_when_its_stream_fails_to_dispose()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        using var cts = new CancellationTokenSource();
        var body = new GatedStream("payload") { DisposeError = new IOException("dispose failed") };
        var content = new StreamContent(body);
        HttpRequestMessage Request() => new(HttpMethod.Put, "http://localhost/thing") { Content = content };

        var call = invoker.SendAsync(Request(), cts.Token);
        Assert.Equal(1, body.Reads);
        cts.Cancel();
        await Within(call);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(body.Disposed);

        // The read that was left behind now ends well. The load finishes on the pool just after
        // the last read, so it is given a moment.
        body.Release();
        await Within(body.Ended.Task);
        await Task.Delay(100);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.SendAsync(Request(), CancellationToken.None));
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// Two threads that send one content at the same moment load it once. The second waits for
    /// the first to start its read, then goes out with the same whole body.
    /// </summary>
    /// <remarks>
    /// HttpContent is not made for this, and LoadIntoBufferAsync itself does not guard against
    /// it, but the handler says a content is not loaded a second time while a load is under way.
    /// Measured before, with the first serializer held on its thread: the second send entered the
    /// serializer beside it, 2 calls where there is 1 now. The half second is how long the test
    /// gives the second send to get that far, and it is only waited out when the handler holds
    /// the second send back.
    /// </remarks>
    [Fact]
    public async Task Two_sends_of_one_content_at_the_same_moment_load_it_once()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        var content = new BlockingContent("payload");
        HttpRequestMessage Request() => new(HttpMethod.Put, "http://localhost/thing") { Content = content };

        // Each send runs on its own thread up to its first wait, which is inside the serializer.
        Task<HttpResponseMessage>? first = null, second = null;
        var one = new Thread(() => first = invoker.SendAsync(Request(), CancellationToken.None)) { IsBackground = true };
        var two = new Thread(() => second = invoker.SendAsync(Request(), CancellationToken.None)) { IsBackground = true };
        try
        {
            one.Start();
            Assert.True(content.Entered.Wait(Guard));
            two.Start();
            content.EnteredAgain.Wait(TimeSpan.FromMilliseconds(500));
        }
        finally
        {
            content.Gate.Set();
        }

        Assert.True(one.Join(Guard));
        Assert.True(two.Join(Guard));
        await Within(Task.WhenAll(first!, second!));
        Assert.Equal(1, content.Calls);
        Assert.Equal(HttpStatusCode.OK, (await first!).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second!).StatusCode);
        Assert.Equal(new[] { "payload", "payload" }, inner.Bodies);
    }

    /// <summary>
    /// The time a serializer takes before its first wait comes out of the wait for the body.
    /// </summary>
    /// <remarks>
    /// LoadIntoBufferAsync runs the serializer on the caller's thread until it first waits, and
    /// only then is there a task to wait for. On the handler's clock that part takes all but one
    /// second of a 60 second timeout here, and the body never arrives, so the wait is cut after
    /// one second. Measured before with real time, a 500 ms timeout and a serializer that held
    /// its caller for 400 ms: the call ended after 910 ms. With the full timeout for the wait
    /// this test would run 60 seconds and the guard would fail it.
    /// </remarks>
    [Fact]
    public async Task Time_the_serializer_takes_before_its_first_wait_comes_out_of_the_wait_for_the_body()
    {
        long now = 0;
        var inner = new RecordingHandler(failFirst: 0);
        var timeout = TimeSpan.FromSeconds(60);
        var handler = new CaromHttpHandler(inner, Bounce.Times(2).WithTimeout(timeout))
        {
            Timestamp = () => Volatile.Read(ref now)
        };
        using var invoker = new HttpMessageInvoker(handler);
        var body = new DoomedStream(() => Volatile.Write(ref now, 59 * Stopwatch.Frequency));
        var content = new StreamContent(body);
        HttpRequestMessage Request() => new(HttpMethod.Put, "http://localhost/thing") { Content = content };

        var call = invoker.SendAsync(Request(), CancellationToken.None);

        await Within(call);
        var ex = await Assert.ThrowsAsync<TimeoutRejectedException>(() => call);
        Assert.Equal(timeout, ex.Timeout);
        Assert.True(body.Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.SendAsync(Request(), CancellationToken.None));
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// A serializer that uses up the timeout before its first wait leaves no wait at all: the
    /// read is given up at once, as it is when the wait runs out.
    /// </summary>
    /// <remarks>
    /// The last row is there because a remainder under a millisecond sets a zero timer.
    /// </remarks>
    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    public async Task A_serializer_that_uses_up_the_bounce_timeout_leaves_no_wait_for_the_body(double millisecondsLeft)
    {
        long now = 0;
        var afterTheSerializer = 60 * Stopwatch.Frequency - (long)(millisecondsLeft * Stopwatch.Frequency / 1000);
        var inner = new RecordingHandler(failFirst: 0);
        var timeout = TimeSpan.FromSeconds(60);
        var handler = new CaromHttpHandler(inner, Bounce.Times(2).WithTimeout(timeout))
        {
            Timestamp = () => Volatile.Read(ref now)
        };
        using var invoker = new HttpMessageInvoker(handler);
        var body = new DoomedStream(() => Volatile.Write(ref now, afterTheSerializer));
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = new StreamContent(body) };

        // Nothing is waited for, so the call is over by the time SendAsync returns.
        var call = invoker.SendAsync(request, CancellationToken.None);
        Assert.True(call.IsCompleted);

        var ex = await Assert.ThrowsAsync<TimeoutRejectedException>(() => call);
        Assert.Equal(timeout, ex.Timeout);
        Assert.True(body.Disposed);
        Assert.Equal(0, inner.Calls);
    }

    /// <summary>
    /// A token that is already cancelled ends the call before the body is touched.
    /// </summary>
    /// <remarks>
    /// Measured before: the read was started on the caller's stream and left behind.
    /// </remarks>
    [Fact]
    public async Task A_token_cancelled_before_the_call_starts_no_read()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var body = new StalledStream();
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = new StreamContent(body) };

        // A handler that started the read and waited for it would never come back from this body.
        var call = invoker.SendAsync(request, cts.Token);
        await Within(call);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.False(body.ReadStarted.Task.IsCompleted);
        Assert.False(body.Disposed);
        Assert.Equal(0, inner.Calls);
    }

    // Sends a body whose first read cancels the caller's token, so the wait is given up before it
    // starts. Kept in its own method so nothing here keeps the request or its content alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<DoomedStream> SendABodyThatIsGivenUpAtOnce()
    {
        var inner = new RecordingHandler(failFirst: 0);
        using var invoker = new HttpMessageInvoker(new CaromHttpHandler { InnerHandler = inner });
        using var cts = new CancellationTokenSource();
        var body = new DoomedStream(cts.Cancel);
        var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost/thing") { Content = new StreamContent(body) };

        var call = invoker.SendAsync(request, cts.Token);
        await Within(call);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, inner.Calls);
        return body;
    }

    /// <summary>
    /// A read that fails after the handler gave up on it has its failure looked at, so it does not
    /// come back later as an unobserved task exception.
    /// </summary>
    /// <remarks>
    /// The token is cancelled from inside the first read. Core then ends the wait without ever
    /// looking at the read, so only the handler's own observer sees the failure. Measured with that
    /// observer taken out: one UnobservedTaskException per read.
    /// </remarks>
    [Fact]
    public async Task A_read_that_fails_after_it_was_given_up_is_observed()
    {
        var marker = "given up " + Guid.NewGuid().ToString("N");
        var seen = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> count = (_, e) =>
        {
            if (e.Exception.ToString().Contains(marker)) Interlocked.Increment(ref seen);
        };
        TaskScheduler.UnobservedTaskException += count;
        try
        {
            for (var i = 0; i < 5; i++)
            {
                var body = await SendABodyThatIsGivenUpAtOnce();
                body.Fail(new IOException(marker));
            }

            // The failed reads finish on the pool. Give them a turn, then let the finalizers run.
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(50);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.Equal(0, Volatile.Read(ref seen));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= count;
        }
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

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Sightline.App;
using Sightline.Core;
using Xunit;

namespace Sightline.Windows.Tests;

/// <summary>
/// Protocol v1 native-host tests: framing round-trips over in-memory pipe
/// streams with a fake <see cref="IDesktopObserver"/>, so no real window is
/// needed. The pipe stays open while a request is in flight (like a live
/// browser connection) and is closed to signal stdin EOF/disconnect.
/// </summary>
public sealed class NativeHostTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private static byte[] FrameBytes(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));
        return frame;
    }

    private static byte[] HeaderBytes(uint length)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, length);
        return header;
    }

    private static List<JsonElement> ParseFrames(byte[] bytes)
    {
        var frames = new List<JsonElement>();
        var offset = 0;
        while (offset < bytes.Length)
        {
            Assert.True(bytes.Length - offset >= 4, "truncated frame header in host output");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            Assert.True(length > 0 && length <= NativeHost.MaxOutboundBytes, "host output frame exceeds outbound cap");
            Assert.True(bytes.Length - offset - 4 >= (int)length, "truncated frame body in host output");
            using var document = JsonDocument.Parse(bytes.AsMemory(offset + 4, (int)length));
            frames.Add(document.RootElement.Clone());
            offset += 4 + (int)length;
        }

        return frames;
    }

    private static async Task<List<JsonElement>> WaitForFramesAsync(
        LockedBufferStream output, int expectedCount)
    {
        var deadline = DateTime.UtcNow + TestTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = output.Snapshot();
            if (TryParseFrames(snapshot, out var frames) && frames.Count >= expectedCount)
                return frames;

            await Task.Delay(5);
        }

        throw new TimeoutException($"host did not produce {expectedCount} frame(s) within {TestTimeout}");
    }

    private static bool TryParseFrames(byte[] bytes, out List<JsonElement> frames)
    {
        frames = [];
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < 4) return false;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            if (length == 0 || length > NativeHost.MaxOutboundBytes) return false;
            if (bytes.Length - offset - 4 < (int)length) return false;
            using var document = JsonDocument.Parse(bytes.AsMemory(offset + 4, (int)length));
            frames.Add(document.RootElement.Clone());
            offset += 4 + (int)length;
        }

        return true;
    }

    private sealed class Harness : IDisposable
    {
        public required PipeInputStream Input { get; init; }
        public required LockedBufferStream Output { get; init; }
        public required StringWriter Diagnostics { get; init; }
        public required Task<int> Run { get; init; }

        public void Send(string json) => Input.WriteChunk(FrameBytes(json));

        public void SendRaw(byte[] bytes) => Input.WriteChunk(bytes);

        public async Task<int> StopAsync()
        {
            Input.CloseWriter();
            return await Run.WaitAsync(TestTimeout);
        }

        public void Dispose()
        {
            Input.CloseWriter();
            Input.Dispose();
            Output.Dispose();
            Diagnostics.Dispose();
        }
    }

    private static Harness Start(IDesktopObserver observer)
    {
        var input = new PipeInputStream();
        var output = new LockedBufferStream();
        var diagnostics = new StringWriter();
        var run = NativeHost.RunAsync(input, output, diagnostics, observer);
        return new Harness { Input = input, Output = output, Diagnostics = diagnostics, Run = run };
    }

    private static void AssertError(JsonElement frame, string expectedMessageId, string expectedCode)
    {
        Assert.Equal(1, frame.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(expectedMessageId, frame.GetProperty("messageId").GetString());
        Assert.Equal("error", frame.GetProperty("type").GetString());
        var payload = frame.GetProperty("payload");
        Assert.Equal(expectedCode, payload.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task Ping_round_trips_as_pong_with_same_message_id()
    {
        using var harness = Start(new FakeObserver());
        harness.Send("""{"protocolVersion":1,"messageId":"ping-1","type":"ping","payload":{}}""");

        var frames = await WaitForFramesAsync(harness.Output, 1);
        Assert.Equal("pong", frames[0].GetProperty("type").GetString());
        Assert.Equal("ping-1", frames[0].GetProperty("messageId").GetString());
        Assert.Equal(1, frames[0].GetProperty("protocolVersion").GetInt32());
        Assert.True(frames[0].GetProperty("payload").GetProperty("ok").GetBoolean());

        Assert.Equal(0, await harness.StopAsync());
    }

    [Fact]
    public async Task Hello_returns_capabilities_and_read_only()
    {
        var observer = new FakeObserver();
        using var harness = Start(observer);
        harness.Send("""{"protocolVersion":1,"messageId":"hello-1","type":"hello","payload":{}}""");

        var frames = await WaitForFramesAsync(harness.Output, 1);
        var payload = frames[0].GetProperty("payload");
        Assert.Equal("hello", frames[0].GetProperty("type").GetString());
        Assert.True(payload.GetProperty("readOnly").GetBoolean());
        var capabilities = payload.GetProperty("capabilities").EnumerateArray()
            .Select(item => item.GetString()!).ToArray();
        Assert.Equal(["hello", "ping", "status", "observeDesktop"], capabilities);

        Assert.Equal(0, await harness.StopAsync());
        Assert.Equal(0, observer.Calls);
    }

    [Fact]
    public async Task Status_returns_read_only_capabilities_without_observing()
    {
        var observer = new FakeObserver();
        using var harness = Start(observer);
        harness.Send("""{"protocolVersion":1,"messageId":"status-1","type":"status","payload":{}}""");

        var frames = await WaitForFramesAsync(harness.Output, 1);
        var payload = frames[0].GetProperty("payload");
        Assert.Equal("status", frames[0].GetProperty("type").GetString());
        Assert.True(payload.GetProperty("readOnly").GetBoolean());
        Assert.Contains("observeDesktop", payload.GetProperty("capabilities").EnumerateArray()
            .Select(item => item.GetString()));

        Assert.Equal(0, await harness.StopAsync());
        Assert.Equal(0, observer.Calls);
    }

    [Fact]
    public async Task Sequential_frames_are_answered_in_order()
    {
        using var harness = Start(new FakeObserver());
        harness.Send("""{"protocolVersion":1,"messageId":"seq-a","type":"ping","payload":{}}""");
        harness.Send("""{"protocolVersion":1,"messageId":"seq-b","type":"status","payload":{}}""");
        harness.Send("""{"protocolVersion":1,"messageId":"seq-c","type":"ping","payload":{}}""");

        Assert.Equal(0, await harness.StopAsync());

        var frames = ParseFrames(harness.Output.Snapshot());
        Assert.Equal(3, frames.Count);
        Assert.Equal(["seq-a", "seq-b", "seq-c"],
            frames.Select(frame => frame.GetProperty("messageId").GetString()!).ToArray());
        Assert.Equal(["pong", "status", "pong"],
            frames.Select(frame => frame.GetProperty("type").GetString()!).ToArray());
    }

    [Fact]
    public async Task Wrong_protocol_version_is_rejected_and_host_continues()
    {
        using var harness = Start(new FakeObserver());
        harness.Send("""{"protocolVersion":2,"messageId":"ver-2","type":"ping","payload":{}}""");
        harness.Send("""{"protocolVersion":1,"messageId":"ver-1","type":"ping","payload":{}}""");

        Assert.Equal(0, await harness.StopAsync());

        var frames = ParseFrames(harness.Output.Snapshot());
        Assert.Equal(2, frames.Count);
        AssertError(frames[0], "ver-2", "unsupported_protocol_version");
        Assert.Equal("pong", frames[1].GetProperty("type").GetString());
        Assert.Equal("ver-1", frames[1].GetProperty("messageId").GetString());
    }

    [Theory]
    [InlineData("execute")]
    [InlineData("confirm")]
    [InlineData("arm")]
    [InlineData("ExecuteDesktopAction")]
    public async Task Unknown_types_are_rejected_without_echoing_payload(string type)
    {
        var observer = new FakeObserver();
        using var harness = Start(observer);
        const string canary = "payload-canary-do-not-echo";
        harness.Send("{\"protocolVersion\":1,\"messageId\":\"unk-1\",\"type\":\"" + type +
            "\",\"payload\":{\"processId\":42,\"note\":\"" + canary + "\"}}");

        Assert.Equal(0, await harness.StopAsync());

        var frames = ParseFrames(harness.Output.Snapshot());
        Assert.Single(frames);
        AssertError(frames[0], "unk-1", "unknown_type");
        Assert.DoesNotContain(canary, Encoding.UTF8.GetString(harness.Output.Snapshot()));
        Assert.DoesNotContain(canary, harness.Diagnostics.ToString());
        Assert.Equal(0, observer.Calls);
    }

    [Fact]
    public async Task Malformed_json_is_rejected_and_host_continues()
    {
        using var harness = Start(new FakeObserver());
        harness.SendRaw(FrameBytes("{not json"));
        harness.Send("""{"protocolVersion":1,"messageId":"after-bad","type":"ping","payload":{}}""");

        Assert.Equal(0, await harness.StopAsync());

        var frames = ParseFrames(harness.Output.Snapshot());
        Assert.Equal(2, frames.Count);
        AssertError(frames[0], string.Empty, "malformed_json");
        Assert.Equal("pong", frames[1].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(uint.MaxValue, "message_too_large")]
    [InlineData(0u, "invalid_frame")]
    public async Task Implausible_length_prefix_is_framing_fatal_without_reading_a_body(
        uint length, string expectedCode)
    {
        using var harness = Start(new FakeObserver());
        // Only the header is sent: honoring this length would mean allocating
        // (and awaiting) a body that never arrives. The host must fail closed
        // on the header alone and exit 2 while the input is still open.
        harness.SendRaw(HeaderBytes(length));

        var exitCode = await harness.Run.WaitAsync(TestTimeout);
        Assert.Equal(2, exitCode);

        var frames = ParseFrames(harness.Output.Snapshot());
        Assert.Single(frames);
        AssertError(frames[0], string.Empty, expectedCode);
    }

    [Fact]
    public async Task Partial_header_at_eof_is_framing_fatal()
    {
        using var harness = Start(new FakeObserver());
        harness.SendRaw([0x05, 0x00]);

        Assert.Equal(2, await harness.StopAsync());

        var frames = ParseFrames(harness.Output.Snapshot());
        Assert.Single(frames);
        AssertError(frames[0], string.Empty, "truncated_frame");
    }

    [Fact]
    public async Task Eof_on_empty_input_exits_zero_with_no_output()
    {
        using var harness = Start(new FakeObserver());

        Assert.Equal(0, await harness.StopAsync());
        Assert.Empty(harness.Output.Snapshot());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"processId":0}""")]
    [InlineData("""{"processId":-7}""")]
    [InlineData("""{"processId":"42"}""")]
    [InlineData("""{"processId":1.5}""")]
    [InlineData("""{"windowHandle":1234}""")]
    [InlineData("""{"processId":42,"ref":"w:42:g1:e1"}""")]
    [InlineData("""{"processId":42,"elementRef":"w:42:g1:e1"}""")]
    public async Task Observe_with_invalid_pid_payload_is_rejected_without_observer_call(string payload)
    {
        var observer = new FakeObserver();
        using var harness = Start(observer);
        harness.Send("{\"protocolVersion\":1,\"messageId\":\"obs-bad\",\"type\":\"observeDesktop\",\"payload\":" +
            payload + "}");

        Assert.Equal(0, await harness.StopAsync());

        var frames = ParseFrames(harness.Output.Snapshot());
        Assert.Single(frames);
        AssertError(frames[0], "obs-bad", "invalid_payload");
        Assert.Equal(0, observer.Calls);
    }

    [Fact]
    public async Task Observe_success_returns_bounded_summary_without_element_names()
    {
        var observer = new FakeObserver();
        using var harness = Start(observer);
        harness.Send("""{"protocolVersion":1,"messageId":"obs-ok","type":"observeDesktop","payload":{"processId":42}}""");

        var frames = await WaitForFramesAsync(harness.Output, 1);
        Assert.Equal("observeDesktop", frames[0].GetProperty("type").GetString());
        Assert.Equal("obs-ok", frames[0].GetProperty("messageId").GetString());

        var payload = frames[0].GetProperty("payload");
        var keys = payload.EnumerateObject().Select(property => property.Name).OrderBy(name => name).ToArray();
        Assert.Equal(["capturedAt", "elementCount", "processId", "truncated", "windowHandle"], keys);
        Assert.Equal(42, payload.GetProperty("processId").GetInt32());
        Assert.Equal(1234, payload.GetProperty("windowHandle").GetInt64());
        Assert.Equal(3, payload.GetProperty("elementCount").GetInt32());
        Assert.False(payload.GetProperty("truncated").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("capturedAt").GetString()));

        var raw = Encoding.UTF8.GetString(harness.Output.Snapshot());
        Assert.DoesNotContain("canary-element-name", raw);
        Assert.DoesNotContain("canary-element-value", raw);
        Assert.DoesNotContain("w:42:", raw);

        Assert.Equal(0, await harness.StopAsync());
        Assert.Equal(1, observer.Calls);
        Assert.Equal(42, observer.LastProcessId);
    }

    [Fact]
    public async Task Observe_failure_returns_error_without_exception_text()
    {
        // A dead/unobservable pid surfaces as an observer exception (the real
        // FlaUI observer throws for a process with no main window). The host
        // must turn that into a bounded error reply, never a hang or a leak
        // of exception text (which may embed observed UI content).
        var observer = new FakeObserver
        {
            Handler = (_, _) => throw new InvalidOperationException("canary-exception-text")
        };
        using var harness = Start(observer);
        harness.Send("""{"protocolVersion":1,"messageId":"obs-dead","type":"observeDesktop","payload":{"processId":999999}}""");

        var frames = await WaitForFramesAsync(harness.Output, 1);
        AssertError(frames[0], "obs-dead", "observe_failed");

        var raw = Encoding.UTF8.GetString(harness.Output.Snapshot());
        Assert.DoesNotContain("canary-exception-text", raw);
        Assert.DoesNotContain("canary-exception-text", harness.Diagnostics.ToString());
        Assert.Contains("exception=InvalidOperationException", harness.Diagnostics.ToString());

        Assert.Equal(0, await harness.StopAsync());
        Assert.Equal(1, observer.Calls);
    }

    [Fact]
    public async Task Real_observer_with_dead_pid_returns_observe_failed_without_hanging()
    {
        // Real FlaUI observer against a pid that has just exited: the reply
        // must arrive well within the harness timeout (WaitForFramesAsync
        // bounds it), as an observe_failed error -- never a hang. If a
        // future FlaUI attach change hangs here, this test fails by timeout
        // and that is the attach-watchdog lane's signal, by design.
        using var exited = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c exit") { UseShellExecute = false, CreateNoWindow = true });
        Assert.NotNull(exited);
        exited.WaitForExit();
        Assert.True(exited.Id > 0);

        await using var session = new WindowsAutomationSession();
        using var harness = Start(session.Observer);
        harness.Send("{\"protocolVersion\":1,\"messageId\":\"obs-real-dead\",\"type\":\"observeDesktop\",\"payload\":{\"processId\":" +
            exited.Id + "}}");

        var frames = await WaitForFramesAsync(harness.Output, 1);
        AssertError(frames[0], "obs-real-dead", "observe_failed");

        Assert.Equal(0, await harness.StopAsync());
    }

    [Fact]
    public async Task Eof_cancels_in_flight_observe_and_exits_cleanly()
    {
        var observer = new FakeObserver
        {
            Handler = async (_, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

                throw new InvalidOperationException("unreachable");
            }
        };
        using var harness = Start(observer);
        harness.Send("""{"protocolVersion":1,"messageId":"obs-cancel","type":"observeDesktop","payload":{"processId":42}}""");

        await observer.Started.Task.WaitAsync(TestTimeout);
        var exitCode = await harness.StopAsync();

        Assert.Equal(0, exitCode);
        Assert.True(observer.CancelledObserved);
        Assert.Empty(harness.Output.Snapshot());
        Assert.Contains("result=cancelled", harness.Diagnostics.ToString());
    }

    private sealed class FakeObserver : IDesktopObserver
    {
        public int Calls;
        public int LastProcessId;
        public bool CancelledObserved;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<int, CancellationToken, Task<SemanticSnapshot>>? Handler { get; init; }

        public async ValueTask<SemanticSnapshot> ObserveAsync(
            int processId, ObservationBudget budget, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            LastProcessId = processId;
            Started.TrySetResult();
            try
            {
                if (Handler is not null)
                    return await Handler(processId, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                return new SemanticSnapshot(
                    "ws:fake",
                    processId,
                    1234,
                    DateTimeOffset.UtcNow,
                    [
                        new SemanticElement("w:42:g1:e1", "canary-element-name", "canary-automation-id", "Button", true, 0),
                        new SemanticElement("w:42:g1:e2", "canary-element-name-2", null, "Edit", true, 1),
                        new SemanticElement("w:42:g1:e3", "canary-element-value", null, "Text", false, 1)
                    ],
                    false,
                    null);
            }
            catch (OperationCanceledException)
            {
                CancelledObserved = true;
                throw;
            }
        }
    }

    /// <summary>Input stream whose writer side stays open until closed, like a live browser pipe.</summary>
    private sealed class PipeInputStream : Stream
    {
        private readonly object _gate = new();
        private readonly Queue<byte[]> _chunks = new();
        private readonly SemaphoreSlim _dataAvailable = new(0);
        private byte[]? _current;
        private int _offset;
        private bool _closed;

        public void WriteChunk(byte[] bytes)
        {
            lock (_gate) _chunks.Enqueue(bytes);
            _dataAvailable.Release();
        }

        public void CloseWriter()
        {
            lock (_gate) _closed = true;
            _dataAvailable.Release();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_current is not null)
                    {
                        var count = Math.Min(buffer.Length, _current.Length - _offset);
                        _current.AsSpan(_offset, count).CopyTo(buffer.Span);
                        _offset += count;
                        if (_offset == _current.Length)
                        {
                            _current = null;
                            _offset = 0;
                        }

                        return count;
                    }

                    if (_chunks.Count > 0)
                    {
                        _current = _chunks.Dequeue();
                        _offset = 0;
                        continue;
                    }

                    if (_closed) return 0;
                }

                await _dataAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("async reads only");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _dataAvailable.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Output stream safe to snapshot from the test thread while the host writes.</summary>
    private sealed class LockedBufferStream : Stream
    {
        private readonly object _gate = new();
        private readonly MemoryStream _inner = new();

        public byte[] Snapshot()
        {
            lock (_gate) return _inner.ToArray();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate) _inner.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate) _inner.Write(buffer, offset, count);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length
        {
            get { lock (_gate) return _inner.Length; }
        }
        public override long Position
        {
            get { lock (_gate) return _inner.Position; }
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_gate) _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

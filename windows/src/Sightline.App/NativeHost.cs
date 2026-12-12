using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using Sightline.Core;
using Sightline.Windows;

namespace Sightline.App;

/// <summary>
/// Chrome/Edge native-messaging host, protocol v1 (read-only).
///
/// Transport: 4-byte little-endian length prefix + UTF-8 JSON on stdin/stdout,
/// one host process per browser connection. stdout is protocol-only; all
/// diagnostics go to stderr and contain only known type names and outcome
/// codes -- never payloads, message ids, or exception messages.
///
/// Envelope (requests and replies):
///   { "protocolVersion": 1, "messageId": "...", "type": "...", "payload": { } }
///
/// Inbound allowlist (the ONLY message types that exist in v1):
///   hello, ping, status, observeDesktop
/// There are no execute/confirm/arm messages: anything else, including those
/// names, is rejected as unknown. Replies use type pong (for ping), hello,
/// status, observeDesktop (bounded summary only), or error.
///
/// Fail-closed rules: wrong protocol version, unknown type, malformed JSON,
/// oversized or malformed payloads all produce a bounded error reply and the
/// host keeps its framing; framing itself breaking (partial frame, zero or
/// oversized length prefix, stdin I/O error) is protocol-fatal: one best
/// effort error reply, then exit 2. Clean stdin EOF at a frame boundary
/// exits 0. An observer failure produces an observe_failed error reply with
/// a static message; exception text is never sent to the extension.
///
/// observeDesktop accepts exactly one field, an integer processId &gt; 0, and
/// returns only { processId, windowHandle, capturedAt, elementCount,
/// truncated }. Element names/values/refs are never sent in v1, and raw
/// desktop refs supplied over IPC are rejected. The host owns its own
/// WindowsAutomationSession constructed with no approval and no mutation
/// journal, and holds only its IDesktopObserver: the action executor is
/// unreachable from this surface. Extension-supplied claims are treated as
/// unverified input throughout.
///
/// Concurrency: a single reader pump owns stdin framing and feeds a bounded
/// channel; messages are processed sequentially by the consuming loop. The
/// pump signals stdin EOF (or a fatal framing error) by cancelling a token
/// linked into any in-flight observeDesktop, so a browser disconnect cancels
/// the observation instead of leaving the host waiting on it.
/// </summary>
internal static class NativeHost
{
    internal const int ProtocolVersion = 1;
    internal const int MaxInboundBytes = 64 * 1024;
    internal const int MaxOutboundBytes = 256 * 1024;
    internal const int MaxMessageIdChars = 128;
    internal const int ExitClean = 0;
    internal const int ExitProtocolFatal = 2;

    private static readonly string[] CapabilityTypes =
        ["hello", "ping", "status", "observeDesktop"];

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        MaxDepth = 16,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow
    };

    private abstract record PumpItem;
    private sealed record FrameItem(byte[] Body) : PumpItem;
    private sealed record FatalItem(string Code) : PumpItem;

    /// <summary>
    /// Production entry point: owns a fresh read-only automation session
    /// (no approval instance, no journal) and serves stdio until EOF.
    /// </summary>
    public static async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        await using var session = new WindowsAutomationSession();
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        return await RunAsync(stdin, stdout, Console.Error, session.Observer, cancellationToken);
    }

    internal static async Task<int> RunAsync(
        Stream input,
        Stream output,
        TextWriter diagnostics,
        IDesktopObserver observer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(observer);

        var channel = Channel.CreateBounded<PumpItem>(new BoundedChannelOptions(4)
        {
            SingleWriter = true,
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pump = PumpAsync(input, channel.Writer, disconnect, pumpStop.Token);

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken))
            {
                if (item is FatalItem fatal)
                {
                    WriteDiagnostic(diagnostics, $"framing-error code={fatal.Code}");
                    await TryWriteErrorAsync(output, string.Empty, fatal.Code).ConfigureAwait(false);
                    return ExitProtocolFatal;
                }

                var frame = (FrameItem)item;
                var outcome = await HandleFrameAsync(frame.Body, output, diagnostics, observer, disconnect.Token)
                    .ConfigureAwait(false);
                if (outcome)
                {
                    // In-flight observe was cancelled by stdin EOF: the peer is
                    // gone, so there is nobody to reply to. Exit cleanly.
                    WriteDiagnostic(diagnostics, "eof outcome=clean");
                    return ExitClean;
                }
            }

            await pump.ConfigureAwait(false);
            WriteDiagnostic(diagnostics, "eof outcome=clean");
            return ExitClean;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            WriteDiagnostic(diagnostics, "eof outcome=clean");
            return ExitClean;
        }
        finally
        {
            pumpStop.Cancel();
        }
    }

    private static async Task PumpAsync(
        Stream input,
        ChannelWriter<PumpItem> writer,
        CancellationTokenSource disconnect,
        CancellationToken pumpToken)
    {
        try
        {
            while (!pumpToken.IsCancellationRequested)
            {
                var header = new byte[4];
                var headerBytes = await ReadUpToAsync(input, header, pumpToken).ConfigureAwait(false);
                if (headerBytes == 0)
                {
                    // Clean EOF at a frame boundary.
                    disconnect.Cancel();
                    return;
                }

                if (headerBytes < header.Length)
                {
                    disconnect.Cancel();
                    await TryEnqueueAsync(writer, new FatalItem("truncated_frame"), pumpToken).ConfigureAwait(false);
                    return;
                }

                var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (length == 0)
                {
                    disconnect.Cancel();
                    await TryEnqueueAsync(writer, new FatalItem("invalid_frame"), pumpToken).ConfigureAwait(false);
                    return;
                }

                if (length > MaxInboundBytes)
                {
                    // Never allocate or read based on an untrusted length
                    // beyond the cap: framing is unrecoverable, so fail and exit.
                    disconnect.Cancel();
                    await TryEnqueueAsync(writer, new FatalItem("message_too_large"), pumpToken).ConfigureAwait(false);
                    return;
                }

                var body = new byte[length];
                var bodyBytes = await ReadUpToAsync(input, body, pumpToken).ConfigureAwait(false);
                if (bodyBytes < body.Length)
                {
                    disconnect.Cancel();
                    await TryEnqueueAsync(writer, new FatalItem("truncated_frame"), pumpToken).ConfigureAwait(false);
                    return;
                }

                await writer.WriteAsync(new FrameItem(body), pumpToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (pumpToken.IsCancellationRequested)
        {
            disconnect.Cancel();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            disconnect.Cancel();
            await TryEnqueueAsync(writer, new FatalItem("io_error"), pumpToken).ConfigureAwait(false);
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private static async Task<bool> TryEnqueueAsync(
        ChannelWriter<PumpItem> writer, PumpItem item, CancellationToken cancellationToken)
    {
        try
        {
            await writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }

    private static async Task<int> ReadUpToAsync(Stream input, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await input.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            offset += read;
        }

        return offset;
    }

    /// <returns>True when the host should exit cleanly without a reply (disconnect during observe).</returns>
    private static async Task<bool> HandleFrameAsync(
        byte[] body,
        Stream output,
        TextWriter diagnostics,
        IDesktopObserver observer,
        CancellationToken disconnectToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, ParseOptions);
        }
        catch (JsonException)
        {
            WriteDiagnostic(diagnostics, "result=error code=malformed_json");
            return await WriteErrorOrDisconnectAsync(output, string.Empty, "malformed_json").ConfigureAwait(false);
        }

        using (document)
        {
            var root = document.RootElement;
            var replyMessageId = ExtractReplyMessageId(root);
            if (root.ValueKind != JsonValueKind.Object)
            {
                WriteDiagnostic(diagnostics, "result=error code=invalid_request");
                return await WriteErrorOrDisconnectAsync(output, replyMessageId, "invalid_request").ConfigureAwait(false);
            }

            if (!TryGetProtocolVersion(root, out var version) || version != ProtocolVersion)
            {
                WriteDiagnostic(diagnostics, "result=error code=unsupported_protocol_version");
                return await WriteErrorOrDisconnectAsync(output, replyMessageId, "unsupported_protocol_version").ConfigureAwait(false);
            }

            if (!TryGetValidMessageId(root, out var messageId))
            {
                WriteDiagnostic(diagnostics, "result=error code=invalid_request");
                return await WriteErrorOrDisconnectAsync(output, replyMessageId, "invalid_request").ConfigureAwait(false);
            }

            if (!TryGetMessageType(root, out var type))
            {
                WriteDiagnostic(diagnostics, "result=error code=invalid_request");
                return await WriteErrorOrDisconnectAsync(output, messageId, "invalid_request").ConfigureAwait(false);
            }

            switch (type)
            {
                case "hello":
                case "ping":
                case "status":
                    if (!PayloadIsAbsentNullOrObject(root))
                    {
                        WriteDiagnostic(diagnostics, $"type={type} result=error code=invalid_payload");
                        return await WriteErrorOrDisconnectAsync(output, messageId, "invalid_payload").ConfigureAwait(false);
                    }

                    return await HandleStatelessAsync(type, messageId, output, diagnostics).ConfigureAwait(false);

                case "observeDesktop":
                    return await HandleObserveAsync(root, messageId, output, diagnostics, observer, disconnectToken)
                        .ConfigureAwait(false);

                default:
                    // Includes execute/confirm/arm and any future type: v1 has
                    // no such messages, and the type string is never echoed.
                    WriteDiagnostic(diagnostics, "result=error code=unknown_type");
                    return await WriteErrorOrDisconnectAsync(output, messageId, "unknown_type").ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> HandleStatelessAsync(
        string type, string messageId, Stream output, TextWriter diagnostics)
    {
        var replyType = type == "ping" ? "pong" : type;
        var bytes = SerializeEnvelope(messageId, replyType, writer =>
        {
            if (type == "ping")
            {
                writer.WriteBoolean("ok", true);
            }
            else
            {
                writer.WriteNumber("protocolVersion", ProtocolVersion);
                writer.WriteBoolean("readOnly", true);
                writer.WriteStartArray("capabilities");
                foreach (var capability in CapabilityTypes)
                    writer.WriteStringValue(capability);
                writer.WriteEndArray();
                writer.WriteNumber("maxInboundBytes", MaxInboundBytes);
                writer.WriteNumber("maxOutboundBytes", MaxOutboundBytes);
            }
        });

        if (!await TryWriteFrameAsync(output, bytes).ConfigureAwait(false))
            return true;

        WriteDiagnostic(diagnostics, $"type={type} result=ok");
        return false;
    }

    private static async Task<bool> HandleObserveAsync(
        JsonElement root,
        string messageId,
        Stream output,
        TextWriter diagnostics,
        IDesktopObserver observer,
        CancellationToken disconnectToken)
    {
        if (!TryGetObserveProcessId(root, out var processId))
        {
            WriteDiagnostic(diagnostics, "type=observeDesktop result=error code=invalid_payload");
            return await WriteErrorOrDisconnectAsync(output, messageId, "invalid_payload").ConfigureAwait(false);
        }

        SemanticSnapshot snapshot;
        try
        {
            snapshot = await observer.ObserveAsync(processId, new ObservationBudget(), disconnectToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (disconnectToken.IsCancellationRequested)
        {
            WriteDiagnostic(diagnostics, "type=observeDesktop result=cancelled code=disconnected");
            return true;
        }
        catch (Exception ex)
        {
            // Observer exceptions may embed observed UI text; report only the
            // exception type name to stderr and a static message to the peer.
            WriteDiagnostic(diagnostics,
                $"type=observeDesktop result=error code=observe_failed exception={ex.GetType().Name}");
            return await WriteErrorOrDisconnectAsync(output, messageId, "observe_failed").ConfigureAwait(false);
        }

        var bytes = SerializeEnvelope(messageId, "observeDesktop", writer =>
        {
            writer.WriteNumber("processId", snapshot.ProcessId);
            writer.WriteNumber("windowHandle", snapshot.WindowHandle);
            writer.WriteString("capturedAt", snapshot.CapturedAt.ToString("O"));
            writer.WriteNumber("elementCount", snapshot.Elements.Count);
            writer.WriteBoolean("truncated", snapshot.Truncated);
        });

        if (!await TryWriteFrameAsync(output, bytes).ConfigureAwait(false))
            return true;

        WriteDiagnostic(diagnostics, "type=observeDesktop result=ok");
        return false;
    }

    private static bool TryGetObserveProcessId(JsonElement root, out int processId)
    {
        processId = 0;
        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            return false;

        // Exactly one field is accepted. Any other key (a raw desktop ref, a
        // window handle, a snapshot id, ...) is unverified peer input and the
        // whole payload is rejected before the observer is touched.
        var propertyCount = 0;
        var found = false;
        foreach (var property in payload.EnumerateObject())
        {
            propertyCount++;
            if (property.NameEquals("processId"))
            {
                found = true;
                if (property.Value.ValueKind != JsonValueKind.Number ||
                    !property.Value.TryGetInt32(out processId))
                {
                    return false;
                }
            }
        }

        return found && propertyCount == 1 && processId > 0;
    }

    private static bool TryGetProtocolVersion(JsonElement root, out int version)
    {
        version = 0;
        return root.TryGetProperty("protocolVersion", out var element) &&
            element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out version);
    }

    private static bool TryGetValidMessageId(JsonElement root, out string messageId)
    {
        messageId = string.Empty;
        if (!root.TryGetProperty("messageId", out var element) || element.ValueKind != JsonValueKind.String)
            return false;

        var value = element.GetString();
        if (string.IsNullOrEmpty(value) || value.Length > MaxMessageIdChars)
            return false;

        messageId = value;
        return true;
    }

    private static string ExtractReplyMessageId(JsonElement root)
    {
        // Echo the peer's id only when it is a short string; never echo an
        // unbounded or non-string value back.
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("messageId", out var element) &&
            element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (!string.IsNullOrEmpty(value) && value.Length <= MaxMessageIdChars)
                return value;
        }

        return string.Empty;
    }

    private static bool TryGetMessageType(JsonElement root, out string type)
    {
        type = string.Empty;
        if (!root.TryGetProperty("type", out var element) || element.ValueKind != JsonValueKind.String)
            return false;

        var value = element.GetString();
        if (string.IsNullOrEmpty(value))
            return false;

        type = value;
        return true;
    }

    private static bool PayloadIsAbsentNullOrObject(JsonElement root)
    {
        return !root.TryGetProperty("payload", out var payload) ||
            payload.ValueKind is JsonValueKind.Null or JsonValueKind.Object;
    }

    private static byte[] SerializeEnvelope(string messageId, string type, Action<Utf8JsonWriter> writePayload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("protocolVersion", ProtocolVersion);
            writer.WriteString("messageId", messageId);
            writer.WriteString("type", type);
            writer.WritePropertyName("payload");
            writer.WriteStartObject();
            writePayload(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static string ErrorMessage(string code) => code switch
    {
        "unsupported_protocol_version" => "Unsupported protocol version.",
        "unknown_type" => "Unknown message type.",
        "invalid_request" => "Invalid request envelope.",
        "invalid_payload" => "Invalid message payload.",
        "malformed_json" => "Malformed JSON message.",
        "message_too_large" => "Message exceeds the maximum inbound size.",
        "truncated_frame" => "Truncated message frame.",
        "invalid_frame" => "Invalid message frame.",
        "io_error" => "Transport read failed.",
        "observe_failed" => "Desktop observation failed.",
        _ => "Request failed."
    };

    private static async Task<bool> TryWriteErrorAsync(Stream output, string messageId, string code)
    {
        var bytes = SerializeEnvelope(messageId, "error", writer =>
        {
            writer.WriteString("code", code);
            writer.WriteString("message", ErrorMessage(code));
        });
        return await TryWriteFrameAsync(output, bytes).ConfigureAwait(false);
    }

    /// <returns>True when writing failed because the peer is gone (caller should exit cleanly).</returns>
    private static async Task<bool> WriteErrorOrDisconnectAsync(Stream output, string messageId, string code)
    {
        return !await TryWriteErrorAsync(output, messageId, code).ConfigureAwait(false);
    }

    private static async Task<bool> TryWriteFrameAsync(Stream output, byte[] body)
    {
        if (body.Length == 0 || body.Length > MaxOutboundBytes)
            return false;

        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));
        try
        {
            await output.WriteAsync(frame).ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static void WriteDiagnostic(TextWriter diagnostics, string message)
    {
        try
        {
            diagnostics.WriteLine($"native-host: {message}");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Diagnostics must never break the protocol loop.
        }
    }
}

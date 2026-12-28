// MatPlatform 2.9.0 – a copy from MatDesign, do not edit here
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MatPlatform;

/// <summary>A message of the control connection: <c>ping</c>, or <c>open</c> with the id of the stream.</summary>
internal sealed record MatCloudBridgeMessage(string Type, string? Id = null)
{
    public const string Ping = "ping";
    public const string Open = "open";
    public const string PongJson = """{"type":"pong"}""";

    /// <summary>Null for what is not a message of the protocol, and for an <c>open</c> whose id is no plain token (it becomes part of an address).</summary>
    public static MatCloudBridgeMessage? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "type") is not { } type)
            {
                return null;
            }

            if (type != Open)
            {
                return new MatCloudBridgeMessage(type);
            }

            var id = Text(root, "id");
            return id is { Length: > 0 and <= 64 } && id.All(char.IsAsciiLetterOrDigit) ? new MatCloudBridgeMessage(type, id) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>MatCloud did not take a WebSocket; <see cref="Status"/> is its answer, null when there was none.</summary>
internal sealed class MatCloudBridgeConnectException(HttpStatusCode? status, Exception? inner = null) : Exception("The WebSocket was not accepted.", inner)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>The sockets of <see cref="MatCloudBridge"/> (docs/BRIDGE.md "The tunnel"), without its state: connecting, the control loop, the bytes of one stream.</summary>
internal static class MatCloudBridgeTunnel
{
    private const int BufferSize = 32 * 1024;
    private const int MaxControlMessage = 64 * 1024;

    /// <summary><c>https://matcloud.info/</c> → <c>wss://matcloud.info/api/v1/bridge/tunnel[/{id}]</c>.</summary>
    public static Uri Address(string server, string? id = null)
    {
        var url = server.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + server["https://".Length..] : "ws://" + server["http://".Length..];
        return new Uri($"{url.TrimEnd('/')}/api/v1/bridge/tunnel{(id is null ? string.Empty : "/" + id)}");
    }

    /// <summary>Opens a WebSocket to MatCloud; a <see cref="MatCloudBridgeConnectException"/> carries the status of a refusal.</summary>
    public static async Task<WebSocket> ConnectAsync(Uri address, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            foreach (var (name, value) in headers)
            {
                socket.Options.SetRequestHeader(name, value);
            }

            socket.Options.CollectHttpResponseDetails = true;
            await socket.ConnectAsync(address, ct);
            return socket;
        }
        catch (WebSocketException ex)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            throw new MatCloudBridgeConnectException(status == 0 ? null : status, ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The control loop: answers ping with pong and hands the id of every <c>open</c> to <paramref name="open"/> (which must not block). Returns when MatCloud closes the
    /// connection; throws <see cref="TimeoutException"/> after <paramref name="silence"/> without a message.
    /// </summary>
    public static async Task ServeAsync(WebSocket socket, Action<string> open, TimeSpan silence, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quiet.CancelAfter(silence);
        try
        {
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), quiet.Token);
                quiet.CancelAfter(silence);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, quiet.Token);
                    }

                    return;
                }

                message.Write(buffer, 0, received.Count);
                if (message.Length > MaxControlMessage)
                {
                    throw new InvalidDataException("A message of the control connection is too large.");
                }

                if (!received.EndOfMessage)
                {
                    continue;
                }

                var text = received.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length) : null;
                message.SetLength(0);
                switch (MatCloudBridgeMessage.Parse(text))
                {
                    case { Type: MatCloudBridgeMessage.Ping }:
                        await socket.SendAsync(Encoding.UTF8.GetBytes(MatCloudBridgeMessage.PongJson), WebSocketMessageType.Text, endOfMessage: true, quiet.Token);
                        break;
                    case { Type: MatCloudBridgeMessage.Open, Id: { } id }:
                        open(id);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The control connection was silent for too long.");
        }
    }

    /// <summary>Tells MatCloud that the app's own server does not answer (<c>1011</c>).</summary>
    public static async Task RefuseAsync(WebSocket socket, TimeSpan limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        await socket.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, "The app does not answer.", timeout.Token);

        // What the visitor sent already is read away: a socket closed with unread bytes is reset, and the reset can overtake the close frame.
        var buffer = new byte[4096];
        while (socket.State == WebSocketState.CloseSent && (await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token)).MessageType != WebSocketMessageType.Close)
        {
        }
    }

    /// <summary>
    /// Copies the bytes of one connection both ways until both directions ended, one failed or <paramref name="ct"/> is cancelled. The end of one direction is passed on as a
    /// half-close (a close frame there, <c>Shutdown(Send)</c> here); the other one may go on until it was idle for <paramref name="linger"/>, or for <paramref name="drain"/> when the
    /// app ended first: MatCloud then still hands the last bytes to the visitor, and nothing moves here meanwhile. Neither side is disposed.
    /// </summary>
    public static async Task PipeAsync(WebSocket socket, Socket connection, TimeSpan linger, TimeSpan drain, CancellationToken ct)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var moved = new Moved();
        var inbound = SocketToAppAsync(socket, connection, moved, end.Token);
        var outbound = AppToSocketAsync(connection, socket, moved, end.Token);
        var first = await Task.WhenAny(inbound, outbound);
        var other = first == inbound ? outbound : inbound;
        var patience = first == outbound ? drain : linger;
        if (first.IsCompletedSuccessfully)
        {
            long seen;
            do
            {
                seen = moved.Bytes;
                using var pause = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
                await Task.WhenAny(other, Task.Delay(patience, pause.Token));
                await pause.CancelAsync();
            }
            while (!other.IsCompleted && !end.IsCancellationRequested && moved.Bytes != seen);
        }

        await end.CancelAsync();
        try
        {
            await Task.WhenAll(inbound, outbound);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or SocketException or IOException or ObjectDisposedException)
        {
            // One side went away: the stream is over, and the other side learns it by a broken connection, not by a clean end.
            socket.Abort();
        }
    }

    private static async Task SocketToAppAsync(WebSocket socket, Socket connection, Moved moved, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.CloseStatus is not (null or WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.Empty))
                    {
                        throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
                    }

                    connection.Shutdown(SocketShutdown.Send);
                    return;
                }

                for (var sent = 0; sent < received.Count;)
                {
                    sent += await connection.SendAsync(buffer.AsMemory(sent, received.Count - sent), SocketFlags.None, ct);
                }

                moved.Add(received.Count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task AppToSocketAsync(Socket connection, WebSocket socket, Moved moved, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                var read = await connection.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct);
                if (read == 0)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                    return;
                }

                await socket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, endOfMessage: true, ct);
                moved.Add(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class Moved
    {
        private long _bytes;

        public long Bytes => Interlocked.Read(ref _bytes);

        public void Add(int count) => Interlocked.Add(ref _bytes, count);
    }
}

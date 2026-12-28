using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatFile.Tests.Platform;

/// <summary>
/// Ein kleines MatCloud auf echten Sockets, nach MatDesign docs/BRIDGE.md: die Anmeldung mit einem Code, <c>/api/v1/bridge</c>, die Steuerverbindung und
/// die Streams. <see cref="Visitor"/> ist ein Browser, der durch die Brücke kommt, samt dem, was MatClouds BridgeEdge mit den Kopfzeilen macht.
/// </summary>
internal sealed class BridgeCloud : IAsyncDisposable
{
    public const string Domain = "bridge.example";
    public const string TakenName = "vergeben";
    private const string Token = "device-token-1";

    private readonly ConcurrentDictionary<string, TaskCompletionSource<WebSocket>> _waiting = [];
    private readonly CancellationTokenSource _end = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private WebApplication _app = null!;
    private WebSocket? _control;

    public string Url { get; private set; } = string.Empty;

    /// <summary>Jemand hat den Code in MatCloud bestätigt.</summary>
    public bool Confirmed { get; set; } = true;

    public bool Allowed { get; set; } = true;

    public string? Name { get; private set; }

    /// <summary>Was die App beim Verbinden von sich sagt (<c>app</c>, <c>appVersion</c>, <c>deviceName</c>).</summary>
    public JsonElement Link { get; private set; }

    public int ControlAttempts { get; private set; }

    public int Streams { get; private set; }

    public static async Task<BridgeCloud> StartAsync()
    {
        var cloud = new BridgeCloud();
        await cloud.RunAsync();
        return cloud;
    }

    /// <summary>
    /// Ein Browser unter der öffentlichen Adresse, der von <paramref name="address"/> kommt. Wie MatCloud wirft er weg, was der Besucher als Absender
    /// mitschickt, und nennt einen Wert; mit <paramref name="careless"/> hängt er ihn nur an - dann muss MatFile selbst den richtigen nehmen.
    /// </summary>
    public HttpClient Visitor(string address, bool careless = false)
        => new(new Edge(address, careless)
        {
            InnerHandler = new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectCallback = async (_, cancellationToken) => new SocketStream(await OpenStreamAsync(cancellationToken))
            }
        })
        { BaseAddress = new Uri($"http://{Name}.{Domain}"), Timeout = TimeSpan.FromSeconds(20) };

    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task<WebSocket> OpenStreamAsync(CancellationToken cancellationToken)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var waiting = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiting;

        await _sending.WaitAsync(cancellationToken);
        try
        {
            await _control!.SendAsync(Encoding.UTF8.GetBytes($$"""{"type":"open","id":"{{id}}"}"""), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sending.Release();
        }

        return await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
    }

    private async Task RunAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments("/api/v1/devices/link")
                && (http.Request.Headers.Authorization != "Bearer " + Token || http.Request.Headers["X-MatCloud-Protocol"] != "1"))
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next();
        });

        _app.MapPost("/api/v1/devices/link", (JsonElement body) =>
        {
            Link = body.Clone();
            return new { code = "ABCD-EFGH", verificationUrl = Url + "/Connect", pollToken = "p", expiresInSeconds = 600, intervalSeconds = 1 };
        });
        _app.MapPost("/api/v1/devices/link/poll", () => Confirmed
            ? Results.Json(new { state = "Approved", login = new { token = Token, deviceId = 42, account = new { userName = "familie", displayName = "Familie Test", deviceName = "MatFile (test)", app = "matfile" } } })
            : Results.Json(new { state = "Pending" }));
        _app.MapPost("/api/v1/devices/logout", () => Results.NoContent());

        _app.MapGet("/api/v1/bridge", () => Status());
        _app.MapPut("/api/v1/bridge", (JsonElement body) =>
        {
            var name = body.GetProperty("name").GetString();
            if (name == TakenName)
            {
                return Results.Json(new { message = "Der Name ist vergeben.", field = "name" }, statusCode: StatusCodes.Status409Conflict);
            }

            Name = name;
            return Results.Json(Status());
        });
        _app.MapDelete("/api/v1/bridge", () =>
        {
            Name = null;
            _control?.Abort();
            return Results.NoContent();
        });

        _app.MapGet("/api/v1/bridge/tunnel", async (HttpContext http) =>
        {
            ControlAttempts++;
            if (Name is null)
            {
                http.Response.StatusCode = StatusCodes.Status409Conflict;
                return;
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            _control = socket;
            try
            {
                while ((await socket.ReceiveAsync(new byte[1024], _end.Token)).MessageType != WebSocketMessageType.Close)
                {
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
            {
            }
        });
        _app.MapGet("/api/v1/bridge/tunnel/{id}", async (string id, HttpContext http) =>
        {
            if (!_waiting.TryRemove(id, out var waiting))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            Streams++;
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            waiting.SetResult(socket);
            while (socket.State is not (WebSocketState.Closed or WebSocketState.Aborted) && !_end.IsCancellationRequested)
            {
                await Task.Delay(20);
            }
        });

        await _app.StartAsync();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    private object Status() => new
    {
        available = Allowed,
        domain = Allowed ? Domain : null,
        name = Name,
        address = Name is null ? null : $"https://{Name}.{Domain}",
        connected = false,
        reason = Allowed ? null : "Dein Konto darf keine Brücken anlegen."
    };

    /// <summary>MatClouds Seite einer Anfrage: ein Absender, https, der öffentliche Name - und die Cookies des Browsers für diese Adresse.</summary>
    private sealed class Edge(string address, bool careless) : DelegatingHandler
    {
        private readonly CookieContainer _cookies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var seen = new UriBuilder(request.RequestUri!) { Scheme = "https", Port = 443 }.Uri;
            var sent = request.Headers.TryGetValues("X-Forwarded-For", out var values) ? string.Join(", ", values) : null;
            foreach (var header in request.Headers.Select(h => h.Key).Where(h => h.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                request.Headers.Remove(header);
            }

            request.Headers.TryAddWithoutValidation("X-Forwarded-For", careless && sent is not null ? $"{sent}, {address}" : address);
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            request.Headers.TryAddWithoutValidation("X-Forwarded-Host", seen.Host);
            if (_cookies.GetCookieHeader(seen) is { Length: > 0 } cookies)
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookies);
            }

            var response = await base.SendAsync(request, cancellationToken);
            foreach (var cookie in response.Headers.TryGetValues("Set-Cookie", out var set) ? set : [])
            {
                _cookies.SetCookies(seen, cookie);
            }

            return response;
        }
    }

    /// <summary>Das Ende eines Streams bei MatCloud als Verbindung eines <see cref="HttpClient"/>.</summary>
    private sealed class SocketStream(WebSocket socket) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            try
            {
                var received = await socket.ReceiveAsync(buffer, cancellationToken);
                return received.MessageType == WebSocketMessageType.Close ? 0 : received.Count;
            }
            catch (WebSocketException ex)
            {
                throw new IOException("Der Stream ist abgerissen.", ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => socket.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) => socket.Abort();
    }
}

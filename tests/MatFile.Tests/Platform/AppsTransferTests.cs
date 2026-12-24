using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using MatPlatform;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatFile.Tests.Platform;

/// <summary>
/// Was nur über eine echte Verbindung zu sehen ist (Kestrel auf einem freien Port): ein Körper, der mittendrin endet, und die Größengrenzen.
/// Dazu ein Speicherort auf einem WebDAV-Server im Speicher, der auf Wunsch versagt.
/// </summary>
public sealed class AppsTransferTests : IAsyncLifetime
{
    private const string Files = "/api/apps/v1/files";

    private readonly MatFileFactory _site = new();
    private readonly FakeDav _dav = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("matfile-transfer-").FullName;
    private HttpClient _app = null!;
    private string _key = null!;
    private long _root;
    private long _remote;

    public async Task InitializeAsync()
    {
        _site.UseKestrel(0);
        _site.StartServer();
        await _dav.StartAsync();
        _key = MatDeviceSignIn.KeyPrefix + Guid.NewGuid().ToString("N");

        _site.Db(db =>
        {
            db.UserDevice.Add(new UserDevice { UserId = db.User.Single(u => u.Username == "admin").Id, KeyHash = MatDeviceSignIn.Hash(_key), Client = "matdrive-ios", DeviceName = "iPhone" });
            var local = new StorageRoot { Name = "Lokal", StorageType = StorageType.Local, BasePath = _folder };
            var remote = new StorageRoot { Name = "Fern", StorageType = StorageType.WebDav, SettingsJson = new ConnectionSettings { Url = _dav.Address }.ToJson() };
            db.StorageRoot.AddRange(local, remote);
            db.SaveChanges();
            (_root, _remote) = (local.Id, remote.Id);
            return 0;
        });

        _app = _site.CreateClient();
        _app.DefaultRequestHeaders.Authorization = new("Bearer", _key);
    }

    public async Task DisposeAsync()
    {
        await _site.DisposeAsync();
        await _dav.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task A_form_without_a_sign_in_stays_small()
    {
        using var stranger = _site.CreateClient();
        var page = await stranger.GetStringAsync("/Login");
        Assert.Equal(HttpStatusCode.OK, (await SignIn.PostLocalFormAsync(stranger, "/Login", page, password: "falsch")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SignIn.PostLocalFormAsync(stranger, "/Login", page, password: new string('x', 300_000))).StatusCode);
    }

    [Fact]
    public async Task A_connection_that_breaks_never_leaves_half_a_file()
    {
        // In einem Zug: nichts bleibt, weder im Ordner noch im Zwischenspeicher.
        await BreakAsync("POST", $"{Files}/files?parentId={Id("")}&name=halb.txt", announced: 1000, sent: 400);
        await UntilAsync(() => !Directory.EnumerateFiles(Uploads).Any());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));

        // In Stücken: was ankam, zählt, und danach geht es dort weiter.
        var bytes = Enumerable.Range(0, 1000).Select(n => (byte)n).ToArray();
        var id = (await (await _app.PostAsJsonAsync(Files + "/uploads", new { size = 1000, parentId = Id(""), name = "ganz.bin" })).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetString();
        await BreakAsync("PUT", $"{Files}/uploads/{id}/chunk?offset=0", announced: 1000, sent: 400);
        await UntilAsync(() => new FileInfo(Path.Combine(Uploads, $"{Guid.Parse(id!):N}.part")).Length == 400);
        Assert.Equal(400, (await _app.GetFromJsonAsync<JsonElement>($"{Files}/uploads/{id}")).GetProperty("received").GetInt64());
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.PostAsync($"{Files}/uploads/{id}/finish", null)).StatusCode);

        // Dasselbe Stück noch einmal ganz: der Rest davon wird angehängt.
        var piece = await _app.PutAsync($"{Files}/uploads/{id}/chunk?offset=0", new ByteArrayContent(bytes));
        Assert.Equal(1000, (await piece.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("received").GetInt64());
        Assert.Equal(HttpStatusCode.Created, (await _app.PostAsync($"{Files}/uploads/{id}/finish", null)).StatusCode);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_folder, "ganz.bin")));
    }

    [Fact]
    public async Task Large_bodies_pass_where_they_may()
    {
        // Kestrel selbst nimmt sonst nur 30 MB an.
        var large = new byte[40 * 1024 * 1024];
        new Random(2).NextBytes(large);
        Assert.Equal(HttpStatusCode.Created, (await _app.PostAsync($"{Files}/files?parentId={Id("")}&name=a.bin", new ByteArrayContent(large))).StatusCode);
        Assert.Equal(large, File.ReadAllBytes(Path.Combine(_folder, "a.bin")));

        // Eine Anfrage ohne Dateiinhalt ist klein; auch das sagt die Schnittstelle mit einem Satz.
        var answer = await _app.PostAsJsonAsync(Files + "/folders", new { parentId = Id(""), name = new string('x', 100_000) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, answer.StatusCode);
        Assert.NotEmpty((await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!);
        Assert.Equal(["a.bin"], Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Too_many_requests_are_answered_with_a_sentence()
    {
        HttpResponseMessage answer;
        var attempts = 0;

        do
        {
            var request = new HttpRequestMessage(HttpMethod.Post, MatDeviceSignIn.Root + "/start") { Content = JsonContent.Create(new { client = "matdrive-ios", deviceName = "iPhone" }) };
            request.Headers.AcceptLanguage.ParseAdd("de");
            answer = await _app.SendAsync(request);
        }
        while (answer.StatusCode != HttpStatusCode.TooManyRequests && ++attempts < 100);

        Assert.Equal(HttpStatusCode.TooManyRequests, answer.StatusCode);
        Assert.Equal("60", answer.Headers.GetValues("Retry-After").Single());
        Assert.Equal("Zu viele Anfragen. Bitte versuche es in einer Minute noch einmal.", (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    // ---------------------------------------------------------------- Ein entfernter Speicherort

    [Fact]
    public async Task A_remote_location_works_the_same_way()
    {
        _dav.Files["fotos/a.bin"] = "0123456789"u8.ToArray();
        _dav.Folders["fotos"] = 0;
        var parent = AppItemId.Of(_remote, "fotos");

        var list = await _app.GetFromJsonAsync<JsonElement>($"{Files}/items?parentId={parent}");
        Assert.Equal("a.bin", list.GetProperty("items")[0].GetProperty("name").GetString());

        // Die Gegenstelle liefert nur von vorn; der Bereich stimmt trotzdem.
        var range = new HttpRequestMessage(HttpMethod.Get, $"{Files}/items/{AppItemId.Of(_remote, "fotos/a.bin")}/content");
        range.Headers.Range = new RangeHeaderValue(6, 8);
        var part = await _app.SendAsync(range);
        Assert.Equal((HttpStatusCode.PartialContent, "678"), (part.StatusCode, await part.Content.ReadAsStringAsync()));

        // Ein 304 und ein HEAD holen den Inhalt gar nicht erst.
        var reads = _dav.Reads;
        var same = new HttpRequestMessage(HttpMethod.Get, range.RequestUri);
        same.Headers.IfNoneMatch.Add(part.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await _app.SendAsync(same)).StatusCode);
        Assert.Equal(10, (await _app.SendAsync(new HttpRequestMessage(HttpMethod.Head, range.RequestUri))).Content.Headers.ContentLength);
        Assert.Equal(reads, _dav.Reads);

        var created = await _app.PostAsync($"{Files}/files?parentId={parent}&name=a.bin&onConflict=Rename", new StringContent("neu"));
        Assert.Equal("a (2).bin", (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());
        Assert.Equal("neu", Encoding.UTF8.GetString(_dav.Files["fotos/a (2).bin"]));
        Assert.Equal(2, _dav.Files.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.InsufficientStorage, HttpStatusCode.InsufficientStorage)]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    public async Task A_write_that_fails_halfway_is_cleaned_up(HttpStatusCode remote, HttpStatusCode expected)
    {
        _dav.Files["da.txt"] = "alt"u8.ToArray();
        _dav.HalfWrites = remote;
        var parent = AppItemId.Of(_remote, "");

        var answer = await _app.PostAsync($"{Files}/files?parentId={parent}&name=neu.txt", new StringContent("0123456789"));
        Assert.Equal(expected, answer.StatusCode);
        Assert.DoesNotContain("127.0.0.1", await answer.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(["da.txt"], _dav.Files.Keys);

        // In Stücken bleibt der Upload stehen: ist wieder Platz, genügt der Abschluss.
        var id = (await (await _app.PostAsJsonAsync(Files + "/uploads", new { size = 3, parentId = parent, name = "neu.txt" })).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await _app.PutAsync($"{Files}/uploads/{id}/chunk?offset=0", new StringContent("neu"))).StatusCode);
        Assert.Equal(expected, (await _app.PostAsync($"{Files}/uploads/{id}/finish", null)).StatusCode);
        Assert.Equal(["da.txt"], _dav.Files.Keys);
        _dav.HalfWrites = null;
        Assert.Equal(HttpStatusCode.Created, (await _app.PostAsync($"{Files}/uploads/{id}/finish", null)).StatusCode);
        Assert.Equal("neu", Encoding.UTF8.GetString(_dav.Files["neu.txt"]));
    }

    [Fact]
    public async Task A_remote_location_that_is_gone_is_unavailable_and_not_empty()
    {
        await _dav.DisposeAsync();

        foreach (var path in new[] { $"/items?parentId={AppItemId.Of(_remote, "")}", $"/items/{AppItemId.Of(_remote, "a.txt")}", $"/items/{AppItemId.Of(_remote, "a.txt")}/content" })
        {
            var answer = await _app.GetAsync(Files + path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
            Assert.Equal("This storage location does not answer right now.", (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        }

        Assert.Equal(2, (await _app.GetFromJsonAsync<JsonElement>(Files + "/items")).GetProperty("total").GetInt32());
        Assert.True((await _app.GetFromJsonAsync<JsonElement>(Files + "/search?q=abc")).GetProperty("isPartial").GetBoolean());
    }

    // ---------------------------------------------------------------- Hilfen

    private string Uploads => Directory.CreateDirectory(Path.Combine(_site.DataDirectory, "temp", "uploads")).FullName;

    private string Id(string path) => AppItemId.Of(_root, path);

    /// <summary>Kündigt einen Körper an, schickt nur einen Teil und legt auf.</summary>
    private async Task BreakAsync(string method, string path, int announced, int sent)
    {
        var address = _app.BaseAddress!;
        using var client = new TcpClient();
        await client.ConnectAsync(address.Host, address.Port);
        var stream = client.GetStream();
        var body = Enumerable.Range(0, sent).Select(n => (byte)n).ToArray();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {_key}\r\nContent-Length: {announced}\r\n\r\n"));
        await stream.WriteAsync(body);
        await stream.FlushAsync();

        // Der Server soll den Anfang schon haben, wenn die Verbindung endet.
        await UntilAsync(() => Directory.EnumerateFiles(Uploads, "*.part").Any(f => new FileInfo(f).Length == sent));
        client.Client.LingerState = new LingerOption(true, 0);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var attempt = 0; attempt < 200 && !done(); attempt++)
        {
            await Task.Delay(25);
        }

        Assert.True(done());
    }

    /// <summary>Gerade so viel WebDAV, wie MatFile spricht.</summary>
    private sealed class FakeDav : IAsyncDisposable
    {
        private WebApplication? _server;

        public ConcurrentDictionary<string, byte[]> Files { get; } = new();

        public ConcurrentDictionary<string, byte> Folders { get; } = new() { [""] = 0 };

        /// <summary>Behält bei jedem PUT nur die Hälfte und antwortet mit diesem Status.</summary>
        public HttpStatusCode? HalfWrites { get; set; }

        public int Reads { get; private set; }

        public string Address { get; private set; } = string.Empty;

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _server = builder.Build();
            _server.Run(AnswerAsync);
            await _server.StartAsync();
            Address = _server.Urls.Single();
        }

        public async ValueTask DisposeAsync()
        {
            if (_server is { } server)
            {
                _server = null;
                await server.DisposeAsync();
            }
        }

        private async Task AnswerAsync(HttpContext http)
        {
            var path = http.Request.Path.Value!.Trim('/');

            switch (http.Request.Method)
            {
                case "PROPFIND" when Files.ContainsKey(path) || Folders.ContainsKey(path):
                    var paths = http.Request.Headers["Depth"] == "1" ? Files.Keys.Concat(Folders.Keys).Where(p => p.Length > 0 && Parent(p) == path).Prepend(path) : [path];
                    http.Response.StatusCode = StatusCodes.Status207MultiStatus;
                    XNamespace dav = "DAV:";
                    await http.Response.WriteAsync(new XDocument(new XElement(dav + "multistatus", paths.Select(p => new XElement(dav + "response",
                        new XElement(dav + "href", "/" + string.Join('/', p.Split('/').Select(Uri.EscapeDataString))),
                        new XElement(dav + "propstat", new XElement(dav + "prop",
                            new XElement(dav + "resourcetype", Folders.ContainsKey(p) ? new XElement(dav + "collection") : null),
                            Files.TryGetValue(p, out var file) ? new XElement(dav + "getcontentlength", file.Length) : null,
                            new XElement(dav + "getlastmodified", new DateTime(2026, 12, 24, 20, 15, 0, DateTimeKind.Utc).ToString("R", CultureInfo.InvariantCulture)))))))).ToString());
                    break;
                case "GET" when Files.TryGetValue(path, out var content):
                    Reads++;
                    await http.Response.Body.WriteAsync(content);
                    break;
                case "PUT":
                    using (var body = new MemoryStream())
                    {
                        await http.Request.Body.CopyToAsync(body);
                        Files[path] = HalfWrites is null ? body.ToArray() : body.ToArray()[..(int)(body.Length / 2)];
                        http.Response.StatusCode = (int)(HalfWrites ?? HttpStatusCode.Created);
                    }

                    break;
                case "MOVE":
                    var target = Uri.UnescapeDataString(new Uri(http.Request.Headers["Destination"]!).AbsolutePath).Trim('/');
                    http.Response.StatusCode = !Files.TryRemove(path, out var moved) ? 404 : Files.TryAdd(target, moved) ? 201 : 412;
                    break;
                case "DELETE":
                    http.Response.StatusCode = Files.TryRemove(path, out _) ? 204 : 404;
                    break;
                default:
                    http.Response.StatusCode = 404;
                    break;
            }
        }

        private static string Parent(string path) => path.LastIndexOf('/') is >= 0 and var index ? path[..index] : string.Empty;
    }
}

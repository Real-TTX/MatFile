using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MatFile.Web.Api;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using MatPlatform;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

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

    // ---------------------------------------------------------------- Abschließen, wenn die Gegenstelle nicht mitspielt

    [Fact]
    public async Task The_rest_of_a_broken_attempt_is_not_a_taken_name()
    {
        var id = await UploadedAsync("film.mp4", "0123456789");
        _dav.Files[Hidden(id)] = "0123"u8.ToArray();

        Assert.Equal((HttpStatusCode.Created, "film.mp4"), await FinishAsync(id));
        Assert.Equal(["film.mp4"], _dav.Files.Keys);
        Assert.Equal("0123456789", Remote("film.mp4"));
    }

    [Theory]
    [InlineData("Fail", "bild.jpg")]
    [InlineData("Rename", "bild (2).jpg")]
    public async Task A_name_that_was_given_although_the_answer_got_lost_is_recognised(string onConflict, string name)
    {
        if (onConflict == "Rename")
        {
            _dav.Files["bild.jpg"] = "da"u8.ToArray();
        }

        // Der Proxy davor gibt auf, der Server dahinter hat umbenannt.
        _dav.AfterMove = () => HttpStatusCode.GatewayTimeout;
        var id = await UploadedAsync("bild.jpg", "0123456789", onConflict);
        Assert.Equal((HttpStatusCode.Created, name), await FinishAsync(id));
        Assert.Equal((HttpStatusCode.Created, name), await FinishAsync(id));
        Assert.Equal("0123456789", Remote(name));
        Assert.Equal(onConflict == "Rename" ? 2 : 1, _dav.Files.Count);
    }

    [Theory]
    [InlineData("Fail", "bild.jpg")]
    [InlineData("Rename", "bild (2).jpg")]
    public async Task The_next_attempt_recognises_it_when_the_server_was_gone_right_after(string onConflict, string name)
    {
        if (onConflict == "Rename")
        {
            _dav.Files["bild.jpg"] = "da"u8.ToArray();
        }

        _dav.AfterMove = () =>
        {
            _dav.Refuse = (_, _) => HttpStatusCode.BadGateway;
            return HttpStatusCode.BadGateway;
        };
        var id = await UploadedAsync("bild.jpg", "0123456789", onConflict);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await FinishAsync(id)).Status);

        (_dav.Refuse, _dav.AfterMove) = (null, null);
        Assert.Equal((HttpStatusCode.Created, name), await FinishAsync(id));
        Assert.Equal(onConflict == "Rename" ? 2 : 1, _dav.Files.Count);
        Assert.Empty(Directory.EnumerateFiles(Uploads, "*.part"));
    }

    [Fact]
    public async Task The_file_of_somebody_else_is_never_taken_for_the_own_one()
    {
        // Weder umbenennen noch gleich unter dem Namen schreiben: dieser Versuch hat nichts hinterlassen.
        _dav.Refuse = (method, path) => method == "MOVE" || (method == "PUT" && !path.StartsWith('.')) ? HttpStatusCode.Forbidden : null;
        var id = await UploadedAsync("bild.jpg", "0123456789");
        Assert.Equal(HttpStatusCode.Forbidden, (await FinishAsync(id)).Status);
        Assert.Empty(_dav.Files);

        // Zufällig genauso groß.
        _dav.Refuse = null;
        _dav.Files["bild.jpg"] = "9876543210"u8.ToArray();
        Assert.Equal(HttpStatusCode.Conflict, (await FinishAsync(id)).Status);
        Assert.Equal("9876543210", Remote("bild.jpg"));
    }

    [Fact]
    public async Task A_server_that_takes_files_but_renames_none_gets_them_under_their_name()
    {
        _dav.Refuse = (method, _) => method switch { "MOVE" => HttpStatusCode.MethodNotAllowed, "DELETE" => HttpStatusCode.Forbidden, _ => null };
        var parent = AppItemId.Of(_remote, "");

        Assert.Equal(HttpStatusCode.Created, (await _app.PostAsync($"{Files}/files?parentId={parent}&name=a.txt", new StringContent("eins"))).StatusCode);
        Assert.Equal("eins", Remote("a.txt"));

        // Hier darf MatFile auch nichts löschen: der versteckte Rest bleibt bei diesem einen Mal, danach weiß es Bescheid - nicht nur eine Stunde.
        Assert.Single(_dav.Files.Keys, IsHidden);
        _site.Services.GetRequiredService<UploadLocks>().Clock = new Later(TimeSpan.FromDays(3));
        _dav.Puts.Clear();
        Assert.Equal(HttpStatusCode.Conflict, (await _app.PostAsync($"{Files}/files?parentId={parent}&name=a.txt", new StringContent("zwei"))).StatusCode);
        var second = await _app.PostAsync($"{Files}/files?parentId={parent}&name=a.txt&onConflict=Rename", new StringContent("zwei"));
        Assert.Equal("a (2).txt", (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());
        var id = await UploadedAsync("b.txt", "drei");
        Assert.Equal((HttpStatusCode.Created, "b.txt"), await FinishAsync(id));
        Assert.Equal(["a (2).txt", "b.txt"], _dav.Puts);
        Assert.Equal("eins", Remote("a.txt"));

        // Erst wenn jemand den Speicherort ändert, kann es anders sein.
        _site.Db(db => { db.StorageRoot.Single(r => r.Id == _remote).SortOrder = 7; return db.SaveChanges(); });
        Assert.Equal((HttpStatusCode.Created, "c.txt"), await FinishAsync(await UploadedAsync("c.txt", "vier")));
        Assert.Equal(2, _dav.Files.Keys.Count(IsHidden));
    }

    [Fact]
    public async Task Whether_a_server_renames_is_asked_again_after_an_hour_and_after_a_failure_at_once()
    {
        async Task<string[]> WritesOfAsync(string name)
        {
            _dav.Puts.Clear();
            Assert.Equal((HttpStatusCode.Created, name), await FinishAsync(await UploadedAsync(name, name)));
            return [.. _dav.Puts.Select(path => IsHidden(path) ? "versteckt" : path)];
        }

        // Eine Störung ist keine Weigerung: die nächste Datei geht wieder den sicheren Weg.
        _dav.Refuse = (method, _) => method == "MOVE" ? HttpStatusCode.ServiceUnavailable : null;
        Assert.Equal(["versteckt", "a.txt"], await WritesOfAsync("a.txt"));
        Assert.Equal(["versteckt", "b.txt"], await WritesOfAsync("b.txt"));
        Assert.Equal(["a.txt", "b.txt"], _dav.Files.Keys.Order());

        // Mit 502 und 400 lehnen Apache und nginx hinter einem Proxy mit TLS jedes Ziel ab, auch morgen noch.
        var hours = 0;
        foreach (var refusal in new[] { HttpStatusCode.Forbidden, HttpStatusCode.BadGateway, HttpStatusCode.BadRequest })
        {
            _dav.Files.Clear();
            _dav.Refuse = (method, _) => method == "MOVE" ? refusal : null;
            Assert.Equal(["versteckt", "c.txt"], await WritesOfAsync("c.txt"));
            Assert.Equal(["d.txt"], await WritesOfAsync("d.txt"));
            _site.Services.GetRequiredService<UploadLocks>().Clock = new Later(TimeSpan.FromHours(hours += 2));
            Assert.Equal(["versteckt", "e.txt"], await WritesOfAsync("e.txt"));
            Assert.Equal(["c.txt", "d.txt", "e.txt"], _dav.Files.Keys.Order());
            _site.Services.GetRequiredService<UploadLocks>().Clock = new Later(TimeSpan.FromHours(hours += 2));
        }
    }

    [Theory]
    [InlineData("von jemand anderem", "von jemand anderem")]
    [InlineData("9876543210", "9876543210")]
    [InlineData("0123", null)]
    public async Task Only_the_own_rest_is_removed_where_nothing_can_be_renamed(string left, string? after)
    {
        // Der Server antwortet mit einem Fehler, und unter dem Namen liegt danach das hier.
        _dav.Refuse = (method, path) =>
        {
            if (method != "PUT" || IsHidden(path))
            {
                return method == "MOVE" ? HttpStatusCode.Forbidden : null;
            }

            _dav.Files[path] = Encoding.UTF8.GetBytes(left);
            return HttpStatusCode.BadGateway;
        };

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await FinishAsync(await UploadedAsync("bild.jpg", "0123456789"))).Status);
        Assert.Equal(after, _dav.Files.ContainsKey("bild.jpg") ? Remote("bild.jpg") : null);
    }

    [Fact]
    public async Task An_empty_file_is_not_the_one_that_was_on_its_way()
    {
        // Ob die Datei ihren Namen bekam, blieb offen; als der Server wiederkommt, liegt dort eine leere.
        _dav.AfterMove = () =>
        {
            _dav.Refuse = (_, _) => HttpStatusCode.BadGateway;
            return HttpStatusCode.BadGateway;
        };
        var id = await UploadedAsync("bild.jpg", "0123456789");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await FinishAsync(id)).Status);

        (_dav.Refuse, _dav.AfterMove) = (null, null);
        _dav.Files["bild.jpg"] = [];
        Assert.Equal(HttpStatusCode.Conflict, (await FinishAsync(id)).Status);
        Assert.Single(Directory.EnumerateFiles(Uploads, "*.part"));

        _dav.Files.Clear();
        Assert.Equal((HttpStatusCode.Created, "bild.jpg"), await FinishAsync(id));
        Assert.Equal("0123456789", Remote("bild.jpg"));
    }

    [Fact]
    public async Task The_pages_upload_to_a_server_that_renames_none_too()
    {
        _dav.Refuse = (method, _) => method == "MOVE" ? HttpStatusCode.NotImplemented : null;
        var browser = await BrowserAsync();

        Assert.Equal(HttpStatusCode.OK, (await PageUploadAsync(browser, "seite.txt", "0123456789")).Status);
        Assert.Equal(["seite.txt"], _dav.Files.Keys);
        Assert.Equal("0123456789", Remote("seite.txt"));

        // Ersetzen geht dort nur, indem hineingeschrieben wird.
        Assert.Equal(HttpStatusCode.OK, (await PageUploadAsync(browser, "seite.txt", "neu", overwrite: true)).Status);
        Assert.Equal(["seite.txt"], _dav.Files.Keys);
        Assert.Equal("neu", Remote("seite.txt"));
    }

    // ---------------------------------------------------------------- Ersetzen

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Until_the_new_file_is_whole_the_old_one_stays(bool asText)
    {
        var browser = await BrowserAsync();
        _dav.Files["alt.txt"] = "alt"u8.ToArray();

        async Task<(HttpStatusCode Status, string? Error)> ReplaceAsync(string text)
        {
            if (!asText)
            {
                return await PageUploadAsync(browser, "alt.txt", text, overwrite: true);
            }

            var answer = await browser.PutAsJsonAsync("/api/fs/text", new { rootId = _remote, path = "alt.txt", content = text });
            var json = await answer.Content.ReadFromJsonAsync<JsonElement>();
            return (answer.StatusCode, json.TryGetProperty("error", out var error) ? error.GetString() : null);
        }

        void AssertOnly(string text)
        {
            Assert.Equal(["alt.txt"], _dav.Files.Keys);
            Assert.Equal(text, Remote("alt.txt"));
        }

        // Nur die Hälfte passt noch.
        _dav.HalfWrites = HttpStatusCode.InsufficientStorage;
        Assert.Equal((HttpStatusCode.InsufficientStorage, "space_full"), await ReplaceAsync("0123456789"));
        AssertOnly("alt");

        // Der neue Inhalt kommt ganz an, nur die Antwort nicht: auch dann bleibt nichts davon liegen.
        _dav.HalfWrites = null;
        _dav.Refuse = (method, path) =>
        {
            if (method != "PUT")
            {
                return null;
            }

            _dav.Files[path] = "0123456789"u8.ToArray();
            return HttpStatusCode.GatewayTimeout;
        };
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "remote_error"), await ReplaceAsync("0123456789"));
        AssertOnly("alt");

        // Der Server ist beim Tauschen gerade nicht zu erreichen.
        _dav.Refuse = (method, _) => method == "MOVE" ? HttpStatusCode.ServiceUnavailable : null;
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "remote_error"), await ReplaceAsync("0123456789"));
        AssertOnly("alt");

        // Getauscht, nur die Antwort geht verloren.
        _dav.Refuse = null;
        _dav.AfterMove = () => HttpStatusCode.GatewayTimeout;
        Assert.Equal(HttpStatusCode.OK, (await ReplaceAsync("0123456789")).Status);
        AssertOnly("0123456789");

        // In diesem Ordner darf nichts Neues entstehen, die Datei selbst lässt sich ändern.
        _dav.AfterMove = null;
        _dav.Refuse = (method, path) => method == "PUT" && IsHidden(path) ? HttpStatusCode.Forbidden : null;
        Assert.Equal(HttpStatusCode.OK, (await ReplaceAsync("neu")).Status);
        AssertOnly("neu");

        // Oder der Server benennt nie um, weil vor ihm ein Proxy mit TLS steht.
        foreach (var (hours, refusal) in new[] { (0, HttpStatusCode.BadGateway), (2, HttpStatusCode.BadRequest) })
        {
            _site.Services.GetRequiredService<UploadLocks>().Clock = new Later(TimeSpan.FromHours(hours));
            _dav.Refuse = (method, _) => method == "MOVE" ? refusal : null;
            Assert.Equal(HttpStatusCode.OK, (await ReplaceAsync($"{refusal}")).Status);
            AssertOnly($"{refusal}");
        }
    }

    [Fact]
    public async Task A_folder_is_never_replaced_by_a_file()
    {
        _dav.Folders["alt.txt"] = 0;
        _dav.Files["alt.txt/drin.txt"] = [1];
        Assert.Equal((HttpStatusCode.Conflict, "conflict"), await PageUploadAsync(await BrowserAsync(), "alt.txt", "neu", overwrite: true));
        Assert.Equal(["alt.txt/drin.txt"], _dav.Files.Keys);
    }

    [Fact]
    public async Task A_closed_tab_does_not_stop_what_is_complete()
    {
        var browser = await BrowserAsync();
        _dav.Files["alt.txt"] = "alt"u8.ToArray();
        using var closed = new CancellationTokenSource();
        using var go = new ManualResetEventSlim();

        // Der Tab geht zu, während der Server nach der alten Datei gefragt wird.
        _dav.Refuse = (method, path) =>
        {
            if (method == "PROPFIND" && path == "alt.txt" && !closed.IsCancellationRequested)
            {
                closed.Cancel();
                go.Wait(TimeSpan.FromSeconds(10));
            }

            return null;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PageUploadAsync(browser, "alt.txt", "0123456789", overwrite: true, closed.Token));
        await Task.Delay(200);
        go.Set();
        await UntilAsync(() => Remote("alt.txt") == "0123456789" && !Directory.EnumerateFiles(Uploads).Any());
        Assert.Equal(["alt.txt"], _dav.Files.Keys);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    public async Task A_file_that_was_cut_off_silently_is_not_taken_for_whole(int kept)
    {
        _dav.KeepsAtMost = kept;
        var parent = AppItemId.Of(_remote, "");
        Assert.Equal(HttpStatusCode.InsufficientStorage, (await _app.PostAsync($"{Files}/files?parentId={parent}&name=neu.txt", new StringContent("0123456789"))).StatusCode);
        Assert.Empty(_dav.Files);

        // Der Upload bleibt: er ist die einzige ganze Kopie.
        var id = await UploadedAsync("neu.txt", "0123456789");
        Assert.Equal(HttpStatusCode.InsufficientStorage, (await FinishAsync(id)).Status);
        Assert.Empty(_dav.Files);
        Assert.Equal(10, (await _app.GetFromJsonAsync<JsonElement>($"{Files}/uploads/{id}")).GetProperty("received").GetInt64());

        // Auch beim Ersetzen durch die Seiten; dort steht noch die alte Datei.
        _dav.KeepsAtMost = null;
        _dav.Files["alt.txt"] = "alt"u8.ToArray();
        _dav.KeepsAtMost = kept;
        Assert.Equal((HttpStatusCode.InsufficientStorage, "space_full"), await PageUploadAsync(await BrowserAsync(), "alt.txt", "0123456789", overwrite: true));
        Assert.Equal("alt", Remote("alt.txt"));

        _dav.KeepsAtMost = null;
        Assert.Equal((HttpStatusCode.Created, "neu.txt"), await FinishAsync(id));
        Assert.Equal("0123456789", Remote("neu.txt"));
    }

    [Fact]
    public async Task A_server_that_tells_no_sizes_is_believed()
    {
        _dav.HidesSizes = true;
        var id = await UploadedAsync("a.txt", "0123456789");
        Assert.Equal((HttpStatusCode.Created, "a.txt"), await FinishAsync(id));

        // Auch wenn sich dort nichts lesen lässt: ein Ordner nur zum Abgeben.
        _dav.Refuse = (method, _) => method == "GET" ? HttpStatusCode.Forbidden : null;
        id = await UploadedAsync("b.txt", "0123456789");
        Assert.Equal((HttpStatusCode.Created, "b.txt"), await FinishAsync(id));

        // Eine leere Datei ist leer.
        id = await UploadedAsync("leer.txt", "");
        Assert.Equal((HttpStatusCode.Created, "leer.txt"), await FinishAsync(id));
        Assert.Equal(["a.txt", "b.txt", "leer.txt"], _dav.Files.Keys.Order());
    }

    [Fact]
    public async Task The_pages_get_an_answer_when_a_library_fails()
    {
        // Kein StorageException, sondern was der XML-Leser wirft.
        _dav.Garbles = true;
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "root_unavailable"), await PageUploadAsync(await BrowserAsync(), "a.txt", "x"));

        foreach (var (code, status) in new[] { ("locked", 423), ("space_full", 507), ("root_unavailable", 503), ("connection_failed", 503), ("conflict", 409), ("invalid_name", 400) })
        {
            Assert.Equal(status, ((IStatusCodeHttpResult)FileOperationEndpoints.Problem(code)).StatusCode);
        }
    }

    // ---------------------------------------------------------------- Listen

    [Fact]
    public async Task A_folder_is_read_once_for_all_its_pages()
    {
        _dav.Folders["fotos"] = 0;
        foreach (var number in Enumerable.Range(1, 6))
        {
            _dav.Files[$"fotos/{number}.jpg"] = [1];
        }

        var parent = AppItemId.Of(_remote, "fotos");

        Assert.Equal(("1.jpg 2.jpg", 6), await PageAsync(_app, parent, 0));
        Assert.Equal(1, _dav.Lists);

        // Was inzwischen am Server geschieht, verschiebt die Seiten nicht gegeneinander.
        _dav.Files["fotos/0.jpg"] = [1];
        Assert.Equal(("3.jpg 4.jpg", 6), await PageAsync(_app, parent, 2));
        Assert.Equal(("5.jpg 6.jpg", 6), await PageAsync(_app, parent, 4));
        Assert.Equal(1, _dav.Lists);

        // Eine andere Reihenfolge ist eine andere Liste, und die erste Seite wird immer gelesen.
        Assert.Equal(("4.jpg 3.jpg", 7), await PageAsync(_app, parent, 2, "&descending=true"));
        Assert.Equal(("0.jpg 1.jpg", 7), await PageAsync(_app, parent, 0));
        Assert.Equal(3, _dav.Lists);

        // Was über MatFile geschieht, gilt sofort: hochladen, umbenennen, löschen, ein Ordner.
        Assert.Equal(HttpStatusCode.Created, (await _app.PostAsync($"{Files}/files?parentId={parent}&name=7.jpg", new StringContent("x"))).StatusCode);
        Assert.Equal(("2.jpg 3.jpg", 8), await PageAsync(_app, parent, 2));
        await _app.PostAsJsonAsync($"{Files}/items/{AppItemId.Of(_remote, "fotos/0.jpg")}/rename", new { name = "9.jpg" });
        Assert.Equal(("3.jpg 4.jpg", 8), await PageAsync(_app, parent, 2));
        await _app.DeleteAsync($"{Files}/items/{AppItemId.Of(_remote, "fotos/1.jpg")}");
        Assert.Equal(("4.jpg 5.jpg", 7), await PageAsync(_app, parent, 2));
        Assert.Equal(6, _dav.Lists);
        Assert.Equal(("6.jpg 7.jpg", 7), await PageAsync(_app, parent, 4));
        Assert.Equal(6, _dav.Lists);

        // Nach einer halben Minute ist sie alt.
        var lists = _site.Services.GetRequiredService<FolderLists>();
        lists.Clock = new Later(FolderLists.Lifetime + TimeSpan.FromSeconds(1));
        _dav.Files["fotos/8.jpg"] = [1];
        Assert.Equal(("6.jpg 7.jpg", 8), await PageAsync(_app, parent, 4));
        Assert.Equal(7, _dav.Lists);
    }

    [Fact]
    public async Task A_kept_list_is_only_for_those_who_may_see_it()
    {
        foreach (var number in Enumerable.Range(1, 5))
        {
            _dav.Files[$"{number}.jpg"] = [1];
        }

        var parent = AppItemId.Of(_remote, "");
        await PageAsync(_app, parent, 0);

        var person = SignIn.AddUser(_site, "transfer-vera", "Start12345", null);
        var role = _site.AddRole("transfer-vera", Permission.UseExplorer);
        _site.Db(db => { db.UserRole.Add(new UserRole { UserId = person, RoleId = role }); return db.SaveChanges(); });
        var key = MatDeviceSignIn.KeyPrefix + Guid.NewGuid().ToString("N");
        _site.Db(db => { db.UserDevice.Add(new UserDevice { UserId = person, KeyHash = MatDeviceSignIn.Hash(key), Client = "matdrive-ios", DeviceName = "iPad" }); return db.SaveChanges(); });
        using var other = _site.CreateClient();
        other.DefaultRequestHeaders.Authorization = new("Bearer", key);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{Files}/items?parentId={parent}&offset=2&limit=2")).StatusCode);

        // Derselbe Speicherort an einer anderen Stelle ist ein anderer.
        _dav.Folders["anders"] = 0;
        _site.Db(db => { db.StorageRoot.Single(r => r.Id == _remote).BasePath = "/anders"; return db.SaveChanges(); });
        Assert.Equal(("", 0), await PageAsync(_app, parent, 2));
    }

    [Fact]
    public async Task Only_entries_whose_id_leads_back_to_them_are_listed()
    {
        _dav.Folders["a"] = 0;
        _dav.Folders["c\\d"] = 0;
        foreach (var path in new[] { "a/b.txt", "a\\b.txt", "bericht.txt", "bericht.txt ", "mit\tTab.txt", "c\\d/in.txt" })
        {
            _dav.Files[path] = Encoding.UTF8.GetBytes(path);
        }

        var list = await _app.GetFromJsonAsync<JsonElement>($"{Files}/items?parentId={AppItemId.Of(_remote, "")}");
        var found = await _app.GetFromJsonAsync<JsonElement>($"{Files}/search?q=.txt&parentId={AppItemId.Of(_remote, "")}");

        foreach (var page in new[] { list, found })
        {
            var items = page.GetProperty("items").EnumerateArray().ToList();
            var names = items.Select(item => item.GetProperty("name").GetString()!).ToList();
            Assert.Equal(items.Count, page.GetProperty("total").GetInt32());
            Assert.Contains("bericht.txt", names);
            Assert.DoesNotContain(names, name => name.Contains('\\') || name.Contains('\t'));

            foreach (var item in items.Where(item => item.GetProperty("kind").GetString() == "File"))
            {
                // Was unter der Kennung liegt, ist genau dieser Eintrag und nicht der daneben.
                var content = await _app.GetStringAsync($"{Files}/items/{item.GetProperty("id").GetString()}/content");
                Assert.Equal(item.GetProperty("name").GetString(), content[(content.LastIndexOf('/') + 1)..]);
            }
        }

        Assert.Equal(["a/b.txt"], await Task.WhenAll(found.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("name").GetString() == "b.txt")
            .Select(i => _app.GetStringAsync($"{Files}/items/{i.GetProperty("id").GetString()}/content"))));
    }

    [Fact]
    public async Task A_missing_base_folder_is_not_a_deleted_folder()
    {
        _dav.Folders["fotos"] = 0;
        var url = $"{Files}/items?parentId={AppItemId.Of(_remote, "fotos")}";
        Assert.Equal(HttpStatusCode.OK, (await _app.GetAsync(url)).StatusCode);

        _dav.Folders.TryRemove("fotos", out _);
        Assert.Equal(HttpStatusCode.NotFound, (await _app.GetAsync(url)).StatusCode);

        // Der ganze Speicherort ist weg, etwa eine Platte, die nicht eingehängt ist.
        _dav.Folders.Clear();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _app.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _app.GetAsync($"{Files}/items?parentId={AppItemId.Of(_remote, "")}")).StatusCode);
    }

    // ---------------------------------------------------------------- Suche

    [Fact]
    public async Task A_new_search_takes_the_place_of_the_oldest()
    {
        _dav.Files["treffer.txt"] = [1];
        _site.Db(db => { db.StorageRoot.Single(r => r.Id == _root).IsEnabled = false; return db.SaveChanges(); });
        _dav.Gate = new TaskCompletionSource();

        // Wie jemand tippt: jeder Buchstabe eine Suche, und alle hängen noch.
        var searches = new List<Task<JsonElement>>();
        foreach (var query in new[] { "tr", "tre", "tref", "treff", "treffe", "treffer" })
        {
            searches.Add(_app.GetFromJsonAsync<JsonElement>($"{Files}/search?q={query}"));
            var count = searches.Count;
            await UntilAsync(() => _dav.Lists == count);
        }

        foreach (var given in searches[..2])
        {
            var page = await given.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((0, true), (page.GetProperty("total").GetInt32(), page.GetProperty("isPartial").GetBoolean()));
        }

        Assert.All(searches[2..], search => Assert.False(search.IsCompleted));
        _dav.Gate.SetResult();

        foreach (var page in await Task.WhenAll(searches[2..]))
        {
            Assert.Equal((1, false), (page.GetProperty("total").GetInt32(), page.GetProperty("isPartial").GetBoolean()));
        }
    }

    [Fact]
    public async Task A_single_letter_searches_nothing()
    {
        _dav.Files["a.txt"] = [1];

        // Ein "ü" aus zwei Zeichen ist auch nur eines.
        foreach (var query in new[] { "a", "%20a%20", Uri.EscapeDataString("u\u0308") })
        {
            var page = await _app.GetFromJsonAsync<JsonElement>($"{Files}/search?q={query}");
            Assert.Equal((0, false), (page.GetProperty("total").GetInt32(), page.GetProperty("isPartial").GetBoolean()));
        }

        Assert.Equal(0, _dav.Lists);
    }

    // ---------------------------------------------------------------- Hilfen

    private string Remote(string path) => Encoding.UTF8.GetString(_dav.Files[path]);

    private static string Hidden(string id) => $".{Guid.Parse(id):N}.matfile-part";

    private static bool IsHidden(string path) => path.EndsWith(".matfile-part", StringComparison.Ordinal);

    /// <summary>Ein Upload in Stücken an den entfernten Speicherort, bei dem nur noch der Abschluss fehlt.</summary>
    private async Task<string> UploadedAsync(string name, string text, string onConflict = "Fail")
    {
        var begun = await _app.PostAsJsonAsync(Files + "/uploads", new { size = text.Length, parentId = AppItemId.Of(_remote, ""), name, onConflict });
        Assert.Equal(HttpStatusCode.Created, begun.StatusCode);
        var id = (await begun.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await _app.PutAsync($"{Files}/uploads/{id}/chunk?offset=0", new StringContent(text))).StatusCode);
        return id;
    }

    private async Task<(HttpStatusCode Status, string? Name)> FinishAsync(string id)
    {
        var answer = await _app.PostAsync($"{Files}/uploads/{id}/finish", null);
        var json = await answer.Content.ReadFromJsonAsync<JsonElement>();
        return (answer.StatusCode, json.TryGetProperty("name", out var name) ? name.GetString() : null);
    }

    private static async Task<(string Names, int Total)> PageAsync(HttpClient app, string parent, int offset, string more = "")
    {
        var page = await app.GetFromJsonAsync<JsonElement>($"{Files}/items?parentId={parent}&offset={offset}&limit=2{more}");
        return (string.Join(' ', page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("name").GetString())), page.GetProperty("total").GetInt32());
    }

    /// <summary>Ein angemeldeter Browser am echten Server.</summary>
    private async Task<HttpClient> BrowserAsync()
    {
        using var scope = _site.Services.CreateScope();
        var http = _site.Context(scope);
        await scope.ServiceProvider.GetRequiredService<AuthService>().StartSessionAsync(http, _site.AdminId());
        var browser = _site.CreateClient();
        browser.DefaultRequestHeaders.Add("Cookie", http.Response.Headers.SetCookie.Select(cookie => cookie!.Split(';')[0]));
        return browser;
    }

    /// <summary>Beginnen, ein Stück, abschließen - bis etwas davon scheitert.</summary>
    private async Task<(HttpStatusCode Status, string? Error)> PageUploadAsync(
        HttpClient browser, string name, string text, bool overwrite = false, CancellationToken closed = default)
    {
        var answer = await browser.PostAsJsonAsync("/api/fs/upload/begin", new { rootId = _remote, path = "", name, size = text.Length, overwrite });

        if (answer.IsSuccessStatusCode)
        {
            var id = (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("uploadId").GetString();
            Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/api/fs/upload/chunk?uploadId={id}&offset=0", new StringContent(text))).StatusCode);
            answer = await browser.PostAsync($"/api/fs/upload/finish?uploadId={id}", null, closed);
        }

        var json = await answer.Content.ReadFromJsonAsync<JsonElement>();
        return (answer.StatusCode, json.TryGetProperty("error", out var error) ? error.GetString() : null);
    }

    /// <summary>Die Uhr, um so viel vorgestellt.</summary>
    private sealed class Later(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + ahead;
    }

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
}

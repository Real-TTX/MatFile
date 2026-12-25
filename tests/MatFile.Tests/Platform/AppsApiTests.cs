using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatFile.Web.Api;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatFile.Tests.Platform;

/// <summary>Die App mit einem Gerät des Administrators; die Anmeldung kostet mehr als jeder Aufruf danach.</summary>
public sealed class AppsSite : MatFileFactory
{
    private HttpClient? _app;

    public async Task<HttpClient> AppAsync() => _app ??= await this.DeviceAsync(this.AdminId());
}

/// <summary>
/// Die feste Schnittstelle für Apps (docs/APPS-API.md). Die Namen und Wörter stehen hier ausgeschrieben: ändert sich eines, soll ein Test scheitern -
/// sie stehen auch in Apps, die schon auf fremden Telefonen liegen.
/// </summary>
public sealed partial class AppsApiTests : IClassFixture<AppsSite>, IDisposable
{
    private const string Files = "/api/apps/v1/files";
    private const string Chunk = "application/octet-stream";

    private readonly AppsSite _site;
    private readonly string _folder = Directory.CreateTempSubdirectory("matfile-apps-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("matfile-apps-outside-").FullName;
    private readonly string _name;
    private readonly long _root;

    public AppsApiTests(AppsSite site)
    {
        _site = site;
        _name = Path.GetFileName(_folder);
        _root = AddRoot(_name, _folder);
    }

    public void Dispose()
    {
        // Jeder Test sieht nur seine eigenen Speicherorte.
        _site.Db(db =>
        {
            foreach (var root in db.StorageRoot)
            {
                root.IsEnabled = false;
            }

            return db.SaveChanges();
        });

        // Ein angefangener Upload gehört nicht zum nächsten Test.
        foreach (var file in Directory.EnumerateFiles(Uploads))
        {
            File.Delete(file);
        }

        // Den Link zuerst und für sich: rekursiv löscht Windows ihn nicht.
        if (Directory.Exists(Local("Link")))
        {
            Directory.Delete(Local("Link"));
        }

        Directory.Delete(_folder, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    // ---------------------------------------------------------------- Die Wörter der Schnittstelle

    [Fact]
    public async Task The_capabilities_say_what_the_server_can()
    {
        var app = await _site.AppAsync();

        var can = await OkAsync(await app.GetAsync(Files + "/capabilities"));
        Assert.Equal(["product", "version", "can", "maxSimpleUploadBytes", "chunkBytes"], Names(can));
        Assert.Equal("MatFile", can.GetProperty("product").GetString());
        Assert.NotEmpty(can.GetProperty("version").GetString()!);
        Assert.Equal(["download", "upload", "createFolder", "rename", "delete", "search", "sort"], Words(can.GetProperty("can")));
        Assert.Equal(64 * 1024 * 1024, can.GetProperty("maxSimpleUploadBytes").GetInt64());
        Assert.Equal(8 * 1024 * 1024, can.GetProperty("chunkBytes").GetInt64());

        using var limit = Limit(10);
        can = await OkAsync(await app.GetAsync(Files + "/capabilities"));
        Assert.Equal(["product", "version", "can", "maxFileBytes", "maxSimpleUploadBytes", "chunkBytes"], Names(can));
        Assert.Equal(10 * 1024 * 1024, can.GetProperty("maxFileBytes").GetInt64());
        Assert.Equal(10 * 1024 * 1024, can.GetProperty("maxSimpleUploadBytes").GetInt64());
    }

    [Fact]
    public async Task An_item_has_these_names_and_no_others()
    {
        Write("fotos/DJ1.jpg", "12345");
        File.SetLastWriteTimeUtc(Local("fotos/DJ1.jpg"), new DateTime(2026, 12, 24, 20, 15, 0, 500, DateTimeKind.Utc));
        Directory.CreateDirectory(Local("fotos/alt"));
        var app = await _site.AppAsync();

        var list = await OkAsync(await app.GetAsync($"{Files}/items?parentId={Id("fotos")}"));
        Assert.Equal(["folder", "items", "total", "offset", "limit", "can"], Names(list));
        Assert.Equal((2, 0, 200), (list.GetProperty("total").GetInt32(), list.GetProperty("offset").GetInt32(), list.GetProperty("limit").GetInt32()));
        Assert.Equal(["download", "upload", "createFolder", "rename", "delete"], Words(list.GetProperty("can")));

        var folder = list.GetProperty("folder");
        Assert.Equal(["id", "parentId", "kind", "name", "location"], Names(folder));
        Assert.Equal((Id("fotos"), Id(""), "Folder", "fotos", "/" + _name), (Text(folder, "id"), Text(folder, "parentId"), Text(folder, "kind"), Text(folder, "name"), Text(folder, "location")));

        var sub = list.GetProperty("items")[0];
        Assert.Equal(["id", "parentId", "kind", "name", "modifiedAt", "location"], Names(sub));
        Assert.Equal(("Folder", "alt", $"/{_name}/fotos"), (Text(sub, "kind"), Text(sub, "name"), Text(sub, "location")));

        var file = list.GetProperty("items")[1];
        Assert.Equal(["id", "parentId", "kind", "name", "size", "contentType", "eTag", "modifiedAt", "location"], Names(file));
        Assert.Equal((Id("fotos/DJ1.jpg"), Id("fotos"), "File", "DJ1.jpg"), (Text(file, "id"), Text(file, "parentId"), Text(file, "kind"), Text(file, "name")));
        Assert.Equal((5, "image/jpeg", "2026-12-24T20:15:00Z"), (file.GetProperty("size").GetInt64(), Text(file, "contentType"), Text(file, "modifiedAt")));
        Assert.Matches("^\"5-[0-9a-f]+\"$", Text(file, "eTag"));

        // Einzeln kommt dasselbe, dazu was die Person dort darf.
        var single = await OkAsync(await app.GetAsync($"{Files}/items/{Id("fotos/DJ1.jpg")}"));
        Assert.Equal(["id", "parentId", "kind", "name", "size", "contentType", "eTag", "modifiedAt", "location", "can"], Names(single));
        Assert.Equal(Text(file, "eTag"), Text(single, "eTag"));
        Assert.Equal(["download", "upload", "createFolder", "rename", "delete"], Words(single.GetProperty("can")));
    }

    [Fact]
    public void The_words_and_limits_are_these()
    {
        Assert.Equal(["Folder", "File"], Enum.GetNames<AppItemKind>());
        Assert.Equal(["Name", "Modified", "Size", "Type"], Enum.GetNames<AppSort>());
        Assert.Equal(["Fail", "Rename"], Enum.GetNames<AppNameConflict>());
        Assert.Equal(["Pending", "Running", "Completed", "Failed", "Cancelled"], Enum.GetNames<JobStatus>());

        // Kestrel nimmt sonst nur 30 MB an; der Testserver hat gar keine Grenze, darum stehen sie hier.
        var limits = _site.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith(Files, StringComparison.Ordinal))
            .ToDictionary(
                e => $"{string.Join(',', e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])} {e.RoutePattern.RawText![Files.Length..]}",
                e => e.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
        Assert.Equal(64L * 1024 * 1024, limits["POST /files"]);
        Assert.Equal(16L * 1024 * 1024, limits["PUT /uploads/{id}/chunk"]);
        Assert.Equal(64L * 1024, limits["POST /folders"]);
        Assert.DoesNotContain(null, limits.Values);
    }

    // ---------------------------------------------------------------- Wer darf hinein

    [Fact]
    public async Task Without_a_device_there_is_nothing_to_see()
    {
        var wrong = _site.Browser();
        wrong.DefaultRequestHeaders.Authorization = new("Bearer", "mdk_wrong");

        // Auch wer im Browser angemeldet ist, ist es hier nicht: sonst könnte eine fremde Seite in seinem Namen fragen.
        foreach (var client in new[] { _site.Browser(), wrong, await _site.SignedInAsync(_site.AdminId()), _site.Api() })
        {
            foreach (var path in new[] { "/capabilities", "/items", "/nothing" })
            {
                await ErrorAsync(await client.GetAsync(Files + path), HttpStatusCode.Unauthorized);
            }
        }
    }

    [Fact]
    public async Task Without_the_right_for_the_explorer_every_call_is_refused()
    {
        var role = _site.AddRole("apps-no-explorer", Permission.ViewActivityLog);
        var app = await PersonAsync("apps-nora", role, RootPermissions.Full);

        foreach (var path in new[] { "/capabilities", "/items", $"/items/{Id("")}", "/search?q=a", "/nothing" })
        {
            await ErrorAsync(await app.GetAsync(Files + path), HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Without_any_location_the_list_is_empty_and_no_id_leads_anywhere()
    {
        Write("geheim.txt", "x");
        var app = await PersonAsync("apps-olga", _site.AddRole("apps-nothing", Permission.UseExplorer), null);

        var list = await OkAsync(await app.GetAsync(Files + "/items"));
        Assert.Equal((0, 0), (list.GetProperty("total").GetInt32(), list.GetProperty("items").GetArrayLength()));
        Assert.Equal(0, (await OkAsync(await app.GetAsync(Files + "/search?q=geheim"))).GetProperty("total").GetInt32());

        await NowhereAsync(app, Id("geheim.txt"));
        await NowhereAsync(app, Id(""));
        Assert.True(File.Exists(Local("geheim.txt")));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("write")]
    [InlineData("delete")]
    [InlineData("upload")]
    [InlineData("download")]
    [InlineData("all")]
    public async Task Each_action_needs_exactly_its_right(string missing)
    {
        // "all": nur ansehen.
        bool Has(string right) => missing != "all" && missing != right;
        Write("a.txt", "a");
        Write("b.txt", "b");
        var app = await PersonAsync("apps-right-" + missing, _site.AddRole("apps-right-" + missing, Permission.UseExplorer),
            new RootPermissions(true, Has("write"), Has("delete"), Has("upload"), Has("download")));

        string[] expected =
        [
            .. Has("download") ? ["download"] : Array.Empty<string>(),
            .. Has("upload") ? ["upload"] : Array.Empty<string>(),
            .. Has("write") ? ["createFolder", "rename"] : Array.Empty<string>(),
            .. Has("delete") ? ["delete"] : Array.Empty<string>()
        ];
        Assert.Equal(expected, Words((await OkAsync(await app.GetAsync($"{Files}/items?parentId={Id("")}"))).GetProperty("can")));
        Assert.Equal(expected, Words((await OkAsync(await app.GetAsync($"{Files}/items/{Id("a.txt")}"))).GetProperty("can")));
        Assert.Equal(expected, Words((await OkAsync(await app.GetAsync(Files + "/search?q=a.txt"))).GetProperty("items").EnumerateArray().Single().GetProperty("can")));

        async Task CheckAsync(string right, HttpStatusCode status, HttpResponseMessage answer)
        {
            if (Has(right))
            {
                Assert.Equal(status, answer.StatusCode);
            }
            else
            {
                await ErrorAsync(answer, HttpStatusCode.Forbidden);
            }
        }

        await CheckAsync("download", HttpStatusCode.OK, await app.GetAsync($"{Files}/items/{Id("a.txt")}/content"));
        await CheckAsync("write", HttpStatusCode.Created, await PostAsync(app, "/folders", new { parentId = Id(""), name = "Neu" }));
        await CheckAsync("write", HttpStatusCode.OK, await PostAsync(app, $"/items/{Id("a.txt")}/rename", new { name = "c.txt" }));
        await CheckAsync("delete", HttpStatusCode.NoContent, await app.DeleteAsync($"{Files}/items/{Id("b.txt")}"));
        await CheckAsync("upload", HttpStatusCode.Created, await SendAsync(app, "", "d.txt", "d"));
        await CheckAsync("upload", HttpStatusCode.Created, await PostAsync(app, "/uploads", new { size = 1, parentId = Id(""), name = "e.txt" }));

        Assert.Equal(Has("write"), Directory.Exists(Local("Neu")) && File.Exists(Local("c.txt")));
        Assert.Equal(Has("delete"), !File.Exists(Local("b.txt")));
        Assert.Equal(Has("upload"), File.Exists(Local("d.txt")));
    }

    [Fact]
    public async Task An_id_never_leads_out()
    {
        File.WriteAllText(Path.Combine(_outside, "geheim.txt"), "x");
        Write("a/b.txt", "b");
        LinkOutside("Link");
        var app = await PersonAsync("apps-paul", _site.AddRole("apps-paul", Permission.UseExplorer), RootPermissions.Full);
        var other = AddRoot("other", _outside);

        string[] paths =
        [
            "..", "../" + Path.GetFileName(_outside) + "/geheim.txt", "a/../../" + Path.GetFileName(_outside) + "/geheim.txt", "a/../a/b.txt", "./a/b.txt", "a//b.txt", "/a/b.txt",
            "a\\b.txt", "a/b.txt/", " ", _outside.Replace('\\', '/') + "/geheim.txt", "/etc/passwd", "a/b.txt\n", "a/b.txt\0", "Link", "Link/geheim.txt", "gibt es nicht"
        ];

        foreach (var id in paths.Select(path => Encode($"{_root}:{path}"))
                     .Concat([Encode($"{other}:"), Encode($"{other}:geheim.txt"), Encode($"0{_root}:a/b.txt"), Encode($"+{_root}:a/b.txt"), Encode("a/b.txt"), Encode(":a/b.txt")])
                     .Concat(["x", "%20", "****", "..", Convert.ToBase64String([0xFF, 0xFE, 0x3A]).TrimEnd('='), Id("a/b.txt") + "=", new string('A', 20_000)]))
        {
            await NowhereAsync(app, id);
        }

        Assert.Equal(["geheim.txt"], Directory.EnumerateFileSystemEntries(_outside).Select(Path.GetFileName));
        Assert.Equal("b", File.ReadAllText(Local("a/b.txt")));

        // Der Link steht auch in keiner Liste, und die Suche folgt ihm nicht.
        Assert.Equal(["a"], await NamesAsync(app, ""));
        Assert.Equal(0, (await OkAsync(await app.GetAsync(Files + "/search?q=geheim"))).GetProperty("total").GetInt32());
    }

    // ---------------------------------------------------------------- Ansehen

    [Fact]
    public async Task The_locations_come_in_their_own_order_even_when_one_is_away()
    {
        var gone = AddRoot("Archiv", Path.Combine(_outside, "weg"));
        _site.Db(db =>
        {
            db.StorageRoot.Single(r => r.Id == _root).SortOrder = 1;
            db.StorageRoot.Single(r => r.Id == gone).SortOrder = 2;
            return db.SaveChanges();
        });
        Write("Zeugnis.pdf", "x");
        var app = await _site.AppAsync();

        var list = await OkAsync(await app.GetAsync(Files + "/items?sort=Name&descending=true"));
        Assert.Equal(["items", "total", "offset", "limit", "can"], Names(list));
        Assert.Empty(Words(list.GetProperty("can")));
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([_name, "Archiv"], items.Select(i => Text(i, "name")));
        Assert.All(items, item => Assert.Equal(["id", "kind", "name", "location"], Names(item)));
        Assert.Equal((Id(""), "Folder", "/"), (Text(items[0], "id"), Text(items[0], "kind"), Text(items[0], "location")));

        // Ein Speicherort lässt sich nicht umbenennen, nur sein Inhalt.
        var single = await OkAsync(await app.GetAsync($"{Files}/items/{Id("")}"));
        Assert.Equal(["download", "upload", "createFolder"], Words(single.GetProperty("can")));

        // Der fehlende antwortet mit 503 und nicht mit 404 - die App vergäße ihn sonst.
        var away = AppItemId.Of(gone, "");
        await ErrorAsync(await app.GetAsync($"{Files}/items?parentId={away}"), HttpStatusCode.ServiceUnavailable);
        await ErrorAsync(await app.GetAsync($"{Files}/items/{AppItemId.Of(gone, "a.txt")}"), HttpStatusCode.ServiceUnavailable);
        await ErrorAsync(await app.GetAsync($"{Files}/items/{AppItemId.Of(gone, "a.txt")}/content"), HttpStatusCode.ServiceUnavailable);
        await ErrorAsync(await PostAsync(app, "/folders", new { parentId = away, name = "Neu" }), HttpStatusCode.ServiceUnavailable);
        await ErrorAsync(await app.DeleteAsync($"{Files}/items/{AppItemId.Of(gone, "a.txt")}"), HttpStatusCode.ServiceUnavailable);
        await ErrorAsync(await SendAsync(app, "", "a.txt", "a", parentId: away), HttpStatusCode.ServiceUnavailable);
        Assert.False(Directory.Exists(Path.Combine(_outside, "weg")));

        // Die Suche findet, was da ist, und sagt, dass etwas fehlt.
        var found = await OkAsync(await app.GetAsync(Files + "/search?q=zeugnis"));
        Assert.Equal((1, true), (found.GetProperty("total").GetInt32(), found.GetProperty("isPartial").GetBoolean()));
        found = await OkAsync(await app.GetAsync($"{Files}/search?q=zeugnis&parentId={Id("")}"));
        Assert.Equal((1, false), (found.GetProperty("total").GetInt32(), found.GetProperty("isPartial").GetBoolean()));
    }

    [Fact]
    public async Task A_list_is_sorted_as_people_expect()
    {
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (name, size, age) in new[] { ("Bild 10.jpg", 1, 3), ("bild 2.jpg", 3, 1), ("Ähre.txt", 2, 2), ("Zoo.txt", 2, 5), ("ohne", 4, 4), (".versteckt", 1, 1) })
        {
            Write(name, new string('x', size));
            File.SetLastWriteTimeUtc(Local(name), day.AddDays(-age));
        }

        foreach (var (name, age) in new[] { ("ordner 10", 1), ("Ordner 9", 2) })
        {
            Directory.CreateDirectory(Local(name));
            Directory.SetLastWriteTimeUtc(Local(name), day.AddDays(-age));
        }

        var app = await _site.AppAsync();

        // Ordner zuerst, Zahlen nach ihrem Wert, Groß- und Kleinschreibung egal, Verstecktes gar nicht.
        Assert.Equal(["Ordner 9", "ordner 10", "Ähre.txt", "bild 2.jpg", "Bild 10.jpg", "ohne", "Zoo.txt"], await NamesAsync(app, ""));
        Assert.Equal(["ordner 10", "Ordner 9", "Zoo.txt", "ohne", "Bild 10.jpg", "bild 2.jpg", "Ähre.txt"], await NamesAsync(app, "", "&descending=true"));
        Assert.Equal(["Ordner 9", "ordner 10", "Zoo.txt", "ohne", "Bild 10.jpg", "Ähre.txt", "bild 2.jpg"], await NamesAsync(app, "", "&sort=Modified"));
        Assert.Equal(["Ordner 9", "ordner 10", "ohne", "bild 2.jpg", "Ähre.txt", "Zoo.txt", "Bild 10.jpg"], await NamesAsync(app, "", "&sort=Size&descending=true"));
        Assert.Equal(["Ordner 9", "ordner 10", "ohne", "bild 2.jpg", "Bild 10.jpg", "Ähre.txt", "Zoo.txt"], await NamesAsync(app, "", "&sort=type"));
    }

    [Fact]
    public async Task A_list_comes_in_pages()
    {
        for (var number = 1; number <= 12; number++)
        {
            Write($"Datei {number}.txt", "x");
        }

        var app = await _site.AppAsync();
        var all = new List<string>();

        for (var offset = 0; offset < 15; offset += 5)
        {
            var page = await OkAsync(await app.GetAsync($"{Files}/items?parentId={Id("")}&offset={offset}&limit=5"));
            Assert.Equal((12, offset, 5), (page.GetProperty("total").GetInt32(), page.GetProperty("offset").GetInt32(), page.GetProperty("limit").GetInt32()));
            all.AddRange(page.GetProperty("items").EnumerateArray().Select(i => Text(i, "name")!));
        }

        Assert.Equal(Enumerable.Range(1, 12).Select(n => $"Datei {n}.txt"), all);
        Assert.Empty(await NamesAsync(app, "", "&offset=99"));

        // Außerhalb der Grenzen gilt die Grenze.
        Assert.Equal(500, (await OkAsync(await app.GetAsync(Files + "/items?limit=9999999999"))).GetProperty("limit").GetInt32());
        Assert.Equal(1, (await OkAsync(await app.GetAsync(Files + "/items?limit=0"))).GetProperty("limit").GetInt32());
        Assert.Equal(0, (await OkAsync(await app.GetAsync(Files + "/items?offset=-5"))).GetProperty("offset").GetInt32());

        foreach (var (query, field) in new[] { ("limit=viele", "limit"), ("offset=x", "offset"), ("sort=Farbe", "sort"), ("sort=1", "sort"), ("descending=ja", "descending") })
        {
            await ErrorAsync(await app.GetAsync($"{Files}/items?{query}"), HttpStatusCode.BadRequest, field);
        }
    }

    [Fact]
    public async Task The_search_finds_names_below_a_folder_or_everywhere()
    {
        Write("Rechnung 10.pdf", "x");
        Write("2026/rechnung 9.pdf", "xx");
        Write("2026/Bild.jpg", "x");
        Write(".papierkorb/Rechnung alt.pdf", "x");
        Directory.CreateDirectory(Local("Rechnungen"));
        var second = AddRoot("Zweiter", _outside);
        File.WriteAllText(Path.Combine(_outside, "Rechnung 1.pdf"), "x");
        var app = await _site.AppAsync();

        var page = await OkAsync(await app.GetAsync(Files + "/search?q=rechnung"));
        Assert.Equal(["items", "total", "offset", "limit", "isPartial"], Names(page));
        Assert.Equal(["Rechnungen", "Rechnung 1.pdf", "rechnung 9.pdf", "Rechnung 10.pdf"], page.GetProperty("items").EnumerateArray().Select(i => Text(i, "name")));
        Assert.False(page.GetProperty("isPartial").GetBoolean());

        // Ein Treffer ist dasselbe Element, das eine einzelne Frage danach nennt.
        var hit = page.GetProperty("items")[2];
        Assert.Equal((Id("2026/rechnung 9.pdf"), $"/{_name}/2026", 2), (Text(hit, "id"), Text(hit, "location"), hit.GetProperty("size").GetInt64()));
        foreach (var one in page.GetProperty("items").EnumerateArray())
        {
            Assert.Equal((await OkAsync(await app.GetAsync($"{Files}/items/{Text(one, "id")}"))).GetRawText(), one.GetRawText());
        }

        page = await OkAsync(await app.GetAsync($"{Files}/search?q=rechnung&parentId={Id("2026")}"));
        Assert.Equal(["rechnung 9.pdf"], page.GetProperty("items").EnumerateArray().Select(i => Text(i, "name")));
        page = await OkAsync(await app.GetAsync($"{Files}/search?q=rechnung&offset=1&limit=2"));
        Assert.Equal((4, 1, 2), (page.GetProperty("total").GetInt32(), page.GetProperty("offset").GetInt32(), page.GetProperty("limit").GetInt32()));
        Assert.Equal(["Rechnung 1.pdf", "rechnung 9.pdf"], page.GetProperty("items").EnumerateArray().Select(i => Text(i, "name")));

        Assert.Equal(0, (await OkAsync(await app.GetAsync(Files + "/search?q=%20"))).GetProperty("total").GetInt32());
        Assert.Equal(0, (await OkAsync(await app.GetAsync(Files + "/search"))).GetProperty("total").GetInt32());
        await ErrorAsync(await app.GetAsync($"{Files}/search?q=rechnung&parentId={Id("Rechnung 10.pdf")}"), HttpStatusCode.NotFound);
        Assert.NotEqual(0, second);
    }

    [Fact]
    public async Task Every_hit_says_what_may_be_done_there()
    {
        Write("Vertrag.pdf", "x");
        File.WriteAllText(Path.Combine(_outside, "Vertrag alt.pdf"), "x");
        Directory.CreateDirectory(Path.Combine(_outside, "Verträge", "Vertragsentwurf"));
        var second = AddRoot("Nur ansehen", _outside);
        var role = _site.AddRole("apps-hits", Permission.UseExplorer);
        var app = await PersonAsync("apps-hits", role, RootPermissions.Full);
        _site.Db(db =>
        {
            db.RootAccess.Add(new RootAccess { RoleId = role, StorageRootId = second, CanRead = true, CanDownload = true });
            return db.SaveChanges();
        });

        var hits = (await OkAsync(await app.GetAsync(Files + "/search?q=vertrag"))).GetProperty("items").EnumerateArray().ToDictionary(i => Text(i, "name"), i => Words(i.GetProperty("can")));
        Assert.Equal(3, hits.Count);
        Assert.Equal(["download", "upload", "createFolder", "rename", "delete"], hits["Vertrag.pdf"]);
        Assert.Equal(["download"], hits["Vertrag alt.pdf"]);
        Assert.Equal(["download"], hits["Vertragsentwurf"]);
    }

    [Fact]
    public async Task The_search_says_when_there_may_be_more()
    {
        for (var number = 0; number < SearchService.MaxHits + 5; number++)
        {
            Write($"treffer {number}.txt", "");
        }

        var page = await OkAsync(await (await _site.AppAsync()).GetAsync(Files + "/search?q=treffer&limit=500"));
        Assert.Equal((SearchService.MaxHits, true), (page.GetProperty("total").GetInt32(), page.GetProperty("isPartial").GetBoolean()));
    }

    /// <summary>Wie ein Mac es schreibt: das "ü" aus zwei Zeichen.</summary>
    private static string Decomposed(string name) => name.Normalize(NormalizationForm.FormD);

    [Fact]
    public async Task A_name_is_found_however_its_umlauts_are_composed()
    {
        Write(Decomposed("Übersicht.pdf"), "x");
        Write("Prüfung.pdf", "x");
        var app = await _site.AppAsync();

        foreach (var query in new[] { "übersicht", "prüfung" })
        {
            foreach (var typed in new[] { query, Decomposed(query) })
            {
                var page = await OkAsync(await app.GetAsync($"{Files}/search?q={Uri.EscapeDataString(typed)}"));
                Assert.Equal(1, page.GetProperty("total").GetInt32());

                // Die Kennung führt zu der Datei, wie sie wirklich heißt.
                await OkAsync(await app.GetAsync($"{Files}/items/{Text(page.GetProperty("items")[0], "id")}"));
            }
        }
    }

    // ---------------------------------------------------------------- Inhalt

    [Fact]
    public async Task The_content_comes_with_everything_a_download_needs()
    {
        const string name = "Größe & \"Maß\".html";
        var path = OperatingSystem.IsWindows() ? "Größe & Maß.html" : name;
        Write(path, "0123456789");
        var app = await _site.AppAsync();
        var url = $"{Files}/items/{Id(path)}/content";
        var item = await OkAsync(await app.GetAsync($"{Files}/items/{Id(path)}"));

        var answer = await app.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("0123456789", await answer.Content.ReadAsStringAsync());
        Assert.Equal(10, answer.Content.Headers.ContentLength);
        Assert.Equal("text/html", answer.Content.Headers.ContentType!.MediaType);
        Assert.Equal(("attachment", path), (answer.Content.Headers.ContentDisposition!.DispositionType, answer.Content.Headers.ContentDisposition.FileNameStar));
        Assert.Equal("nosniff", answer.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(["bytes"], answer.Headers.AcceptRanges);
        Assert.Equal(Text(item, "eTag"), answer.Headers.ETag!.Tag);
        Assert.Equal(Text(item, "modifiedAt"), answer.Content.Headers.LastModified!.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

        var head = await app.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        Assert.Equal((HttpStatusCode.OK, 10L), (head.StatusCode, head.Content.Headers.ContentLength));
        Assert.Equal(answer.Headers.ETag, head.Headers.ETag);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());

        var same = await AskAsync(app, url, r => r.Headers.IfNoneMatch.Add(answer.Headers.ETag));
        Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
        Assert.Empty(await same.Content.ReadAsByteArrayAsync());

        // Eine Änderung in derselben Sekunde und mit derselben Größe zählt auch.
        File.WriteAllText(Local(path), "9876543210");
        File.SetLastWriteTimeUtc(Local(path), File.GetLastWriteTimeUtc(Local(path)).AddMilliseconds(3));
        var changed = await AskAsync(app, url, r => r.Headers.IfNoneMatch.Add(answer.Headers.ETag));
        Assert.Equal((HttpStatusCode.OK, "9876543210"), (changed.StatusCode, await changed.Content.ReadAsStringAsync()));
        Assert.NotEqual(answer.Headers.ETag, changed.Headers.ETag);
    }

    [Fact]
    public async Task A_download_goes_on_where_it_broke_off()
    {
        Write("a.bin", "0123456789");
        Directory.CreateDirectory(Local("ordner"));
        var app = await _site.AppAsync();
        var url = $"{Files}/items/{Id("a.bin")}/content";
        var eTag = (await app.GetAsync(url)).Headers.ETag!;

        async Task RangeAsync(long? from, long? to, string expected, string range)
        {
            var answer = await AskAsync(app, url, r => r.Headers.Range = new RangeHeaderValue(from, to));
            Assert.Equal((HttpStatusCode.PartialContent, expected), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
            Assert.Equal(range, answer.Content.Headers.ContentRange!.ToString());
        }

        await RangeAsync(4, null, "456789", "bytes 4-9/10");
        await RangeAsync(2, 4, "234", "bytes 2-4/10");
        await RangeAsync(null, 3, "789", "bytes 7-9/10");

        var goesOn = await AskAsync(app, url, r => { r.Headers.Range = new RangeHeaderValue(8, null); r.Headers.IfRange = new RangeConditionHeaderValue(eTag); });
        Assert.Equal((HttpStatusCode.PartialContent, "89"), (goesOn.StatusCode, await goesOn.Content.ReadAsStringAsync()));
        var anew = await AskAsync(app, url, r => { r.Headers.Range = new RangeHeaderValue(8, null); r.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"alt\"")); });
        Assert.Equal((HttpStatusCode.OK, "0123456789"), (anew.StatusCode, await anew.Content.ReadAsStringAsync()));

        var behind = await AskAsync(app, url, r => r.Headers.Range = new RangeHeaderValue(10, null));
        Assert.Equal("bytes */10", behind.Content.Headers.ContentRange!.ToString());
        await ErrorAsync(behind, HttpStatusCode.RequestedRangeNotSatisfiable);

        await ErrorAsync(await app.GetAsync($"{Files}/items/{Id("ordner")}/content"), HttpStatusCode.NotFound);
        await ErrorAsync(await app.GetAsync($"{Files}/items/{Id("")}/content"), HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------- Ändern

    [Fact]
    public async Task A_folder_is_created_once()
    {
        var app = await _site.AppAsync();

        var folder = await CreatedAsync(await PostAsync(app, "/folders", new { parentId = Id(""), name = "  Urlaub " }));
        Assert.Equal(["id", "parentId", "kind", "name", "modifiedAt", "location"], Names(folder));
        Assert.Equal((Id("Urlaub"), "Folder", "Urlaub"), (Text(folder, "id"), Text(folder, "kind"), Text(folder, "name")));
        Assert.True(Directory.Exists(Local("Urlaub")));

        var taken = await ErrorAsync(await PostAsync(app, "/folders", new { parentId = Id(""), name = "Urlaub" }), HttpStatusCode.Conflict, "name");
        Assert.Equal(["message", "field", "current"], Names(taken));
        Assert.Equal((Id("Urlaub"), "Folder"), (Text(taken.GetProperty("current"), "id"), Text(taken.GetProperty("current"), "kind")));

        foreach (var name in new[] { null, "", " ", ".", "..", "a/b", "a\\b", "a\nb", "a\0b", new string('ä', 200) })
        {
            await ErrorAsync(await PostAsync(app, "/folders", new { parentId = Id(""), name }), HttpStatusCode.BadRequest, "name");
        }

        await ErrorAsync(await PostAsync(app, "/folders", new { name = "Neu" }), HttpStatusCode.BadRequest, "parentId");
        await ErrorAsync(await PostAsync(app, "/folders", new { parentId = Id("weg"), name = "Neu" }), HttpStatusCode.NotFound);
        Write("datei.txt", "x");
        await ErrorAsync(await PostAsync(app, "/folders", new { parentId = Id("datei.txt"), name = "Neu" }), HttpStatusCode.NotFound);
        await ErrorAsync(await app.PostAsync(Files + "/folders", new StringContent("{")), HttpStatusCode.BadRequest);
        await ErrorAsync(await app.PostAsync(Files + "/folders", new StringContent("null")), HttpStatusCode.BadRequest);
        await ErrorAsync(await app.PostAsync(Files + "/folders", new StringContent("{\"name\": 5}")), HttpStatusCode.BadRequest, "name");
        Assert.Equal(["Urlaub", "datei.txt"], await NamesAsync(app, ""));
    }

    [Fact]
    public async Task Renaming_gives_the_item_another_id()
    {
        Write("Ordner/foto.jpg", "123");
        Write("Ordner/da.jpg", "1");
        var app = await _site.AppAsync();

        var item = await OkAsync(await PostAsync(app, $"/items/{Id("Ordner/foto.jpg")}/rename", new { name = "Strand.jpg" }));
        Assert.Equal((Id("Ordner/Strand.jpg"), "Strand.jpg", 3), (Text(item, "id"), Text(item, "name"), item.GetProperty("size").GetInt64()));
        await ErrorAsync(await app.GetAsync($"{Files}/items/{Id("Ordner/foto.jpg")}"), HttpStatusCode.NotFound);

        // Derselbe Name ist kein Fehler, nur die Schreibweise ändern geht auch - bei Dateien und Ordnern.
        Assert.Equal(item.GetRawText(), (await OkAsync(await PostAsync(app, $"/items/{Id("Ordner/Strand.jpg")}/rename", new { name = "Strand.jpg" }))).GetRawText());
        item = await OkAsync(await PostAsync(app, $"/items/{Id("Ordner/Strand.jpg")}/rename", new { name = "STRAND.jpg" }));
        Assert.Equal((Id("Ordner/STRAND.jpg"), "STRAND.jpg"), (Text(item, "id"), Text(item, "name")));
        Assert.Equal(["da.jpg", "STRAND.jpg"], await NamesAsync(app, "Ordner"));
        Assert.Equal("ORDNER", Text(await OkAsync(await PostAsync(app, $"/items/{Id("Ordner")}/rename", new { name = "ORDNER" })), "name"));
        Assert.Equal(["ORDNER"], await NamesAsync(app, ""));

        var taken = await ErrorAsync(await PostAsync(app, $"/items/{Id("ORDNER/STRAND.jpg")}/rename", new { name = "da.jpg" }), HttpStatusCode.Conflict, "name");
        Assert.Equal(Id("ORDNER/da.jpg"), Text(taken.GetProperty("current"), "id"));
        Assert.Equal("1", File.ReadAllText(Local("ORDNER/da.jpg")));

        await ErrorAsync(await PostAsync(app, $"/items/{Id("ORDNER/da.jpg")}/rename", new { name = "../da.jpg" }), HttpStatusCode.BadRequest, "name");
        await ErrorAsync(await PostAsync(app, $"/items/{Id("weg.jpg")}/rename", new { name = "da.jpg" }), HttpStatusCode.NotFound);
        await ErrorAsync(await PostAsync(app, $"/items/{Id("")}/rename", new { name = "Anders" }), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task New_names_are_composed_and_old_ones_stay_as_they_are()
    {
        var app = await _site.AppAsync();
        var browser = await _site.SignedInAsync(_site.AdminId());

        Assert.Equal("Übung", Text(await CreatedAsync(await PostAsync(app, "/folders", new { parentId = Id(""), name = Decomposed("Übung") })), "name"));
        Assert.Equal("Tür.txt", Text(await CreatedAsync(await SendAsync(app, "Übung", Decomposed("Tür.txt"), "x")), "name"));
        await ErrorAsync(await SendAsync(app, "Übung", "Tür.txt", "y"), HttpStatusCode.Conflict, "name");
        await ErrorAsync(await PostAsync(app, "/uploads", new { size = 1, parentId = Id("Übung"), name = Decomposed("Tür.txt") }), HttpStatusCode.Conflict, "name");
        Assert.Equal("Öl.txt", Text(await OkAsync(await PostAsync(app, $"/items/{Id("Übung/Tür.txt")}/rename", new { name = Decomposed("Öl.txt") })), "name"));

        // Auch von den Seiten, samt den Leerzeichen am Rand.
        await OkAsync(await browser.PostAsJsonAsync("/api/fs/folder", new { rootId = _root, path = "Übung", name = Decomposed("Süd") }));
        await OkAsync(await browser.PostAsJsonAsync("/api/fs/file", new { rootId = _root, path = "Übung", name = Decomposed(" Grün.txt ") }));
        var begun = await OkAsync(await browser.PostAsJsonAsync("/api/fs/upload/begin", new { rootId = _root, path = "Übung", name = Decomposed(" Blüte.txt "), size = 0, overwrite = false }));
        await OkAsync(await browser.PostAsync($"/api/fs/upload/finish?uploadId={Text(begun, "uploadId")}", null));
        Assert.Equal(new[] { "Blüte.txt", "Grün.txt", "Süd", "Öl.txt" }.Order(StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(Local("Übung")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // Was schon da ist, behält seinen Namen und seine Kennung, auch wenn jemand ihn unverändert bestätigt.
        var old = Decomposed("Käse.txt");
        Write(old, "x");
        foreach (var name in new[] { "Käse.txt", old })
        {
            Assert.Equal(Id(old), Text(await OkAsync(await PostAsync(app, $"/items/{Id(old)}/rename", new { name })), "id"));
            Assert.Equal(old, Text(await OkAsync(await browser.PostAsJsonAsync("/api/fs/rename", new { rootId = _root, path = old, newName = name })), "path"));
        }

        Assert.Equal([old], Directory.EnumerateFiles(_folder).Select(Path.GetFileName));
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/fs/rename", new { rootId = _root, path = old, newName = " " })).StatusCode);
    }

    [Fact]
    public async Task An_archive_from_a_Mac_unpacks_with_composed_names()
    {
        using (var archive = ZipFile.Open(Local(Decomposed("Grüße.zip")), ZipArchiveMode.Create))
        {
            await using var entry = archive.CreateEntry(Decomposed("Ähre/Öl.txt")).Open();
            entry.Write("x"u8);
        }

        var browser = await _site.SignedInAsync(_site.AdminId());

        // Was ein Absturz mitten im Entpacken liegen ließ, räumt der nächste Start weg, sonst nichts.
        var (left, other) = (Path.Combine(_site.DataDirectory, "temp", "extract-alt.zip"), Path.Combine(_site.DataDirectory, "temp", "anderes.zip"));
        File.WriteAllText(left, "x");
        File.WriteAllText(other, "x");

        using (Runner())
        {
            await OkAsync(await browser.PostAsJsonAsync("/api/fs/extract", new { rootId = _root, path = Decomposed("Grüße.zip"), targetPath = "" }));

            for (var attempt = 0; attempt < 200 && !File.Exists(Local("Grüße/Ähre/Öl.txt")); attempt++)
            {
                await Task.Delay(25);
            }
        }

        Assert.Equal("x", File.ReadAllText(Local("Grüße/Ähre/Öl.txt")));
        Assert.Equal((false, true), (File.Exists(left), File.Exists(other)));
        File.Delete(other);
    }

    [Fact]
    public async Task Deleting_is_done_at_once_or_becomes_a_job()
    {
        Write("a.txt", "a");
        Write("Klein/b.txt", "b");
        Write("Groß/c.txt", "c");
        var app = await _site.AppAsync();

        var gone = await app.DeleteAsync($"{Files}/items/{Id("a.txt")}");
        Assert.Equal((HttpStatusCode.NoContent, 0), (gone.StatusCode, (await gone.Content.ReadAsByteArrayAsync()).Length));
        Assert.False(File.Exists(Local("a.txt")));
        await ErrorAsync(await app.DeleteAsync($"{Files}/items/{Id("a.txt")}"), HttpStatusCode.NotFound);
        await ErrorAsync(await app.DeleteAsync($"{Files}/items/{Id("Weg")}"), HttpStatusCode.NotFound);
        await ErrorAsync(await app.DeleteAsync($"{Files}/items/{Id("")}"), HttpStatusCode.Forbidden);

        using (Runner())
        {
            Assert.Equal(HttpStatusCode.NoContent, (await app.DeleteAsync($"{Files}/items/{Id("Klein")}")).StatusCode);
            Assert.False(Directory.Exists(Local("Klein")));
        }

        // Kommt der Job nicht dazu, fragt die App selbst nach ihm.
        var waiting = await app.DeleteAsync($"{Files}/items/{Id("Groß")}");
        Assert.Equal(HttpStatusCode.Accepted, waiting.StatusCode);
        var job = await JsonAsync(waiting);
        Assert.Equal(["id", "status", "percent"], Names(job));
        Assert.Equal(("Pending", 0), (Text(job, "status"), job.GetProperty("percent").GetInt32()));
        var url = $"{Files}/jobs/{Text(job, "id")}";
        Assert.Equal(job.GetRawText(), (await OkAsync(await app.GetAsync(url))).GetRawText());

        var stranger = await PersonAsync("apps-rita", _site.AddRole("apps-rita", Permission.UseExplorer), RootPermissions.Full);
        await ErrorAsync(await stranger.GetAsync(url), HttpStatusCode.NotFound);
        await ErrorAsync(await app.GetAsync($"{Files}/jobs/{Guid.NewGuid()}"), HttpStatusCode.NotFound);
        await ErrorAsync(await app.GetAsync($"{Files}/jobs/1"), HttpStatusCode.NotFound);

        using (Runner())
        {
            for (var attempt = 0; attempt < 100 && Text(job, "status") is "Pending" or "Running"; attempt++)
            {
                await Task.Delay(50);
                job = await OkAsync(await app.GetAsync(url));
            }
        }

        Assert.Equal(("Completed", 100), (Text(job, "status"), job.GetProperty("percent").GetInt32()));
        Assert.False(Directory.Exists(Local("Groß")));
    }

    [Fact]
    public async Task A_failed_job_says_why_in_a_sentence()
    {
        var app = await _site.AppAsync();

        foreach (var (code, message) in new[] { ("access_denied", "You do not have the right to do this."), ("locked", "This file is locked right now."), ("error", "That did not work. Please try again.") })
        {
            var token = Guid.NewGuid();
            _site.Db(db =>
            {
                db.JobTask.Add(new JobTask { Token = token, UserId = _site.AdminId(), JobType = JobType.Delete, Status = JobStatus.Failed, ErrorMessage = code });
                return db.SaveChanges();
            });

            var job = await OkAsync(await app.GetAsync($"{Files}/jobs/{token}"));
            Assert.Equal(["id", "status", "percent", "message"], Names(job));
            Assert.Equal(("Failed", message), (Text(job, "status"), Text(job, "message")));
        }
    }

    // ---------------------------------------------------------------- Hochladen in einem Zug

    [Fact]
    public async Task A_file_goes_up_in_one_go()
    {
        Directory.CreateDirectory(Local("Ziel"));
        var app = await _site.AppAsync();

        var item = await CreatedAsync(await SendAsync(app, "Ziel", "Angebot.pdf", "eins"));
        Assert.Equal(["id", "parentId", "kind", "name", "size", "contentType", "eTag", "modifiedAt", "location"], Names(item));
        Assert.Equal((Id("Ziel/Angebot.pdf"), "File", 4), (Text(item, "id"), Text(item, "kind"), item.GetProperty("size").GetInt64()));
        Assert.Equal("eins", File.ReadAllText(Local("Ziel/Angebot.pdf")));

        // Nie eine andere ersetzen.
        foreach (var conflict in new[] { "", "&onConflict=Fail" })
        {
            var taken = await ErrorAsync(await SendAsync(app, "Ziel", "Angebot.pdf", "sieben", conflict), HttpStatusCode.Conflict, "name");
            Assert.Equal(item.GetRawText(), taken.GetProperty("current").GetRawText());
        }

        Assert.Equal("Angebot (2).pdf", Text(await CreatedAsync(await SendAsync(app, "Ziel", "Angebot.pdf", "zwei", "&onConflict=Rename")), "name"));
        Assert.Equal("Angebot (3).pdf", Text(await CreatedAsync(await SendAsync(app, "Ziel", "Angebot.pdf", "drei", "&onConflict=rename")), "name"));
        Assert.Equal("Neu.pdf", Text(await CreatedAsync(await SendAsync(app, "Ziel", "Neu.pdf", "", "&onConflict=Rename")), "name"));
        Assert.Equal(["eins", "zwei", "drei", ""], new[] { "Angebot.pdf", "Angebot (2).pdf", "Angebot (3).pdf", "Neu.pdf" }.Select(n => File.ReadAllText(Local("Ziel/" + n))));

        // Auch ein Ordner kann den Namen haben, und ein Name kann mit einem Punkt anfangen.
        await ErrorAsync(await SendAsync(app, "", "Ziel", "x"), HttpStatusCode.Conflict, "name");
        await CreatedAsync(await SendAsync(app, "Ziel", ".profil", "x"));
        Assert.Equal(".profil (2)", Text(await CreatedAsync(await SendAsync(app, "Ziel", ".profil", "x", "&onConflict=Rename")), "name"));

        await ErrorAsync(await SendAsync(app, "Ziel", "a/b.pdf", "x"), HttpStatusCode.BadRequest, "name");
        await ErrorAsync(await SendAsync(app, "Ziel", "", "x"), HttpStatusCode.BadRequest, "name");
        await ErrorAsync(await SendAsync(app, "Ziel", "x.pdf", "x", "&onConflict=Replace"), HttpStatusCode.BadRequest, "onConflict");
        await ErrorAsync(await app.PostAsync(Files + "/files?name=x.pdf", new StringContent("x")), HttpStatusCode.BadRequest, "parentId");
        await ErrorAsync(await SendAsync(app, "Weg", "x.pdf", "x"), HttpStatusCode.NotFound);
        await ErrorAsync(await SendAsync(app, "Ziel/Neu.pdf", "x.pdf", "x"), HttpStatusCode.NotFound);
        AssertNothingLeft();
    }

    [Fact]
    public async Task A_file_that_is_sent_twice_can_be_recognised_by_its_checksum()
    {
        var app = await _site.AppAsync();
        await CreatedAsync(await SendAsync(app, "", "Foto.jpg", "dieselben Bytes"));
        Write("leer.jpg", "");
        Directory.CreateDirectory(Local("Ordner"));

        async Task<JsonElement> CurrentAsync(HttpResponseMessage answer) => (await ErrorAsync(answer, HttpStatusCode.Conflict, "name")).GetProperty("current");

        // Noch einmal dieselbe, weil die Antwort verloren ging - und eine andere, die nur genauso groß ist.
        foreach (var text in new[] { "dieselben Bytes", "die selben_Byte" })
        {
            var there = await CurrentAsync(await SendAsync(app, "", "Foto.jpg", text));
            Assert.Equal(["id", "parentId", "kind", "name", "size", "contentType", "eTag", "sha256", "modifiedAt", "location"], Names(there));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("dieselben Bytes"u8)), Text(there, "sha256"));
        }

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData([])), Text(await CurrentAsync(await SendAsync(app, "", "leer.jpg", "")), "sha256"));

        // Anders groß, ohne angekündigte Größe, ein Ordner, ein Upload in Stücken: dafür liest niemand eine Datei.
        Assert.DoesNotContain("sha256", Names(await CurrentAsync(await SendAsync(app, "", "Foto.jpg", "kürzer"))));
        Assert.DoesNotContain("sha256", Names(await CurrentAsync(await app.PostAsync($"{Files}/files?parentId={Id("")}&name=Foto.jpg", new StreamContent(new Unknown("dieselben Bytes"u8.ToArray()))))));
        Assert.DoesNotContain("sha256", Names(await CurrentAsync(await SendAsync(app, "", "Ordner", ""))));
        Assert.DoesNotContain("sha256", Names(await CurrentAsync(await PostAsync(app, "/uploads", new { size = 15, parentId = Id(""), name = "Foto.jpg" }))));

        // Wer die Datei nicht lesen darf, erfährt auch ihre Prüfsumme nicht.
        var stranger = await PersonAsync("apps-ute", _site.AddRole("apps-ute", Permission.UseExplorer), RootPermissions.Full with { CanDownload = false });
        Assert.DoesNotContain("sha256", Names(await CurrentAsync(await SendAsync(stranger, "", "Foto.jpg", "dieselben Bytes"))));
        AssertNothingLeft();
    }

    [Fact]
    public async Task A_body_that_is_not_what_it_says_leaves_nothing_behind()
    {
        var app = await _site.AppAsync();
        var body = new ByteArrayContent("kurz"u8.ToArray());
        body.Headers.ContentLength = 10;

        await ErrorAsync(await app.PostAsync($"{Files}/files?parentId={Id("")}&name=halb.txt", body), HttpStatusCode.BadRequest);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
        AssertNothingLeft();
    }

    [Fact]
    public async Task What_is_too_large_is_refused()
    {
        var app = await _site.AppAsync();
        using var limit = Limit(1);
        var tooMuch = new byte[1024 * 1024 + 1];

        await ErrorAsync(await PostAsync(app, "/uploads", new { size = tooMuch.Length, parentId = Id(""), name = "a.bin" }), HttpStatusCode.RequestEntityTooLarge, "size");
        await ErrorAsync(await app.PostAsync($"{Files}/files?parentId={Id("")}&name=a.bin", new ByteArrayContent(tooMuch)), HttpStatusCode.RequestEntityTooLarge, "size");
        // Ohne angekündigte Größe fällt es erst beim Lesen auf.
        await ErrorAsync(await app.PostAsync($"{Files}/files?parentId={Id("")}&name=a.bin", new StreamContent(new Unknown(tooMuch))), HttpStatusCode.RequestEntityTooLarge, "size");
        await CreatedAsync(await app.PostAsync($"{Files}/files?parentId={Id("")}&name=b.bin", new ByteArrayContent(tooMuch[1..])));

        var id = await BeginAsync(app, "c.bin", 1024 * 1024);
        await ErrorAsync(await app.PutAsync($"{Files}/uploads/{id}/chunk?offset=0", Announced(17L * 1024 * 1024)), HttpStatusCode.RequestEntityTooLarge, "size");
        Assert.Equal(["b.bin"], await NamesAsync(app, ""));
    }

    // ---------------------------------------------------------------- Hochladen in Stücken

    [Fact]
    public async Task A_file_goes_up_in_pieces()
    {
        var app = await _site.AppAsync();
        var answer = await CreatedAsync(await PostAsync(app, "/uploads", new { size = 10, parentId = Id(""), name = "Film.mp4", onConflict = "Fail" }));
        Assert.Equal(["id", "size", "received", "chunkBytes", "expiresAt"], Names(answer));
        Assert.Equal((10, 0, 8 * 1024 * 1024), (answer.GetProperty("size").GetInt64(), answer.GetProperty("received").GetInt64(), answer.GetProperty("chunkBytes").GetInt32()));
        Assert.Matches(TimeRegex(), Text(answer, "expiresAt"));
        Assert.InRange(answer.GetProperty("expiresAt").GetDateTime() - DateTime.UtcNow, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.1));
        var id = Text(answer, "id")!;

        Assert.Equal(4, await PutAsync(app, id, 0, "0123"));
        // Noch einmal, und ein Stück, von dem ein Teil schon da ist.
        Assert.Equal(4, await PutAsync(app, id, 0, "0123"));
        Assert.Equal(7, await PutAsync(app, id, 2, "23456"));

        // Eine Lücke, und mehr als angekündigt: beides ändert nichts.
        await ErrorAsync(await ChunkAsync(app, id, "8", "89"), HttpStatusCode.BadRequest, "offset");
        await ErrorAsync(await ChunkAsync(app, id, "-1", "x"), HttpStatusCode.BadRequest, "offset");
        await ErrorAsync(await ChunkAsync(app, id, "", "x"), HttpStatusCode.BadRequest, "offset");
        await ErrorAsync(await ChunkAsync(app, id, "7", "789zuviel"), HttpStatusCode.BadRequest, "size");
        var state = await OkAsync(await app.GetAsync($"{Files}/uploads/{id}"));
        Assert.Equal(["id", "size", "received", "chunkBytes", "expiresAt"], Names(state));
        Assert.Equal(7, state.GetProperty("received").GetInt64());

        // Fertig ist sie erst mit allen Bytes; vorher sieht der Ordner nichts.
        await ErrorAsync(await app.PostAsync($"{Files}/uploads/{id}/finish", null), HttpStatusCode.BadRequest, "offset");
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
        Assert.Equal(10, await PutAsync(app, id, 7, "789"));

        var item = await CreatedAsync(await app.PostAsync($"{Files}/uploads/{id}/finish", null));
        Assert.Equal((Id("Film.mp4"), "File", 10), (Text(item, "id"), Text(item, "kind"), item.GetProperty("size").GetInt64()));
        Assert.Equal("0123456789", File.ReadAllText(Local("Film.mp4")));

        // Ging die Antwort verloren, kommt sie noch einmal - und es gibt trotzdem nur eine Datei.
        Assert.Equal(item.GetRawText(), (await CreatedAsync(await app.PostAsync($"{Files}/uploads/{id}/finish", null))).GetRawText());
        Assert.Equal(10, await PutAsync(app, id, 7, "789"));
        Assert.Equal(10, (await OkAsync(await app.GetAsync($"{Files}/uploads/{id}"))).GetProperty("received").GetInt64());
        Assert.Equal(["Film.mp4"], await NamesAsync(app, ""));
        Assert.Equal([$"{Guid.Parse(id):N}.json"], Directory.EnumerateFiles(Uploads).Select(Path.GetFileName));

        Assert.Equal(HttpStatusCode.NoContent, (await app.DeleteAsync($"{Files}/uploads/{id}")).StatusCode);
        Assert.True(File.Exists(Local("Film.mp4")));
        AssertNothingLeft();
    }

    [Fact]
    public async Task An_upload_belongs_to_its_person_and_can_be_given_up()
    {
        var app = await _site.AppAsync();
        var id = await BeginAsync(app, "a.txt", 3);
        await PutAsync(app, id, 0, "ab");

        var stranger = await PersonAsync("apps-sven", _site.AddRole("apps-sven", Permission.UseExplorer), RootPermissions.Full);
        foreach (var other in new[] { id, $"{Guid.NewGuid()}", "x" })
        {
            await ErrorAsync(await stranger.GetAsync($"{Files}/uploads/{other}"), HttpStatusCode.NotFound);
            await ErrorAsync(await ChunkAsync(stranger, other, "2", "c"), HttpStatusCode.NotFound);
            await ErrorAsync(await stranger.PostAsync($"{Files}/uploads/{other}/finish", null), HttpStatusCode.NotFound);
            await ErrorAsync(await stranger.DeleteAsync($"{Files}/uploads/{other}"), HttpStatusCode.NotFound);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await app.DeleteAsync($"{Files}/uploads/{id}")).StatusCode);
        await ErrorAsync(await app.GetAsync($"{Files}/uploads/{id}"), HttpStatusCode.NotFound);
        AssertNothingLeft();

        await ErrorAsync(await PostAsync(app, "/uploads", new { parentId = Id(""), name = "a.txt" }), HttpStatusCode.BadRequest, "size");
        await ErrorAsync(await PostAsync(app, "/uploads", new { size = -1, parentId = Id(""), name = "a.txt" }), HttpStatusCode.BadRequest, "size");
        await ErrorAsync(await PostAsync(app, "/uploads", new { size = "viel", parentId = Id(""), name = "a.txt" }), HttpStatusCode.BadRequest, "size");
        await ErrorAsync(await PostAsync(app, "/uploads", new { size = 1, name = "a.txt" }), HttpStatusCode.BadRequest, "parentId");
        await ErrorAsync(await PostAsync(app, "/uploads", new { size = 1, parentId = Id(""), name = "a.txt", onConflict = "Replace" }), HttpStatusCode.BadRequest, "onConflict");
        AssertNothingLeft();
    }

    [Fact]
    public async Task A_right_that_is_taken_away_ends_an_upload()
    {
        var role = _site.AddRole("apps-tina", Permission.UseExplorer);
        var app = await PersonAsync("apps-tina", role, RootPermissions.Full);
        var id = await BeginAsync(app, "a.txt", 1);
        await PutAsync(app, id, 0, "a");
        _site.Db(db => { db.RootAccess.Single(a => a.RoleId == role).CanUpload = false; return db.SaveChanges(); });

        await ErrorAsync(await ChunkAsync(app, id, "0", "a"), HttpStatusCode.Forbidden);
        await ErrorAsync(await app.PostAsync($"{Files}/uploads/{id}/finish", null), HttpStatusCode.Forbidden);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
        await app.DeleteAsync($"{Files}/uploads/{id}");
    }

    [Fact]
    public async Task A_name_that_was_taken_meanwhile_is_a_conflict_or_the_next_free_one()
    {
        Directory.CreateDirectory(Local("Ziel"));
        var app = await _site.AppAsync();
        var fail = await BeginAsync(app, "a.txt", 3, parent: "Ziel");
        var both = await BeginAsync(app, "a.txt", 3, "Rename", "Ziel");
        await PutAsync(app, fail, 0, "neu");
        await PutAsync(app, both, 0, "neu");
        Write("Ziel/a.txt", "alt");

        await ErrorAsync(await PostAsync(app, "/uploads", new { size = 3, parentId = Id("Ziel"), name = "a.txt" }), HttpStatusCode.Conflict, "name");
        var taken = await ErrorAsync(await app.PostAsync($"{Files}/uploads/{fail}/finish", null), HttpStatusCode.Conflict, "name");
        Assert.Equal(Id("Ziel/a.txt"), Text(taken.GetProperty("current"), "id"));
        Assert.Equal("a (2).txt", Text(await CreatedAsync(await app.PostAsync($"{Files}/uploads/{both}/finish", null)), "name"));
        Assert.Equal(["alt", "neu"], new[] { "a.txt", "a (2).txt" }.Select(n => File.ReadAllText(Local("Ziel/" + n))));
        Assert.Equal(2, Directory.EnumerateFileSystemEntries(Local("Ziel")).Count());

        // Der abgelehnte Upload bleibt: wird der Name frei, geht es ohne neues Hochladen. Und ein gelöschter Ordner kommt nicht zurück.
        Directory.Move(Local("Ziel"), Local("Anders"));
        await ErrorAsync(await app.PostAsync($"{Files}/uploads/{fail}/finish", null), HttpStatusCode.NotFound);
        Assert.False(Directory.Exists(Local("Ziel")));
        Directory.CreateDirectory(Local("Ziel"));
        Assert.Equal("a.txt", Text(await CreatedAsync(await app.PostAsync($"{Files}/uploads/{fail}/finish", null)), "name"));

        await app.DeleteAsync($"{Files}/uploads/{fail}");
        await app.DeleteAsync($"{Files}/uploads/{both}");
    }

    [Fact]
    public async Task Two_at_the_same_moment_do_not_mix()
    {
        var app = await _site.AppAsync();
        var random = new Random(1);
        var bytes = new byte[3 * 1024 * 1024];
        random.NextBytes(bytes);

        // Dieselben Stücke mehrfach zugleich, eines davon überlappend.
        var id = await BeginAsync(app, "groß.bin", bytes.Length);
        foreach (var offset in new[] { 0, 1024 * 1024, 2 * 1024 * 1024 })
        {
            var piece = bytes.AsMemory(offset, 1024 * 1024);
            var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.PutAsync($"{Files}/uploads/{id}/chunk?offset={offset}", new ReadOnlyMemoryContent(piece))));
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
        }

        var finished = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.PostAsync($"{Files}/uploads/{id}/finish", null)));
        var items = await Task.WhenAll(finished.Select(CreatedAsync));
        Assert.Single(items.Select(i => i.GetRawText()).Distinct());
        Assert.Equal(bytes, File.ReadAllBytes(Local("groß.bin")));

        // Derselbe Name zugleich: einer bekommt ihn, die anderen einen Konflikt - oder jeder seinen eigenen.
        var race = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => SendAsync(app, "", "a.txt", $"{n}")));
        Assert.Single(race, a => a.StatusCode == HttpStatusCode.Created);
        Assert.Equal(7, race.Count(a => a.StatusCode == HttpStatusCode.Conflict));
        race = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => SendAsync(app, "", "b.txt", $"{n}", "&onConflict=Rename")));
        Assert.All(race, a => Assert.Equal(HttpStatusCode.Created, a.StatusCode));
        Assert.Equal(Enumerable.Range(0, 8).Select(n => $"{n}"), Directory.EnumerateFiles(_folder, "b*.txt").Select(File.ReadAllText).Order());

        Assert.Equal(10, Directory.EnumerateFileSystemEntries(_folder).Count());
        await app.DeleteAsync($"{Files}/uploads/{id}");
        AssertNothingLeft();
    }

    [Fact]
    public async Task Abandoned_uploads_go_after_a_day()
    {
        var app = await _site.AppAsync();
        var admin = _site.AdminId();
        var old = Guid.Parse(await BeginAsync(app, "alt.txt", 3));
        var fresh = Guid.Parse(await BeginAsync(app, "neu.txt", 3));
        var busy = Guid.Parse(await BeginAsync(app, "gerade.txt", 3));
        var page = (await _site.UseAsync<UploadService, UploadSession>(s => s.BeginAsync(admin, _root, null, "seite.txt", 3, false))).Id;
        await PutAsync(app, $"{fresh}", 0, "ab");
        var orphan = Path.Combine(Uploads, $"{Guid.NewGuid():N}.part");
        File.WriteAllText(orphan, "x");
        File.WriteAllText(Path.Combine(Uploads, "fremd.txt"), "x");

        foreach (var file in Directory.EnumerateFiles(Uploads))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-25));
        }

        // Ein Stück von eben hält den ganzen Upload am Leben.
        File.SetLastWriteTimeUtc(Path.Combine(Uploads, $"{fresh:N}.part"), DateTime.UtcNow.AddHours(-23));
        await ErrorAsync(await app.GetAsync($"{Files}/uploads/{old}"), HttpStatusCode.NotFound);

        using (await _site.Services.GetRequiredService<UploadLocks>().EnterAsync($"upload:{busy:N}", default))
        {
            Assert.Equal(3, await _site.UseAsync<UploadService, int>(s => Task.FromResult(s.CleanExpired())));
        }

        Assert.Equal(new[] { $"{fresh:N}.json", $"{fresh:N}.part", $"{busy:N}.json", $"{busy:N}.part", "fremd.txt" }.Order(), Directory.EnumerateFiles(Uploads).Select(f => Path.GetFileName(f)!).Order());
        Assert.Equal(2, (await OkAsync(await app.GetAsync($"{Files}/uploads/{fresh}"))).GetProperty("received").GetInt64());
        Assert.False(File.Exists(Path.Combine(Uploads, $"{page:N}.json")));

        Assert.Equal(1, await _site.UseAsync<UploadService, int>(s => Task.FromResult(s.CleanExpired())));
        await app.DeleteAsync($"{Files}/uploads/{fresh}");
        File.Delete(Path.Combine(Uploads, "fremd.txt"));
        AssertNothingLeft();
    }

    [Fact]
    public async Task The_uploads_of_the_pages_work_as_before()
    {
        var admin = _site.AdminId();
        var browser = await _site.SignedInAsync(admin);

        async Task<JsonElement> StartAsync(string name, long size, bool overwrite = false)
            => await OkAsync(await browser.PostAsJsonAsync("/api/fs/upload/begin", new { rootId = _root, path = "", name, size, overwrite }));

        var id = Text(await StartAsync("seite.txt", 6), "uploadId")!;
        async Task<long> PieceAsync(int offset, string text)
            => (await OkAsync(await browser.PostAsync($"/api/fs/upload/chunk?uploadId={id}&offset={offset}", new StringContent(text)))).GetProperty("received").GetInt64();
        Assert.Equal(3, await PieceAsync(0, "abc"));
        // Die falsche Stelle ändert nichts und sagt die richtige.
        Assert.Equal(3, await PieceAsync(0, "abc"));
        Assert.Equal(3, await PieceAsync(5, "f"));
        Assert.Equal(6, await PieceAsync(3, "def"));

        // Für eine App gibt es den Upload einer Seite nicht.
        await ErrorAsync(await (await _site.AppAsync()).GetAsync($"{Files}/uploads/{id}"), HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/api/fs/upload/finish?uploadId={id}", null)).StatusCode);
        Assert.Equal("abcdef", File.ReadAllText(Local("seite.txt")));

        var taken = await browser.PostAsJsonAsync("/api/fs/upload/begin", new { rootId = _root, path = "", name = "seite.txt", size = 1, overwrite = false });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        id = Text(await StartAsync("seite.txt", 1, overwrite: true), "uploadId")!;
        await PieceAsync(0, "x");
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/api/fs/upload/finish?uploadId={id}", null)).StatusCode);
        Assert.Equal("x", File.ReadAllText(Local("seite.txt")));
        Assert.Single(Directory.EnumerateFileSystemEntries(_folder));
        AssertNothingLeft();
    }

    // ---------------------------------------------------------------- Protokoll, Sprache, Fehler

    [Fact]
    public async Task The_log_names_the_device()
    {
        Write("a.txt", "a");
        Write("Ordner/b.txt", "b");
        var app = await _site.AppAsync();
        await CreatedAsync(await PostAsync(app, "/folders", new { parentId = Id(""), name = "Neu" }));
        await OkAsync(await PostAsync(app, $"/items/{Id("a.txt")}/rename", new { name = "c.txt" }));
        await app.DeleteAsync($"{Files}/items/{Id("c.txt")}");

        using (Runner())
        {
            await app.DeleteAsync($"{Files}/items/{Id("Ordner")}");
        }

        var log = _site.Db(db => db.ActivityLog.Where(a => a.StorageRootId == _root).OrderBy(a => a.Id).ToList());
        Assert.Equal([("CreateFolder", "Neu"), ("Rename", "c.txt"), ("Delete", "c.txt"), ("Delete", "Ordner")], log.Select(a => (a.ActionType, a.TargetPath)));
        Assert.All(log, a => Assert.Equal((_site.AdminId(), "{\"device\":\"iPhone\"}"), (a.UserId!.Value, a.DetailsJson)));

        var html = await (await _site.SignedInAsync(_site.AdminId())).GetStringAsync("/Admin/Activity");
        Assert.Contains("<small>iPhone</small>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sentences_come_in_the_language_of_the_request()
    {
        Write("a.txt", "a");
        var app = await _site.AppAsync();

        async Task<string?> SayAsync(string language, HttpMethod method, string path, object? body = null)
        {
            var request = new HttpRequestMessage(method, Files + path) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.AcceptLanguage.ParseAdd(language);
            return Text(await JsonAsync(await app.SendAsync(request)), "message");
        }

        Assert.Equal("Diesen Namen gibt es hier schon.", await SayAsync("de-DE,de;q=0.9,en;q=0.8", HttpMethod.Post, "/folders", new { parentId = Id(""), name = "a.txt" }));
        Assert.Equal("This name already exists here.", await SayAsync("en-GB", HttpMethod.Post, "/folders", new { parentId = Id(""), name = "a.txt" }));
        Assert.Equal("Diese Datei oder diesen Ordner gibt es nicht (mehr).", await SayAsync("de", HttpMethod.Get, $"/items/{Id("weg")}"));
        Assert.Equal("Ein Speicherort lässt sich hier nicht umbenennen oder löschen.", await SayAsync("de", HttpMethod.Delete, $"/items/{Id("")}"));
        Assert.Equal("Diesen Aufruf kennt MatFile nicht.", await SayAsync("de", HttpMethod.Get, "/shares"));
    }

    [Fact]
    public void Passing_trouble_has_its_own_status()
    {
        Assert.Equal((423, "Apps.Locked", null), AppEndpoints.Describe("locked"));
        Assert.Equal((429, "Apps.TooManyRequests", null), AppEndpoints.Describe("too_many_searches"));
        Assert.Equal((503, "Apps.Unavailable", null), AppEndpoints.Describe("remote_error"));
    }

    [Fact]
    public async Task An_unknown_call_is_json_too()
    {
        var app = await _site.AppAsync();

        foreach (var (method, path) in new[] { ("GET", ""), ("GET", "/shares"), ("POST", "/items/x/share"), ("PUT", "/items"), ("DELETE", "/capabilities"), ("PATCH", $"/items/{Id("")}") })
        {
            await ErrorAsync(await app.SendAsync(new HttpRequestMessage(new HttpMethod(method), Files + path)), HttpStatusCode.NotFound);
        }
    }

    // ---------------------------------------------------------------- Hilfen

    private string Uploads => Directory.CreateDirectory(Path.Combine(_site.DataDirectory, "temp", "uploads")).FullName;

    private string Local(string path) => Path.Combine(_folder, path.Replace('/', Path.DirectorySeparatorChar));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Local(path))!);
        File.WriteAllText(Local(path), text);
    }

    private long AddRoot(string name, string folder) => _site.Db(db =>
    {
        var root = new StorageRoot { Name = name, StorageType = StorageType.Local, BasePath = folder };
        db.StorageRoot.Add(root);
        db.SaveChanges();
        return root.Id;
    });

    /// <summary>Ein Ordner, der in Wahrheit außerhalb liegt. Unter Windows ein Verzeichnislink: ein Symlink braucht dort besondere Rechte.</summary>
    private void LinkOutside(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Local(name), _outside);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Local(name)}\" \"{_outside}\"") { RedirectStandardOutput = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Das Gerät einer neuen Person mit dieser Rolle und diesen Rechten am Speicherort des Tests.</summary>
    private async Task<HttpClient> PersonAsync(string name, long role, RootPermissions? rights)
    {
        var person = SignIn.AddUser(_site, name, "Start12345", null);
        _site.Db(db =>
        {
            db.UserRole.Add(new UserRole { UserId = person, RoleId = role });
            if (rights is not null)
            {
                db.RootAccess.Add(new RootAccess
                {
                    RoleId = role, StorageRootId = _root, CanRead = rights.CanRead, CanWrite = rights.CanWrite, CanDelete = rights.CanDelete, CanUpload = rights.CanUpload,
                    CanDownload = rights.CanDownload
                });
            }

            return db.SaveChanges();
        });
        return await _site.DeviceAsync(person);
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>Eine Höchstgröße für Uploads, bis zum Ende des Tests.</summary>
    private Undo Limit(int megabytes)
    {
        var settings = _site.Services.GetRequiredService<MatFileConfigStore>().Settings;
        var before = settings.MaxUploadMegabytes;
        settings.MaxUploadMegabytes = megabytes;
        return new Undo(() => settings.MaxUploadMegabytes = before);
    }

    /// <summary>Der Job-Runner, der in den Tests sonst nicht läuft.</summary>
    private Undo Runner()
    {
        var runner = new JobRunner(_site.Services.GetRequiredService<IServiceScopeFactory>(), _site.Services.GetRequiredService<JobService>(), NullLogger<JobRunner>.Instance);
        runner.StartAsync(default).GetAwaiter().GetResult();
        return new Undo(() =>
        {
            runner.StopAsync(default).GetAwaiter().GetResult();
            runner.Dispose();
        });
    }

    private string Id(string path) => AppItemId.Of(_root, path);

    private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Task<HttpResponseMessage> PostAsync(HttpClient app, string path, object body) => app.PostAsJsonAsync(Files + path, body);

    private Task<HttpResponseMessage> SendAsync(HttpClient app, string parent, string name, string text, string more = "", string? parentId = null)
        => app.PostAsync($"{Files}/files?parentId={parentId ?? Id(parent)}&name={Uri.EscapeDataString(name)}{more}", new StringContent(text));

    private async Task<string> BeginAsync(HttpClient app, string name, long size, string onConflict = "Fail", string parent = "")
        => Text(await CreatedAsync(await PostAsync(app, "/uploads", new { size, parentId = Id(parent), name, onConflict })), "id")!;

    private static Task<HttpResponseMessage> ChunkAsync(HttpClient app, string id, string offset, string text)
        => app.PutAsync($"{Files}/uploads/{id}/chunk?offset={offset}", new StringContent(text, Encoding.UTF8, Chunk));

    private static async Task<long> PutAsync(HttpClient app, string id, long offset, string text)
        => (await OkAsync(await ChunkAsync(app, id, $"{offset}", text))).GetProperty("received").GetInt64();

    private static Task<HttpResponseMessage> AskAsync(HttpClient app, string url, Action<HttpRequestMessage> prepare)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        prepare(request);
        return app.SendAsync(request);
    }

    private async Task<string[]> NamesAsync(HttpClient app, string folder, string more = "")
        => (await OkAsync(await app.GetAsync($"{Files}/items?parentId={Id(folder)}{more}"))).GetProperty("items").EnumerateArray().Select(i => Text(i, "name")!).ToArray();

    /// <summary>Mit dieser Kennung kommt niemand irgendwohin, bei keinem Aufruf.</summary>
    private static async Task NowhereAsync(HttpClient app, string id)
    {
        id = Uri.EscapeDataString(id);

        // "." und ".." nimmt schon die Adresse weg; als Wert in der Anfrage kommen sie an.
        if (id is not "..")
        {
            await ErrorAsync(await app.GetAsync($"{Files}/items/{id}"), HttpStatusCode.NotFound);
            await ErrorAsync(await app.GetAsync($"{Files}/items/{id}/content"), HttpStatusCode.NotFound);
            await ErrorAsync(await PostAsync(app, $"/items/{id}/rename", new { name = "neu.txt" }), HttpStatusCode.NotFound);
            await ErrorAsync(await app.DeleteAsync($"{Files}/items/{id}"), HttpStatusCode.NotFound);
        }

        await ErrorAsync(await app.GetAsync($"{Files}/items?parentId={id}"), HttpStatusCode.NotFound);
        await ErrorAsync(await app.GetAsync($"{Files}/search?q=geheim&parentId={id}"), HttpStatusCode.NotFound);
        await ErrorAsync(await app.PostAsync($"{Files}/files?parentId={id}&name=neu.txt", new StringContent("x")), HttpStatusCode.NotFound);
        await ErrorAsync(await PostAsync(app, "/folders", new { parentId = Uri.UnescapeDataString(id), name = "neu" }), HttpStatusCode.NotFound);
        await ErrorAsync(await PostAsync(app, "/uploads", new { size = 1, parentId = Uri.UnescapeDataString(id), name = "neu.txt" }), HttpStatusCode.NotFound);
    }

    private void AssertNothingLeft()
    {
        Assert.Empty(Directory.EnumerateFiles(Uploads));
        Assert.DoesNotContain(Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories), file => file.Contains("matfile-part", StringComparison.Ordinal));
    }

    private static string? Text(JsonElement json, string name) => json.TryGetProperty(name, out var value) ? value.ToString() : null;

    private static string[] Names(JsonElement json) => json.EnumerateObject().Select(p => p.Name).ToArray();

    private static string[] Words(JsonElement json) => json.EnumerateArray().Select(v => v.GetString()!).ToArray();

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage answer)
    {
        Assert.Equal("application/json", answer.Content.Headers.ContentType?.MediaType);
        return await answer.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage answer) => await StatusAsync(answer, HttpStatusCode.OK);

    private static async Task<JsonElement> CreatedAsync(HttpResponseMessage answer) => await StatusAsync(answer, HttpStatusCode.Created);

    private static async Task<JsonElement> StatusAsync(HttpResponseMessage answer, HttpStatusCode status)
    {
        Assert.True(answer.StatusCode == status, $"{answer.RequestMessage?.RequestUri}: {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync()}");
        return await JsonAsync(answer);
    }

    /// <summary>Jeder Fehler ist JSON mit einem Satz, dem Feld und sonst nichts aus dem Inneren des Servers.</summary>
    private static async Task<JsonElement> ErrorAsync(HttpResponseMessage answer, HttpStatusCode status, string? field = null)
    {
        var error = await StatusAsync(answer, status);
        Assert.Subset(new HashSet<string> { "message", "field", "current" }, Names(error).ToHashSet());
        Assert.Matches(SentenceRegex(), Text(error, "message"));
        Assert.Equal(field, Text(error, "field"));
        return error;
    }

    private static ByteArrayContent Announced(long length)
    {
        var content = new ByteArrayContent([1]);
        content.Headers.ContentLength = length;
        return content;
    }

    /// <summary>Ein Körper, dessen Größe vorher niemand kennt.</summary>
    private sealed class Unknown(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$")]
    private static partial Regex TimeRegex();

    /// <summary>Ein Satz für Menschen: kein Pfad, kein Fehlercode, kein Name einer Ausnahme.</summary>
    [GeneratedRegex(@"^\p{Lu}[^/\\_:]+[.]$")]
    private static partial Regex SentenceRegex();
}

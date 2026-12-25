using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MatFile.Web.Data;

namespace MatFile.Tests.Platform;

/// <summary>Der Texteditor und der ZIP-Download über die API, an einem Ordner auf der Platte.</summary>
public sealed class FileContentTests : IClassFixture<MatFileFactory>, IDisposable
{
    private readonly MatFileFactory _site;
    private readonly string _folder = Directory.CreateTempSubdirectory("matfile-content-").FullName;
    private readonly long _root;

    public FileContentTests(MatFileFactory site)
    {
        _site = site;
        _root = site.Db(db =>
        {
            var root = new StorageRoot { Name = Path.GetFileName(_folder), StorageType = StorageType.Local, BasePath = _folder };
            db.StorageRoot.Add(root);
            db.SaveChanges();
            return root.Id;
        });
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_file_in_another_encoding_is_only_for_reading()
    {
        byte[] windows = [.. "Gr"u8, 0xFC, 0xDF, .. "e;1\r\n"u8];
        File.WriteAllBytes(Path.Combine(_folder, "alt.csv"), windows);
        var browser = await _site.SignedInAsync(_site.AdminId());

        var text = await TextAsync(browser, "alt.csv");
        Assert.Equal("Grüße;1\r\n", text.GetProperty("content").GetString());
        Assert.False(text.GetProperty("editable").GetBoolean());
        Assert.Equal("other", text.GetProperty("encoding").GetString());

        // Auch eine Seite, die noch offen war, überschreibt sie nicht.
        var saved = await browser.PutAsJsonAsync("/api/fs/text", new { rootId = _root, path = "alt.csv", content = "Gr\uFFFD\uFFFDe;2" });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, saved.StatusCode);
        Assert.Equal(windows, File.ReadAllBytes(Path.Combine(_folder, "alt.csv")));
    }

    [Fact]
    public async Task Saving_keeps_the_byte_order_mark_of_the_file()
    {
        File.WriteAllText(Path.Combine(_folder, "mit.csv"), "Größe", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(_folder, "ohne.csv"), "Größe", new UTF8Encoding(false));
        var browser = await _site.SignedInAsync(_site.AdminId());

        foreach (var (name, start) in new[] { ("mit.csv", "\uFEFF"), ("ohne.csv", string.Empty) })
        {
            var text = await TextAsync(browser, name);
            Assert.Equal("Größe", text.GetProperty("content").GetString());
            Assert.True(text.GetProperty("editable").GetBoolean());
            Assert.Equal("utf-8", text.GetProperty("encoding").GetString());

            var saved = await browser.PutAsJsonAsync("/api/fs/text", new { rootId = _root, path = name, content = "Länge" });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.Equal(Encoding.UTF8.GetBytes(start + "Länge"), File.ReadAllBytes(Path.Combine(_folder, name)));
        }
    }

    [Fact]
    public async Task Saving_leaves_everything_else_about_the_file_as_it_was()
    {
        File.WriteAllText(Path.Combine(_folder, "notiz.txt"), "alt");
        var browser = await _site.SignedInAsync(_site.AdminId());
        Task<HttpResponseMessage> SaveAsync(string name, string content) => browser.PutAsJsonAsync("/api/fs/text", new { rootId = _root, path = name, content });

        Assert.Equal(HttpStatusCode.OK, (await SaveAsync("notiz.txt", "neu")).StatusCode);
        Assert.Equal(["notiz.txt"], Directory.GetFileSystemEntries(_folder).Select(Path.GetFileName));

        // Rechte und Links dieser Art gibt es unter Windows nicht.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var file = Path.Combine(_folder, "notiz.txt");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(file, mode);
        File.CreateSymbolicLink(Path.Combine(_folder, "link.txt"), "notiz.txt");

        Assert.Equal(HttpStatusCode.OK, (await SaveAsync("notiz.txt", "noch neuer")).StatusCode);
        Assert.Equal(mode, File.GetUnixFileMode(file));

        // Ein Link bleibt einer: geändert wird die Datei dahinter.
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync("link.txt", "über den Link")).StatusCode);
        Assert.Equal("notiz.txt", new FileInfo(Path.Combine(_folder, "link.txt")).LinkTarget);
        Assert.Equal("über den Link", File.ReadAllText(file));
    }

    [Fact]
    public async Task A_large_selection_comes_as_a_form()
    {
        const int files = 1500;
        for (var number = 0; number < files; number++)
        {
            File.WriteAllText(Path.Combine(_folder, $"Datei {number} ü.txt"), "x");
        }

        var browser = await _site.SignedInAsync(_site.AdminId());
        var names = Enumerable.Range(0, files).Select(n => $"Datei {n} ü.txt").ToList();

        // Die übrigen Einträge gibt es nicht; das Formular ist damit so groß wie bei einem sehr vollen Ordner.
        var form = names.Concat(Enumerable.Range(0, 30_000).Select(n => $"weg/{n}.txt")).Select(p => KeyValuePair.Create("path", p));
        var answer = await PostZipAsync(browser, form.Append(KeyValuePair.Create("rootId", $"{_root}")));

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("application/zip", answer.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", answer.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(names.Order(), await EntriesAsync(answer));

        var byAddress = await browser.GetAsync($"/api/fs/zip?rootId={_root}&path={Uri.EscapeDataString(names[0])}&path={Uri.EscapeDataString(names[1])}");
        Assert.Equal(names.Take(2).Order(), await EntriesAsync(byAddress));
    }

    [Fact]
    public async Task The_form_answers_like_the_address()
    {
        var browser = await _site.SignedInAsync(_site.AdminId());

        Assert.Equal(HttpStatusCode.NotFound, (await PostZipAsync(browser, [KeyValuePair.Create("rootId", "999999"), KeyValuePair.Create("path", "a")])).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostZipAsync(browser, [KeyValuePair.Create("rootId", $"{_root}")])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostZipAsync(browser, [KeyValuePair.Create("path", "a")])).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostZipAsync(_site.Browser(), [KeyValuePair.Create("rootId", $"{_root}")])).StatusCode);

        // Ohne Recht auf diesen Speicherort gibt es ihn nicht.
        var stranger = await _site.SignedInAsync(SignIn.AddUser(_site, "zip-stranger", "Start12345", null, DbSeeder.UserRole));
        Assert.Equal(HttpStatusCode.NotFound, (await PostZipAsync(stranger, [KeyValuePair.Create("rootId", $"{_root}"), KeyValuePair.Create("path", "a")])).StatusCode);
    }

    private async Task<JsonElement> TextAsync(HttpClient browser, string path)
        => await browser.GetFromJsonAsync<JsonElement>($"/api/fs/text?rootId={_root}&path={path}");

    private static Task<HttpResponseMessage> PostZipAsync(HttpClient browser, IEnumerable<KeyValuePair<string, string>> fields)
        => browser.PostAsync("/api/fs/zip", new FormUrlEncodedContent(fields));

    private static async Task<IEnumerable<string>> EntriesAsync(HttpResponseMessage answer)
    {
        using var archive = new ZipArchive(await answer.Content.ReadAsStreamAsync());
        return archive.Entries.Select(e => e.FullName).Order().ToList();
    }
}

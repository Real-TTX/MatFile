using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MatFile.Tests.Fixtures;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MatFile.Tests.Platform;

/// <summary>Kopieren, Verschieben, Packen und Entpacken zwischen einem Ordner auf der Platte und einem Server, der auf Wunsch stört.</summary>
public sealed class FileJobsTests(MatFileFactory site) : IClassFixture<MatFileFactory>, IAsyncLifetime
{
    private readonly FakeDav _dav = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("matfile-jobs-").FullName;
    private readonly List<string> _links = [];
    private long _local;
    private long _remote;

    public async Task InitializeAsync()
    {
        await _dav.StartAsync();
        _local = AddRoot("Lokal", StorageType.Local, _folder);
        _remote = AddRoot("Fern", StorageType.WebDav, string.Empty);
    }

    public async Task DisposeAsync()
    {
        await _dav.DisposeAsync();

        // Erst die Links: rekursiv löscht Windows sie nicht.
        _links.Where(Directory.Exists).ToList().ForEach(Directory.Delete);
        Directory.Delete(_folder, recursive: true);
    }

    // ---------------------------------------------------------------- Verschieben

    [Fact]
    public async Task A_move_to_another_location_takes_everything()
    {
        Write("Fotos/a.jpg", "a");
        Write("Fotos/alt/b.jpg", "b");
        Directory.CreateDirectory(At("Fotos/leer"));

        Assert.Null(await TransferAsync(_local, "Fotos", _remote, move: true));
        Assert.False(Directory.Exists(At("Fotos")));
        Assert.Equal(["Fotos/a.jpg", "Fotos/alt/b.jpg"], _dav.Files.Keys.Order());
        Assert.Contains("Fotos/leer", _dav.Folders.Keys);
    }

    [Fact]
    public async Task What_arrives_or_changes_during_a_move_stays_at_the_source()
    {
        Write("Fotos/a.jpg", "a");
        Write("Fotos/alt/b.jpg", "b");
        Write("Fotos/alt/c.jpg", "c");

        // Ist a.jpg unterwegs, liegen b und c schon drüben.
        _dav.Refuse = (method, path) =>
        {
            if (method == "PUT" && path == "Fotos/a.jpg")
            {
                Write("Fotos/neu.jpg", "neu");
                Write("Fotos/alt/b.jpg", "bearbeitet");
            }

            return null;
        };

        Assert.Equal("source_kept", await TransferAsync(_local, "Fotos", _remote, move: true));
        Assert.Equal(["Fotos/alt/b.jpg", "Fotos/neu.jpg"], FilesHere());
        Assert.Equal("bearbeitet", File.ReadAllText(At("Fotos/alt/b.jpg")));
        Assert.Equal(["Fotos/a.jpg", "Fotos/alt/b.jpg", "Fotos/alt/c.jpg"], _dav.Files.Keys.Order());

        var explorer = await (await site.SignedInAsync(site.AdminId())).GetStringAsync("/");
        Assert.Contains("ErrorSourceKept", explorer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Of_a_linked_folder_only_the_link_goes()
    {
        Write("Echt/a.jpg", "a");
        Directory.CreateDirectory(At("Fotos"));
        Link("Fotos/Verweis", At("Echt"));

        Assert.Null(await TransferAsync(_local, "Fotos", _remote, move: true));
        Assert.Equal(["Fotos/Verweis/a.jpg"], _dav.Files.Keys);
        Assert.False(Directory.Exists(At("Fotos")));
        Assert.Equal(["Echt/a.jpg"], FilesHere());
    }

    [Theory]
    [InlineData("Fotos")]
    [InlineData("Fotos/Verweis")]
    public async Task Where_nothing_names_a_link_the_folder_behind_it_stays_full(string path)
    {
        var source = new MemoryStorage(StorageType.Smb)
        {
            HidesLinks = true,
            Folders = { "Echt", "Fotos" },
            Files = { ["Echt/a.jpg"] = "a", ["Fotos/b.jpg"] = "b" },
            Links = { ["Fotos/Verweis"] = "Echt" }
        };
        var target = new MemoryStorage(StorageType.Local);

        Assert.False(await TransferAsync(source, target, move: true, path));
        Assert.Contains("Echt/a.jpg", source.Files.Keys);
        Assert.Contains("Fotos/Verweis", source.Links.Keys);
        Assert.Contains(path == "Fotos" ? "Fotos/Verweis/a.jpg" : "Verweis/a.jpg", target.Files.Keys);
        Assert.Equal(path != "Fotos", source.Files.ContainsKey("Fotos/b.jpg"));
    }

    [Fact]
    public async Task Where_only_the_list_names_a_link_the_folder_behind_it_stays_full()
    {
        var source = new MemoryStorage(StorageType.Sftp)
        {
            Folders = { "Projekte", "Projekte/2026" },
            Files = { ["Projekte/2026/a.pdf"] = "a", ["Projekte/2026/b.pdf"] = "b" },
            Links = { ["Aktuell"] = "Projekte/2026", ["Notiz.txt"] = "Projekte/2026/a.pdf" }
        };
        var target = new MemoryStorage(StorageType.Sftp);

        Assert.True(await TransferAsync(source, target, move: true, "Aktuell", "Notiz.txt"));
        Assert.Equal(["Aktuell/a.pdf", "Aktuell/b.pdf", "Notiz.txt"], target.Files.Keys.Order());
        Assert.Empty(source.Links);
        Assert.Equal(["Projekte/2026/a.pdf", "Projekte/2026/b.pdf"], source.Files.Keys.Order());
    }

    [Theory]
    [InlineData(HttpStatusCode.Locked)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task One_file_that_cannot_be_deleted_does_not_keep_the_others(HttpStatusCode refusal)
    {
        foreach (var name in new[] { "a.pdf", "b.pdf", "c.pdf" })
        {
            _dav.Files[name] = "x"u8.ToArray();
        }

        _dav.Refuse = (method, path) => method == "DELETE" && path == "b.pdf" ? refusal : null;
        Assert.Equal("source_kept", await RunAsync(o => o.EnqueueTransferAsync(site.AdminId(), _remote, ["a.pdf", "b.pdf", "c.pdf"], _local, "", true, false)));
        Assert.Equal(["b.pdf"], _dav.Files.Keys);
        Assert.Equal(["a.pdf", "b.pdf", "c.pdf"], FilesHere());
        Assert.Equal(3, site.Db(db => db.ActivityLog.Count(entry => entry.StorageRootId == _local && entry.ActionType == "Move")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_full_folder_does_not_ask_for_every_file(bool move)
    {
        const int files = 450;
        var source = new MemoryStorage(StorageType.Ftp) { Folders = { "Fotos" } };
        var target = new MemoryStorage(StorageType.Sftp);
        foreach (var number in Enumerable.Range(1, files))
        {
            source.Files[$"Fotos/{number}.jpg"] = "x";
        }

        // Auch das Löschen zählt zum Fortschritt.
        var progress = (Done: 0, Total: 0);
        var atFirstDelete = 1.0;
        source.Fail = (method, _) =>
        {
            atFirstDelete = method == nameof(IStorageProvider.DeleteAsync) && source.Count(method) == 1 ? (double)progress.Done / progress.Total : atFirstDelete;
            return null;
        };

        Assert.True(await TransferAsync(source, target, move, (done, total) => progress = (done, total), "Fotos"));
        Assert.Equal(files, target.Files.Count);
        Assert.Equal(move ? 0 : files, source.Files.Count);
        Assert.InRange(source.Count(nameof(IStorageProvider.GetAsync)) + source.Count(nameof(IStorageProvider.ListAsync)), 1, 10);
        Assert.Equal(progress.Total, progress.Done);
        Assert.Equal(move, atFirstDelete < 0.6);

        // Ein Archiv daraus auch nicht.
        _dav.Folders["Fotos"] = 0;
        foreach (var number in Enumerable.Range(1, 30))
        {
            _dav.Files[$"Fotos/{number}.jpg"] = [1];
        }

        Assert.Null(await RunAsync(o => o.EnqueueCompressAsync(site.AdminId(), _remote, ["Fotos"], "", "Archiv")));
        Assert.InRange(_dav.Looks + _dav.Lists, 1, 10);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_never_goes_into_itself(bool move)
    {
        Write("Fotos/a.jpg", "a");
        var inside = AddRoot("Fotos", StorageType.Local, At("Fotos"));

        // Über einen zweiten Speicherort, der darin liegt.
        Assert.Equal("target_inside_source", await TransferAsync(_local, "Fotos", inside, move));
        Assert.Equal(["Fotos/a.jpg"], FilesHere());

        // Über einen Link, der wieder hineinführt - und eine Datei nicht auf sich selbst.
        Link("Umweg", At("Fotos"));
        Assert.Equal("target_inside_source", await TransferAsync(_local, "Fotos", _local, move: false, to: "Umweg"));
        Assert.Equal("target_inside_source", await TransferAsync(_local, "Fotos/a.jpg", inside, move, overwrite: true));
        Assert.Equal(["a"], FilesHere().Where(path => path.StartsWith("Fotos", StringComparison.Ordinal)).Select(path => File.ReadAllText(At(path))));
    }

    // ---------------------------------------------------------------- Was unterwegs abreißt

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_transfer_that_ends_early_is_no_copy(bool move)
    {
        _dav.Files["film.mp4"] = "0123"u8.ToArray();
        _dav.ClaimsMore = 6;

        Assert.Equal("connection_failed", await TransferAsync(_remote, "film.mp4", _local, move));
        Assert.Empty(FilesHere());
        Assert.Equal(["film.mp4"], _dav.Files.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_shrinks_meanwhile_is_copied_as_it_is(bool move)
    {
        _dav.Files["log.txt"] = "0123456789"u8.ToArray();
        _dav.Refuse = (method, _) =>
        {
            _dav.Files["log.txt"] = method == "GET" ? "0123"u8.ToArray() : _dav.Files["log.txt"];
            return null;
        };

        // Beim Verschieben ist sie damit nicht mehr die, um die es ging.
        Assert.Equal(move ? "source_kept" : null, await TransferAsync(_remote, "log.txt", _local, move));
        Assert.Equal("0123", File.ReadAllText(At("log.txt")));
        Assert.Equal(["log.txt"], _dav.Files.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_somebody_else_puts_there_meanwhile_stays(bool breaks)
    {
        // WebDAV bekommt alles erst am Schluss; bis dahin sieht dort niemand, dass etwas unterwegs ist.
        var content = new Breaking(100_000, () =>
        {
            _dav.Files["urlaub.mp4"] = "ein anderer Urlaub"u8.ToArray();

            if (breaks)
            {
                throw new InvalidDataException("kaputt");
            }
        });

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => CopyAsync(_remote, "urlaub.mp4", overwrite: false, content));
        Assert.Equal(breaks ? null : "conflict", (failure as StorageException)?.Code);
        Assert.Empty(_dav.Puts);
        Assert.Equal("ein anderer Urlaub", Encoding.UTF8.GetString(_dav.Files["urlaub.mp4"]));
    }

    [Fact]
    public async Task Half_a_content_is_never_sent()
    {
        _dav.Files["alt.txt"] = "alt"u8.ToArray();

        foreach (var (name, overwrite) in new[] { ("neu.txt", false), ("alt.txt", true) })
        {
            // Der erste Fehler zählt, nicht der, dass der Rest dann verworfen wird.
            Assert.Equal("kaputt", (await Assert.ThrowsAsync<InvalidDataException>(() => CopyAsync(_remote, name, overwrite, new Breaking(100_000)))).Message);
        }

        Assert.Empty(_dav.Puts);
        Assert.Equal("alt", Encoding.UTF8.GetString(_dav.Files["alt.txt"]));
    }

    [Fact]
    public async Task What_a_break_leaves_behind_is_removed_unless_it_was_there_before()
    {
        Write("da.txt", "da");

        await Assert.ThrowsAsync<InvalidDataException>(() => CopyAsync(_local, "neu.txt", overwrite: false, new Breaking(100_000)));
        Assert.Equal(["da.txt"], FilesHere());

        // Auch nach einem Abbruch.
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CopyAsync(_local, "neu.txt", overwrite: false, new Breaking(100_000, cancelled.Cancel), cancelled.Token));
        Assert.Equal(["da.txt"], FilesHere());

        Assert.Equal("conflict", (await Assert.ThrowsAsync<StorageException>(() => CopyAsync(_local, "da.txt", overwrite: false, new Breaking(0)))).Code);
        Assert.Equal("da", File.ReadAllText(At("da.txt")));

        await Assert.ThrowsAsync<InvalidDataException>(() => CopyAsync(_local, "da.txt", overwrite: true, new Breaking(10)));
        Assert.True(File.Exists(At("da.txt")));
    }

    [Fact]
    public async Task An_archive_that_does_not_get_finished_goes_again()
    {
        Write("Ordner/a.txt", "a");
        Write("Ordner/b.txt", "b");

        // Die zweite Datei hat gerade jemand anders für sich allein.
        await using (new FileStream(At("Ordner/b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal("root_unavailable", await RunAsync(o => o.EnqueueCompressAsync(site.AdminId(), _local, ["Ordner"], "", "Archiv")));
        }

        Assert.Equal(["Ordner/a.txt", "Ordner/b.txt"], FilesHere());
        Assert.Null(await RunAsync(o => o.EnqueueCompressAsync(site.AdminId(), _local, ["Ordner"], "", "Archiv")));

        using var archive = ZipFile.OpenRead(At("Archiv.zip"));
        Assert.Equal(["Ordner/a.txt", "Ordner/b.txt"], archive.Entries.Select(entry => entry.FullName).Order());
    }

    // ---------------------------------------------------------------- Entpacken

    [Fact]
    public async Task Names_that_meet_in_an_archive_do_not_replace_each_other()
    {
        await File.WriteAllBytesAsync(At("a.zip"), Zip(
            ("Öl/", ""), (Decomposed("Öl/"), ""),
            ("Öl/Müller.txt", "eins"), (Decomposed("Öl/Müller.txt"), "zwei"), ("Öl/Müller.txt", "drei"),
            ("Öl/Brief.txt", "vier"), ("Öl/brief.txt", "fünf")));

        Assert.Null(await RunAsync(o => o.EnqueueExtractAsync(site.AdminId(), _local, "a.zip", "")));
        var files = Directory.GetFiles(At("a"), "*", SearchOption.AllDirectories);
        Assert.Equal(new[] { "drei", "eins", "fünf", "vier", "zwei" }, files.Select(File.ReadAllText).Order(StringComparer.Ordinal));
        Assert.Equal(["Öl"], Directory.GetFileSystemEntries(At("a")).Select(Path.GetFileName));
        Assert.Contains("Müller (2).txt", files.Select(Path.GetFileName));
    }

    [Fact]
    public async Task An_archive_that_comes_as_a_stream_lies_on_the_disk_meanwhile()
    {
        _dav.Files["a.zip"] = Zip(("a.txt", "eins"));
        string[] Kept() => Directory.GetFiles(Path.Combine(site.DataDirectory, "temp"), "extract-*");
        var during = 0;
        _dav.Refuse = (method, _) =>
        {
            during = method == "PUT" ? Kept().Length : during;
            return null;
        };

        Assert.Null(await RunAsync(o => o.EnqueueExtractAsync(site.AdminId(), _remote, "a.zip", "")));
        Assert.Equal("eins", Encoding.UTF8.GetString(_dav.Files["a/a.txt"]));
        Assert.Equal((1, 0), (during, Kept().Length));

        // Reißt es schon beim Holen ab, entsteht nicht einmal der Ordner.
        _dav.ClaimsMore = 5;
        Assert.Equal("connection_failed", await RunAsync(o => o.EnqueueExtractAsync(site.AdminId(), _remote, "a.zip", "")));
        Assert.DoesNotContain("a (2)", _dav.Folders.Keys);
        Assert.Empty(Kept());
    }

    // ---------------------------------------------------------------- Namen mit einem Backslash

    [Fact]
    public async Task An_entry_whose_path_leads_elsewhere_is_shown_but_not_usable()
    {
        _dav.Folders["Fotos"] = 0;
        _dav.Folders["Fotos\\"] = 0;
        _dav.Files["Fotos/bild.jpg"] = "das richtige"u8.ToArray();
        _dav.Files["Fotos\\bild.jpg"] = "das andere"u8.ToArray();
        var browser = await site.SignedInAsync(site.AdminId());

        var list = await browser.GetFromJsonAsync<JsonElement>($"/api/fs/list?rootId={_remote}&path=");
        Assert.Equal([("Fotos", false), ("Fotos\\", true), ("Fotos\\bild.jpg", true)], Shown(list.GetProperty("entries")));

        var id = (await (await browser.PostAsJsonAsync("/api/search", new { rootId = _remote, path = "", query = "bild", content = true, includeHidden = false }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("searchId").GetString();
        JsonElement found;
        do
        {
            await Task.Delay(25);
            found = await browser.GetFromJsonAsync<JsonElement>($"/api/search/{id}");
        }
        while (found.GetProperty("state").GetString() == "running");

        Assert.Equal([("Fotos\\bild.jpg", true), ("bild.jpg", false)], Shown(found.GetProperty("hits")));
        Assert.Equal(["", "Fotos"], found.GetProperty("hits").EnumerateArray().Select(hit => hit.GetProperty("parentPath").GetString()!).Order());
    }

    [Fact]
    public async Task No_other_file_takes_the_place_of_such_an_entry()
    {
        _dav.Folders["Ordner"] = 0;
        _dav.Folders["Ordner/Fotos"] = 0;
        _dav.Files["Ordner/Fotos/bild.jpg"] = "das richtige"u8.ToArray();
        _dav.Files["Ordner/Fotos\\bild.jpg"] = "das andere"u8.ToArray();

        Assert.Equal("invalid_name", await RunAsync(o => o.EnqueueCompressAsync(site.AdminId(), _remote, ["Ordner"], "", "Archiv")));
        Assert.Equal("invalid_name", await TransferAsync(_remote, "Ordner", _local, move: true));
        Assert.Empty(FilesHere());
        Assert.Empty(_dav.Puts);
        Assert.Equal(2, _dav.Files.Count);

        var browser = await site.SignedInAsync(site.AdminId());
        await Assert.ThrowsAnyAsync<Exception>(() => browser.GetByteArrayAsync($"/api/fs/zip?rootId={_remote}&path=Ordner"));
    }

    // ---------------------------------------------------------------- Rechte

    [Fact]
    public async Task Content_leaves_a_location_only_with_the_right_to_download()
    {
        Write("geheim.txt", "x");
        var there = AddRoot("Ziel", StorageType.Local, Directory.CreateDirectory(At("Ziel")).FullName);
        var role = site.AddRole("jobs-lena", Permission.UseExplorer);
        var lena = Person("jobs-lena", role);
        Allow(role, _local, access => (access.CanWrite, access.CanDelete, access.CanDownload) = (true, true, false));
        Allow(role, there, access => access.CanWrite = true);
        var browser = await site.SignedInAsync(lena);

        async Task<HttpStatusCode> AskAsync(long target, bool move) => (await browser.PostAsJsonAsync("/api/fs/transfer",
            new { sourceRootId = _local, paths = new[] { "geheim.txt" }, targetRootId = target, targetPath = "", move, overwrite = false })).StatusCode;

        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(there, move: false));
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(there, move: true));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(_local, move: false));

        // Es zählt auch noch, wenn der Auftrag an der Reihe ist.
        Allow(role, _local, access => access.CanDownload = true);
        Assert.Equal(HttpStatusCode.OK, await AskAsync(there, move: false));
        Assert.Equal("access_denied", await RunAsync(async o =>
        {
            var job = await o.EnqueueTransferAsync(lena, _local, ["geheim.txt"], there, "", false, false);
            Allow(role, _local, access => access.CanDownload = false);
            return job;
        }));
        Assert.Empty(Directory.EnumerateFiles(At("Ziel")));
    }

    [Fact]
    public async Task Replacing_a_file_needs_the_right_to_write()
    {
        Write("a.txt", "alt");
        var role = site.AddRole("jobs-olaf", Permission.UseExplorer);
        var olaf = Person("jobs-olaf", role);
        Allow(role, _local, access => access.CanUpload = true);
        var browser = await site.SignedInAsync(olaf);

        Task<HttpResponseMessage> BeginAsync(string name, bool overwrite)
            => browser.PostAsJsonAsync("/api/fs/upload/begin", new { rootId = _local, path = "", name, size = 3, overwrite });

        async Task<HttpStatusCode> FinishAsync(HttpResponseMessage begun, string text)
        {
            var id = (await begun.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("uploadId").GetString();
            await browser.PostAsync($"/api/fs/upload/chunk?uploadId={id}&offset=0", new StringContent(text));
            return (await browser.PostAsync($"/api/fs/upload/finish?uploadId={id}", null)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await BeginAsync("a.txt", overwrite: true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await FinishAsync(await BeginAsync("b.txt", overwrite: false), "neu"));

        // Auch wenn das Recht zwischendurch verschwindet.
        Allow(role, _local, access => access.CanWrite = true);
        var begun = await BeginAsync("a.txt", overwrite: true);
        Allow(role, _local, access => access.CanWrite = false);
        Assert.Equal(HttpStatusCode.Forbidden, await FinishAsync(begun, "neu"));
        Assert.Equal(("alt", "neu"), (File.ReadAllText(At("a.txt")), File.ReadAllText(At("b.txt"))));

        Allow(role, _local, access => access.CanWrite = true);
        Assert.Equal(HttpStatusCode.OK, await FinishAsync(await BeginAsync("a.txt", overwrite: true), "neu"));
        Assert.Equal("neu", File.ReadAllText(At("a.txt")));
    }

    // ---------------------------------------------------------------- Hilfen

    private string At(string path) => Path.Combine(_folder, path.Replace('/', Path.DirectorySeparatorChar));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text);
    }

    /// <summary>Alle Dateien auf der Platte, ohne die hinter einem Link.</summary>
    private string[] FilesHere() => Directory.EnumerateFiles(_folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
        .Select(file => Path.GetRelativePath(_folder, file).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Unter Windows ein Verzeichnislink: ein Symlink braucht dort besondere Rechte.</summary>
    private void Link(string name, string target)
    {
        _links.Add(At(name));

        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(At(name), target);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{At(name)}\" \"{target}\"") { RedirectStandardOutput = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private long AddRoot(string name, StorageType type, string path) => site.Db(db =>
    {
        var root = new StorageRoot { Name = $"{name} {Path.GetFileName(_folder)}", StorageType = type, BasePath = path };
        root.SettingsJson = type == StorageType.WebDav ? new ConnectionSettings { Url = _dav.Address }.ToJson() : null;
        db.StorageRoot.Add(root);
        db.SaveChanges();
        return root.Id;
    });

    private long Person(string name, long role)
    {
        var person = SignIn.AddUser(site, name, "Start12345", null);
        site.Db(db => { db.UserRole.Add(new UserRole { UserId = person, RoleId = role }); return db.SaveChanges(); });
        return person;
    }

    /// <summary>Lesen darf die Rolle hier immer; alles Weitere sagt <paramref name="change"/>.</summary>
    private void Allow(long role, long root, Action<RootAccess> change) => site.Db(db =>
    {
        var access = db.RootAccess.SingleOrDefault(a => a.RoleId == role && a.StorageRootId == root);

        if (access is null)
        {
            db.RootAccess.Add(access = new RootAccess { RoleId = role, StorageRootId = root });
        }

        change(access);
        return db.SaveChanges();
    });

    private Task<string?> TransferAsync(long from, string path, long target, bool move, string to = "", bool overwrite = false)
        => RunAsync(operations => operations.EnqueueTransferAsync(site.AdminId(), from, [path], target, to, move, overwrite));

    private Task<bool> TransferAsync(MemoryStorage source, MemoryStorage target, bool move, params string[] paths)
        => TransferAsync(source, target, move, (_, _) => { }, paths);

    /// <summary>Kopiert oder verschiebt alles an die oberste Stelle eines anderen Speicherorts. False, wenn an der Quelle etwas blieb.</summary>
    private Task<bool> TransferAsync(MemoryStorage source, MemoryStorage target, bool move, Action<int, int> report, params string[] paths)
        => site.UseAsync<FileOperationService, bool>(async operations => (await operations.TransferAsync(
            (new StorageRoot { Id = 1, StorageType = source.StorageType }, source),
            (new StorageRoot { Id = 2, StorageType = target.StorageType }, target),
            new JobPayload(1, paths, 2),
            move,
            (done, total) => { report(done, total); return Task.CompletedTask; },
            CancellationToken.None)).IsGone);

    /// <summary>Führt einen Auftrag gleich aus. Liefert den Fehler, den die Seite zeigt, oder null.</summary>
    private Task<string?> RunAsync(Func<FileOperationService, Task<JobTask>> enqueue) => site.UseAsync<FileOperationService, string?>(async operations =>
    {
        var job = await enqueue(operations);

        try
        {
            await operations.ExecuteAsync(job, (_, _) => Task.CompletedTask, CancellationToken.None);
            return null;
        }
        catch (Exception exception) when (StorageFailure.CodeOf(exception) is not null)
        {
            return StorageFailure.CodeOf(exception);
        }
    });

    private Task<int> CopyAsync(long root, string path, bool overwrite, Stream content, CancellationToken cancellationToken = default)
        => site.UseAsync<StorageRootService, int>(async roots =>
        {
            var opened = await roots.OpenAsync(site.AdminId(), root);
            await site.Services.GetRequiredService<FileWriter>().CopyAsync(opened!.Value.Provider, path, overwrite, content, 0, cancellationToken);
            return 0;
        });

    private static (string, bool)[] Shown(JsonElement entries) => entries.EnumerateArray()
        .Select(entry => (entry.GetProperty("name").GetString()!, entry.GetProperty("isUnusable").GetBoolean())).OrderBy(entry => entry.Item1, StringComparer.Ordinal).ToArray();

    private static string Decomposed(string text) => text.Normalize(NormalizationForm.FormD);

    /// <summary>Ein Archiv mit diesen Einträgen; ein Name darf mehrmals vorkommen.</summary>
    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var stream = new MemoryStream();

        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        return stream.ToArray();
    }

    /// <summary>Liefert so viele Bytes und reißt dann ab - oder tut dann das hier und ist zu Ende.</summary>
    private sealed class Breaking(int bytes, Action? atEnd = null) : MemoryStream(new byte[bytes])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length)
            {
                return await base.ReadAsync(buffer, cancellationToken);
            }

            (atEnd ?? throw new InvalidDataException("kaputt"))();
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }

        // CopyToAsync von MemoryStream schriebe alles in einem Stück, ohne je zu lesen.
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];

            for (int read; (read = await ReadAsync(buffer, cancellationToken)) > 0;)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
    }
}

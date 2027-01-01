using MatFile.Tests.Fixtures;
using MatFile.Web.Data;
using MatFile.Web.Storage;
using SMBLibrary;

namespace MatFile.Tests;

/// <summary>SMB gegen eine Freigabe im Speicher, die auch sagt, was echte Server nur an schlechten Tagen sagen.</summary>
public sealed class SmbStorageTests
{
    private readonly FakeSmbServer _server = new();

    [Theory]
    [InlineData(NTStatus.STATUS_IO_TIMEOUT, "connection_failed")]
    [InlineData(NTStatus.STATUS_INVALID_SMB, "connection_failed")]
    [InlineData(NTStatus.STATUS_FILE_LOCK_CONFLICT, "locked")]
    [InlineData(NTStatus.STATUS_DATA_ERROR, "remote_error")]
    // Der Server hat doch weniger, als er sagte - oder schickt einen leeren Block.
    [InlineData(NTStatus.STATUS_END_OF_FILE, "remote_error")]
    [InlineData(NTStatus.STATUS_SUCCESS, "connection_failed")]
    public async Task A_read_that_breaks_off_is_an_error_and_not_the_end(NTStatus status, string code)
    {
        _server.File("film.mkv", "0123456789").Block = 4;
        _server.Answer = (call, _) => call == "Read" && _server.Calls.Count(done => done == "Read") == 2 ? status : null;

        await using var stream = await Storage().OpenReadAsync("film.mkv");
        var copy = new MemoryStream();

        Assert.Equal(code, await CodeOf(() => stream.CopyToAsync(copy)));
        Assert.Equal(4, copy.Length);
    }

    [Fact]
    public async Task A_file_is_read_to_its_end_and_from_any_place()
    {
        _server.File("film.mkv", "0123456789").Block = 4;

        await using (var stream = await Storage().OpenReadAsync("film.mkv"))
        {
            // Ein Lesen ohne Platz für Bytes ist weder ein Fehler noch das Ende.
            Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty));
            Assert.Equal("0123456789", await new StreamReader(stream).ReadToEndAsync());
        }

        await using (var rest = await Storage().OpenReadAsync("film.mkv", 7))
        {
            Assert.Equal("789", await new StreamReader(rest).ReadToEndAsync());
        }

        Assert.Equal(_server.Calls.Count(call => call == "TreeConnect"), _server.Calls.Count(call => call == "Logoff"));
    }

    [Fact]
    public async Task A_file_whose_length_the_server_does_not_tell_is_not_an_empty_file()
    {
        _server.File("film.mkv", "0123456789");
        _server.Answer = (call, _) => call == "Describe" ? NTStatus.STATUS_IO_TIMEOUT : null;

        Assert.Equal("connection_failed", await CodeOf(() => Storage().OpenReadAsync("film.mkv")));
        Assert.Equal("connection_failed", await CodeOf(() => Storage().GetAsync("film.mkv")));
    }

    [Theory]
    [InlineData("Read")]
    [InlineData("Write")]
    [InlineData("Open")]
    [InlineData("TreeConnect")]
    public async Task After_a_missing_answer_nobody_waits_for_a_goodbye(string silent)
    {
        _server.File("a.txt", "inhalt");
        _server.Answer = (call, _) => call == silent ? NTStatus.STATUS_IO_TIMEOUT : null;

        Assert.Equal("connection_failed", await CodeOf(async () =>
        {
            if (silent == "Write")
            {
                await using var output = await Storage().OpenWriteAsync("neu.txt", overwrite: true);
                await output.WriteAsync("x"u8.ToArray());
                return;
            }

            await using var input = await Storage().OpenReadAsync("a.txt");
            await input.CopyToAsync(Stream.Null);
        }));

        Assert.Equal([silent, "Disconnect"], _server.Calls.TakeLast(2));
    }

    [Fact]
    public async Task An_exception_of_the_library_is_a_lost_connection()
    {
        _server.File("a.txt", "inhalt");
        _server.Answer = (call, _) => call == "Read" ? throw new InvalidOperationException("The client is no longer connected") : null;

        await using var stream = await Storage().OpenReadAsync("a.txt");
        Assert.Equal("connection_failed", await CodeOf(() => stream.CopyToAsync(Stream.Null)));
    }

    [Fact]
    public async Task A_file_somebody_has_open_is_locked_and_not_missing()
    {
        _server.Folder("Buch").File(@"Buch\Budget.xlsx", "zahlen").InUse.Add(@"Buch\Budget.xlsx");
        var storage = Storage();

        Assert.Equal(6, (await storage.GetAsync("Buch/Budget.xlsx"))!.Size);
        Assert.Equal("locked", await CodeOf(() => storage.DeleteAsync("Buch/Budget.xlsx")));
        Assert.Equal("locked", await CodeOf(() => storage.DeleteAsync("Buch")));
        Assert.Equal("locked", await CodeOf(() => storage.RenameAsync("Buch/Budget.xlsx", "Neu.xlsx")));
        Assert.Equal("locked", await CodeOf(() => storage.OpenWriteAsync("Buch/Budget.xlsx", overwrite: true)));
        Assert.Equal("zahlen", _server.ContentOf(@"Buch\Budget.xlsx"));

        _server.Answer = (call, path) => call == "Open" && path.EndsWith("xlsx") ? NTStatus.STATUS_DELETE_PENDING : null;
        Assert.Equal("locked", await CodeOf(() => storage.GetAsync("Buch/Budget.xlsx")));
    }

    [Theory]
    [InlineData(NTStatus.STATUS_IO_TIMEOUT, "connection_failed")]
    [InlineData(NTStatus.STATUS_ACCESS_DENIED, "access_denied")]
    public async Task A_look_that_fails_does_not_mean_the_name_is_free(NTStatus status, string code)
    {
        _server.File("a.txt", "alt").File("b.txt", "neu");
        var storage = Storage();
        _server.Answer = (call, path) => call == "Open" && path == "a.txt" ? status : null;

        Assert.Equal(code, await CodeOf(() => storage.GetAsync("a.txt")));
        Assert.Equal(code, await CodeOf(() => storage.CreateDirectoryAsync("a.txt")));
        Assert.Equal(code, await CodeOf(() => storage.MoveAsync("b.txt", "a.txt", overwrite: false)));
        Assert.Equal(code, await CodeOf(() => storage.OpenWriteAsync("a.txt", overwrite: false)));
        Assert.Equal("alt", _server.ContentOf("a.txt"));
    }

    [Fact]
    public async Task Without_overwriting_the_server_decides_whether_the_name_is_free()
    {
        _server.File("a.txt", "alt").Folder("Ordner");
        var storage = Storage();

        Assert.Equal("conflict", await CodeOf(() => storage.OpenWriteAsync("a.txt", overwrite: false)));
        Assert.Equal("conflict", await CodeOf(() => storage.OpenWriteAsync("Ordner", overwrite: false)));
        Assert.DoesNotContain(_server.Opens, open => open.Disposition == CreateDisposition.FILE_OVERWRITE_IF);
        Assert.Equal("conflict", await CodeOf(() => storage.OpenWriteAsync("Ordner", overwrite: true)));
        Assert.Equal("alt", _server.ContentOf("a.txt"));

        await WriteAsync(storage, "tief/unten/neu.txt", "neu", overwrite: false);
        await WriteAsync(storage, "a.txt", "ersetzt", overwrite: true);
        Assert.Equal(("neu", "ersetzt"), (_server.ContentOf(@"tief\unten\neu.txt"), _server.ContentOf("a.txt")));
    }

    [Fact]
    public async Task What_fails_only_on_closing_is_an_error()
    {
        _server.Answer = (call, _) => call == "Close" ? NTStatus.STATUS_DISK_FULL : null;

        Assert.Equal("space_full", await CodeOf(() => WriteAsync(Storage(), "a.txt", "inhalt", overwrite: false)));

        // Schließen nach einem Fehler verdeckt ihn nicht.
        _server.Answer = (call, _) => call == "Write" ? NTStatus.STATUS_DISK_FULL : call == "Close" ? NTStatus.STATUS_DATA_ERROR : null;
        Assert.Equal("space_full", await CodeOf(() => WriteAsync(Storage(), "b.txt", "inhalt", overwrite: false)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Whoever_asks_a_silent_server_can_give_up_before_the_library_does(bool askForSpace)
    {
        using var answers = new ManualResetEventSlim();
        _server.Answer = (_, _) => answers.Wait(TimeSpan.FromSeconds(10)) ? null : NTStatus.STATUS_IO_TIMEOUT;
        var storage = Storage();

        Task call = askForSpace ? ((IStorageSpace)storage).GetSpaceAsync() : storage.IsAvailableAsync();
        Assert.False(call.IsCompleted);

        answers.Set();
        await call;
        Assert.True(await storage.IsAvailableAsync());
        Assert.Equal(new StorageSpace(409_600, 163_840), await ((IStorageSpace)storage).GetSpaceAsync());
    }

    [Fact]
    public async Task A_location_whose_folder_the_account_may_not_open_is_not_available()
    {
        _server.Folder("Leitung").Folder("Alle").File("liste.txt").Closed.Add("Leitung");

        Assert.Equal("access_denied", await CodeOf(() => Storage(basePath: "Leitung").ListAsync("")));
        Assert.False(await Storage(basePath: "Leitung").IsAvailableAsync());
        Assert.False(await Storage(basePath: "liste.txt").IsAvailableAsync());
        Assert.False(await Storage(basePath: "fehlt").IsAvailableAsync());
        Assert.True(await Storage(basePath: "Alle").IsAvailableAsync());
        Assert.True(await Storage().IsAvailableAsync());
    }

    // ---------------------------------------------------------------- Links

    [Fact]
    public async Task A_link_is_one_in_the_list_and_on_its_own()
    {
        _server.Folder("Archiv").File(@"Archiv\2026.txt", "wichtig").Junction("Aktuell", "Archiv").Junction("Leer", "Fehlt");
        var storage = Storage();

        Assert.Equal(["Aktuell", "Leer"], (await storage.ListAsync("")).Entries.Where(entry => entry.IsSymlink).Select(entry => entry.Name));

        var link = await storage.GetAsync("Aktuell");
        Assert.Equal((true, true), (link!.IsDirectory, link.IsSymlink));
        Assert.Null(await storage.GetAsync("Leer"));

        // Was dahinter liegt, ist keiner.
        Assert.Equal((false, 7), ((await storage.GetAsync("Aktuell/2026.txt"))!.IsSymlink, (await storage.GetAsync("Aktuell/2026.txt"))!.Size));
        Assert.False((await storage.GetAsync("Archiv"))!.IsSymlink);

        Assert.True((await storage.RenameAsync("Aktuell", "Jetzt")).IsSymlink);
    }

    [Fact]
    public async Task A_folder_behind_something_that_is_none_itself_is_behind_a_link()
    {
        _server.Folder("Archiv").File(@"Archiv\2026.txt").PlainLink("Aktuell", "Archiv");

        var link = await Storage().GetAsync("Aktuell");

        Assert.Equal((true, true), (link!.IsDirectory, link.IsSymlink));
    }

    [Fact]
    public async Task A_real_folder_with_the_mark_of_a_link_is_none()
    {
        // Die Suche sieht in Links nicht hinein, und beim Verschieben bleibt an der Quelle, was dahinter liegt.
        _server.CloudFolder("Wolke").File(@"Wolke\a.txt");
        var storage = Storage();

        var listed = Assert.Single((await storage.ListAsync("")).Entries);
        Assert.Equal((true, false), (listed.IsDirectory, listed.IsSymlink));
        Assert.False((await storage.GetAsync("Wolke"))!.IsSymlink);
    }

    // ---------------------------------------------------------------- Löschen

    [Fact]
    public async Task A_link_that_samba_follows_silently_is_not_emptied()
    {
        _server.Folder("Archiv").File(@"Archiv\2026.txt", "wichtig")
            .Folder("Projekt").File(@"Projekt\plan.txt").HiddenLink(@"Projekt\Altes", "Archiv").HiddenLink("Aktuell", "Archiv")
            .Folder("Reise").HiddenLink(@"Reise\zurück", "Reise");
        var storage = Storage();

        // In einem anderen Ordner; neben seinem Ziel, wo niemand die beiden unterscheiden kann; und einer, der zu sich selbst führt.
        foreach (var path in new[] { "Projekt", "Projekt/Altes", "Aktuell", "Archiv", "Reise" })
        {
            Assert.Equal("access_denied", (await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync(path))).Code);
        }

        Assert.Equal("wichtig", _server.ContentOf(@"Archiv\2026.txt"));
        Assert.True(await storage.IsHiddenLinkAsync("Projekt/Altes", alone: false));
        Assert.False(await storage.IsHiddenLinkAsync("Archiv", alone: false));
        Assert.True(await storage.IsHiddenLinkAsync("Archiv", alone: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_full_folder_is_deleted_with_and_without_numbers_of_the_server(bool hasIds)
    {
        _server.HasIds = hasIds;
        _server.Folder("Reise").Folder(@"Reise\Tag 1").File(@"Reise\Tag 1\a.txt").File(@"Reise\b.txt").Folder("Anderes");

        await Storage().DeleteAsync("Reise");
        Assert.Equal(["Anderes"], _server.Entries.Keys);
    }

    [Fact]
    public async Task A_junction_is_deleted_itself_and_not_what_it_leads_to()
    {
        _server.Folder("Projekt").File(@"Projekt\plan.txt")
            .Folder("Archiv").File(@"Archiv\2026.txt", "wichtig")
            .Junction(@"Projekt\Archiv", "Archiv").Junction("Aktuell", "Archiv");
        var storage = Storage();

        await storage.DeleteAsync("Aktuell");
        await storage.DeleteAsync("Projekt");

        Assert.Equal(["Archiv", @"Archiv\2026.txt"], _server.Entries.Keys.Order());
        Assert.All(_server.Opens.Where(open => open.Access.HasFlag(AccessMask.DELETE)),
            open => Assert.True(open.Options.HasFlag(CreateOptions.FILE_OPEN_REPARSE_POINT)));
    }

    [Fact]
    public async Task A_real_folder_with_the_mark_of_a_link_is_emptied_first()
    {
        _server.CloudFolder("Wolke").File(@"Wolke\a.txt").File(@"Wolke\b.txt");

        await Storage().DeleteAsync("Wolke");

        Assert.Empty(_server.Entries);
    }

    [Fact]
    public async Task Only_an_empty_folder_is_deleted_as_an_empty_folder()
    {
        _server.Folder("leer").Folder("voll").File(@"voll\a.txt", "da").Junction("zeiger", "voll");
        var storage = Storage();

        Assert.True(await storage.DeleteEmptyDirectoryAsync("leer"));
        Assert.False(await storage.DeleteEmptyDirectoryAsync("voll"));
        Assert.False(await storage.DeleteEmptyDirectoryAsync("zeiger"));
        Assert.Equal("not_found", await CodeOf(() => storage.DeleteEmptyDirectoryAsync("voll/a.txt")));
        Assert.Equal("not_found", await CodeOf(() => storage.DeleteEmptyDirectoryAsync("leer")));
        Assert.Equal(["voll", @"voll\a.txt", "zeiger"], _server.Entries.Keys.Order());
    }

    // ---------------------------------------------------------------- Verschieben

    [Theory]
    [InlineData("foto.jpg", "Foto.jpg")]
    [InlineData("alben", "Alben")]
    public async Task A_name_can_change_only_its_case_in_one_step(string from, string to)
    {
        _server.File("foto.jpg", "bild").Folder("alben").File(@"alben\a.jpg");

        var entry = await Storage().RenameAsync(from, to);

        Assert.Equal((to, from == "alben"), (entry.Name, entry.IsDirectory));
        Assert.Contains(to, _server.Entries.Keys);
        Assert.Equal((from, to, false), Assert.Single(_server.Renames));
    }

    [Fact]
    public async Task Where_case_counts_the_other_file_stays()
    {
        _server.File("foto.jpg", "bild").Answer = (call, _) => call == "Rename" ? NTStatus.STATUS_OBJECT_NAME_COLLISION : null;

        Assert.Equal("conflict", await CodeOf(() => Storage().RenameAsync("foto.jpg", "Foto.jpg")));
        Assert.Equal(("foto.jpg", "Foto.jpg", false), Assert.Single(_server.Renames));
    }

    [Fact]
    public async Task A_move_replaces_a_file_but_never_a_folder()
    {
        _server.File("neu.txt", "neu").Folder("Ordner").File(@"Ordner\alt.txt", "alt");
        var storage = Storage();

        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("neu.txt", "Ordner", overwrite: true)));
        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("Ordner", "neu.txt", overwrite: true)));
        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("neu.txt", "Ordner/alt.txt", overwrite: false)));
        Assert.Empty(_server.Renames);

        await storage.MoveAsync("neu.txt", "Ordner/alt.txt", overwrite: true);
        Assert.Equal(("neu", null), (_server.ContentOf(@"Ordner\alt.txt"), _server.ContentOf("neu.txt")));
    }

    [Fact]
    public async Task A_moved_junction_stays_a_junction()
    {
        _server.Folder("Archiv").File(@"Archiv\a.txt").Junction("Aktuell", "Archiv").Folder("Ablage");

        await Storage().MoveAsync("Aktuell", "Ablage/Aktuell", overwrite: false);

        Assert.Equal("Archiv", _server.Entries[@"Ablage\Aktuell"].LeadsTo);
        Assert.NotNull(_server.ContentOf(@"Archiv\a.txt"));
    }

    // ---------------------------------------------------------------- Ein ganzer Server

    [Theory]
    [InlineData("C$")]
    [InlineData("C$/Users")]
    [InlineData("C$ /Users")]
    [InlineData("ipc$/x")]
    public async Task A_hidden_share_is_not_there_for_somebody_who_guesses_its_name(string path)
    {
        _server.Shares.Add("C$");
        var storage = Storage(share: "");

        Assert.Equal(["Daten"], (await storage.ListAsync("")).Entries.Select(entry => entry.Name));
        _server.Calls.Clear();

        foreach (var call in new Func<Task>[]
                 {
                     () => storage.ListAsync(path),
                     () => storage.OpenReadAsync(path),
                     () => storage.OpenWriteAsync(path, overwrite: false),
                     () => storage.CreateDirectoryAsync(path),
                     () => storage.MoveAsync("Daten/a.txt", path, overwrite: true),
                     () => storage.DeleteAsync(path)
                 })
        {
            Assert.Equal("not_found", await CodeOf(call));
        }

        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task A_hidden_share_can_still_be_the_location_itself()
    {
        _server.File("a.txt");

        Assert.Equal(["a.txt"], (await Storage(share: "daten$").ListAsync("")).Entries.Select(entry => entry.Name));
    }

    private IStorageProvider Storage(string share = "Daten", string basePath = "") => new SmbStorageProvider(
        new StorageRoot { Name = "Freigabe", StorageType = StorageType.Smb, BasePath = basePath },
        new ConnectionSettings { Host = "server", Share = share },
        () => _server);

    private static async Task WriteAsync(IStorageProvider storage, string path, string content, bool overwrite)
    {
        await using var stream = await storage.OpenWriteAsync(path, overwrite);
        await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(content));
    }

    private static async Task<string> CodeOf(Func<Task> call) => (await Assert.ThrowsAsync<StorageException>(call)).Code;
}

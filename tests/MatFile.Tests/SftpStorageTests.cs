using MatFile.Tests.Fixtures;
using MatFile.Web.Data;
using MatFile.Web.Storage;
using Renci.SshNet;

namespace MatFile.Tests;

/// <summary>SFTP gegen einen Server im selben Prozess, der auch tut, was echte nur an schlechten Tagen tun.</summary>
public sealed class SftpStorageTests : IAsyncDisposable
{
    private readonly ConnectionPool<SftpClient> _pool;
    private ScriptedSftpServer _server = new();
    private SftpClient? _client;

    public SftpStorageTests()
    {
        // So kommt ein Test an die Verbindung, um zu sehen, wann sie von ihrem Ende weiß.
        _pool = new(client => (_client = client).IsConnected, client => client.Dispose());
    }

    public async ValueTask DisposeAsync()
    {
        _pool.Dispose();
        await _server.DisposeAsync();
    }

    // ---------------------------------------------------------------- Lesen und Schreiben

    [Fact]
    public async Task What_is_written_arrives_and_the_connection_is_used_again()
    {
        var storage = Storage();
        var content = new string('x', 100_000);

        await WriteAsync(storage, "tief/unten/a.txt", content, overwrite: false);
        await WriteAsync(storage, "tief/unten/a.txt", "kurz", overwrite: true);
        await WriteAsync(storage, "b.txt", content, overwrite: true);

        Assert.Equal("kurz", _server.ContentOf("/tief/unten/a.txt"));
        await using var stream = await storage.OpenReadAsync("b.txt");
        Assert.Equal(content, await new StreamReader(stream).ReadToEndAsync());
        Assert.Equal(1, _server.Logins);
    }

    [Fact]
    public async Task The_rest_of_a_file_does_not_vanish_with_a_closed_channel()
    {
        var storage = Storage();
        await storage.GetAsync("a.txt");

        var stream = await storage.OpenWriteAsync("a.txt", overwrite: false);
        await stream.WriteAsync("ein kleiner Rest"u8.ToArray());
        CloseChannels();

        Assert.Equal("connection_failed", await CodeOf(() => stream.DisposeAsync().AsTask()));

        // Die Verbindung ist damit verbraucht, die nächste steht wieder.
        await WriteAsync(storage, "a.txt", "ganz", overwrite: true);
        Assert.Equal(("ganz", 2), (_server.ContentOf("/a.txt"), _server.Logins));
    }

    [Fact]
    public async Task Reading_from_a_closed_channel_is_an_error_and_not_the_end()
    {
        _server.File("/a.txt", "inhalt");
        var storage = Storage();
        await storage.GetAsync("a.txt");

        await using var stream = await storage.OpenReadAsync("a.txt");
        CloseChannels();

        Assert.Equal("connection_failed", await CodeOf(() => stream.CopyToAsync(Stream.Null)));
    }

    [Fact]
    public async Task A_cancelled_file_is_not_completed_on_closing()
    {
        using var cancellation = new CancellationTokenSource();
        var storage = Storage();

        var stream = await storage.OpenWriteAsync("a.txt", overwrite: false, cancellation.Token);
        await stream.WriteAsync("ein halber Inhalt"u8.ToArray());
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.DisposeAsync().AsTask());
        Assert.Equal("", _server.ContentOf("/a.txt"));
        Assert.Null(await storage.GetAsync("b.txt"));
    }

    [Fact]
    public async Task Without_overwriting_the_server_decides_whether_the_name_is_free()
    {
        _server.Answer = (call, path) =>
        {
            // Jemand kommt zwischen Nachsehen und Anlegen zuvor.
            if (call == "open")
            {
                _server.File(path, "von jemand anderem");
            }

            return null;
        };

        Assert.Equal("conflict", await CodeOf(() => Storage().OpenWriteAsync("a.txt", overwrite: false)));
        Assert.Equal("von jemand anderem", _server.ContentOf("/a.txt"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Whoever_asks_a_silent_server_can_give_up_before_the_library_does(bool askForSpace)
    {
        using var answers = new ManualResetEventSlim();
        _server.Answer = (_, _) => answers.Wait(TimeSpan.FromSeconds(10)) ? null : ScriptedSftpServer.Failure;
        var storage = Storage();

        Task call = askForSpace ? ((IStorageSpace)storage).GetSpaceAsync() : storage.IsAvailableAsync();
        Assert.False(call.IsCompleted);

        answers.Set();
        await call;
        Assert.True(await storage.IsAvailableAsync());
    }

    [Fact]
    public async Task A_link_is_one_in_the_list_and_on_its_own()
    {
        _server.Folder("/Archiv").File("/Archiv/2026.txt", "wichtig")
            .Link("/Aktuell", "/Archiv").Link("/zeiger.txt", "/Archiv/2026.txt").Link("/leer", "/fehlt");
        var storage = Storage();

        Assert.Equal(["Aktuell", "leer", "zeiger.txt"], (await storage.ListAsync("")).Entries.Where(entry => entry.IsSymlink).Select(entry => entry.Name));

        var folder = await storage.GetAsync("Aktuell");
        var file = await storage.GetAsync("zeiger.txt");
        Assert.Equal((true, true), (folder!.IsDirectory, folder.IsSymlink));
        Assert.Equal((false, true, 7), (file!.IsDirectory, file.IsSymlink, file.Size));
        Assert.Null(await storage.GetAsync("leer"));

        // Was dahinter liegt, ist keiner.
        Assert.False((await storage.GetAsync("Aktuell/2026.txt"))!.IsSymlink);
        Assert.False((await storage.GetAsync("Archiv"))!.IsSymlink);
        Assert.False((await storage.GetAsync(""))!.IsSymlink);

        Assert.True((await storage.RenameAsync("Aktuell", "Jetzt")).IsSymlink);
    }

    // ---------------------------------------------------------------- Verschieben

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_move_replaces_a_file_but_never_a_folder(bool hasPosixRename)
    {
        _server.HasPosixRename = hasPosixRename;
        _server.File("/neu.txt", "neu").Folder("/Ordner").File("/Ordner/alt.txt", "alt").Folder("/quelle").Folder("/quelle/Ordner").Link("/zeiger", "/Ordner");
        var storage = Storage();

        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("neu.txt", "Ordner", overwrite: true)));
        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("quelle/Ordner", "Ordner", overwrite: true)));
        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("Ordner", "neu.txt", overwrite: true)));
        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("zeiger", "neu.txt", overwrite: true)));
        Assert.Equal("conflict", await CodeOf(() => storage.MoveAsync("neu.txt", "Ordner/alt.txt", overwrite: false)));
        Assert.Empty(_server.Changes);

        await storage.MoveAsync("neu.txt", "Ordner/alt.txt", overwrite: true);
        Assert.Equal("neu", _server.ContentOf("/Ordner/alt.txt"));
        Assert.Equal(["/Ordner", "/Ordner/alt.txt", "/quelle", "/quelle/Ordner", "/zeiger"], _server.Entries.Keys.Order());
        Assert.Equal(hasPosixRename, _server.Changes.SequenceEqual(["posix-rename /neu.txt /Ordner/alt.txt"]));
    }

    [Fact]
    public async Task A_file_moved_onto_itself_through_a_link_is_still_there()
    {
        _server.Folder("/A").File("/A/x.txt", "das einzige").Link("/B", "/A").Link("/zeiger", "/A/x.txt");
        var storage = Storage();

        await storage.MoveAsync("A/x.txt", "B/x.txt", overwrite: true);
        await storage.MoveAsync("zeiger", "A/x.txt", overwrite: true);

        Assert.Equal("das einzige", _server.ContentOf("/A/x.txt"));
        Assert.Empty(_server.Changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_replaced_file_comes_back_when_the_new_one_does_not_arrive(bool connectionIsLost)
    {
        _server.HasPosixRename = false;
        _server.File("/neu.txt", "neu").File("/alt.txt", "alt");
        _server.Answer = (call, path) => (call, path) != ("rename", "/neu.txt") ? null
            : connectionIsLost ? throw new IOException() : ScriptedSftpServer.Denied;

        Assert.Equal(connectionIsLost ? "connection_failed" : "access_denied",
            StorageFailure.CodeOf(await Assert.ThrowsAnyAsync<Exception>(() => Storage().MoveAsync("neu.txt", "alt.txt", overwrite: true))));

        Assert.Equal(["/alt.txt", "/neu.txt"], _server.Entries.Keys.Order());
        Assert.Equal(("alt", "neu"), (_server.ContentOf("/alt.txt"), _server.ContentOf("/neu.txt")));
    }

    [Fact]
    public async Task A_replaced_file_that_cannot_come_back_is_named()
    {
        _server.HasPosixRename = false;
        _server.File("/neu.txt", "neu").File("/alt.txt", "alt");
        _server.Answer = (call, path) => call == "rename" && path != "/alt.txt" ? ScriptedSftpServer.Failure : null;

        var exception = await Assert.ThrowsAsync<StorageException>(() => Storage().MoveAsync("neu.txt", "alt.txt", overwrite: true));

        Assert.Contains(_server.Entries.Keys.Single(path => path.EndsWith(".matfile-old")), exception.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_link_is_moved_itself_and_a_link_as_target_stays(bool hasPosixRename)
    {
        _server.HasPosixRename = hasPosixRename;
        _server.File("/a.txt", "a").File("/b.txt", "b").File("/c.txt", "c").Link("/zeigt-auf-a", "/a.txt").Link("/zeigt-auf-c", "/c.txt");
        var storage = Storage();

        await storage.MoveAsync("zeigt-auf-a", "b.txt", overwrite: true);
        Assert.Equal(("a", "/a.txt"), (_server.ContentOf("/a.txt"), _server.Entries["/b.txt"].LeadsTo));

        await storage.MoveAsync("a.txt", "zeigt-auf-c", overwrite: true);
        Assert.Equal(("a", "/c.txt"), (_server.ContentOf("/c.txt"), _server.Entries["/zeigt-auf-c"].LeadsTo));
        Assert.Equal(["/b.txt", "/c.txt", "/zeigt-auf-c"], _server.Entries.Keys.Order());
    }

    // ---------------------------------------------------------------- Nur Groß- und Kleinschreibung

    [Theory]
    [InlineData("foto.jpg", "Foto.jpg")]
    [InlineData("alben", "Alben")]
    public async Task A_name_can_change_only_its_case_in_one_step(string from, string to)
    {
        await UseAsync(new ScriptedSftpServer(ignoresCase: true));
        _server.File("/foto.jpg", "bild").Folder("/alben").File("/alben/a.jpg");

        var entry = await Storage().RenameAsync(from, to);

        Assert.Equal((to, from == "alben"), (entry.Name, entry.IsDirectory));
        Assert.Contains($"/{to}", _server.Entries.Keys);
        Assert.Equal([$"posix-rename /{from} /{to}"], _server.Changes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Where_that_does_not_work_nothing_changes(bool hasPosixRename, bool resolvesCase)
    {
        // Einmal liegt neben der Datei schon eine mit dem neuen Namen, sonst kann der Server den Schritt nicht.
        await UseAsync(new ScriptedSftpServer(ignoresCase: !hasPosixRename || resolvesCase) { HasPosixRename = hasPosixRename, ResolvesCase = resolvesCase });
        _server.File("/foto.jpg", "bild");

        if (hasPosixRename && !resolvesCase)
        {
            _server.File("/Foto.jpg", "ein anderes");
        }

        var before = _server.Entries.Keys.Order().ToList();

        Assert.Equal("conflict", await CodeOf(() => Storage().RenameAsync("foto.jpg", "Foto.jpg")));
        Assert.Equal(before, _server.Entries.Keys.Order());
        Assert.Equal("bild", _server.ContentOf("/foto.jpg"));
    }

    // ---------------------------------------------------------------- Löschen

    [Fact]
    public async Task Only_an_empty_folder_is_deleted_as_an_empty_folder()
    {
        _server.Folder("/leer").Folder("/voll").File("/voll/.versteckt").Link("/zeigt-auf-voll", "/voll").Folder("/auch-leer").Link("/zeigt-auf-leer", "/auch-leer");
        var storage = Storage();

        Assert.True(await storage.DeleteEmptyDirectoryAsync("leer"));
        Assert.True(await storage.DeleteEmptyDirectoryAsync("zeigt-auf-leer"));
        Assert.False(await storage.DeleteEmptyDirectoryAsync("voll"));
        Assert.False(await storage.DeleteEmptyDirectoryAsync("zeigt-auf-voll"));
        Assert.Equal("not_found", await CodeOf(() => storage.DeleteEmptyDirectoryAsync("leer")));
        Assert.Equal("not_found", await CodeOf(() => storage.DeleteEmptyDirectoryAsync("voll/.versteckt")));
        Assert.Equal(["/auch-leer", "/voll", "/voll/.versteckt", "/zeigt-auf-voll"], _server.Entries.Keys.Order());
    }

    [Fact]
    public async Task An_empty_folder_that_may_not_be_deleted_is_not_called_full()
    {
        _server.Folder("/leer").Answer = (call, _) => call == "rmdir" ? ScriptedSftpServer.Denied : null;

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => Storage().DeleteEmptyDirectoryAsync("leer"));

        Assert.Equal("access_denied", StorageFailure.CodeOf(exception));
    }

    // ---------------------------------------------------------------- Hilfen

    private async Task UseAsync(ScriptedSftpServer server)
    {
        await _server.DisposeAsync();
        _server = server;
    }

    private void CloseChannels()
    {
        _server.CloseChannels();
        Assert.True(SpinWait.SpinUntil(() => !_client!.IsConnected, TimeSpan.FromSeconds(10)));
    }

    private IStorageProvider Storage() => new SftpStorageProvider(
        new StorageRoot { Name = "Server", StorageType = StorageType.Sftp, BasePath = "" },
        new ConnectionSettings { Host = "127.0.0.1", Port = _server.Port, Username = "test" },
        "test",
        _pool);

    private static async Task WriteAsync(IStorageProvider storage, string path, string content, bool overwrite)
    {
        await using var stream = await storage.OpenWriteAsync(path, overwrite);
        await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(content));
    }

    private static async Task<string> CodeOf(Func<Task> call) => (await Assert.ThrowsAsync<StorageException>(call)).Code;
}

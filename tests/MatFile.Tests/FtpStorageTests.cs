using MatFile.Tests.Fixtures;
using MatFile.Web.Data;
using MatFile.Web.Storage;

namespace MatFile.Tests;

/// <summary>FTP gegen einen kleinen Server, der antwortet, was der Test vorschreibt - auch das, was echte Server nur an schlechten Tagen tun.</summary>
public sealed class FtpStorageTests : IAsyncLifetime
{
    /// <summary>Mit Sekunden, die in einer Liste nach Art von <c>ls -l</c> nicht stehen.</summary>
    private static readonly DateTime Modified = DateTime.UtcNow.Date.AddDays(-3).Add(new TimeSpan(9, 15, 42));

    private readonly ScriptedFtpServer _server = new();
    private readonly ConnectionPool<FluentFTP.AsyncFtpClient> _pool = new(client => client.IsConnected, client => client.Dispose());

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _pool.Dispose();
        await _server.DisposeAsync();
    }

    [Theory]
    // Der Server nimmt alles an und lehnt am Ende ab, etwa wegen eines Kontingents.
    [InlineData("452 Insufficient storage space.", false)]
    [InlineData("552 Exceeded storage allocation.", false)]
    // Die Platte ist mittendrin voll: er legt sofort auf. vsftpd sagt dazu nur "local error".
    [InlineData("452 Insufficient storage space.", true)]
    [InlineData("451 Failure writing to local file.", true)]
    public async Task A_store_the_server_refuses_at_the_end_is_an_error(string answer, bool breaksOff)
    {
        (_server.StoreAnswer, _server.StoreLimit, _server.StoreBreaksOff) = (answer, 100_000, breaksOff);
        var storage = Storage();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => WriteAsync(storage, "voll.bin", Bytes(1_000_000)));
        Assert.Equal("space_full", StorageFailure.CodeOf(error));

        // Die Verbindung taugt noch, und die nächste Datei kommt ganz an.
        (_server.StoreAnswer, _server.StoreLimit) = (null, int.MaxValue);
        await WriteAsync(storage, "passt.bin", Bytes(1_000_000));
        Assert.Equal(Bytes(1_000_000), _server.ContentOf("/passt.bin"));
        Assert.Single(_server.Commands, "USER");
    }

    [Fact]
    public async Task A_refused_store_is_an_error_when_the_stream_is_closed_the_old_way()
    {
        (_server.StoreAnswer, _server.StoreLimit) = ("452 Insufficient storage space.", 10);
        var stream = await Storage().OpenWriteAsync("voll.bin", overwrite: false);
        stream.Write(Bytes(1000));

        Assert.Equal("space_full", StorageFailure.CodeOf(Assert.ThrowsAny<Exception>(stream.Dispose)));

        // Ein ZIP schließt seinen Strom zweimal; das zweite Mal wartet auf nichts mehr.
        await stream.DisposeAsync();
    }

    [Fact]
    public async Task A_store_nobody_confirms_does_not_count_as_done()
    {
        _server.StoreAnswer = string.Empty;
        var storage = Storage(confirmLimit: TimeSpan.FromMilliseconds(300));

        var error = await Assert.ThrowsAsync<StorageException>(() => WriteAsync(storage, "still.bin", Bytes(1000)));
        Assert.Equal("connection_failed", error.Code);

        // Die stumme Verbindung geht nicht zurück in den Pool.
        _server.StoreAnswer = null;
        await WriteAsync(storage, "still.bin", Bytes(1000), overwrite: true);
        Assert.Equal(2, _server.Commands.Count(command => command == "USER"));
    }

    [Fact]
    public async Task A_cancelled_store_stays_cancelled_whatever_the_server_says()
    {
        _server.StoreAnswer = "426 Transfer aborted.";
        using var cancellation = new CancellationTokenSource();
        var stream = await Storage().OpenWriteAsync("halb.bin", overwrite: false, cancellation.Token);
        await stream.WriteAsync(Bytes(1000), cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.DisposeAsync());
    }

    [Theory]
    [InlineData("SIZE", "MDTM")]
    // Diese Server nennen Größe oder Stand nur in der Liste.
    [InlineData("MDTM")]
    [InlineData("SIZE")]
    [InlineData]
    [InlineData("SIZE", "MDTM", "MLST type*;size*;modify*;", "MLST")]
    public async Task A_file_looks_the_same_alone_and_in_its_folder(params string[] features)
    {
        _server.Features.Clear();
        _server.Features.UnionWith(features);
        _server.AddFolder("/Berichte");
        _server.AddFile("/Berichte/Januar.txt", Bytes(1234), Modified);
        var storage = Storage();

        var listed = Assert.Single((await storage.ListAsync("Berichte")).Entries);
        Assert.Equal(1234, listed.Size);
        Assert.Equal(listed, await storage.GetAsync("Berichte/Januar.txt"));

        var folder = Assert.Single((await storage.ListAsync("")).Entries);
        Assert.Equal(folder, await storage.GetAsync("Berichte"));
    }

    [Fact]
    public async Task A_name_the_server_does_not_list_still_has_its_size()
    {
        _server.AddFile("/.versteckt", Bytes(77), Modified);
        var storage = Storage();

        Assert.Empty((await storage.ListAsync("")).Entries);
        var hidden = await storage.GetAsync(".versteckt");
        Assert.Equal((77, Modified, true), (hidden!.Size, hidden.ModifiedDate, hidden.IsHidden));

        // Ohne MDTM weiß niemand, wann das war. Das sieht bei jedem Aufruf gleich aus, sonst gälte die Datei jedes Mal als geändert.
        _server.Features.Remove("MDTM");
        Assert.Equal(DateTime.UnixEpoch, (await Storage(pooled: false).GetAsync(".versteckt"))!.ModifiedDate);
    }

    [Fact]
    public async Task A_folder_the_server_refuses_is_not_reported_as_created()
    {
        _server.Answers["MKD"] = "550 Permission denied.";

        var error = await Assert.ThrowsAsync<StorageException>(() => Storage().CreateDirectoryAsync("Neu"));
        Assert.Equal("access_denied", error.Code);
    }

    [Fact]
    public async Task Missing_rights_are_called_missing_rights()
    {
        _server.AddFile("/da.txt", Bytes(10));
        _server.AddFolder("/Ordner");
        _server.AddFile("/Ordner/darin.txt", Bytes(10));
        _server.Answers["STOR"] = "553 Could not create file.";
        _server.Answers["RNFR"] = "550 Permission denied.";
        _server.Answers["DELE"] = "550 Permission denied.";
        _server.Answers["RETR"] = "550 Failed to open file.";
        var storage = Storage();

        Func<Task>[] calls =
        [
            () => WriteAsync(storage, "neu.txt", Bytes(10)),
            () => storage.RenameAsync("da.txt", "dort.txt"),
            () => storage.DeleteAsync("da.txt"),
            () => storage.DeleteAsync("Ordner"),
            () => storage.OpenReadAsync("da.txt", 0)
        ];

        foreach (var call in calls)
        {
            Assert.Equal("access_denied", StorageFailure.CodeOf(await Assert.ThrowsAnyAsync<Exception>(call)));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reading_from_a_position_transfers_only_what_follows(bool knowsRest)
    {
        var content = Bytes(3_000_000);
        _server.AddFile("/Film.mp4", content);

        if (!knowsRest)
        {
            // Dann geht es nur von vorn, aber die Bytes stimmen trotzdem.
            _server.Features.Remove("REST STREAM");
        }

        IStorageProvider storage = Storage();
        await using (var stream = new StorageReadStream((start, token) => storage.OpenReadAsync("Film.mp4", start, token), content.Length))
        {
            stream.Position = 2_900_000;
            var rest = new MemoryStream();
            await stream.CopyToAsync(rest);
            Assert.Equal(content[2_900_000..], rest.ToArray());
        }

        Assert.Equal(knowsRest ? 100_000 : content.Length, _server.Sent);
    }

    [Fact]
    public async Task A_name_that_ends_with_a_space_never_hits_the_file_without_it()
    {
        _server.AddFile("/a.txt", Bytes(1));
        _server.AddFile("/a.txt ", Bytes(2));
        var storage = Storage();

        // FluentFTP kann den Namen nicht aussprechen: er steht in der Liste, und mehr geht damit nicht.
        Assert.Equal(["a.txt", "a.txt "], (await storage.ListAsync("")).Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal));
        await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync("a.txt "));
        await Assert.ThrowsAsync<StorageException>(() => storage.RenameAsync("a.txt ", "b.txt"));

        Assert.Equal(["/a.txt", "/a.txt "], _server.Entries.Keys.Order(StringComparer.Ordinal));
    }

    private FtpStorageProvider Storage(TimeSpan? confirmLimit = null, bool pooled = true) => new(
        new StorageRoot { Name = "ftp", StorageType = StorageType.Ftp, BasePath = string.Empty },
        new ConnectionSettings { Host = "127.0.0.1", Port = _server.Port, Username = "nas", Passive = true },
        "geheim",
        pooled ? _pool : null)
    {
        ConfirmLimit = confirmLimit ?? TimeSpan.FromSeconds(20)
    };

    private static async Task WriteAsync(IStorageProvider storage, string path, byte[] content, bool overwrite = false)
    {
        await using var stream = await storage.OpenWriteAsync(path, overwrite);
        await stream.WriteAsync(content);
    }

    private static byte[] Bytes(int count) => Enumerable.Range(0, count).Select(n => (byte)(n * 7 / 5)).ToArray();
}

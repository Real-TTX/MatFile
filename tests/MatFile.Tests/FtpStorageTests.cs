using System.Diagnostics;
using FluentFTP.Exceptions;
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
    public async Task A_write_the_server_gives_up_on_says_why_at_once()
    {
        (_server.StoreAnswer, _server.StoreLimit, _server.StoreBreaksOff) = ("451 Failure writing to local file.", 100_000, true);
        var storage = Storage();
        var stream = await storage.OpenWriteAsync("voll.bin", overwrite: false);

        // Bis hier ankommt, dass der Server aufgelegt hat, nimmt das Netzwerk noch einiges an.
        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            while (true)
            {
                await stream.WriteAsync(Bytes(1_000_000));
            }
        });

        Assert.Equal("space_full", StorageFailure.CodeOf(error));
        await stream.DisposeAsync();

        (_server.StoreAnswer, _server.StoreLimit) = (null, int.MaxValue);
        await WriteAsync(storage, "passt.bin", Bytes(1000));
        Assert.Single(_server.Commands, "USER");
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

    [Fact]
    public async Task A_name_that_begins_with_a_space_is_not_the_one_without_it()
    {
        _server.AddFile("/b.txt", Bytes(1));
        _server.AddFile("/ b.txt", Bytes(22));
        _server.AddFile("/  c ", Bytes(3));
        var storage = Storage();

        Assert.Equal(
            [("  c ", 3), (" b.txt", 22), ("b.txt", 1)],
            (await storage.ListAsync("")).Entries.Select(entry => (entry.Path, entry.Size)).OrderBy(entry => entry.Path, StringComparer.Ordinal));
        Assert.Equal(1, (await storage.GetAsync("b.txt"))!.Size);
        Assert.Equal(22, (await storage.GetAsync(" b.txt"))!.Size);

        await storage.DeleteAsync(" b.txt");
        Assert.Equal(["/  c ", "/b.txt"], Names());
    }

    [Theory]
    [InlineData("Rabatt 50%.pdf")]
    [InlineData("a..b;c.txt")]
    [InlineData("Bericht..pdf")]
    // Ein Schreibrichtungszeichen, wie es Handys in Namen setzen.
    [InlineData("Foto\u202a1\u202c.jpg")]
    public async Task A_name_that_looks_like_an_attack_is_a_name(string name)
    {
        var storage = Storage();

        await WriteAsync(storage, name, Bytes(10));
        Assert.Equal(Bytes(10), await ReadAsync(storage, name));
        Assert.Equal(10, (await storage.GetAsync(name))!.Size);
        await storage.RenameAsync(name, "neu " + name);
        await storage.DeleteAsync("neu " + name);

        Assert.Empty(_server.Entries);
        Assert.Superset(new HashSet<string> { $"STOR /{name}", $"RETR /{name}", $"RNFR /{name}", $"DELE /neu {name}" }, _server.Lines.ToHashSet());
    }

    [Fact]
    public async Task A_name_with_a_line_break_is_refused_and_not_tried_again_later()
    {
        var error = await Assert.ThrowsAsync<StorageException>(() => WriteAsync(Storage(), "a\r\nDELE b.txt", Bytes(1)));
        Assert.Equal("invalid_name", error.Code);
        Assert.Empty(_server.Lines);

        // Was der Filter von FluentFTP trotzdem noch ablehnt, ist ebenso wenig eine Störung.
        Assert.Equal("invalid_name", StorageFailure.CodeOf(new FtpSanitizeException("newlines", "/a", "SanitizeMultiline")));
    }

    // ---------------------------------------------------------------- Lesen bis zum Ende

    [Theory]
    // Der Server schließt ordentlich nach der Hälfte: einmal verrät es die Länge aus SIZE, einmal nur seine letzte Antwort.
    [InlineData(true, 100_000, "451 Failure reading local file.")]
    [InlineData(true, 100_000, null)]
    [InlineData(false, 100_000, "426 Transfer aborted.")]
    // Alles kam an, aber der Server sagt, dass es nicht alles war - etwa bei einer Datei, die gerade noch wächst.
    [InlineData(true, int.MaxValue, "426 Transfer aborted.")]
    public async Task A_file_the_server_breaks_off_is_no_whole_file(bool knowsSize, int limit, string? answer)
    {
        _server.AddFile("/Bild.tif", Bytes(200_000));
        (_server.SendLimit, _server.SendAnswer) = (limit, answer);

        if (!knowsSize)
        {
            _server.Features.Remove("SIZE");
        }

        var storage = Storage();
        Assert.Equal("connection_failed", (await Assert.ThrowsAsync<StorageException>(() => ReadAsync(storage, "Bild.tif"))).Code);

        // Auch ein ZIP liest so, und ab einer Stelle gilt dasselbe.
        await using (var stream = await storage.OpenReadAsync("Bild.tif", 50_000))
        {
            Assert.Equal("connection_failed", Assert.Throws<StorageException>(() => stream.CopyTo(Stream.Null)).Code);
            Assert.Throws<StorageException>(() => stream.CopyTo(Stream.Null));
        }

        // Die Verbindungen sind verbraucht; auf einer neuen kommt die Datei ganz an.
        (_server.SendLimit, _server.SendAnswer) = (int.MaxValue, null);
        Assert.Equal(Bytes(200_000), await ReadAsync(storage, "Bild.tif"));
        Assert.Equal(3, _server.Commands.Count(command => command == "USER"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_last_word_matters_only_where_nothing_else_tells_the_length(bool knowsSize)
    {
        _server.AddFile("/Film.mp4", Bytes(200_000));
        _server.HangsUpAfterSending = true;

        if (!knowsSize)
        {
            _server.Features.Remove("SIZE");
        }

        var storage = Storage();

        if (knowsSize)
        {
            Assert.Equal(Bytes(200_000), await ReadAsync(storage, "Film.mp4"));
        }
        else
        {
            Assert.Equal("connection_failed", (await Assert.ThrowsAsync<StorageException>(() => ReadAsync(storage, "Film.mp4"))).Code);
        }

        await storage.ListAsync("");
        Assert.Equal(2, _server.Commands.Count(command => command == "USER"));
    }

    [Fact]
    public async Task A_whole_file_leaves_its_connection_to_the_next()
    {
        _server.AddFile("/a.txt", Bytes(100_000));
        _server.AddFile("/leer.txt", []);
        var storage = Storage();

        Assert.Equal(Bytes(100_000), await ReadAsync(storage, "a.txt"));
        Assert.Empty(await ReadAsync(storage, "leer.txt"));

        // Auch wer nach dem Ende noch einmal fragt, bekommt eine Antwort.
        await using (var stream = await storage.OpenReadAsync("a.txt", 0))
        {
            await stream.CopyToAsync(Stream.Null);
            await stream.CopyToAsync(Stream.Null);
        }

        // Ein Download liest nur bis zur angekündigten Länge und fragt danach nicht noch einmal.
        await using (var stream = new StorageReadStream((start, token) => storage.OpenReadAsync("a.txt", start, token), 100_000))
        {
            await stream.CopyToAsync(Stream.Null);
        }

        await storage.ListAsync("");
        Assert.Single(_server.Commands, "USER");
    }

    [Fact]
    public async Task A_reader_that_stops_early_waits_for_nothing()
    {
        _server.AddFile("/Film.mp4", Bytes(100_000));
        _server.SendAnswer = string.Empty;
        var storage = Storage();
        var time = Stopwatch.StartNew();

        await using (var stream = await storage.OpenReadAsync("Film.mp4", 0))
        {
            Assert.Equal(1, await stream.ReadAsync(new byte[1]));
        }

        await storage.ListAsync("");
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(5), $"{time.Elapsed}");
        Assert.Equal(2, _server.Commands.Count(command => command == "USER"));
    }

    // ---------------------------------------------------------------- Löschen

    [Theory]
    // Eine Liste nennt den Link, oder PWD nennt nach dem Betreten sein Ziel - oder beides.
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(false, false, "LIST")]
    [InlineData(true, true)]
    [InlineData(true, true, "MLSD")]
    [InlineData(true, false, "LIST", "MLSD")]
    public async Task Deleting_a_link_leaves_alone_what_it_points_to(bool knowsMlsd, bool namesFoldersAsEntered, params string[] listsThatFollowLinks)
    {
        if (knowsMlsd)
        {
            _server.Features.Add("MLST");
        }

        (_server.NamesFoldersAsEntered, _server.ListsThatFollowLinks) = (namesFoldersAsEntered, listsThatFollowLinks);
        _server.AddFolder("/public_html");
        _server.AddFile("/public_html/index.html", Bytes(10));
        _server.AddLink("/www", "/public_html");
        _server.AddFolder("/Alt");
        _server.AddLink("/Alt/live", "/public_html");
        var storage = Storage();

        // Ohne das Recht dazu bleibt der Link stehen - und erst recht, was hinter ihm liegt.
        _server.Script = line => line is "DELE /www" or "DELE /Alt/live" ? "550 Permission denied." : null;

        foreach (var path in new[] { "www", "Alt" })
        {
            Assert.Equal("access_denied", StorageFailure.CodeOf(await Assert.ThrowsAnyAsync<Exception>(() => storage.DeleteAsync(path))));
        }

        Assert.Equal(["/Alt", "/Alt/live", "/public_html", "/public_html/index.html", "/www"], Names());

        _server.Script = _ => null;
        await storage.DeleteAsync("www");
        await storage.DeleteAsync("Alt");

        Assert.Equal(["/public_html", "/public_html/index.html"], Names());
        Assert.DoesNotContain(_server.Lines, line => line.StartsWith("DELE /www/") || line.StartsWith("DELE /Alt/live/"));
    }

    [Fact]
    public async Task A_folder_link_on_Windows_is_removed_without_what_it_points_to()
    {
        // Eine Junction steht dort als Ordner in der Liste, und PWD nennt den Pfad, mit dem sie betreten wurde.
        _server.RemovesFolderLinksLikeFolders = _server.NamesFoldersAsEntered = true;
        _server.ListsThatFollowLinks = ["LIST"];
        _server.AddFolder("/public");
        _server.AddFile("/public/index.html", Bytes(10));
        _server.AddLink("/www", "/public");
        _server.AddFolder("/Alt");
        _server.AddFile("/Alt/a.txt", Bytes(1));
        _server.AddLink("/Alt/live", "/public");
        var storage = Storage();

        await storage.DeleteAsync("www");
        await storage.DeleteAsync("Alt");

        Assert.Equal(["/public", "/public/index.html"], Names());
        Assert.DoesNotContain(_server.Lines, line => line.Contains("/www/") || line.Contains("/live/"));
    }

    [Fact]
    public async Task A_group_with_a_space_in_its_name_hides_neither_folders_nor_links()
    {
        _server.Features.Add("MLST");
        (_server.Group, _server.NamesFoldersAsEntered, _server.ListsThatFollowLinks) = ("domain users", true, ["MLSD"]);
        _server.AddFolder("/Alle Fotos");
        _server.AddFile("/Alle Fotos/Meer.jpg", Bytes(1));
        _server.AddFolder("/Alt");
        _server.AddFolder("/Alt/Fotos");
        _server.AddFile("/Alt/Fotos/Berg.jpg", Bytes(1));
        _server.AddLink("/Alt/Alle Fotos", "/Alle Fotos");
        var storage = Storage();

        // MLSD nennt den Link einen Ordner, und löschen lässt er sich nicht: dann bleibt sein Ziel, wie es ist.
        _server.Script = line => line == "DELE /Alt/Alle Fotos" ? "550 Permission denied." : null;
        Assert.Equal("access_denied", StorageFailure.CodeOf(await Assert.ThrowsAnyAsync<Exception>(() => storage.DeleteAsync("Alt/Alle Fotos"))));
        Assert.NotNull(_server.ContentOf("/Alle Fotos/Meer.jpg"));

        // Der Ordner, dessen Name am Ende des Links steht, ist trotzdem einer.
        await storage.DeleteAsync("Alt/Fotos");
        Assert.Equal(["/Alle Fotos", "/Alle Fotos/Meer.jpg", "/Alt", "/Alt/Alle Fotos"], Names());

        _server.Script = _ => null;
        await storage.DeleteAsync("Alt");
        Assert.Equal(["/Alle Fotos", "/Alle Fotos/Meer.jpg"], Names());
    }

    [Fact]
    public async Task A_link_to_nowhere_is_deleted_even_if_only_one_list_shows_it()
    {
        _server.Features.Add("MLST");
        _server.ListsThatFollowLinks = ["MLSD"];
        _server.AddFolder("/Alt");
        _server.AddLink("/Alt/tot", "/gibt es nicht");

        await Storage().DeleteAsync("Alt");
        Assert.Empty(_server.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, "SIZE", "MDTM", "MLST type*;size*;modify*;", "MLST")]
    public async Task A_folder_is_deleted_with_everything_in_it(bool leavesQuotesAlone, params string[] features)
    {
        _server.LeavesQuotesAlone = leavesQuotesAlone;
        _server.Features.Clear();
        _server.Features.UnionWith(features);
        string[] folders = ["/Alt", "/Alt/Fotos [2024]", "/Alt/Fotos [2024]/ mit Rand ", "/Alt/sagt \"ja\"", "/Alt/Monitor 24\" neu", "/Alt/.git"];
        string[] files =
        [
            "/Alt/a.txt", "/Alt/a.txt ", "/Alt/50%;|.pdf", "/Alt/.htaccess", "/Alt/Fotos [2024]/ mit Rand /b..c", "/Alt/sagt \"ja\"/nein", "/Alt/Monitor 24\" neu/Rechnung.pdf",
            "/Alt/.git/HEAD"
        ];
        Array.ForEach(folders, _server.AddFolder);
        Array.ForEach(files, path => _server.AddFile(path, Bytes(1)));
        _server.AddFile("/Alt und neu.txt", Bytes(1));
        var storage = Storage();

        await storage.DeleteAsync("Alt");
        Assert.Equal(["/Alt und neu.txt"], Names());

        // Die Verbindung steht in keinem Ordner, den es nicht mehr gibt.
        Assert.Single((await storage.ListAsync("")).Entries);
        Assert.Single(_server.Commands, "USER");
    }

    [Fact]
    public async Task A_folder_is_deleted_on_a_server_without_options_for_its_lists()
    {
        _server.AddFolder("/Alt");
        _server.AddFile("/Alt/a.txt", Bytes(1));
        _server.Script = line => line == "LIST -a" ? "550 No such file: -a" : null;

        await Storage().DeleteAsync("Alt");
        Assert.Empty(_server.Entries);
    }

    [Fact]
    public async Task What_is_not_there_cannot_be_deleted()
    {
        var storage = Storage();

        foreach (var path in new[] { "nichts.txt", "kein Ordner/nichts.txt" })
        {
            Assert.Equal("not_found", (await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync(path))).Code);
            Assert.Equal("not_found", (await Assert.ThrowsAsync<StorageException>(() => storage.DeleteEmptyDirectoryAsync(path))).Code);
        }

        Assert.Equal("invalid_path", (await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync("/"))).Code);
        Assert.Equal("invalid_path", (await Assert.ThrowsAsync<StorageException>(() => storage.DeleteEmptyDirectoryAsync(""))).Code);
    }

    [Fact]
    public async Task Only_an_empty_folder_is_deleted_as_an_empty_one()
    {
        _server.AddFolder("/leer");
        _server.AddFolder("/fast leer");
        _server.AddFile("/fast leer/.htaccess", Bytes(1));
        _server.AddFolder("/fest");
        var storage = Storage();

        Assert.True(await storage.DeleteEmptyDirectoryAsync("leer"));

        // ListAsync verschweigt Namen mit Punkt; stehen bleibt der Ordner trotzdem.
        Assert.Empty((await storage.ListAsync("fast leer")).Entries);
        Assert.False(await storage.DeleteEmptyDirectoryAsync("fast leer"));

        _server.Answers["RMD"] = "550 Permission denied.";
        Assert.Equal("access_denied", StorageFailure.CodeOf(await Assert.ThrowsAnyAsync<Exception>(() => storage.DeleteEmptyDirectoryAsync("fest"))));
        Assert.Equal(["/fast leer", "/fast leer/.htaccess", "/fest"], Names());
    }

    // ---------------------------------------------------------------- Verschieben auf einen vergebenen Namen

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_is_never_removed_to_make_room(bool overwrite)
    {
        _server.AddFolder("/neu");
        _server.AddFolder("/neu/Projekt");
        _server.AddFile("/neu/Datei", Bytes(1));
        _server.AddFolder("/Projekt");
        _server.AddFile("/Projekt/wichtig.txt", Bytes(1));
        _server.AddLink("/Link", "/Projekt");
        _server.AddFile("/Datei", Bytes(1));
        var before = Names();
        var storage = Storage();

        // Auf einen Ordner, auf einen Link zu einem Ordner - und ein Ordner auf eine Datei.
        foreach (var (from, to) in new[] { ("neu/Projekt", "Projekt"), ("neu/Datei", "Projekt"), ("neu/Projekt", "Link"), ("neu/Projekt", "Datei") })
        {
            Assert.Equal("conflict", (await Assert.ThrowsAsync<StorageException>(() => storage.MoveAsync(from, to, overwrite))).Code);
        }

        Assert.Equal(before, Names());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_replaces_a_file(bool refusesTakenNames)
    {
        _server.RefusesTakenNames = refusesTakenNames;
        _server.AddFile("/neu.txt", Bytes(20));
        _server.AddFile("/alt.txt", Bytes(10));
        var storage = Storage();

        await Assert.ThrowsAsync<StorageException>(() => storage.MoveAsync("neu.txt", "alt.txt", overwrite: false));
        Assert.Equal(Bytes(10), _server.ContentOf("/alt.txt"));

        await storage.MoveAsync("neu.txt", "alt.txt", overwrite: true);
        Assert.Equal(["/alt.txt"], Names());
        Assert.Equal(Bytes(20), _server.ContentOf("/alt.txt"));

        // Die alte Datei wird nie gelöscht, bevor die neue an ihrem Platz ist.
        Assert.DoesNotContain("DELE /alt.txt", _server.Lines);
    }

    [Fact]
    public async Task A_file_that_cannot_be_replaced_is_still_there()
    {
        _server.AddFile("/neu.txt", Bytes(20));
        _server.AddFile("/alt.txt", Bytes(10));
        var refusals = 2;
        _server.Script = line => line == "RNTO /alt.txt" && refusals-- > 0 ? "553 Not allowed." : null;

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Storage().MoveAsync("neu.txt", "alt.txt", overwrite: true));
        Assert.Equal("access_denied", StorageFailure.CodeOf(error));
        Assert.Equal((10, 20), (_server.ContentOf("/alt.txt")!.Length, _server.ContentOf("/neu.txt")!.Length));
        Assert.Equal(["/alt.txt", "/neu.txt"], Names());
    }

    [Fact]
    public async Task A_file_that_was_replaced_although_the_server_says_no_stays_replaced()
    {
        _server.AddFile("/neu.txt", Bytes(20));
        _server.AddFile("/alt.txt", Bytes(10));
        var tries = 0;
        _server.Script = line =>
        {
            if (line != "RNTO /alt.txt")
            {
                return null;
            }

            if (++tries == 2 && _server.Entries.TryRemove("/neu.txt", out var file))
            {
                _server.Entries["/alt.txt"] = file;
            }

            return "451 Local error.";
        };

        await Storage().MoveAsync("neu.txt", "alt.txt", overwrite: true);
        Assert.Equal(["/alt.txt"], Names());
        Assert.Equal(20, _server.ContentOf("/alt.txt")!.Length);
    }

    private IEnumerable<string> Names() => _server.Entries.Keys.Order(StringComparer.Ordinal).ToList();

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

    private static async Task<byte[]> ReadAsync(IStorageProvider storage, string path)
    {
        await using var stream = await storage.OpenReadAsync(path);
        var content = new MemoryStream();
        await stream.CopyToAsync(content);
        return content.ToArray();
    }

    private static byte[] Bytes(int count) => Enumerable.Range(0, count).Select(n => (byte)(n * 7 / 5)).ToArray();
}

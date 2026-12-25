using System.Text;
using FluentFTP.Exceptions;
using MatFile.Tests.Fixtures;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatFile.Tests;

/// <summary>Eine vorhandene Datei bekommt einen neuen Inhalt, an Speicherorten, die dabei nicht alles mitmachen.</summary>
public sealed class FileWriterTests
{
    private const int Shared = 0b110_110_000;

    private readonly StorageRoot _root = new() { Id = 7 };
    private readonly UploadLocks _locks = new();

    [Fact]
    public void A_refusal_is_not_a_failure()
    {
        foreach (var refusal in new Exception[]
                 {
                     StorageException.AccessDenied(), StorageException.ReadOnly(), new UnauthorizedAccessException(),
                     new StorageException("remote_error", "405 Method Not Allowed"), new StorageException("remote_error", "501 Not Implemented"),
                     Ftp("550"), Ftp("502"), Ftp("553")
                 })
        {
            Assert.True(FileWriter.IsRefusal(refusal), refusal.Message);
            Assert.True(FileWriter.RefusesMove(refusal), refusal.Message);
        }

        foreach (var failure in new Exception[]
                 {
                     new StorageException("remote_error", "503 Service Unavailable"), new StorageException("remote_error", "504 Gateway Timeout"),
                     new StorageException("connection_failed", "weg"), StorageException.Locked("a.txt"),
                     new TimeoutException(), new HttpRequestException(), new IOException(), Ftp("421"), Ftp("450"), Ftp("552")
                 })
        {
            Assert.False(FileWriter.IsRefusal(failure), failure.Message);
            Assert.False(FileWriter.RefusesMove(failure), failure.Message);
        }

        // Diese beiden sagen nur beim Umbenennen etwas.
        foreach (var answer in new[] { "400 Bad Request", "502 Bad Gateway" })
        {
            var exception = new StorageException("remote_error", answer);
            Assert.Equal((false, true), (FileWriter.IsRefusal(exception), FileWriter.RefusesMove(exception)));
        }
    }

    // ---------------------------------------------------------------- Rechte an der Datei

    [Fact]
    public async Task With_the_same_owner_the_new_file_takes_the_place_of_the_old_one()
    {
        var storage = With("plan.txt", new(Shared, "matfile", "matfile"));

        await ReplaceAsync(storage, "plan.txt");
        Assert.Equal(1, storage.Count(nameof(IStorageProvider.MoveAsync)));
        Assert.Equal(new(Shared, "matfile", "matfile"), storage.Rights["plan.txt"]);
        AssertOnly(storage, "plan.txt", "neu");
    }

    [Theory]
    [InlineData("anna", "matfile")]
    [InlineData("matfile", "team")]
    [InlineData(null, null)]
    public async Task A_file_that_would_change_hands_is_written_into(string? owner, string? group)
    {
        var storage = With("plan.txt", new(Shared, owner, group));

        await ReplaceAsync(storage, "plan.txt");
        Assert.Equal(0, storage.Count(nameof(IStorageProvider.MoveAsync)));
        Assert.Equal(new(Shared, owner, group), storage.Rights["plan.txt"]);
        AssertOnly(storage, "plan.txt", "neu");
    }

    [Fact]
    public async Task A_share_that_says_nothing_about_rights_keeps_its_file()
    {
        var storage = new MemoryStorage(StorageType.Smb) { Files = { ["gehalt.xlsx"] = "alt" } };

        await ReplaceAsync(storage, "gehalt.xlsx");
        Assert.Equal(0, storage.Count(nameof(IStorageProvider.MoveAsync)));
        AssertOnly(storage, "gehalt.xlsx", "neu");

        // Auch dort kostet eine volle Platte nicht den alten Inhalt.
        storage.Fail = (method, _) => method == "Close" ? StorageException.SpaceFull() : null;
        Assert.Equal("space_full", (await Assert.ThrowsAsync<StorageException>(() => ReplaceAsync(storage, "gehalt.xlsx", "zu groß"))).Code);
        AssertOnly(storage, "gehalt.xlsx", "neu");
    }

    [Fact]
    public async Task A_write_protected_file_stays_as_it_is()
    {
        var storage = With("plan.txt", new(0b100_100_100, "matfile", "matfile"));
        storage.Fail = (method, path) => method == nameof(IStorageProvider.OpenWriteAsync) && path == "plan.txt" ? StorageException.AccessDenied() : null;

        Assert.Equal("access_denied", (await Assert.ThrowsAsync<StorageException>(() => ReplaceAsync(storage, "plan.txt"))).Code);
        AssertOnly(storage, "plan.txt", "alt");
    }

    // ---------------------------------------------------------------- Was der Server verweigert

    [Fact]
    public async Task A_refusal_after_the_content_leaves_the_old_file_alone()
    {
        // So meldet der FTP-Server von IIS ein erschöpftes Kontingent: mit dem Code, der sonst ein fehlendes Recht nennt.
        var storage = With("notiz.txt", MemoryStorage.Fresh, StorageType.Ftp);
        storage.Fail = (method, _) => method == "Close" ? Ftp("550") : null;

        await Assert.ThrowsAsync<FtpCommandException>(() => ReplaceAsync(storage, "notiz.txt"));
        Assert.DoesNotContain((nameof(IStorageProvider.OpenWriteAsync), "notiz.txt"), storage.Calls);
        AssertOnly(storage, "notiz.txt", "alt");

        // Vor dem Inhalt heißt er wirklich: hier darf nichts Neues entstehen.
        storage.Fail = (method, path) => method == nameof(IStorageProvider.OpenWriteAsync) && path != "notiz.txt" ? Ftp("550") : null;
        await ReplaceAsync(storage, "notiz.txt");
        AssertOnly(storage, "notiz.txt", "neu");
    }

    [Theory]
    [InlineData("access_denied", true)]
    [InlineData("connection_failed", false)]
    public async Task Only_who_may_not_delete_either_is_never_asked_to_rename_again(string deleting, bool forGood)
    {
        var storage = With("notiz.txt", MemoryStorage.Fresh);
        storage.Fail = (method, _) => method switch
        {
            nameof(IStorageProvider.MoveAsync) => StorageException.AccessDenied(),
            nameof(IStorageProvider.DeleteAsync) => new StorageException(deleting, "x"),
            _ => null
        };

        await ReplaceAsync(storage, "notiz.txt");
        Assert.Equal("neu", storage.Files["notiz.txt"]);
        Assert.True(_locks.RefusesRename(_root));
        _locks.Clock = new Tomorrow();
        Assert.Equal(forGood, _locks.RefusesRename(_root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_link_to_another_disk_is_written_through(bool namesLinks)
    {
        var storage = new MemoryStorageWithRights(StorageType.Sftp)
        {
            NamesLinks = namesLinks,
            Files = { ["ssd/config.yml"] = "alt", ["notiz.txt"] = "alt" },
            Links = { ["config.yml"] = "ssd/config.yml" },
            Fail = (method, _) => method == nameof(IStorageProvider.MoveAsync) ? new Renci.SshNet.Common.SshException("Failure") : null
        };

        await ReplaceAsync(storage, "config.yml");
        Assert.Equal("neu", storage.Files["ssd/config.yml"]);
        Assert.Equal("ssd/config.yml", storage.Links["config.yml"]);

        // Das liegt an dieser einen Datei, nicht am Speicherort. Und bei einer gewöhnlichen ist es eine Störung.
        Assert.False(_locks.RefusesRename(_root));
        await Assert.ThrowsAsync<Renci.SshNet.Common.SshException>(() => ReplaceAsync(storage, "notiz.txt"));
        Assert.Equal("alt", storage.Files["notiz.txt"]);
        Assert.Equal(2, storage.Files.Count);
    }

    // ---------------------------------------------------------------- Hilfen

    private Task ReplaceAsync(MemoryStorage storage, string path, string text = "neu")
        => new FileWriter(_locks, NullLogger<FileWriter>.Instance).ReplaceAsync(storage, _root, path, new MemoryStream(Encoding.UTF8.GetBytes(text)));

    private static MemoryStorageWithRights With(string path, StoragePermissions rights, StorageType type = StorageType.Sftp)
        => new(type) { Files = { [path] = "alt" }, Rights = { [path] = rights } };

    private static void AssertOnly(MemoryStorage storage, string path, string text)
        => Assert.Equal([KeyValuePair.Create(path, text)], storage.Files);

    private static FtpCommandException Ftp(string code) => new(code, code);

    private sealed class Tomorrow : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddDays(1);
    }
}

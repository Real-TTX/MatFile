using System.Diagnostics;
using MatFile.Web.Data;
using MatFile.Web.Storage;

namespace MatFile.Tests;

/// <summary>Ein Speicherort über MatFiles eigenem Ordner, und Links darin (unter Windows eine Junction: die darf jeder anlegen).</summary>
public sealed class LocalStorageTests : IDisposable
{
    private readonly string _base = Directory.CreateTempSubdirectory("matfile-local-").FullName;
    private readonly IStorageProvider _storage;
    private readonly List<string> _links = [];

    public LocalStorageTests()
    {
        Directory.CreateDirectory(In("data"));
        File.WriteAllText(In("data", "matfile.db"), "geheim");
        Directory.CreateDirectory(In("fotos"));
        File.WriteAllText(In("fotos", "a.jpg"), "bild");
        _storage = new LocalStorageProvider(new StorageRoot { Name = "Alles", StorageType = StorageType.Local, BasePath = _base }, In("data"));
    }

    public void Dispose()
    {
        // Erst die Links: unter Windows stolpert das Löschen über einen, dessen Ziel schon weg ist.
        _links.ForEach(Directory.Delete);
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task The_own_data_stays_hidden_behind_a_link()
    {
        Link("umweg", In("data"));
        Link("bilder", In("fotos"));
        Directory.CreateDirectory(In("tiefer"));
        Link(Path.Combine("tiefer", "nochmal"), In("umweg"));

        Assert.Equal(["bilder", "fotos", "tiefer"], (await _storage.ListAsync("")).Entries.Select(e => e.Name).Order());
        Assert.Empty((await _storage.ListAsync("tiefer")).Entries);
        Assert.Equal(["a.jpg"], (await _storage.ListAsync("bilder")).Entries.Select(e => e.Name));

        foreach (var path in new[] { "data", "data/matfile.db", "umweg/matfile.db", "tiefer/nochmal/matfile.db" })
        {
            Assert.Equal("not_found", (await Assert.ThrowsAsync<StorageException>(() => _storage.OpenReadAsync(path))).Code);
            Assert.Equal("not_found", (await Assert.ThrowsAsync<StorageException>(() => _storage.DeleteAsync(path))).Code);
        }

        Assert.True(File.Exists(In("data", "matfile.db")));
    }

    [Fact]
    public async Task The_own_folder_may_itself_be_reached_through_a_link()
    {
        Link("daten", In("data"));
        IStorageProvider storage = new LocalStorageProvider(new StorageRoot { Name = "Alles", StorageType = StorageType.Local, BasePath = _base }, In("daten"));

        Assert.Equal(["fotos"], (await storage.ListAsync("")).Entries.Select(e => e.Name));
        Assert.Equal("not_found", (await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("data/matfile.db"))).Code);
    }

    [Fact]
    public async Task A_link_to_a_file_has_the_size_of_the_file()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Ein Link auf eine Datei braucht unter Windows besondere Rechte.
        }

        File.WriteAllText(In("lang.txt"), new string('x', 5000));
        File.SetLastWriteTimeUtc(In("lang.txt"), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        File.CreateSymbolicLink(In("zeiger.txt"), In("lang.txt"));

        var entry = await _storage.GetAsync("zeiger.txt");
        Assert.Equal((5000, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), true), (entry!.Size, entry.ModifiedDate, entry.IsSymlink));
        Assert.Equal(5000, (await _storage.ListAsync("")).Entries.Single(e => e.Name == "zeiger.txt").Size);
    }

    [Fact]
    public async Task What_the_system_knows_about_processes_is_no_folder()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        IStorageProvider storage = new LocalStorageProvider(new StorageRoot { Name = "Alles", StorageType = StorageType.Local, BasePath = "/" });

        Assert.DoesNotContain((await storage.ListAsync("")).Entries, e => e.Name == "proc");
        Assert.Equal("not_found", (await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync("proc/self/environ"))).Code);
    }

    [Fact]
    public async Task A_name_that_ends_with_a_space_is_another_name()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Windows schneidet das Leerzeichen ab.
        }

        File.WriteAllText(In("a.txt"), "eins");
        File.WriteAllText(In("a.txt "), "zwei");

        await _storage.DeleteAsync((await _storage.ListAsync("")).Entries.Single(e => e.Name == "a.txt ").Path);

        Assert.True(File.Exists(In("a.txt")));
        Assert.False(File.Exists(In("a.txt ")));
    }

    private string In(params string[] parts) => Path.Combine([_base, .. parts]);

    private void Link(string name, string target)
    {
        _links.Insert(0, In(name));

        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(In(name), target);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{In(name)}\" \"{target}\"") { RedirectStandardOutput = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}

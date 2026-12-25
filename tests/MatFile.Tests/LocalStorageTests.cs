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

    [Fact]
    public async Task A_link_with_a_detour_does_not_open_the_own_data()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Unter Windows braucht ein Link mit relativem Text besondere Rechte.
        }

        Directory.CreateDirectory(In("data", "keys"));
        Directory.CreateDirectory(In("teil"));
        File.CreateSymbolicLink(In("teil", "b"), In("data", "keys"));
        File.CreateSymbolicLink(In("teil", "evil"), "b/..");

        // Für den Speicherort "alles" liegt das Ziel innen, für "teil" außen.
        foreach (var (storage, folder) in new[] { (_storage, "teil"), (Location(In("teil"), In("data")), "") })
        {
            Assert.Empty((await storage.ListAsync(folder)).Entries);
            await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync(PathGuard.Combine(folder, "evil/matfile.db")));
            await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync(PathGuard.Combine(folder, "evil/matfile.db")));
        }

        Assert.True(File.Exists(In("data", "matfile.db")));
    }

    [Fact]
    public async Task A_location_that_is_itself_a_link_shows_links_to_its_real_place()
    {
        Directory.CreateDirectory(In("echt", "ordner"));
        File.WriteAllText(In("echt", "ordner", "a.txt"), "a");
        Link("ort", In("echt"));
        Link(Path.Combine("echt", "zeiger"), In("echt", "ordner"));
        Link(Path.Combine("echt", "hinaus"), In("fotos"));
        var storage = Location(In("ort"));

        Assert.Equal(["ordner", "zeiger"], (await storage.ListAsync("")).Entries.Select(e => e.Name));
        Assert.Equal(["a.txt"], (await storage.ListAsync("zeiger")).Entries.Select(e => e.Name));
        Assert.Equal("invalid_path", await CodeOf(() => storage.ListAsync("hinaus")));
    }

    [Fact]
    public async Task A_location_whose_folder_is_missing_is_unavailable_and_never_created()
    {
        var storage = Location(In("nicht", "da"));

        foreach (var call in new Func<Task>[]
                 {
                     () => storage.ListAsync(""),
                     () => storage.GetAsync("a.txt"),
                     () => storage.OpenReadAsync("a.txt"),
                     () => storage.OpenWriteAsync("a.txt", overwrite: false),
                     () => storage.OpenWriteAsync("ordner/a.txt", overwrite: true),
                     () => storage.CreateDirectoryAsync("ordner"),
                     () => storage.RenameAsync("a.txt", "b.txt"),
                     () => storage.MoveAsync("a.txt", "ordner/a.txt", overwrite: false),
                     () => storage.DeleteAsync("a.txt"),
                     () => storage.DeleteEmptyDirectoryAsync("ordner")
                 })
        {
            Assert.Equal("root_unavailable", await CodeOf(call));
        }

        Assert.False(Directory.Exists(In("nicht")));
    }

    [Fact]
    public async Task A_folder_with_the_own_data_in_it_stays_where_it_is()
    {
        Directory.CreateDirectory(In("apps", "matfile"));
        File.WriteAllText(In("apps", "matfile", "matfile.db"), "geheim");
        Link("zeiger", In("apps"));
        var storage = Location(_base, In("apps", "matfile"));

        // Sie sieht leer aus, ist es aber nicht.
        Assert.Empty((await storage.ListAsync("apps")).Entries);
        Assert.Equal("access_denied", await CodeOf(() => storage.DeleteAsync("apps")));
        Assert.Equal("access_denied", await CodeOf(() => storage.RenameAsync("apps", "anders")));
        Assert.Equal("access_denied", await CodeOf(() => storage.MoveAsync("apps", "fotos/apps", overwrite: false)));
        Assert.False(await storage.DeleteEmptyDirectoryAsync("apps"));

        // Ein Link dorthin darf weg: mit ihm verschwindet nur er selbst.
        await storage.DeleteAsync("zeiger");
        _links.Remove(In("zeiger"));
        Assert.False(Directory.Exists(In("zeiger")));
        Assert.True(File.Exists(In("apps", "matfile", "matfile.db")));
    }

    [Fact]
    public async Task A_link_is_deleted_itself()
    {
        Link("bilder", In("fotos"));
        await _storage.DeleteAsync("bilder");
        _links.Clear();

        // In einem Ordner löscht .NET eine Junction nur mit Rechten, die ein gewöhnliches Windows-Konto nicht hat.
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(In("sammlung"));
            Directory.CreateSymbolicLink(In("sammlung", "bilder"), In("fotos"));
            await _storage.DeleteAsync("sammlung");
        }

        Assert.Equal(["data", "fotos"], Directory.GetFileSystemEntries(_base).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(In("fotos", "a.jpg")));
    }

    [Fact]
    public async Task Only_an_empty_folder_is_deleted_as_an_empty_folder()
    {
        Directory.CreateDirectory(In("leer"));

        Assert.False(await _storage.DeleteEmptyDirectoryAsync("fotos"));
        Assert.True(await _storage.DeleteEmptyDirectoryAsync("leer"));
        Assert.Equal((true, false), (File.Exists(In("fotos", "a.jpg")), Directory.Exists(In("leer"))));
        Assert.Equal("not_found", await CodeOf(() => _storage.DeleteEmptyDirectoryAsync("fotos/a.jpg")));
    }

    [Fact]
    public async Task Without_overwriting_what_is_there_stays()
    {
        Directory.CreateDirectory(In("ordner"));
        File.WriteAllText(In("neu.txt"), "neu");

        foreach (var target in new[] { "fotos/a.jpg", "ordner" })
        {
            Assert.Equal("conflict", await CodeOf(() => _storage.OpenWriteAsync(target, overwrite: false)));
            Assert.Equal("conflict", await CodeOf(() => _storage.MoveAsync("neu.txt", target, overwrite: false)));
        }

        Assert.Equal(("bild", "neu"), (File.ReadAllText(In("fotos", "a.jpg")), File.ReadAllText(In("neu.txt"))));
    }

    [Fact]
    public async Task A_move_replaces_a_file_but_never_a_folder()
    {
        Directory.CreateDirectory(In("ordner"));
        File.WriteAllText(In("ordner", "darin.txt"), "darin");
        File.WriteAllText(In("neu.txt"), "neu");

        Assert.Equal("conflict", await CodeOf(() => _storage.MoveAsync("neu.txt", "ordner", overwrite: true)));
        Assert.Equal("conflict", await CodeOf(() => _storage.MoveAsync("ordner", "neu.txt", overwrite: true)));
        Assert.Equal("darin", File.ReadAllText(In("ordner", "darin.txt")));

        await _storage.MoveAsync("neu.txt", "fotos/a.jpg", overwrite: true);

        Assert.Equal("neu", File.ReadAllText(In("fotos", "a.jpg")));
        Assert.Equal(["a.jpg"], Directory.GetFileSystemEntries(In("fotos")).Select(Path.GetFileName));
        Assert.False(File.Exists(In("neu.txt")));
    }

    [Fact]
    public async Task A_file_moved_onto_itself_through_a_link_is_still_there()
    {
        Link("bilder", In("fotos"));

        await _storage.MoveAsync("fotos/a.jpg", "bilder/a.jpg", overwrite: true);

        Assert.Equal("bild", File.ReadAllText(In("fotos", "a.jpg")));
    }

    [Fact]
    public async Task A_replaced_file_keeps_its_rights_its_group_and_the_link_to_it()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Rechte und Links auf Dateien, wie Linux sie kennt.
        }

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(In("fotos", "a.jpg"), mode);
        File.CreateSymbolicLink(In("zeiger.jpg"), "fotos/a.jpg");

        // Eine zweite Gruppe hat nicht jedes Konto; root darf jede vergeben.
        var group = Run("id", "-G").Split(' ').Last();
        Run("chgrp", group, In("fotos", "a.jpg"));

        File.WriteAllText(In("neu.txt"), "neu");
        await _storage.MoveAsync("neu.txt", "zeiger.jpg", overwrite: true);

        Assert.Equal("fotos/a.jpg", new FileInfo(In("zeiger.jpg")).LinkTarget);
        Assert.Equal(("neu", mode), (File.ReadAllText(In("fotos", "a.jpg")), File.GetUnixFileMode(In("fotos", "a.jpg"))));
        Assert.Equal(group, Run("stat", "-c", "%g", In("fotos", "a.jpg")));

        // Der Link auf die Datei, die er ersetzen soll, zeigte danach auf sich selbst.
        await _storage.MoveAsync("zeiger.jpg", "fotos/a.jpg", overwrite: true);
        Assert.Equal("neu", File.ReadAllText(In("fotos", "a.jpg")));
    }

    [Fact]
    public async Task A_pipe_is_refused_instead_of_waited_for()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Run("mkfifo", In("pipe"));

        // Ohne Gegenstelle kehrte das Öffnen nie zurück - deshalb in einem eigenen Faden.
        foreach (var open in new Func<Task>[] { () => _storage.OpenReadAsync("pipe"), () => _storage.OpenWriteAsync("pipe", overwrite: true) })
        {
            Assert.Equal("access_denied", await Task.Run(() => CodeOf(open)).WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task A_name_can_change_only_its_case()
    {
        Assert.Equal("Fotos", (await _storage.RenameAsync("fotos", "Fotos")).Name);
        Assert.Equal("A.jpg", (await _storage.RenameAsync("Fotos/a.jpg", "A.jpg")).Name);
        Assert.Equal(["Fotos"], Directory.GetDirectories(_base, "fotos", CaseBlind).Select(Path.GetFileName));
        Assert.Equal(["A.jpg"], Directory.GetFiles(In("Fotos")).Select(Path.GetFileName));

        if (OperatingSystem.IsLinux())
        {
            // Hier sind das zwei Dateien.
            File.WriteAllText(In("Fotos", "a.jpg"), "andere");
            Assert.Equal("conflict", await CodeOf(() => _storage.RenameAsync("Fotos/a.jpg", "A.jpg")));
            Assert.Equal("bild", File.ReadAllText(In("Fotos", "A.jpg")));
        }
    }

    private static readonly EnumerationOptions CaseBlind = new() { MatchCasing = MatchCasing.CaseInsensitive };

    private static IStorageProvider Location(string basePath, string? protectedPath = null)
        => new LocalStorageProvider(new StorageRoot { Name = "Ort", StorageType = StorageType.Local, BasePath = basePath }, protectedPath);

    private static async Task<string> CodeOf(Func<Task> call) => (await Assert.ThrowsAsync<StorageException>(call)).Code;

    private static string Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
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

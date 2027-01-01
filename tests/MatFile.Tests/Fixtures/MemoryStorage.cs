using System.Text;
using MatFile.Web.Data;
using MatFile.Web.Storage;

namespace MatFile.Tests.Fixtures;

/// <summary>
/// Ein Speicherort im Speicher, der sich verhält wie ein SFTP-Server: zu einem Pfad beschreibt er, worauf ein Link zeigt, und nur in der Liste steht
/// der Link selbst. Eine Datei, die zum Schreiben geöffnet wird, ist sofort leer.
/// </summary>
internal class MemoryStorage(StorageType type) : IStorageProvider
{
    /// <summary>Rechte einer neuen Datei.</summary>
    public static readonly StoragePermissions Fresh = new(0b110_100_100, "matfile", "matfile");

    public StorageType StorageType => type;

    public Dictionary<string, string> Files { get; } = [];

    public HashSet<string> Folders { get; } = [""];

    /// <summary>Name und Ziel, beide als Pfad im Speicherort.</summary>
    public Dictionary<string, string> Links { get; } = [];

    public Dictionary<string, StoragePermissions> Rights { get; } = [];

    /// <summary>Wie Samba: ein Link sieht überall aus wie der Ordner, zu dem er führt.</summary>
    public bool HidesLinks { get; init; }

    public Task<bool> IsHiddenLinkAsync(string relativePath, bool alone, CancellationToken cancellationToken = default)
        => Task.FromResult(HidesLinks && Links.ContainsKey(relativePath));

    /// <summary>Sagt auch zu einem Pfad, dass dort ein Link steht.</summary>
    public bool NamesLinks { get; init; }

    /// <summary>Jeder Aufruf mit seinem Pfad; das Schließen einer geschriebenen Datei heißt "Close".</summary>
    public List<(string Method, string Path)> Calls { get; } = [];

    /// <summary>Der Fehler, mit dem dieser Aufruf (Methode, Pfad) scheitert; null: er geht.</summary>
    public Func<string, string, Exception?>? Fail { get; set; }

    public int Count(string method) => Calls.Count(call => call.Method == method);

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<StorageListing> ListAsync(string? relativePath, CancellationToken cancellationToken = default)
    {
        var path = relativePath ?? string.Empty;
        Enter(nameof(ListAsync), path);
        var folder = Real(path);

        if (!Folders.Contains(folder))
        {
            throw StorageException.NotFound(path);
        }

        var entries = Folders.Where(name => name.Length > 0).Select(name => (Path: name, IsFolder: true, Size: 0, IsLink: false))
            .Concat(Files.Select(file => (Path: file.Key, IsFolder: false, Size: file.Value.Length, IsLink: false)))
            .Concat(Links.Select(link => (Path: link.Key, IsFolder: HidesLinks, Size: HidesLinks ? 0 : link.Value.Length, IsLink: !HidesLinks)))
            .Where(entry => PathGuard.GetParent(entry.Path) == folder)
            .Select(entry => new StorageEntry(NameOf(entry.Path), PathGuard.Combine(path, NameOf(entry.Path)), entry.IsFolder, entry.Size, default, false, entry.IsLink));

        return Task.FromResult(new StorageListing(path, PathGuard.GetParent(path), [.. entries]));
    }

    public Task<StorageEntry?> GetAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        Enter(nameof(GetAsync), relativePath);
        var real = Real(relativePath);
        var isLink = NamesLinks && Links.ContainsKey(relativePath);

        return Task.FromResult(Folders.Contains(real) || Files.ContainsKey(real)
            ? new StorageEntry(NameOf(relativePath), relativePath, Folders.Contains(real), Files.GetValueOrDefault(real)?.Length ?? 0, default, false, isLink)
            : null);
    }

    public Task<Stream> OpenReadAsync(string relativePath, long start, CancellationToken cancellationToken = default)
    {
        Enter(nameof(OpenReadAsync), relativePath);

        return Files.TryGetValue(Real(relativePath), out var text)
            ? Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text)) { Position = start })
            : throw StorageException.NotFound(relativePath);
    }

    public Task<Stream> OpenWriteAsync(string relativePath, bool overwrite, CancellationToken cancellationToken = default)
    {
        Enter(nameof(OpenWriteAsync), relativePath);
        var real = Real(relativePath);

        if (Files.ContainsKey(real) && !overwrite)
        {
            throw StorageException.Conflict(relativePath);
        }

        Files[real] = string.Empty;

        return Task.FromResult<Stream>(new Written(content =>
        {
            Enter("Close", relativePath);
            Files[real] = content;
        }));
    }

    public async Task<StorageEntry> CreateDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        Enter(nameof(CreateDirectoryAsync), relativePath);
        return Folders.Add(Real(relativePath)) ? (await GetAsync(relativePath, cancellationToken))! : throw StorageException.Conflict(relativePath);
    }

    public Task<StorageEntry> RenameAsync(string relativePath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task MoveAsync(string sourcePath, string targetPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        Enter(nameof(MoveAsync), targetPath);
        var (source, target) = (Real(sourcePath), Real(targetPath));

        if (Files.ContainsKey(target) && !overwrite)
        {
            throw StorageException.Conflict(targetPath);
        }

        // Mit der Datei kommen auch ihre Rechte.
        Rights[target] = Rights.GetValueOrDefault(source, Fresh);
        Rights.Remove(source);
        Files.Remove(source, out var content);
        Files[target] = content!;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        Enter(nameof(DeleteAsync), relativePath);
        var itself = PathGuard.Combine(Real(PathGuard.GetParent(relativePath)!), NameOf(relativePath));

        if (!Links.Remove(itself) && !Files.Remove(itself))
        {
            throw StorageException.NotFound(relativePath);
        }

        return Task.CompletedTask;
    }

    public Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        Enter(nameof(DeleteEmptyDirectoryAsync), relativePath);
        var real = Real(relativePath);

        if (Files.Keys.Concat(Folders).Concat(Links.Keys).Any(path => path.StartsWith(real + "/", StringComparison.Ordinal)))
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(Links.Remove(relativePath) || Folders.Remove(real));
    }

    private void Enter(string method, string path)
    {
        Calls.Add((method, path));

        if (Fail?.Invoke(method, path) is { } failure)
        {
            throw failure;
        }
    }

    protected string Real(string path)
        => Links.FirstOrDefault(link => path == link.Key || path.StartsWith(link.Key + "/", StringComparison.Ordinal)) is { Key: { } name } link
            ? link.Value + path[name.Length..]
            : path;

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Übergibt beim ersten Schließen, was geschrieben wurde.</summary>
    private sealed class Written(Action<string> close) : MemoryStream
    {
        private bool _isClosed;

        public override ValueTask DisposeAsync()
        {
            if (!_isClosed)
            {
                _isClosed = true;
                close(Encoding.UTF8.GetString(ToArray()));
            }

            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Dasselbe mit Rechten, wie sie SFTP und FTP nennen.</summary>
internal sealed class MemoryStorageWithRights(StorageType type) : MemoryStorage(type), IPermissionStorage
{
    public Task<StoragePermissions?> GetPermissionsAsync(string relativePath, CancellationToken cancellationToken = default)
        => Task.FromResult<StoragePermissions?>(Rights.GetValueOrDefault(Real(relativePath), Fresh));

    public Task SetPermissionsAsync(string relativePath, int mode, CancellationToken cancellationToken = default)
    {
        Rights[relativePath] = Rights.GetValueOrDefault(relativePath, Fresh) with { Mode = mode };
        return Task.CompletedTask;
    }
}

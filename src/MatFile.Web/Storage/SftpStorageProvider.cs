using MatFile.Web.Data;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace MatFile.Web.Storage;

/// <summary>
/// Zugriff auf eine SFTP-Gegenstelle. Die Verbindungen kommen aus einem Pool -
/// Anmelden kostet bei SSH mehrere hundert Millisekunden, und jede Anfrage des
/// Explorers wäre sonst genau so lange unterwegs.
/// </summary>
public sealed class SftpStorageProvider : IStorageProvider, IPermissionStorage, IStorageSpace
{
    private readonly ConnectionSettings _settings;
    private readonly string _basePath;
    private readonly string? _password;
    private readonly ConnectionPool<SftpClient>? _pool;

    /// <summary>
    /// So lange wartet ein Aufruf auf die Antwort des Servers. SSH.NET wartet von sich aus ohne Ende - auf einer Leitung,
    /// die still abgerissen ist, also bis der Kernel aufgibt.
    /// </summary>
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(30);

    public SftpStorageProvider(
        StorageRoot root,
        ConnectionSettings settings,
        string? password,
        ConnectionPool<SftpClient>? pool = null)
    {
        _settings = settings;
        _basePath = RemotePath.NormalizeBase(root.BasePath);
        _password = password;
        _pool = pool;
    }

    public StorageType StorageType => StorageType.Sftp;

    /// <summary>
    /// Verbindung aus dem Pool oder eine neue. Der Rückgabewert gehört in ein using -
    /// beim Verlassen geht die Verbindung zurück, nach einem Fehler wird sie verworfen.
    /// </summary>
    private ConnectionPool<SftpClient>.Lease Connect()
    {
        if (_pool is null)
        {
            // Ohne Pool (Verbindungstest) bleibt es beim Wegwerfclient.
            return new ConnectionPool<SftpClient>(c => c.IsConnected, c => c.Dispose(), perKey: 0).Rent("einmalig", CreateClient);
        }

        var key = ConnectionPool<SftpClient>.KeyOf(
            "sftp", _settings.Host, _settings.EffectivePort(StorageType.Sftp).ToString(),
            _settings.Username, _password);

        return _pool.Rent(key, CreateClient);
    }

    /// <summary>
    /// Führt einen Aufruf mit einer geliehenen Verbindung aus. Nach einer Zeitüberschreitung gilt sie als kaputt: sie zählt
    /// weiter als verbunden, und der nächste Aufruf wartete auf ihr genauso lange.
    /// </summary>
    private T Use<T>(Func<SftpClient, T> work)
    {
        using var lease = Connect();

        try
        {
            return work(lease.Client);
        }
        catch (SshOperationTimeoutException exception)
        {
            lease.Broken = true;
            throw new StorageException("connection_failed", exception.Message);
        }
    }

    /// <summary>Wie <see cref="Use{T}"/>, nur behält der Strom die Verbindung, bis er geschlossen wird.</summary>
    private Stream Open(Func<SftpClient, Stream> open)
    {
        var lease = Connect();

        try
        {
            return new ClientStream(lease, open(lease.Client));
        }
        catch (SshOperationTimeoutException exception)
        {
            lease.Broken = true;
            lease.Dispose();
            throw new StorageException("connection_failed", exception.Message);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private SftpClient CreateClient()
    {
        var info = new Renci.SshNet.ConnectionInfo(
            _settings.Host,
            _settings.EffectivePort(StorageType.Sftp),
            _settings.Username ?? string.Empty,
            new PasswordAuthenticationMethod(_settings.Username ?? string.Empty, _password ?? string.Empty))
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        // Das Lebenszeichen hält die Leitung auch dort offen, wo ein Router stille Verbindungen vergisst.
        var client = new SftpClient(info) { OperationTimeout = AnswerLimit, KeepAliveInterval = TimeSpan.FromSeconds(30) };

        try
        {
            client.Connect();
        }
        catch (Exception exception) when (exception is SshException or System.Net.Sockets.SocketException)
        {
            client.Dispose();
            throw new StorageException("connection_failed", exception.Message);
        }

        return client;
    }

    private string Resolve(string? relativePath)
    {
        if (!RemotePath.TryResolve(_basePath, relativePath, out var full))
        {
            throw StorageException.InvalidPath(PathGuard.Normalize(relativePath));
        }

        return full;
    }

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult(Use(client => client.Exists(_basePath.Length == 0 ? "/" : _basePath)));
        }
        catch (StorageException)
        {
            return Task.FromResult(false);
        }
    }

    public Task<StorageListing> ListAsync(string? relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        var files = Use(client => client.Exists(remote) ? client.ListDirectory(remote).ToList() : null)
                    ?? throw StorageException.NotFound(normalized);

        var entries = new List<StorageEntry>();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (file.Name is "." or "..")
            {
                continue;
            }

            entries.Add(ToEntry(file, PathGuard.Combine(normalized, file.Name), file.Name));
        }

        var sorted = entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Task.FromResult(new StorageListing(normalized, PathGuard.GetParent(normalized), sorted));
    }

    public Task<StorageEntry?> GetAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        return Task.FromResult(Use(client => client.Exists(remote) ? ToEntry(client.Get(remote), normalized, NameOf(normalized)) : null));
    }

    public Task<Stream> OpenReadAsync(string relativePath, long start, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        return Open(client => client.Exists(remote) ? client.OpenRead(remote) : throw StorageException.NotFound(normalized))
            .StartAtAsync(start, cancellationToken);
    }

    public Task<Stream> OpenWriteAsync(string relativePath, bool overwrite, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        return Task.FromResult(Open(client =>
        {
            if (!overwrite && client.Exists(remote))
            {
                throw StorageException.Conflict(normalized);
            }

            EnsureParent(client, normalized);
            return client.Create(remote);
        }));
    }

    public Task<StorageEntry> CreateDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        return Task.FromResult(Use(client =>
        {
            if (client.Exists(remote))
            {
                throw StorageException.Conflict(normalized);
            }

            EnsureParent(client, normalized);
            client.CreateDirectory(remote);

            return ToEntry(client.Get(remote), normalized, NameOf(normalized));
        }));
    }

    public Task<StorageEntry> RenameAsync(string relativePath, string newName, CancellationToken cancellationToken = default)
    {
        if (!PathGuard.IsValidName(newName))
        {
            throw StorageException.InvalidName(newName);
        }

        var normalized = PathGuard.Normalize(relativePath);
        var targetPath = PathGuard.Combine(PathGuard.GetParent(normalized), newName);

        return Task.FromResult(Use(client =>
        {
            var entry = Move(client, normalized, targetPath, overwrite: false);
            var target = Resolve(targetPath);

            // Ein Link ins Leere lässt sich umbenennen, aber nicht nachsehen.
            return ToEntry(client.Exists(target) ? client.Get(target) : entry, targetPath, newName);
        }));
    }

    public Task MoveAsync(string sourcePath, string targetPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        Use(client => Move(client, PathGuard.Normalize(sourcePath), PathGuard.Normalize(targetPath), overwrite));
        return Task.CompletedTask;
    }

    private ISftpFile Move(SftpClient client, string sourcePath, string targetPath, bool overwrite)
    {
        var entry = Find(client, sourcePath) ?? throw StorageException.NotFound(sourcePath);
        var target = Resolve(targetPath);

        if (client.Exists(target))
        {
            if (!overwrite)
            {
                throw StorageException.Conflict(targetPath);
            }

            Remove(client, targetPath);
        }

        EnsureParent(client, targetPath);
        entry.MoveTo(target);

        return entry;
    }

    public Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0)
        {
            throw StorageException.InvalidPath(normalized);
        }

        Use(client => Remove(client, normalized));
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- Platz

    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var info = Use(client => client.GetStatus(_basePath.Length == 0 ? "/" : _basePath));
            var block = (long)info.BlockSize;

            return Task.FromResult<StorageSpace?>(new StorageSpace(
                (long)info.TotalBlocks * block,
                (long)info.AvailableBlocks * block));
        }
        catch (Exception exception) when (exception is SshException or NotSupportedException)
        {
            // Nicht jeder Server beantwortet statvfs.
            return Task.FromResult<StorageSpace?>(null);
        }
    }

    // ---------------------------------------------------------------- Rechte

    public Task<StoragePermissions?> GetPermissionsAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        var file = Use(client => client.Exists(remote) ? client.Get(remote) : throw StorageException.NotFound(normalized));

        var mode = PermissionMode.FromParts(
            file.OwnerCanRead, file.OwnerCanWrite, file.OwnerCanExecute,
            file.GroupCanRead, file.GroupCanWrite, file.GroupCanExecute,
            file.OthersCanRead, file.OthersCanWrite, file.OthersCanExecute);

        // Namen liefert SFTP nicht mit, nur die Kennungen - die sind besser als nichts.
        return Task.FromResult<StoragePermissions?>(
            new StoragePermissions(mode, file.UserId.ToString(), file.GroupId.ToString()));
    }

    public Task SetPermissionsAsync(string relativePath, int mode, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        try
        {
            Use(client =>
            {
                if (!client.Exists(remote))
                {
                    throw StorageException.NotFound(normalized);
                }

                // SSH.NET erwartet die Oktalschreibweise als Zahl, also 700 statt 448.
                client.ChangePermissions(remote, short.Parse(PermissionMode.ToText(mode)));
                return true;
            });
        }
        catch (SftpPermissionDeniedException)
        {
            throw StorageException.AccessDenied();
        }

        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- Hilfen

    /// <summary>
    /// Der Eintrag selbst, auch wenn er ein Link ist. Wo SSH.NET einen Pfad bekommt, folgt es ihm bis ans Ziel: löschen oder
    /// umbenennen träfe dann, worauf der Link zeigt. Nur was aus einer Liste kommt, trägt noch den eigenen Pfad.
    /// </summary>
    private ISftpFile? Find(SftpClient client, string normalized)
    {
        var folder = Resolve(PathGuard.GetParent(normalized));
        var remote = Resolve(normalized);
        var name = NameOf(normalized);

        if (normalized.Length == 0 || !client.Exists(folder))
        {
            return null;
        }

        // Führt der Pfad dorthin, wo er steht, ist er kein Link. Das spart die Liste eines Ordners mit Tausenden Dateien.
        if (client.Exists(remote)
            && client.Get(remote) is var entry
            && entry.FullName == $"{client.Get(folder).FullName.TrimEnd('/')}/{name}")
        {
            return entry;
        }

        return client.ListDirectory(folder).FirstOrDefault(file => file.Name == name);
    }

    private bool Remove(SftpClient client, string normalized)
    {
        Remove(client, Find(client, normalized) ?? throw StorageException.NotFound(normalized));
        return true;
    }

    private static void Remove(SftpClient client, ISftpFile entry)
    {
        // Ein Link gilt hier nicht als Ordner. Manche Server beschreiben in der Liste aber schon das Ziel -
        // dann führt der Pfad woandershin, und der Inhalt dort geht niemanden etwas an.
        if (entry.IsDirectory && client.Get(entry.FullName).FullName == entry.FullName)
        {
            foreach (var child in client.ListDirectory(entry.FullName).Where(file => file.Name is not ("." or "..")))
            {
                Remove(client, child);
            }
        }

        entry.Delete();
    }

    private static string NameOf(string normalized) => normalized[(normalized.LastIndexOf('/') + 1)..];

    /// <summary>Legt fehlende Ordner oberhalb des Ziels an.</summary>
    private void EnsureParent(SftpClient client, string normalized)
    {
        var parent = PathGuard.GetParent(normalized);

        if (string.IsNullOrEmpty(parent))
        {
            return;
        }

        var segments = parent.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;

        foreach (var segment in segments)
        {
            current = current.Length == 0 ? segment : $"{current}/{segment}";
            var remote = Resolve(current);

            if (!client.Exists(remote))
            {
                client.CreateDirectory(remote);
            }
        }
    }

    /// <param name="name">Der eigene Name: nach einem Link nennt SSH.NET sonst den des Ziels.</param>
    private static StorageEntry ToEntry(ISftpFile file, string relativePath, string name) => new(
        name,
        relativePath,
        file.IsDirectory,
        file.IsDirectory ? 0 : file.Length,
        file.LastWriteTimeUtc,
        name.StartsWith('.'),
        file.IsSymbolicLink);

    /// <summary>
    /// Hält die geliehene Verbindung, solange der Strom gebraucht wird, und gibt
    /// sie danach in den Pool zurück.
    /// </summary>
    private sealed class ClientStream : Stream
    {
        private readonly ConnectionPool<SftpClient>.Lease _lease;
        private readonly Stream _inner;

        public ClientStream(ConnectionPool<SftpClient>.Lease lease, Stream inner)
        {
            _lease = lease;
            _inner = inner;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => Guarded(() => _inner.Read(buffer, offset, count));
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => Guarded(() =>
        {
            _inner.Write(buffer, offset, count);
            return true;
        });

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Auf einer stummen Verbindung wartete auch das Schließen der Datei wieder bis zur Grenze.
                if (_lease.Broken)
                {
                    _lease.Dispose();
                }

                try
                {
                    _inner.Dispose();
                }
                catch (SshOperationTimeoutException)
                {
                    _lease.Broken = true;
                    throw;
                }
                finally
                {
                    _lease.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        private T Guarded<T>(Func<T> work)
        {
            try
            {
                return work();
            }
            catch (SshOperationTimeoutException)
            {
                _lease.Broken = true;
                throw;
            }
        }
    }
}

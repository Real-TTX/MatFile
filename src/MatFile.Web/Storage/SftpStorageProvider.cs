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
    /// Jeder Aufruf auf einer geliehenen Verbindung geht hier durch. Nach einer Zeitüberschreitung gilt sie als kaputt: sie zählt weiter als
    /// verbunden, und der nächste Aufruf wartete auf ihr genauso lange. Ist sie abgerissen, nennt SSH.NET das je nach Aufruf anders.
    /// </summary>
    private static T Guarded<T>(ConnectionPool<SftpClient>.Lease lease, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (
            exception is SshOperationTimeoutException or StorageException { Code: "connection_failed" }
            || (exception is not StorageException && !lease.Client.IsConnected))
        {
            lease.Broken = true;
            throw new StorageException("connection_failed", exception.Message);
        }
    }

    private T Use<T>(Func<SftpClient, T> work)
    {
        using var lease = Connect();
        return Guarded(lease, () => work(lease.Client));
    }

    /// <summary>Wie <see cref="Use{T}"/>, nur behält der Strom die Verbindung, bis er geschlossen wird.</summary>
    private Stream Open(Func<SftpClient, Stream> open, CancellationToken cancellationToken)
    {
        var lease = Connect();

        try
        {
            return new ClientStream(lease, Guarded(lease, () => open(lease.Client)), cancellationToken);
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

    /// <summary>
    /// Auf einem eigenen Thread: so kann, wer fragt, früher aufgeben als SSH.NET - die Übersicht aller Speicherorte stünde sonst bei jedem
    /// stummen Server bis zur Grenze still.
    /// </summary>
    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.Run(IsAvailable, cancellationToken);

    private bool IsAvailable()
    {
        try
        {
            return Use(client => client.Exists(_basePath.Length == 0 ? "/" : _basePath));
        }
        catch (StorageException)
        {
            return false;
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
        return Task.FromResult(Use(client => Look(client, normalized)));
    }

    public Task<Stream> OpenReadAsync(string relativePath, long start, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        return Open(client => client.Exists(remote) ? client.OpenRead(remote) : throw StorageException.NotFound(normalized), cancellationToken)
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

            if (overwrite)
            {
                return client.Create(remote);
            }

            try
            {
                return client.Open(remote, FileMode.CreateNew, FileAccess.Write);
            }
            catch (SftpException) when (client.Exists(remote))
            {
                // Seit dem Nachsehen hat jemand den Namen genommen.
                throw StorageException.Conflict(normalized);
            }
        }, cancellationToken));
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

            // Ein Link ins Leere lässt sich umbenennen, aber nicht nachsehen.
            return Look(client, targetPath) ?? ToEntry(entry, targetPath, newName);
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

        if (!client.Exists(target))
        {
            EnsureParent(client, targetPath);
            entry.MoveTo(target);
            return entry;
        }

        var old = client.Get(target);

        if (IsSameEntry(client, sourcePath, targetPath))
        {
            RenameCase(client, entry, old, targetPath);
            return entry;
        }

        if (!overwrite || old.IsDirectory)
        {
            throw StorageException.Conflict(targetPath);
        }

        // Wohin ein Link führt, sonst der Eintrag selbst.
        var source = Resolve(sourcePath);
        var real = client.Exists(source) ? client.Get(source) : entry;

        if (real.IsDirectory)
        {
            throw StorageException.Conflict(targetPath);
        }

        // Dieselbe Datei auf einem anderen Weg: sie steht schon dort.
        if (real.FullName != old.FullName && (IsLink(entry, real) || !TryPosixRename(client, entry, old.FullName)))
        {
            Replace(entry, old);
        }

        return entry;
    }

    private static bool IsLink(ISftpFile entry, ISftpFile real) => entry.IsSymbolicLink || real.FullName != entry.FullName;

    /// <summary>Nur anders geschrieben ("foto.jpg", "Foto.jpg"), und im Ordner steht keiner, der schon genau so heißt: das ist der Eintrag selbst.</summary>
    private bool IsSameEntry(SftpClient client, string sourcePath, string targetPath)
        => sourcePath != targetPath
           && string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase)
           && !client.ListDirectory(Resolve(PathGuard.GetParent(targetPath))).Any(file => file.Name == NameOf(targetPath));

    /// <summary>Ändert nur die Schreibweise. OpenSSH nimmt das bloß als posix-rename an: sonst steht ihm der Eintrag selbst im Weg.</summary>
    private static void RenameCase(SftpClient client, ISftpFile entry, ISftpFile itself, string targetPath)
    {
        try
        {
            // Ein Server, der auch den neuen Namen in der alten Schreibweise auflöst, machte daraus einen Tausch mit sich selbst.
            if (entry.IsSymbolicLink || itself.FullName == entry.FullName || !TryPosixRename(client, entry, itself.FullName))
            {
                entry.MoveTo($"{entry.FullName[..^entry.Name.Length]}{NameOf(targetPath)}");
            }
        }
        catch (SftpException exception) when (exception is not SftpPermissionDeniedException)
        {
            throw StorageException.Conflict(targetPath);
        }
    }

    /// <summary>
    /// Umbenennen, das eine Datei am Ziel in einem Zug ersetzt. Das kann nicht jeder Server, und nicht mit einem Link als Quelle: SSH.NET folgt
    /// ihm und benennte um, worauf er zeigt.
    /// </summary>
    private static bool TryPosixRename(SftpClient client, ISftpFile entry, string target)
    {
        try
        {
            client.RenameFile(entry.FullName, target, isPosix: true);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Ersetzt eine Datei ohne posix-rename: die alte tritt zur Seite, bis die neue an ihrem Platz ist, und kommt sonst zurück.</summary>
    private void Replace(ISftpFile entry, ISftpFile old)
    {
        var place = old.FullName;
        var aside = $"{place[..^old.Name.Length]}.{Guid.NewGuid():N}.matfile-old";

        try
        {
            old.MoveTo(aside);
            entry.MoveTo(place);
        }
        catch (Exception exception)
        {
            try
            {
                PutBack(aside, place);
            }
            catch (Exception)
            {
                throw new StorageException("connection_failed", $"{exception.Message} The replaced file may still be there as {aside}.");
            }

            throw;
        }

        old.Delete();
    }

    /// <summary>Über eine andere Verbindung: an der ersten kann es gelegen haben. Ging nur die Antwort verloren, liegt am Ziel schon die neue Datei.</summary>
    private void PutBack(string aside, string place) => Use(client =>
    {
        if (client.Exists(aside) && !client.Exists(place))
        {
            client.RenameFile(aside, place);
        }

        return true;
    });

    public Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0)
        {
            throw StorageException.InvalidPath(normalized);
        }

        var remote = Resolve(normalized);

        return Task.FromResult(Use(client =>
        {
            if (Find(client, normalized) is not { } entry || !client.Exists(remote) || !client.Get(remote).IsDirectory)
            {
                throw StorageException.NotFound(normalized);
            }

            // Ein Link ist selbst nie voll; hier zählt, was dahinter zu sehen ist.
            if (entry.IsSymbolicLink && HasContent(client, remote))
            {
                return false;
            }

            try
            {
                entry.Delete();
                return true;
            }
            catch (SftpException) when (HasContent(client, remote))
            {
                // Warum er einen Ordner nicht löscht, sagt der Server nicht; ist er leer, fehlte das Recht.
                return false;
            }
        }));
    }

    private static bool HasContent(SftpClient client, string remote) => client.ListDirectory(remote).Any(file => file.Name is not ("." or ".."));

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

    /// <summary>Wie <see cref="IsAvailableAsync"/> auf einem eigenen Thread.</summary>
    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken = default) => Task.Run(GetSpace, cancellationToken);

    private StorageSpace? GetSpace()
    {
        try
        {
            var info = Use(client => client.GetStatus(_basePath.Length == 0 ? "/" : _basePath));
            var block = (long)info.BlockSize;

            return new StorageSpace((long)info.TotalBlocks * block, (long)info.AvailableBlocks * block);
        }
        catch (Exception exception) when (exception is SshException or NotSupportedException)
        {
            // Nicht jeder Server beantwortet statvfs.
            return null;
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

    /// <summary>Was unter einem Pfad steht. Hinter einem Link ist es das, wohin er führt; dass er einer ist, sagt nur der Pfad, der herauskommt.</summary>
    private StorageEntry? Look(SftpClient client, string normalized)
    {
        try
        {
            var file = client.Get(Resolve(normalized));
            var entry = ToEntry(file, normalized, NameOf(normalized));

            return normalized.Length > 0 && !IsInPlace(client, file, normalized) ? entry with { IsSymlink = true } : entry;
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Führt der Pfad dorthin, wo er steht? Dann ist er kein Link.</summary>
    private bool IsInPlace(SftpClient client, ISftpFile file, string normalized)
        => file.FullName == $"{client.Get(Resolve(PathGuard.GetParent(normalized))).FullName.TrimEnd('/')}/{NameOf(normalized)}";

    /// <summary>
    /// Der Eintrag selbst, auch wenn er ein Link ist. Wo SSH.NET einen Pfad bekommt, folgt es ihm bis ans Ziel: löschen oder
    /// umbenennen träfe dann, worauf der Link zeigt. Nur was aus einer Liste kommt, trägt noch den eigenen Pfad.
    /// </summary>
    private ISftpFile? Find(SftpClient client, string normalized)
    {
        var folder = Resolve(PathGuard.GetParent(normalized));
        var remote = Resolve(normalized);

        if (normalized.Length == 0 || !client.Exists(folder))
        {
            return null;
        }

        // Das spart die Liste eines Ordners mit Tausenden Dateien.
        if (client.Exists(remote) && client.Get(remote) is var entry && IsInPlace(client, entry, normalized))
        {
            return entry;
        }

        return client.ListDirectory(folder).FirstOrDefault(file => file.Name == NameOf(normalized));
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
    private sealed class ClientStream(ConnectionPool<SftpClient>.Lease lease, Stream inner, CancellationToken cancellationToken) : Stream
    {
        private bool _closed;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => Guarded(() => inner.Length);

        public override long Position
        {
            get => inner.Position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush() => Guarded(() =>
        {
            inner.Flush();
            return true;
        });

        public override int Read(byte[] buffer, int offset, int count) => Guarded(() => inner.Read(buffer, offset, count));
        public override long Seek(long offset, SeekOrigin origin) => Guarded(() => inner.Seek(offset, origin));

        public override void SetLength(long value) => Guarded(() =>
        {
            inner.SetLength(value);
            return true;
        });

        public override void Write(byte[] buffer, int offset, int count) => Guarded(() =>
        {
            inner.Write(buffer, offset, count);
            return true;
        });

        protected override void Dispose(bool disposing)
        {
            // Ein ZIP schließt seinen Strom selbst, danach noch einmal der, der ihn geöffnet hat.
            if (disposing && !_closed)
            {
                _closed = true;

                var isAbandoned = inner.CanWrite && cancellationToken.IsCancellationRequested;
                lease.Broken |= isAbandoned;

                try
                {
                    if (inner.CanWrite && !lease.Broken)
                    {
                        // Hat der Server den Kanal geschlossen, verschluckt das Schließen den Rest, statt es zu sagen.
                        Flush();
                    }
                }
                finally
                {
                    Close();
                }

                if (isAbandoned)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            base.Dispose(disposing);
        }

        private void Close()
        {
            // Ohne Verbindung schließt SSH.NET still. Auf einer stummen wartete es wieder bis zur Grenze, und nach einem Abbruch schickte es noch
            // den Rest, den es zurückhält - die halbe Datei sähe dann aus wie eine ganze.
            if (lease.Broken)
            {
                lease.Dispose();
            }

            try
            {
                Guarded(() =>
                {
                    inner.Dispose();
                    return true;
                });
            }
            finally
            {
                lease.Dispose();
            }
        }

        private T Guarded<T>(Func<T> work) => SftpStorageProvider.Guarded(lease, work);
    }
}

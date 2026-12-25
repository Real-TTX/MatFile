using FluentFTP;
using FluentFTP.Exceptions;
using MatFile.Web.Data;

namespace MatFile.Web.Storage;

/// <summary>
/// Zugriff auf eine FTP- oder FTPS-Gegenstelle über FluentFTP.
/// Wie bei SFTP wird je Operation verbunden - unkompliziert und robust.
/// </summary>
public sealed class FtpStorageProvider : IStorageProvider, IPermissionStorage
{
    private readonly ConnectionSettings _settings;
    private readonly string _basePath;
    private readonly string? _password;
    private readonly ConnectionPool<AsyncFtpClient>? _pool;

    public FtpStorageProvider(
        StorageRoot root,
        ConnectionSettings settings,
        string? password,
        ConnectionPool<AsyncFtpClient>? pool = null)
    {
        _settings = settings;
        _basePath = RemotePath.NormalizeBase(root.BasePath);
        _password = password;
        _pool = pool;
    }

    public StorageType StorageType => StorageType.Ftp;

    /// <summary>
    /// So lange darf der Server nach dem letzten Byte brauchen, bis er den Empfang bestätigt.
    /// Manche schreiben erst dann weg, was sie bekommen haben.
    /// </summary>
    public TimeSpan ConfirmLimit { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Verbindung aus dem Pool oder eine neue. Gehört in ein using - beim Verlassen
    /// geht sie zurück in den Pool.
    /// </summary>
    private ConnectionPool<AsyncFtpClient>.Lease Connect(CancellationToken cancellationToken)
    {
        if (_pool is null)
        {
            return new ConnectionPool<AsyncFtpClient>(c => c.IsConnected, c => c.Dispose(), perKey: 0)
                .Rent("einmalig", () => CreateAsync(cancellationToken).GetAwaiter().GetResult());
        }

        var key = ConnectionPool<AsyncFtpClient>.KeyOf(
            "ftp", _settings.Host, _settings.EffectivePort(StorageType.Ftp).ToString(),
            _settings.Username, _password, _settings.UseTls.ToString(), _settings.Passive.ToString());

        return _pool.Rent(key, () => CreateAsync(cancellationToken).GetAwaiter().GetResult());
    }

    private async Task<AsyncFtpClient> CreateAsync(CancellationToken cancellationToken)
    {
        var client = new AsyncFtpClient(
            _settings.Host,
            _settings.Username ?? "anonymous",
            _password ?? string.Empty,
            _settings.EffectivePort(StorageType.Ftp));

        client.Config.EncryptionMode = _settings.UseTls ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None;
        client.Config.ValidateAnyCertificate = _settings.IgnoreCertificateErrors;
        client.Config.ConnectTimeout = 15000;
        client.Config.ReadTimeout = 30000;

        // Im Containernetz meldet der Server im PASV-Modus oft eine unerreichbare Adresse.
        // EPSV liefert nur den Port, deshalb ist das hier die sichere Wahl.
        client.Config.DataConnectionType = _settings.Passive
            ? FtpDataConnectionType.EPSV
            : FtpDataConnectionType.AutoActive;

        try
        {
            await client.Connect(cancellationToken);
        }
        catch (Exception exception) when (exception is FtpException or System.Net.Sockets.SocketException or TimeoutException)
        {
            client.Dispose();
            throw new StorageException("connection_failed", exception.Message);
        }

        return client;
    }

    private string Resolve(string? relativePath)
    {
        // FluentFTP schneidet Leerzeichen am Ende ab: aus "a.txt " würde "a.txt" - und die falsche Datei gelöscht.
        if (!RemotePath.TryResolve(_basePath, relativePath, out var full) || char.IsWhiteSpace(full[^1]))
        {
            throw StorageException.InvalidPath(PathGuard.Normalize(relativePath));
        }

        return full;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var lease = Connect(cancellationToken);
            var client = lease.Client;
            return await client.DirectoryExists(_basePath.Length == 0 ? "/" : _basePath, cancellationToken);
        }
        catch (StorageException)
        {
            return false;
        }
    }

    public async Task<StorageListing> ListAsync(string? relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        if (!await client.DirectoryExists(remote, cancellationToken))
        {
            throw StorageException.NotFound(normalized);
        }

        var items = await client.GetListing(remote, cancellationToken);

        var entries = items
            .Where(item => item.Name is not ("." or ".."))
            .Select(item => ToEntry(item, PathGuard.Combine(normalized, ListedName(item))))
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new StorageListing(normalized, PathGuard.GetParent(normalized), entries);
    }

    public async Task<StorageEntry?> GetAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0)
        {
            return new StorageEntry(string.Empty, string.Empty, true, 0, DateTime.UtcNow);
        }

        var remote = Resolve(normalized);
        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        var isDirectory = await client.DirectoryExists(remote, cancellationToken);

        if (!isDirectory && !await client.FileExists(remote, cancellationToken))
        {
            return null;
        }

        var (size, modified) = await DetailsAsync(client, remote, isDirectory, cancellationToken);

        return new StorageEntry(NameOf(normalized), normalized, isDirectory, size, modified, NameOf(normalized).StartsWith('.'));
    }

    public async Task<Stream> OpenReadAsync(string relativePath, long start, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        var lease = Connect(cancellationToken);
        var client = lease.Client;

        try
        {
            if (!await client.FileExists(remote, cancellationToken))
            {
                throw StorageException.NotFound(normalized);
            }

            return await OpenAtAsync(lease, remote, start, cancellationToken);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static async Task<Stream> OpenAtAsync(
        ConnectionPool<AsyncFtpClient>.Lease lease, string remote, long start, CancellationToken cancellationToken)
    {
        try
        {
            return new ClientStream(lease, await lease.Client.OpenRead(remote, FtpDataType.Binary, start, token: cancellationToken));
        }
        catch (FtpCommandException exception) when (start > 0 && exception.CompletionCode is "500" or "501" or "502" or "504")
        {
            // Der Server kennt REST nicht: dann geht es nur von vorn.
            var stream = await lease.Client.OpenRead(remote, FtpDataType.Binary, 0, token: cancellationToken);
            return await new ClientStream(lease, stream).StartAtAsync(start, cancellationToken);
        }
    }

    public async Task<Stream> OpenWriteAsync(string relativePath, bool overwrite, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        var lease = Connect(cancellationToken);
        var client = lease.Client;

        try
        {
            if (!overwrite && await client.FileExists(remote, cancellationToken))
            {
                throw StorageException.Conflict(normalized);
            }

            var parent = PathGuard.GetParent(normalized);
            if (!string.IsNullOrEmpty(parent))
            {
                await client.CreateDirectory(Resolve(parent), true, cancellationToken);
            }

            var stream = await client.OpenWrite(remote, FtpDataType.Binary, false, cancellationToken);
            return new ClientStream(lease, stream, ConfirmLimit, cancellationToken);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<StorageEntry> CreateDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        if (await client.DirectoryExists(remote, cancellationToken) || await client.FileExists(remote, cancellationToken))
        {
            throw StorageException.Conflict(normalized);
        }

        // FluentFTP meldet ein verweigertes MKD nur mit false. Den Ordner gab es eben noch nicht, also fehlt das Recht.
        if (!await client.CreateDirectory(remote, true, cancellationToken) && !await client.DirectoryExists(remote, cancellationToken))
        {
            throw StorageException.AccessDenied();
        }

        return new StorageEntry(NameOf(normalized), normalized, true, 0, DateTime.UtcNow);
    }

    public async Task<StorageEntry> RenameAsync(string relativePath, string newName, CancellationToken cancellationToken = default)
    {
        if (!PathGuard.IsValidName(newName))
        {
            throw StorageException.InvalidName(newName);
        }

        var normalized = PathGuard.Normalize(relativePath);
        var targetPath = PathGuard.Combine(PathGuard.GetParent(normalized), newName);

        await MoveAsync(normalized, targetPath, overwrite: false, cancellationToken);

        return await GetAsync(targetPath, cancellationToken) ?? throw StorageException.NotFound(targetPath);
    }

    public async Task MoveAsync(string sourcePath, string targetPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        var source = Resolve(sourcePath);
        var target = Resolve(targetPath);

        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        var isDirectory = await client.DirectoryExists(source, cancellationToken);

        if (!isDirectory && !await client.FileExists(source, cancellationToken))
        {
            throw StorageException.NotFound(PathGuard.Normalize(sourcePath));
        }

        var exists = isDirectory
            ? await client.DirectoryExists(target, cancellationToken)
            : await client.FileExists(target, cancellationToken);

        if (exists && !overwrite)
        {
            throw StorageException.Conflict(PathGuard.Normalize(targetPath));
        }

        var mode = overwrite ? FtpRemoteExists.Overwrite : FtpRemoteExists.NoCheck;

        var moved = isDirectory
            ? await client.MoveDirectory(source, target, mode, cancellationToken)
            : await client.MoveFile(source, target, mode, cancellationToken);

        if (!moved)
        {
            throw new StorageException("remote_error", "The entry could not be moved.");
        }
    }

    public Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public async Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0)
        {
            throw StorageException.InvalidPath(normalized);
        }

        var remote = Resolve(normalized);
        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        if (await client.DirectoryExists(remote, cancellationToken))
        {
            await client.DeleteDirectory(remote, FtpListOption.Recursive, cancellationToken);
            return;
        }

        if (!await client.FileExists(remote, cancellationToken))
        {
            throw StorageException.NotFound(normalized);
        }

        await client.DeleteFile(remote, cancellationToken);
    }

    // ---------------------------------------------------------------- Rechte

    /// <summary>
    /// FTP kennt Rechte nur, wenn der Server sie im Listing mitschickt (Unix-Format).
    /// Fehlt das, meldet der Provider null und der Dialog blendet den Abschnitt aus.
    /// </summary>
    public async Task<StoragePermissions?> GetPermissionsAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        var item = await client.GetObjectInfo(remote, true, cancellationToken);

        if (item is null)
        {
            throw StorageException.NotFound(normalized);
        }

        if (item.Chmod <= 0)
        {
            return null;
        }

        var owner = string.IsNullOrWhiteSpace(item.RawOwner) ? null : item.RawOwner;
        var group = string.IsNullOrWhiteSpace(item.RawGroup) ? null : item.RawGroup;

        return new StoragePermissions(ToMode(item.Chmod), owner, group);
    }

    public async Task SetPermissionsAsync(string relativePath, int mode, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var remote = Resolve(normalized);

        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        if (!await client.FileExists(remote, cancellationToken)
            && !await client.DirectoryExists(remote, cancellationToken))
        {
            throw StorageException.NotFound(normalized);
        }

        try
        {
            // SITE CHMOD erwartet die Oktalschreibweise als Zahl, also 755 statt 493.
            await client.Chmod(remote, int.Parse(PermissionMode.ToText(mode)), cancellationToken);
        }
        catch (FtpCommandException exception)
        {
            throw new StorageException("permissions_unsupported", exception.Message);
        }
    }

    /// <summary>FluentFTP liefert 755 - gemeint sind die Bits dahinter.</summary>
    private static int ToMode(int chmod) => Convert.ToInt32(chmod.ToString(), 8) & PermissionMode.Mask;

    // ---------------------------------------------------------------- Hilfen

    private static string NameOf(string normalized) => normalized[(normalized.LastIndexOf('/') + 1)..];

    /// <summary>
    /// Der Name mit den Leerzeichen am Ende: der Parser für LIST schneidet sie ab, und in der Liste stünde der Name eines anderen
    /// Eintrags. Der für MLSD lässt sie stehen und behält die Zeile nicht.
    /// </summary>
    private static string ListedName(FtpListItem item)
        => item.Input is { } line && item.Type != FtpObjectType.Link ? item.Name.TrimEnd() + line[line.TrimEnd().Length..] : item.Name;

    /// <summary>
    /// Größe und Stand aus derselben Quelle wie die Liste: SIZE kennt nicht jeder Server, und MDTM nennt Sekunden, die der Liste fehlen.
    /// SIZE und MDTM bleiben für das, was dort nicht steht (Namen mit Punkt), und für Links, deren Größe dort die ihres Textes ist.
    /// </summary>
    private static async Task<(long Size, DateTime Modified)> DetailsAsync(
        AsyncFtpClient client, string remote, bool isDirectory, CancellationToken cancellationToken)
    {
        FtpListItem? item = null;

        try
        {
            item = await client.GetObjectInfo(remote, false, cancellationToken);
        }
        catch (FtpCommandException)
        {
            // Der Ordner darüber lässt sich nicht auflisten.
        }

        if (item is not null && item.Type != FtpObjectType.Link)
        {
            return (isDirectory ? 0 : Math.Max(0, item.Size), ModifiedOf(item.Modified));
        }

        var size = isDirectory ? 0 : await client.GetFileSize(remote, -1, cancellationToken);
        return (Math.Max(0, size), await SafeModifiedAsync(client, remote, cancellationToken));
    }

    private static async Task<DateTime> SafeModifiedAsync(AsyncFtpClient client, string remote, CancellationToken cancellationToken)
    {
        try
        {
            return ModifiedOf(await client.GetModifiedTime(remote, cancellationToken));
        }
        catch (FtpException)
        {
            // Nicht jeder Server unterstützt MDTM.
            return DateTime.UnixEpoch;
        }
    }

    /// <summary>
    /// Ein unbekannter Stand bleibt immer derselbe - mit der Uhrzeit von jetzt sähe die Datei bei jedem Aufruf geändert aus. FTP nennt seine Zeiten
    /// in UTC, unabhängig davon, in welcher Zeitzone MatFile läuft.
    /// </summary>
    private static DateTime ModifiedOf(DateTime value)
        => value == DateTime.MinValue ? DateTime.UnixEpoch
            : value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();

    private static StorageEntry ToEntry(FtpListItem item, string relativePath) => new(
        ListedName(item),
        relativePath,
        item.Type == FtpObjectType.Directory,
        item.Type == FtpObjectType.Directory ? 0 : Math.Max(0, item.Size),
        ModifiedOf(item.Modified),
        item.Name.StartsWith('.'),
        item.Type == FtpObjectType.Link);

    /// <summary>
    /// Hält die geliehene Verbindung, solange der Strom gebraucht wird, und gibt sie
    /// danach in den Pool zurück. Beim Schreiben wartet er am Ende auf das Urteil des Servers.
    /// </summary>
    private sealed class ClientStream : Stream
    {
        private readonly ConnectionPool<AsyncFtpClient>.Lease _lease;
        private readonly Stream _inner;
        private readonly TimeSpan? _confirmLimit;
        private readonly CancellationToken _cancellation;
        private bool _closed;

        /// <param name="confirmLimit">Nur beim Schreiben: so lange wird auf die Bestätigung gewartet.</param>
        /// <param name="cancellation">Bricht sie das Schreiben ab, ist der Fehler danach keiner.</param>
        public ClientStream(
            ConnectionPool<AsyncFtpClient>.Lease lease, Stream inner, TimeSpan? confirmLimit = null, CancellationToken cancellation = default)
        {
            _lease = lease;
            _inner = inner;
            _confirmLimit = confirmLimit;
            _cancellation = cancellation;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(buffer, cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            await CloseAsync();
            GC.SuppressFinalize(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CloseAsync().GetAwaiter().GetResult();
            }

            base.Dispose(disposing);
        }

        private async Task CloseAsync()
        {
            // Ein ZIP schließt seinen Strom selbst, danach noch einmal der, der ihn geöffnet hat.
            if (_closed)
            {
                return;
            }

            _closed = true;

            try
            {
                await _inner.DisposeAsync();

                if (_confirmLimit is { } limit)
                {
                    await ConfirmAsync(limit);
                }
            }
            finally
            {
                _lease.Dispose();
            }
        }

        /// <summary>
        /// Erst nach dem letzten Byte sagt der Server, ob er die Datei behalten hat. Liest niemand diese Antwort, verwirft FluentFTP
        /// sie vor dem nächsten Befehl - und eine Datei, für die der Platz nicht gereicht hat, gälte als gespeichert.
        /// </summary>
        private async Task ConfirmAsync(TimeSpan limit)
        {
            var client = _lease.Client;
            var usual = client.Config.ReadTimeout;
            FtpReply reply;

            try
            {
                client.Config.ReadTimeout = (int)limit.TotalMilliseconds;
                reply = await client.GetReply(CancellationToken.None);
            }
            catch (Exception exception)
            {
                _lease.Broken = true;
                _cancellation.ThrowIfCancellationRequested();
                throw new StorageException("connection_failed", exception.Message);
            }
            finally
            {
                client.Config.ReadTimeout = usual;
            }

            if (reply.Success)
            {
                return;
            }

            _lease.Broken = string.IsNullOrEmpty(reply.Code);
            _cancellation.ThrowIfCancellationRequested();

            // "Local error" am Ende eines Uploads: so nennt vsftpd eine volle Platte, statt 452 zu melden.
            throw reply.Code == "451" ? StorageException.SpaceFull() : new FtpCommandException(reply);
        }
    }
}

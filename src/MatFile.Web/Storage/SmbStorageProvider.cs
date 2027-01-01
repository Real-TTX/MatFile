using System.Net;
using MatFile.Web.Data;
using SMBLibrary;
using SMBLibrary.Client;
using FileAttributes = SMBLibrary.FileAttributes;

namespace MatFile.Web.Storage;

/// <summary>
/// Zugriff auf eine SMB-Freigabe über SMBLibrary - ohne OS-Mount und damit
/// ohne zusätzliche Rechte im Container.
/// Pfade innerhalb der Freigabe verwenden Backslashes ohne führenden Trenner.
/// </summary>
public sealed class SmbStorageProvider : IStorageProvider, IStorageSpace
{
    /// <summary>So lange wartet ein Aufruf auf die Antwort des Servers. SMBLibrary gäbe nach 5 Sekunden auf - länger braucht schon eine Platte, die erst anläuft.</summary>
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(30);

    /// <summary>Genug, um nachzusehen. Zusammen mit <see cref="SharedWithAll"/> geht das auch bei einer Datei, die jemand gerade bearbeitet.</summary>
    private const AccessMask ReadAttributes = (AccessMask)FileAccessMask.FILE_READ_ATTRIBUTES;

    private const ShareAccess SharedWithAll = ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete;

    private readonly ConnectionSettings _settings;
    private readonly string _basePath;
    private readonly Func<ISMBClient> _login;

    public SmbStorageProvider(StorageRoot root, ConnectionSettings settings, string? password)
        : this(root, settings, () => Login(settings, password))
    {
    }

    /// <param name="login">Liefert eine angemeldete Verbindung - in den Tests eine ohne Server.</param>
    internal SmbStorageProvider(StorageRoot root, ConnectionSettings settings, Func<ISMBClient> login)
    {
        _settings = settings;
        _basePath = PathGuard.Normalize(root.BasePath.Trim());
        _login = login;
    }

    public StorageType StorageType => StorageType.Smb;

    /// <summary>Eine angemeldete Verbindung, meist samt angebundener Freigabe. Wird je Operation aufgebaut.</summary>
    private sealed class Session(ISMBClient client) : IDisposable
    {
        private bool _silent;
        private bool _closed;

        public ISMBClient Client => client;

        public ISMBFileStore Store { get; private set; } = default!;

        /// <summary>
        /// Jeder Aufruf an den Server geht hier durch. Bleibt eine Antwort aus, ist die Verbindung am Ende: auch die nächste käme nicht, und jeder
        /// weitere Aufruf wartete wieder bis zur Grenze.
        /// </summary>
        public NTStatus Ask(Func<NTStatus> call)
        {
            try
            {
                var status = call();
                _silent |= IsSilence(status);
                return status;
            }
            catch (Exception exception)
            {
                // Eine Verbindung, die schon abgerissen ist, meldet SMBLibrary nicht als Status.
                _silent = true;
                throw new StorageException("connection_failed", exception.Message);
            }
        }

        public void Attach(string share)
        {
            var status = Ask(() =>
            {
                Store = client.TreeConnect(share, out var answer);
                return answer;
            });

            if (status != NTStatus.STATUS_SUCCESS || Store is null)
            {
                throw new StorageException(_silent ? "connection_failed" : "share_not_found", status.ToString());
            }
        }

        public NTStatus Open(
            out object handle, string remote, AccessMask access, ShareAccess share, CreateDisposition disposition, CreateOptions options)
        {
            var isDirectory = options.HasFlag(CreateOptions.FILE_DIRECTORY_FILE);
            object opened = null!;

            var status = Ask(() => Store.CreateFile(out opened, out _, remote,
                access | AccessMask.SYNCHRONIZE, isDirectory ? FileAttributes.Directory : FileAttributes.Normal, share, disposition,
                isDirectory ? options : options | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT, null));

            handle = opened;
            return status;
        }

        public T Describe<T>(object handle, FileInformationClass kind, string path) where T : FileInformation
        {
            FileInformation? information = null;
            Check(Ask(() => Store.GetFileInformation(out information, handle, kind)), path);

            return information as T ?? throw new StorageException("connection_failed", $"The remote share did not describe: {path}");
        }

        public NTStatus Close(object handle)
            => _silent ? NTStatus.STATUS_IO_TIMEOUT : Ask(() => Store.CloseFile(handle));

        /// <summary>Handle schließen, ohne dass ein Fehler dabei den eigentlichen verdeckt.</summary>
        public void CloseQuietly(object handle)
        {
            try
            {
                Close(handle);
            }
            catch (StorageException)
            {
                // Verbindung ist weg - dann ist auch das Handle weg.
            }
        }

        public void Dispose()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;

            try
            {
                if (!_silent && Store is not null)
                {
                    Ask(Store.Disconnect);
                }

                if (!_silent)
                {
                    Ask(client.Logoff);
                }
            }
            catch (StorageException)
            {
                // Verbindung ist ohnehin am Ende.
            }
            finally
            {
                client.Disconnect();
            }
        }
    }

    /// <summary>
    /// Ohne eingetragene Freigabe steht der ganze Server als Speicherort da:
    /// die oberste Ebene zeigt dann die Freigaben als Ordner, und der erste
    /// Abschnitt eines Pfades ist die Freigabe.
    /// </summary>
    private bool ServerMode => string.IsNullOrWhiteSpace(_settings.Share);

    public bool HasFixedEntries(string? relativePath) => ServerMode && PathGuard.Normalize(relativePath).Length == 0;

    /// <summary>Zerlegt einen Pfad in Freigabe und den Rest innerhalb der Freigabe.</summary>
    private (string Share, string Path) Split(string? relativePath)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (RemotePath.HasDotSegment(normalized))
        {
            throw StorageException.InvalidPath(normalized);
        }

        if (!ServerMode)
        {
            return (_settings.Share!, normalized);
        }

        var cut = normalized.IndexOf('/');
        var share = cut < 0 ? normalized : normalized[..cut];

        // Administrative Freigaben (C$) stehen nicht in der Liste - dann gibt es sie auch für den nicht, der ihren Namen rät.
        if (IsHiddenShare(share))
        {
            throw StorageException.NotFound(normalized);
        }

        return (share, cut < 0 ? string.Empty : normalized[(cut + 1)..]);
    }

    /// <summary>Leerzeichen am Ende zählen nicht: mancher Server schneidet sie ab.</summary>
    private static bool IsHiddenShare(string share) => share.TrimEnd().EndsWith('$');

    /// <summary>
    /// Auf der obersten Ebene stehen im Servermodus die Freigaben des Servers.
    /// Dort lässt sich nichts anlegen, umbenennen oder löschen - das entscheidet
    /// die Freigabeverwaltung des Servers, nicht MatFile.
    /// </summary>
    private void RequireInsideShare(string? relativePath)
    {
        if (!ServerMode)
        {
            return;
        }

        var (share, path) = Split(relativePath);

        if (share.Length == 0 || path.Length == 0)
        {
            throw new StorageException("share_level",
                "This level lists the shares of the server; entries can only be changed inside a share.");
        }
    }

    private Session Connect(string? relativePath = null)
    {
        var (share, _) = Split(relativePath);

        if (string.IsNullOrWhiteSpace(share))
        {
            // Auf der Ebene der Freigaben selbst gibt es nichts anzubinden.
            throw new StorageException("share_missing", "No share name configured.");
        }

        var session = new Session(_login());

        try
        {
            session.Attach(share);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Anmeldung ohne Freigabe - reicht, um die Freigaben aufzulisten.</summary>
    private static SMB2Client Login(ConnectionSettings settings, string? password)
    {
        var client = new SMB2Client((int)AnswerLimit.TotalMilliseconds);
        IPAddress address;

        try
        {
            address = Dns.GetHostAddresses(settings.Host)
                          .FirstOrDefault(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                      ?? throw new StorageException("connection_failed", $"Host not found: {settings.Host}");
        }
        catch (System.Net.Sockets.SocketException exception)
        {
            throw new StorageException("connection_failed", exception.Message);
        }

        if (!client.Connect(address, SMBTransportType.DirectTCPTransport))
        {
            throw new StorageException("connection_failed", $"No connection to {settings.Host}.");
        }

        var login = client.Login(string.Empty, settings.Username ?? string.Empty, password ?? string.Empty);

        if (login != NTStatus.STATUS_SUCCESS)
        {
            client.Disconnect();
            throw login is NTStatus.STATUS_LOGON_FAILURE or NTStatus.STATUS_ACCESS_DENIED
                ? StorageException.AccessDenied()
                : new StorageException("connection_failed", login.ToString());
        }

        return client;
    }

    /// <summary>
    /// Freigaben des Servers - für die Auswahl im Verbindungsdialog.
    /// Administrative Freigaben (C$, IPC$) bleiben außen vor.
    /// </summary>
    public Task<IReadOnlyList<string>> ListSharesAsync()
    {
        using var session = new Session(_login());
        List<string>? shares = null;

        var status = session.Ask(() =>
        {
            shares = session.Client.ListShares(out var answer);
            return answer;
        });

        if (status != NTStatus.STATUS_SUCCESS || shares is null)
        {
            throw new StorageException("share_list_failed", status.ToString());
        }

        return Task.FromResult<IReadOnlyList<string>>(shares.Where(share => !IsHiddenShare(share)).OrderBy(share => share).ToList());
    }

    /// <summary>
    /// Interner Pfad in die Schreibweise innerhalb der Freigabe übersetzen.
    /// Im Servermodus ist die Freigabe schon abgeschnitten, sonst gilt der Basispfad.
    /// </summary>
    private string Resolve(string? relativePath)
    {
        var (_, path) = Split(relativePath);

        // Im Servermodus steht jede Freigabe für sich - ein gemeinsamer Basispfad ergäbe dort keinen Sinn.
        var basePath = ServerMode ? string.Empty : _basePath;

        var combined = basePath.Length == 0
            ? path
            : path.Length == 0 ? basePath : $"{basePath}/{path}";

        return combined.Replace('/', '\\');
    }

    private static void Check(NTStatus status, string path)
    {
        switch (status)
        {
            case NTStatus.STATUS_SUCCESS:
                return;
            case NTStatus.STATUS_OBJECT_NAME_NOT_FOUND:
            case NTStatus.STATUS_OBJECT_PATH_NOT_FOUND:
            case NTStatus.STATUS_NO_SUCH_FILE:
                throw StorageException.NotFound(path);
            case NTStatus.STATUS_OBJECT_NAME_COLLISION:
                throw StorageException.Conflict(path);
            case NTStatus.STATUS_OBJECT_NAME_INVALID:
                // Zeichen wie ":" oder "?" nimmt Windows nicht an.
                throw StorageException.InvalidName(path);
            case NTStatus.STATUS_SHARING_VIOLATION:
            case NTStatus.STATUS_FILE_LOCK_CONFLICT:
            case NTStatus.STATUS_DELETE_PENDING:
                // Jemand anders hat die Datei offen, oder sie verschwindet, sobald er sie schließt.
                throw StorageException.Locked(path);
            case NTStatus.STATUS_DISK_FULL:
                throw StorageException.SpaceFull();
            case NTStatus.STATUS_ACCESS_DENIED:
            case NTStatus.STATUS_LOGON_FAILURE:
                throw StorageException.AccessDenied();
            default:
                throw new StorageException(IsSilence(status) ? "connection_failed" : "remote_error", status.ToString());
        }
    }

    /// <summary>So meldet SMBLibrary, dass keine Antwort kam: die Zeit war um, oder die Verbindung ist abgerissen.</summary>
    private static bool IsSilence(NTStatus status) => status is NTStatus.STATUS_IO_TIMEOUT or NTStatus.STATUS_INVALID_SMB;

    private static bool IsMissing(NTStatus status)
        => status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND
            or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND
            or NTStatus.STATUS_NO_SUCH_FILE;

    // ---------------------------------------------------------------- Platz

    /// <summary>Wie <see cref="IsAvailableAsync"/> auf einem eigenen Thread.</summary>
    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken = default) => Task.Run(GetSpace, cancellationToken);

    private StorageSpace? GetSpace()
    {
        // Im Servermodus gehört der Platz zu einer Freigabe, nicht zum Server.
        if (ServerMode)
        {
            return null;
        }

        using var session = Connect(string.Empty);

        FileSystemInformation? info = null;
        var status = session.Ask(() => session.Store.GetFileSystemInformation(out info, FileSystemInformationClass.FileFsFullSizeInformation));

        if (status != NTStatus.STATUS_SUCCESS || info is not FileFsFullSizeInformation size)
        {
            return null;
        }

        var unit = (long)size.SectorsPerAllocationUnit * size.BytesPerSector;

        return new StorageSpace(size.TotalAllocationUnits * unit, size.CallerAvailableAllocationUnits * unit);
    }

    // ---------------------------------------------------------------- Lesen

    /// <summary>
    /// SMBLibrary kennt nur Aufrufe, die warten. Auf einem eigenen Thread kann, wer fragt, früher aufgeben als sie - die Übersicht aller
    /// Speicherorte stünde sonst bei jedem stummen Server bis zur Grenze still.
    /// </summary>
    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.Run(IsAvailable, cancellationToken);

    private bool IsAvailable()
    {
        try
        {
            // Ohne feste Freigabe reicht die Anmeldung: erreichbar ist der Server.
            if (ServerMode)
            {
                using var login = new Session(_login());
                return true;
            }

            // So geöffnet wie für die Liste: bloß nachsehen darf auch, wem der Ordner verschlossen ist.
            using var session = Connect(string.Empty);
            session.CloseQuietly(OpenFolder(session, string.Empty));
            return true;
        }
        catch (StorageException)
        {
            return false;
        }
    }

    /// <summary>Was der Server über einen Eintrag sagt.</summary>
    private sealed record Found(FileAttributes Attributes, long Size, DateTime Modified, bool IsLink)
    {
        public bool IsDirectory => Attributes.HasFlag(FileAttributes.Directory);
    }

    /// <summary>
    /// Führt ein Eintrag mit dem Kennzeichen ReparsePoint woandershin? Das sagt erst seine Art: Junctions und symbolische Links haben darin
    /// dieses Bit, DFS-Ordner, Ordner von OneDrive und deduplizierte Dateien nicht.
    /// </summary>
    private static bool IsLink(uint tag) => (tag & 0x20000000) != 0;

    /// <summary>Ein Ordner, der vielleicht woandershin führt. Zum Löschen genügt das: was stimmt, zeigt der Versuch.</summary>
    private static bool IsMarkedFolder(FileAttributes attributes) => attributes.HasFlag(FileAttributes.Directory | FileAttributes.ReparsePoint);

    /// <summary>Sieht nach, was unter einem Namen steht. Null nur, wenn es ihn wirklich nicht gibt - jede andere Antwort ist ein Fehler, keine Lücke.</summary>
    /// <param name="itself">Bei einem Link er selbst statt dessen, wohin er führt.</param>
    private Found? Look(Session session, string path, bool itself = false)
    {
        var status = session.Open(out var handle, Resolve(path), ReadAttributes, SharedWithAll,
            CreateDisposition.FILE_OPEN, itself ? CreateOptions.FILE_OPEN_REPARSE_POINT : default);

        if (IsMissing(status))
        {
            return null;
        }

        Check(status, path);

        try
        {
            var basic = session.Describe<FileBasicInformation>(handle, FileInformationClass.FileBasicInformation, path);
            var standard = session.Describe<FileStandardInformation>(handle, FileInformationClass.FileStandardInformation, path);
            var isDirectory = basic.FileAttributes.HasFlag(FileAttributes.Directory);

            var isLink = basic.FileAttributes.HasFlag(FileAttributes.ReparsePoint)
                && IsLink(session.Describe<FileAttributeTagInformation>(handle, FileInformationClass.FileAttributeTagInformation, path).ReparsePointTag);

            return new Found(basic.FileAttributes, isDirectory ? 0 : standard.EndOfFile, basic.LastWriteTime.Time ?? DateTime.UtcNow, isLink);
        }
        finally
        {
            session.CloseQuietly(handle);
        }
    }

    public Task<StorageListing> ListAsync(string? relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        // Oberste Ebene ohne feste Freigabe: die Freigaben selbst sind die Ordner.
        if (ServerMode && normalized.Length == 0)
        {
            return ListSharesAsync().ContinueWith(task =>
            {
                var entries = task.Result
                    .Select(share => new StorageEntry(share, share, true, 0, DateTime.UtcNow))
                    .ToList();

                return new StorageListing(string.Empty, null, entries);
            }, cancellationToken, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        using var session = Connect(normalized);
        var entries = new List<StorageEntry>();

        foreach (var file in Children(session, normalized))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isDirectory = file.FileAttributes.HasFlag(FileAttributes.Directory);

            entries.Add(new StorageEntry(
                file.FileName,
                PathGuard.Combine(normalized, file.FileName),
                isDirectory,
                isDirectory ? 0 : file.EndOfFile,
                file.LastWriteTime,
                file.FileName.StartsWith('.'),
                // Mit dem Kennzeichen steht hier die Art, sonst die Länge der erweiterten Attribute.
                file.FileAttributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(file.EaSize)));
        }

        var sorted = entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Task.FromResult(new StorageListing(normalized, PathGuard.GetParent(normalized), sorted));
    }

    /// <summary>Öffnet einen Ordner, um seinen Inhalt zu lesen.</summary>
    private object OpenFolder(Session session, string path)
    {
        Check(session.Open(out var handle, Resolve(path), AccessMask.GENERIC_READ, SharedWithAll,
            CreateDisposition.FILE_OPEN, CreateOptions.FILE_DIRECTORY_FILE), path);

        return handle;
    }

    /// <summary>
    /// Was in einem Ordner ist, und die Nummern, die der Server Ordnern gibt (0: er gibt keine): seine eigene und die des Ordners darüber,
    /// wie der Server ihn sieht.
    /// </summary>
    private sealed record Folder(List<FileIdBothDirectoryInformation> Children, ulong Id, ulong Above)
    {
        /// <summary>Darüber liegt ein anderer Ordner als der, in dem er gefunden wurde: dann führte ein Link hierher.</summary>
        public bool IsSomewhereElse(ulong foundIn) => Above != 0 && foundIn != 0 && Above != foundIn;
    }

    public Task<bool> IsHiddenLinkAsync(string relativePath, bool alone, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0 || (ServerMode && !normalized.Contains('/')))
        {
            return Task.FromResult(false);
        }

        using var session = Connect(normalized);
        return Task.FromResult(IsHiddenLink(session, normalized, Read(session, normalized), alone));
    }

    private bool IsHiddenLink(Session session, string path, Folder folder, bool alone)
    {
        var above = Read(session, PathGuard.GetParent(path) ?? string.Empty);

        return folder.IsSomewhereElse(above.Id)
            || (alone && folder.Id != 0 && above.Children.Any(child => child.FileId == folder.Id
                && !string.Equals(child.FileName, path[(path.LastIndexOf('/') + 1)..], StringComparison.OrdinalIgnoreCase)));
    }

    private List<FileIdBothDirectoryInformation> Children(Session session, string path) => Read(session, path).Children;

    private Folder Read(Session session, string path)
    {
        var handle = OpenFolder(session, path);

        try
        {
            List<QueryDirectoryFileInformation> files = [];
            var status = session.Ask(() => session.Store.QueryDirectory(out files, handle, "*", FileInformationClass.FileIdBothDirectoryInformation));

            if (status != NTStatus.STATUS_NO_MORE_FILES)
            {
                Check(status, path);
            }

            var entries = files.OfType<FileIdBothDirectoryInformation>().ToList();

            return new Folder(
                entries.Where(file => file.FileName is not ("." or "..")).ToList(),
                entries.FirstOrDefault(file => file.FileName == ".")?.FileId ?? 0,
                entries.FirstOrDefault(file => file.FileName == "..")?.FileId ?? 0);
        }
        finally
        {
            session.CloseQuietly(handle);
        }
    }

    public Task<StorageEntry?> GetAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0)
        {
            return Task.FromResult<StorageEntry?>(new StorageEntry(string.Empty, string.Empty, true, 0, DateTime.UtcNow));
        }

        // Eine Freigabe selbst ist ein Ordner - nachsehen lässt sie sich nur in der Liste.
        if (ServerMode && !normalized.Contains('/'))
        {
            var vorhanden = ListSharesAsync().GetAwaiter().GetResult()
                .Any(share => string.Equals(share, normalized, StringComparison.OrdinalIgnoreCase));

            return Task.FromResult<StorageEntry?>(vorhanden
                ? new StorageEntry(normalized, normalized, true, 0, DateTime.UtcNow)
                : null);
        }

        using var session = Connect(normalized);

        if (Look(session, normalized) is not { } found)
        {
            return Task.FromResult<StorageEntry?>(null);
        }

        // Bei einem Link war das schon der Ordner dahinter. Dass er einer ist, sagt nur er selbst; steht dort gar kein Ordner, ist er es auch.
        var isLink = found.IsDirectory && Look(session, normalized, itself: true) is { } itself && (itself.IsLink || !itself.IsDirectory);

        return Task.FromResult<StorageEntry?>(ToEntry(found with { IsLink = isLink }, normalized));
    }

    private static StorageEntry ToEntry(Found found, string normalized)
    {
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        return new StorageEntry(name, normalized, found.IsDirectory, found.Size, found.Modified, name.StartsWith('.'), found.IsLink);
    }

    public Task<Stream> OpenReadAsync(string relativePath, long start, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var session = Connect(normalized);

        try
        {
            Check(session.Open(out var handle, Resolve(normalized), AccessMask.GENERIC_READ, ShareAccess.Read,
                CreateDisposition.FILE_OPEN, CreateOptions.FILE_NON_DIRECTORY_FILE), normalized);

            // Ohne die Länge gäbe es kein Zeichen dafür, dass alles gelesen ist: dann lieber gar nicht erst anfangen.
            var length = session.Describe<FileStandardInformation>(handle, FileInformationClass.FileStandardInformation, normalized).EndOfFile;

            return Task.FromResult<Stream>(new SmbReadStream(session, handle, normalized, length) { Position = start });
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    // ---------------------------------------------------------------- Schreiben

    public Task<Stream> OpenWriteAsync(string relativePath, bool overwrite, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        RequireInsideShare(normalized);
        var session = Connect(normalized);

        try
        {
            EnsureParent(session, normalized);

            // Ob der Name frei ist, entscheidet der Server beim Anlegen: zwischen Nachsehen und Schreiben kann ihn jemand nehmen.
            var status = session.Open(out var handle, Resolve(normalized), AccessMask.GENERIC_WRITE, ShareAccess.None,
                overwrite ? CreateDisposition.FILE_OVERWRITE_IF : CreateDisposition.FILE_CREATE, CreateOptions.FILE_NON_DIRECTORY_FILE);

            if (status == NTStatus.STATUS_FILE_IS_A_DIRECTORY)
            {
                throw StorageException.Conflict(normalized);
            }

            Check(status, normalized);

            return Task.FromResult<Stream>(new SmbWriteStream(session, handle, normalized));
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public Task<StorageEntry> CreateDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        RequireInsideShare(normalized);

        using var session = Connect(normalized);

        if (Look(session, normalized) is not null)
        {
            throw StorageException.Conflict(normalized);
        }

        EnsureParent(session, normalized);
        CreateDirectory(session, normalized);

        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        return Task.FromResult(new StorageEntry(name, normalized, true, 0, DateTime.UtcNow));
    }

    private void CreateDirectory(Session session, string path)
    {
        Check(session.Open(out var handle, Resolve(path), AccessMask.GENERIC_WRITE, ShareAccess.None,
            CreateDisposition.FILE_CREATE, CreateOptions.FILE_DIRECTORY_FILE), path);

        session.CloseQuietly(handle);
    }

    /// <summary>Legt fehlende Ordner an, von unten gesucht: meist fehlt keiner, und in den oberen darf nicht jedes Konto nachsehen.</summary>
    private void EnsureParent(Session session, string normalized)
    {
        if (PathGuard.GetParent(normalized) is not { Length: > 0 } parent || Look(session, parent) is not null)
        {
            return;
        }

        EnsureParent(session, parent);
        CreateDirectory(session, parent);
    }

    public Task<StorageEntry> RenameAsync(string relativePath, string newName, CancellationToken cancellationToken = default)
    {
        if (!PathGuard.IsValidName(newName))
        {
            throw StorageException.InvalidName(newName);
        }

        var normalized = PathGuard.Normalize(relativePath);
        var targetPath = PathGuard.Combine(PathGuard.GetParent(normalized), newName);

        return Task.FromResult(ToEntry(Move(normalized, targetPath, overwrite: false), targetPath));
    }

    public Task MoveAsync(string sourcePath, string targetPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        Move(PathGuard.Normalize(sourcePath), PathGuard.Normalize(targetPath), overwrite);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Verschieben in einem Zug klappt nur innerhalb einer Freigabe - ein Server
    /// kennt keinen Weg, eine Datei von einer Freigabe in die andere umzuhängen.
    /// </summary>
    public bool CanMove(string sourcePath, string targetPath)
        => !ServerMode || string.Equals(Split(sourcePath).Share, Split(targetPath).Share, StringComparison.OrdinalIgnoreCase);

    /// <returns>Der Eintrag, wie er vorher war.</returns>
    private Found Move(string sourcePath, string targetPath, bool overwrite)
    {
        RequireInsideShare(sourcePath);
        RequireInsideShare(targetPath);

        // Umbenennen geht nur innerhalb derselben Freigabe; über Freigaben hinweg
        // kopiert und löscht der Auftrag stattdessen (siehe CanMove).
        if (!CanMove(sourcePath, targetPath))
        {
            throw StorageException.InvalidPath(targetPath);
        }

        using var session = Connect(sourcePath);

        var source = Look(session, sourcePath, itself: true) ?? throw StorageException.NotFound(sourcePath);

        // Nur anders geschrieben ("foto.jpg", "Foto.jpg"): dem neuen Namen steht der Eintrag selbst im Weg, und nachsehen fände immer ihn.
        // Heißt doch schon ein anderer so, lehnt der Server ab - ersetzt wird dabei nie etwas.
        var onlyCase = sourcePath != targetPath && string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase);

        if (!onlyCase
            && Look(session, targetPath, itself: true) is { } target
            && (!overwrite || target.IsDirectory || source.IsDirectory))
        {
            throw StorageException.Conflict(targetPath);
        }

        EnsureParent(session, targetPath);

        // Nur das Recht zu löschen, mehr braucht Umbenennen nicht: Vollzugriff hat ein Konto mit "Ändern" nicht.
        Check(OpenItself(session, out var handle, sourcePath, source.IsDirectory), sourcePath);

        try
        {
            var rename = new FileRenameInformationType2
            {
                FileName = Resolve(targetPath),
                ReplaceIfExists = overwrite && !onlyCase
            };

            Check(session.Ask(() => session.Store.SetFileInformation(handle, rename)), targetPath);
        }
        finally
        {
            session.CloseQuietly(handle);
        }

        return source;
    }

    /// <summary>
    /// Öffnet einen Eintrag, um ihn von seinem Platz zu nehmen. Wie Windows selbst mit FILE_OPEN_REPARSE_POINT: sonst träfe es bei einer Junction
    /// den Ordner, auf den sie zeigt - auch außerhalb der Freigabe.
    /// </summary>
    private NTStatus OpenItself(Session session, out object handle, string path, bool isDirectory)
        => session.Open(out handle, Resolve(path), AccessMask.DELETE, ShareAccess.None, CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_OPEN_REPARSE_POINT | (isDirectory ? CreateOptions.FILE_DIRECTORY_FILE : default));

    public Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        RequireInsideShare(normalized);

        if (normalized.Length == 0)
        {
            throw StorageException.InvalidPath(normalized);
        }

        using var session = Connect(normalized);

        if (Look(session, normalized, itself: true) is not { IsDirectory: true } found)
        {
            throw StorageException.NotFound(normalized);
        }

        // Eine Junction ist selbst immer leer; hier zählt, was dahinter zu sehen ist.
        if (IsMarkedFolder(found.Attributes) && Children(session, normalized).Count > 0)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(TryRemove(session, normalized, isDirectory: true));
    }

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0)
        {
            throw StorageException.InvalidPath(normalized);
        }

        RequireInsideShare(normalized);

        using var session = Connect(normalized);
        var found = Look(session, normalized, itself: true) ?? throw StorageException.NotFound(normalized);
        Remove(session, normalized, found.Attributes, null);

        return Task.CompletedTask;
    }

    /// <param name="foundIn">Die Nummer des Ordners, in dem der Eintrag steht; null bei dem, den jemand ausgewählt hat.</param>
    private void Remove(Session session, string path, FileAttributes attributes, ulong? foundIn)
    {
        var isDirectory = attributes.HasFlag(FileAttributes.Directory);

        // Eine Junction geht selbst weg, und was dahinter liegt, bleibt. Nur wenn sie dem Server "nicht leer" ist, war es doch ein richtiger
        // Ordner: das Kennzeichen tragen auch die von OneDrive.
        if (IsMarkedFolder(attributes) && TryRemove(session, path, isDirectory))
        {
            return;
        }

        if (isDirectory)
        {
            var folder = Read(session, path);

            // Ein Link auf der Platte eines Samba-Servers sieht aus wie ein Ordner. Was dahinter liegt, soll niemand verlieren - und ihn selbst
            // löscht Samba nur, wenn dahinter nichts ist.
            if (folder.Children.Count > 0 && (foundIn is { } parent ? folder.IsSomewhereElse(parent) : IsHiddenLink(session, path, folder, alone: true)))
            {
                throw new StorageException("access_denied", $"\"{path}\" is linked with another folder on the server and can only be deleted there.");
            }

            // SMB löscht nur leere Ordner, also erst den Inhalt.
            foreach (var child in folder.Children)
            {
                Remove(session, PathGuard.Combine(path, child.FileName), child.FileAttributes, folder.Id);
            }
        }

        if (!TryRemove(session, path, isDirectory))
        {
            throw new StorageException("remote_error", $"The folder is still not empty: {path}");
        }
    }

    /// <summary>False, wenn ein Ordner stehen bleibt, weil noch etwas darin ist.</summary>
    private bool TryRemove(Session session, string path, bool isDirectory)
    {
        Check(OpenItself(session, out var handle, path, isDirectory), path);

        try
        {
            var status = session.Ask(() => session.Store.SetFileInformation(handle, new FileDispositionInformation { DeletePending = true }));

            if (status == NTStatus.STATUS_DIRECTORY_NOT_EMPTY)
            {
                return false;
            }

            Check(status, path);
            return true;
        }
        finally
        {
            session.CloseQuietly(handle);
        }
    }

    // ---------------------------------------------------------------- Ströme

    private sealed class SmbReadStream : Stream
    {
        private readonly Session _session;
        private readonly object _handle;
        private readonly string _path;
        private readonly int _chunk;
        private long _position;

        public SmbReadStream(Session session, object handle, string path, long length)
        {
            _session = session;
            _handle = handle;
            _path = path;
            Length = length;
            _chunk = session.Client.MaxReadSize is > 0 and var size ? (int)size : 64 * 1024;
        }

        public override bool CanRead => true;
        // Gelesen wird ohnehin mit Angabe der Stelle - so kostet ein Bereich aus der Mitte nur sich selbst.
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length { get; }

        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new IOException("Negative position.");
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Nicht über das Dateiende hinaus lesen - manche Server beenden dabei die Verbindung.
            var remaining = Length - _position;

            if (remaining <= 0 || count == 0)
            {
                return 0;
            }

            var wanted = (int)Math.Min(Math.Min(count, _chunk), remaining);
            byte[]? data = null;
            Check(_session.Ask(() => _session.Store.ReadFile(out data, _handle, _position, wanted)), _path);

            // Vor der bekannten Länge ist die Datei nicht zu Ende: 0 zu melden machte aus einer halben eine ganze, und Verschieben löschte dann das Original.
            if (data is null or { Length: 0 })
            {
                throw new StorageException("connection_failed", $"The remote share sent only {_position} of {Length} bytes: {_path}");
            }

            Buffer.BlockCopy(data, 0, buffer, offset, data.Length);
            _position += data.Length;

            return data.Length;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset
        };

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _session.CloseQuietly(_handle);
                _session.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class SmbWriteStream : Stream
    {
        private readonly Session _session;
        private readonly object _handle;
        private readonly string _path;
        private readonly int _chunk;
        private long _position;
        private bool _failed;
        private bool _closed;

        public SmbWriteStream(Session session, object handle, string path)
        {
            _session = session;
            _handle = handle;
            _path = path;
            _chunk = session.Client.MaxWriteSize is > 0 and var size ? (int)size : 64 * 1024;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _position;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            var written = 0;

            while (written < count)
            {
                var size = Math.Min(_chunk, count - written);
                var slice = new byte[size];
                Buffer.BlockCopy(buffer, offset + written, slice, 0, size);

                var bytes = WriteBlock(slice);
                _position += bytes;
                written += bytes;
            }
        }

        private int WriteBlock(byte[] block)
        {
            var bytes = 0;
            _failed = true;
            Check(_session.Ask(() => _session.Store.WriteFile(out bytes, _handle, _position, block)), _path);

            if (bytes <= 0)
            {
                throw new StorageException("remote_error", "The remote share accepted no data.");
            }

            _failed = false;
            return bytes;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;

                try
                {
                    if (_failed)
                    {
                        // Der Fehler ist schon gemeldet; einer beim Schließen verdeckte ihn nur.
                        _session.CloseQuietly(_handle);
                    }
                    else
                    {
                        // Mancher Server sagt erst jetzt, dass etwas nicht angekommen ist.
                        Check(_session.Close(_handle), _path);
                    }
                }
                finally
                {
                    _session.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}

using System.Net.Sockets;
using System.Text.RegularExpressions;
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

        // FluentFTP hielte Namen wie "50%.pdf", "a;b" oder "Bericht..pdf" für einen Angriff. Was wirklich nicht geht, weist Resolve ab;
        // nur der Zeilenumbruch bleibt auch hier verboten, denn dahinter begänne ein neuer Befehl.
        client.Config.SanitizeUrlEncoding = false;
        client.Config.SanitizeTraversal = false;
        client.Config.SanitizeControlChars = false;
        client.Config.SanitizeUnicodeSpoofing = false;

        try
        {
            await client.Connect(cancellationToken);

            // Bis dahin gilt ASCII, und mancher Server zählt für SIZE dann die Zeilenenden doppelt.
            await client.Execute("TYPE I", cancellationToken);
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
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Any(char.IsControl))
        {
            throw StorageException.InvalidName(NameOf(normalized));
        }

        // FluentFTP schneidet Leerzeichen am Ende ab: aus "a.txt " würde "a.txt" - und die falsche Datei gelöscht.
        if (!RemotePath.TryResolve(_basePath, relativePath, out var full) || char.IsWhiteSpace(full[^1]))
        {
            throw StorageException.InvalidPath(normalized);
        }

        return full;
    }

    /// <summary>Der volle Pfad eines Eintrags, der gelöscht werden soll - der Speicherort selbst ist keiner.</summary>
    private string ResolveEntry(string relativePath)
        => PathGuard.Normalize(relativePath) is { Length: > 0 } normalized ? Resolve(normalized) : throw StorageException.InvalidPath(string.Empty);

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

        var (size, modified, isLink) = await DetailsAsync(client, remote, isDirectory, cancellationToken);

        return new StorageEntry(NameOf(normalized), normalized, isDirectory, size, modified, NameOf(normalized).StartsWith('.'), isLink);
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

        var isTaken = await client.FileExists(target, cancellationToken);

        if (await client.DirectoryExists(target, cancellationToken) || (isTaken && (isDirectory || !overwrite)))
        {
            throw StorageException.Conflict(PathGuard.Normalize(targetPath));
        }

        // Viele Server ersetzen die Datei dabei selbst, in einem Zug.
        var answer = await RenameToAsync(client, source, target, cancellationToken);

        if (answer.Success)
        {
            return;
        }

        if (!isTaken)
        {
            throw new FtpCommandException(answer);
        }

        await ReplaceAsync(client, source, target);
    }

    /// <summary>
    /// Für Server, die nicht auf einen vergebenen Namen umbenennen: die alte Datei tritt beiseite und kommt zurück, wenn die neue ihren
    /// Platz nicht einnimmt. Abbrechen lässt sich das nicht mehr - dazwischen stünde am Ziel nichts.
    /// </summary>
    private static async Task ReplaceAsync(AsyncFtpClient client, string source, string target)
    {
        var aside = $"{ParentOf(target).TrimEnd('/')}/.{Guid.NewGuid():N}.matfile-old";
        Ensure(await RenameToAsync(client, target, aside, CancellationToken.None));

        try
        {
            Ensure(await RenameToAsync(client, source, target, CancellationToken.None));
        }
        catch
        {
            // Steht das Ziel doch da, ging nur die Antwort verloren.
            if (!await client.FileExists(target))
            {
                Ensure(await RenameToAsync(client, aside, target, CancellationToken.None));
                throw;
            }
        }

        try
        {
            await CommandAsync(client, "DELE", aside, CancellationToken.None);
        }
        catch (Exception exception) when (StorageFailure.CodeOf(exception) is not null)
        {
            // Die neue Datei steht. Bleibt die alte unter ihrem versteckten Namen liegen, ist trotzdem verschoben.
        }
    }

    public async Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var remote = ResolveEntry(relativePath);
        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        // Ob etwas darin ist, entscheidet der Server im selben Zug: zwischen Nachsehen und Löschen käme sonst noch eine Datei dazu.
        var refusal = await CommandAsync(client, "RMD", remote, cancellationToken);

        if (refusal.Success)
        {
            return true;
        }

        var folder = await LookIntoAsync(client, remote, cancellationToken);

        if (folder is { Entries.Count: > 0 })
        {
            return false;
        }

        throw folder is null && (await FindAsync(client, remote, cancellationToken)).Entry is null
            ? StorageException.NotFound(PathGuard.Normalize(relativePath))
            : new FtpCommandException(refusal);
    }

    public async Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var remote = ResolveEntry(relativePath);
        using var lease = Connect(cancellationToken);
        var client = lease.Client;

        if (await RemoveAsync(client, remote, cancellationToken) is not { } refusal)
        {
            return;
        }

        var (entry, parents) = await FindAsync(client, remote, cancellationToken);

        if (entry is null
            && !await client.DirectoryExists(remote, cancellationToken)
            && !await client.FileExists(remote, cancellationToken))
        {
            throw StorageException.NotFound(PathGuard.Normalize(relativePath));
        }

        await DeleteFolderAsync(client, remote, entry, parents, refusal, cancellationToken);
    }

    /// <summary>
    /// Löscht den Eintrag selbst, nie etwas darin: DELE eine Datei oder einen Link, RMD einen leeren Ordner. Unter Windows lehnt DELE auch den
    /// Link auf einen Ordner ab, und nichts verrät ihn dort - RMD entfernt ihn aber, ohne sein Ziel anzurühren.
    /// </summary>
    /// <returns>Null, wenn der Eintrag weg ist, sonst die Ablehnung.</returns>
    private static async Task<FtpReply?> RemoveAsync(AsyncFtpClient client, string path, CancellationToken cancellationToken)
    {
        var refusal = await CommandAsync(client, "DELE", path, cancellationToken);
        return refusal.Success || (await CommandAsync(client, "RMD", path, cancellationToken)).Success ? null : refusal;
    }

    /// <summary>
    /// Löscht einen Ordner mit allem darin, nachdem er sich selbst nicht löschen ließ. Hinein geht es nur, wenn es wirklich ein Ordner ist,
    /// sonst bleibt es bei der Ablehnung. Zwei Zeichen verraten einen Link: eine Liste nennt ihn so, oder man steht nach dem Betreten woanders.
    /// Unerkannt bleibt er nur, wo der Server beides verschweigt (Windows, ProFTPD mit "ShowSymlinks off") und zugleich das Recht fehlt, ihn zu
    /// löschen: dann unterscheidet ihn nichts mehr von einem Ordner.
    /// </summary>
    /// <param name="listed">Der Eintrag, wie ihn der Ordner darüber auflistet.</param>
    /// <param name="parents">Wo der Ordner darüber wirklich liegt, siehe <see cref="PlacesOf"/>.</param>
    private static async Task DeleteFolderAsync(
        AsyncFtpClient client, string path, FtpListItem? listed, List<string> parents, FtpReply refusal, CancellationToken cancellationToken)
    {
        if (listed?.Type != FtpObjectType.Directory
            || await LookIntoAsync(client, path, cancellationToken) is not { } folder
            || !parents.Any(parent => folder.Places.Contains($"{parent}/{NameOf(path)}")))
        {
            throw new FtpCommandException(refusal);
        }

        foreach (var child in folder.Entries)
        {
            var childPath = $"{path}/{ListedName(child)}";

            if (await RemoveAsync(client, childPath, cancellationToken) is { } answer)
            {
                await DeleteFolderAsync(client, childPath, child, folder.Places, answer, cancellationToken);
            }
        }

        Ensure(await CommandAsync(client, "RMD", path, cancellationToken));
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

        var item = await DescribeAsync(client, remote, cancellationToken);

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

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string ParentOf(string remote) => remote.LastIndexOf('/') is > 0 and var cut ? remote[..cut] : "/";

    /// <summary>
    /// Ein Befehl mit genau diesem Pfad. Die Aufrufe von FluentFTP schneiden Leerzeichen am Ende ab und träfen einen anderen Eintrag.
    /// </summary>
    private static Task<FtpReply> CommandAsync(AsyncFtpClient client, string command, string path, CancellationToken cancellationToken)
    {
        // Namen kommen auch aus den Listen des Servers, und ein Umbruch begänne einen neuen Befehl.
        return path.AsSpan().ContainsAny('\r', '\n')
            ? throw StorageException.InvalidName(NameOf(path))
            : client.Execute($"{command} {path}", cancellationToken);
    }

    private static void Ensure(FtpReply reply)
    {
        if (!reply.Success)
        {
            throw new FtpCommandException(reply);
        }
    }

    /// <summary>Benennt um und gibt zurück, was der Server zum neuen Namen sagt. Lehnt er schon den alten ab, liegt es nicht am Ziel.</summary>
    private static async Task<FtpReply> RenameToAsync(AsyncFtpClient client, string from, string to, CancellationToken cancellationToken)
    {
        Ensure(await CommandAsync(client, "RNFR", from, cancellationToken));
        return await CommandAsync(client, "RNTO", to, cancellationToken);
    }

    /// <summary>
    /// Betritt einen Ordner und sagt, wo man dort steht und was darin ist, auch Namen mit Punkt. Null, wenn sich der Pfad nicht betreten lässt.
    /// Aufgelistet wird von innen: einen Pfad hinter LIST liest mancher Server als Muster, und FluentFTP schneidet Leerzeichen davon ab.
    /// </summary>
    private static async Task<(List<string> Places, List<FtpListItem> Entries)?> LookIntoAsync(
        AsyncFtpClient client, string path, CancellationToken cancellationToken)
    {
        var before = await client.GetWorkingDirectory(cancellationToken);

        if (!(await CommandAsync(client, "CWD", path, cancellationToken)).Success)
        {
            return null;
        }

        try
        {
            var places = PlacesOf(await client.Execute("PWD", cancellationToken));
            var entries = await ListHereAsync(client, path, FtpListOption.Auto, cancellationToken);

            if (client.HasFeature(FtpCapability.MLST))
            {
                // Namen und Arten stehen dann in MLSD. Einen Link nennt mancher Server dort aber wie sein Ziel oder gar nicht, erst LIST zeigt ihn.
                foreach (var link in await ListHereAsync(client, path, FtpListOption.ForceList, cancellationToken))
                {
                    if (link.Type == FtpObjectType.Link)
                    {
                        MarkLink(entries, link);
                    }
                }
            }

            return (places, entries);
        }
        finally
        {
            // Stünde die Verbindung noch in einem Ordner, der gleich gelöscht wird, fände FluentFTP später nicht dorthin zurück.
            if (client.IsConnected)
            {
                await CommandAsync(client, "CWD", before, CancellationToken.None);
            }
        }
    }

    /// <summary>Was in dem Ordner ist, in dem die Verbindung gerade steht.</summary>
    private static async Task<List<FtpListItem>> ListHereAsync(
        AsyncFtpClient client, string path, FtpListOption kind, CancellationToken cancellationToken)
    {
        var items = await client.GetListing(path, kind | FtpListOption.AllFiles | FtpListOption.NoPath, cancellationToken);

        if (items.Length == 0)
        {
            // Nicht jeder Server kennt "-a".
            items = await client.GetListing(path, kind | FtpListOption.NoPath, cancellationToken);
        }

        return items.Where(item => item.Name is not ("." or "..")).ToList();
    }

    /// <summary>
    /// Überträgt einen Link aus LIST auf die Einträge aus MLSD. Gesucht wird in der ganzen Zeile: enthält die Gruppe ein Leerzeichen
    /// ("domain users"), liest FluentFTP den Namen falsch. Passen mehrere Namen, ist es der längste - "Fotos" steckt auch in "Alle Fotos".
    /// </summary>
    private static void MarkLink(List<FtpListItem> entries, FtpListItem link)
    {
        if (entries.Where(entry => link.Input.Contains($" {entry.Name} -> ")).MaxBy(entry => entry.Name.Length) is { } same)
        {
            same.Type = FtpObjectType.Link;
        }
        else
        {
            entries.Add(link);
        }
    }

    /// <summary>
    /// Der Ordner aus der Antwort auf PWD, ohne Schrägstrich am Ende. Ein Anführungszeichen im Namen steht dort doppelt, bei Pure-FTPd aber
    /// einfach, und dann ist nicht zu erkennen, welches das letzte ist: deshalb jede Lesart, die möglich ist.
    /// </summary>
    private static List<string> PlacesOf(FtpReply reply)
    {
        var message = reply.Message ?? string.Empty;
        var start = message.IndexOf('"') + 1;

        return Regex.Matches(message, "\"(?= |$)")
            .Where(end => end.Index >= start)
            .Select(end => message[start..end.Index].TrimEnd('/'))
            .SelectMany(place => new[] { place, place.Replace("\"\"", "\"") })
            .ToList();
    }

    /// <summary>Der Eintrag, wie ihn der Ordner darüber auflistet - ein Link bleibt dabei ein Link -, und wo dieser Ordner wirklich liegt.</summary>
    private static async Task<(FtpListItem? Entry, List<string> Parents)> FindAsync(
        AsyncFtpClient client, string remote, CancellationToken cancellationToken)
    {
        var folder = await LookIntoAsync(client, ParentOf(remote), cancellationToken);
        return (folder?.Entries.FirstOrDefault(item => ListedName(item) == NameOf(remote)), folder?.Places ?? []);
    }

    /// <summary>
    /// Der Name mit den Leerzeichen am Rand: der Parser für LIST schneidet sie ab, und in der Liste stünde der Name eines anderen
    /// Eintrags. Der für MLSD lässt sie stehen und behält die Zeile nicht.
    /// </summary>
    private static string ListedName(FtpListItem item)
    {
        if (item.Input is not { } line || item.Type == FtpObjectType.Link || !line.TrimEnd().EndsWith(item.Name, StringComparison.Ordinal))
        {
            return item.Name;
        }

        var start = line.TrimEnd().Length - item.Name.Length;

        // Vor dem Namen steht genau ein Leerzeichen, jedes weitere gehört zu ihm. So streng ist nur das Unix-Format (nur dort gibt es
        // Rechte); Windows füllt seine Spalten auf.
        var leading = item.RawPermissions is null ? 0 : Math.Max(0, start - line[..start].TrimEnd(' ').Length - 1);
        return line[(start - leading)..];
    }

    /// <summary>Was der Server über einen Eintrag sagt: mit MLST er selbst, sonst die Zeile aus der Liste seines Ordners.</summary>
    private static async Task<FtpListItem?> DescribeAsync(AsyncFtpClient client, string remote, CancellationToken cancellationToken)
        => client.HasFeature(FtpCapability.MLST)
            ? await client.GetObjectInfo(remote, false, cancellationToken)
            : (await client.GetListing(ParentOf(remote), cancellationToken)).FirstOrDefault(item => ListedName(item) == NameOf(remote));

    /// <summary>
    /// Größe und Stand aus derselben Quelle wie die Liste: SIZE kennt nicht jeder Server, und MDTM nennt Sekunden, die der Liste fehlen.
    /// SIZE und MDTM bleiben für das, was dort nicht steht (Namen mit Punkt), und für Links, deren Größe dort die ihres Textes ist.
    /// </summary>
    private static async Task<(long Size, DateTime Modified, bool IsLink)> DetailsAsync(
        AsyncFtpClient client, string remote, bool isDirectory, CancellationToken cancellationToken)
    {
        FtpListItem? item = null;

        try
        {
            item = await DescribeAsync(client, remote, cancellationToken);
        }
        catch (FtpCommandException)
        {
            // Der Ordner darüber lässt sich nicht auflisten.
        }

        var isLink = item?.Type == FtpObjectType.Link;

        if (item is not null && !isLink)
        {
            return (isDirectory ? 0 : Math.Max(0, item.Size), ModifiedOf(item.Modified), false);
        }

        var size = isDirectory ? 0 : await client.GetFileSize(remote, -1, cancellationToken);
        return (Math.Max(0, size), await SafeModifiedAsync(client, remote, cancellationToken), isLink);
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
    /// danach in den Pool zurück. Am Ende zählt das Urteil des Servers: beim Schreiben, ob alles angekommen ist, beim Lesen, ob das alles war.
    /// </summary>
    private sealed class ClientStream : Stream
    {
        private readonly ConnectionPool<AsyncFtpClient>.Lease _lease;
        private readonly Stream _inner;
        private readonly TimeSpan? _confirmLimit;
        private readonly CancellationToken _cancellation;
        private bool _closed;

        /// <summary>Das Ende beim Lesen: einmal festgestellt, gilt es auch für jedes weitere Lesen.</summary>
        private Task? _end;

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

        // Nach dem letzten Byte ist die Datenverbindung zu, lesen lässt sich dieser Strom aber weiter - es kommt nur nichts mehr.
        public override bool CanRead => _confirmLimit is null && !_closed;
        public override bool CanSeek => false;
        public override bool CanWrite => _confirmLimit is not null && !_closed;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken);

            if (read == 0 && buffer.Length > 0)
            {
                await (_end ??= EndAsync(cancellationToken));
            }

            return read;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await _inner.WriteAsync(buffer, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or SocketException && !cancellationToken.IsCancellationRequested)
            {
                // Der Server hat mittendrin aufgelegt. Warum, sagt seine letzte Antwort - eine volle Platte ist keine Störung.
                await CloseAsync(TimeSpan.FromMilliseconds(_lease.Client.Config.ReadTimeout));
                throw;
            }
        }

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

        /// <param name="confirmLimit">Weniger Geduld als sonst, wenn die Antwort schon da sein müsste.</param>
        private async Task CloseAsync(TimeSpan? confirmLimit = null)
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
                    await ConfirmAsync(confirmLimit ?? limit);
                }
                else if (_end is null ? !IsComplete : !_end.IsCompletedSuccessfully)
                {
                    // Wer vorher aufhört, wartet auf keine Antwort. Weil sie noch kommen kann, taugt die Verbindung dann nicht mehr -
                    // auch nicht für einen Abschied, auf dessen Antwort FluentFTP warten würde.
                    _lease.Broken = true;
                    _lease.Client.Config.DisconnectWithQuit = false;
                }
            }
            finally
            {
                _lease.Dispose();
            }
        }

        /// <summary>Kam alles, was SIZE angekündigt hat? Ohne diese Angabe (0) weiß das nur die letzte Antwort.</summary>
        private bool IsComplete => _inner.Length > 0 && _inner.Position >= _inner.Length;

        /// <summary>
        /// Gibt ein Server mittendrin auf, schließt er die Datenverbindung genauso wie nach dem letzten Byte. Ob die Datei zu Ende ist, sagen nur
        /// ihre Länge und die letzte Antwort - ohne beide gälte eine halbe Datei als ganze.
        /// </summary>
        private async Task EndAsync(CancellationToken cancellationToken)
        {
            if (_inner.Position < _inner.Length)
            {
                throw new StorageException("connection_failed", $"The transfer ended after {_inner.Position} of {_inner.Length} bytes.");
            }

            // Erst schließen, dann lesen: mit TLS wartet mancher Server vor seiner Antwort auf das Ende dieser Seite.
            await _inner.DisposeAsync();
            FtpReply reply;

            try
            {
                reply = await _lease.Client.GetReply(cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                if (IsComplete)
                {
                    // Dauert eine Übertragung lange, vergisst mancher Router die stille Verbindung, auf der diese Antwort käme. Gefehlt hat nichts.
                    _lease.Broken = true;
                    return;
                }

                throw new StorageException("connection_failed", exception.Message);
            }

            if (reply.Type != FtpResponseType.PositiveCompletion)
            {
                throw new StorageException("connection_failed", $"{reply.Code} {reply.ErrorMessage}");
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

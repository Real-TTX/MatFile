using System.Buffers;
using System.Text.Json;
using MatFile.Web.Data;
using MatFile.Web.Storage;

namespace MatFile.Web.Services;

public record UploadSession(
    Guid Id,
    long UserId,
    long RootId,
    string Path,
    string Name,
    long Size,
    bool Overwrite)
{
    /// <summary>
    /// Von der Schnittstelle für Apps: die Größe gilt genau, ein Stück darf doppelt kommen, und nach dem Abschluss bleibt diese Notiz
    /// stehen, bis der Upload abläuft - geht die Antwort verloren, fragt die App noch einmal.
    /// </summary>
    public bool ForApp { get; init; }

    /// <summary>Ist der Name vergeben, bekommt die Datei den nächsten freien ("Angebot (2).pdf").</summary>
    public bool KeepBoth { get; init; }

    /// <summary>Der Name, den die Datei gerade bekommen sollte. Ging die Antwort darauf verloren, erkennt der nächste Versuch sie wieder.</summary>
    public string? MovingTo { get; init; }

    /// <summary>Wo die fertige Datei liegt; null, solange der Upload läuft.</summary>
    public string? StoredPath { get; init; }
}

/// <summary>Wie weit ein Upload ist und wie lange er noch aufgehoben wird.</summary>
public record UploadState(Guid Id, long Size, long Received, DateTime ExpiresUtc);

/// <summary>
/// Upload in Teilstücken, für die Seiten und für die Apps. Die Teile landen unter /data/temp/uploads und werden erst
/// am Ende in den Zielordner geschrieben - ein abgebrochener Upload lässt sich fortsetzen.
/// </summary>
public sealed class UploadService
{
    /// <summary>So lange nach dem letzten Stück wird ein Upload aufgehoben.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private readonly MatFilePaths _paths;
    private readonly StorageRootService _roots;
    private readonly MatFileConfigStore _config;
    private readonly UploadLocks _locks;
    private readonly FileWriter _writer;
    private readonly FolderLists _lists;
    private readonly ILogger<UploadService> _logger;

    public UploadService(
        MatFilePaths paths,
        StorageRootService roots,
        MatFileConfigStore config,
        UploadLocks locks,
        FileWriter writer,
        FolderLists lists,
        ILogger<UploadService> logger)
    {
        _paths = paths;
        _roots = roots;
        _config = config;
        _locks = locks;
        _writer = writer;
        _lists = lists;
        _logger = logger;
        Directory.CreateDirectory(UploadDirectory);
    }

    /// <summary>Höchstgröße in Byte, oder 0 wenn keine Grenze gesetzt ist.</summary>
    public long MaxBytes => Math.Max(0, _config.Settings.MaxUploadMegabytes) * 1024L * 1024L;

    private string UploadDirectory => Path.Combine(_paths.TempDirectory, "uploads");

    private string PartFile(Guid id) => Path.Combine(UploadDirectory, $"{id:N}.part");

    private string MetaFile(Guid id) => Path.Combine(UploadDirectory, $"{id:N}.json");

    private string DraftFile(Guid id) => MetaFile(id) + ".new";

    // ---------------------------------------------------------------- Beginnen

    public async Task<UploadSession> BeginAsync(
        long userId, long rootId, string? path, string name, long size, bool overwrite, bool forApp = false, bool keepBoth = false)
    {
        var session = new UploadSession(Guid.NewGuid(), userId, rootId, PathGuard.Normalize(path), FileNames.Clean(name), size, overwrite)
        {
            ForApp = forApp,
            KeepBoth = keepBoth
        };

        await CheckAsync(session);
        await SaveAsync(session);
        await using (File.Create(PartFile(session.Id)))
        {
        }

        return session;
    }

    /// <summary>Recht, Name und Größe vor dem ersten Byte - sonst liegt erst alles im Zwischenspeicher, bevor es scheitert.</summary>
    private async Task<(StorageRoot Root, IStorageProvider Provider)> CheckAsync(UploadSession session)
    {
        var opened = await OpenAsync(session);

        if (!PathGuard.IsValidName(session.Name))
        {
            throw StorageException.InvalidName(session.Name);
        }

        if (MaxBytes > 0 && session.Size > MaxBytes)
        {
            throw TooLarge();
        }

        var targetPath = PathGuard.Combine(session.Path, session.Name);

        if (!session.Overwrite && !session.KeepBoth && await opened.Provider.GetAsync(targetPath) is not null)
        {
            throw StorageException.Conflict(targetPath);
        }

        return opened;
    }

    /// <summary>Für einen neuen Namen genügt das Recht hochzuladen; eine vorhandene Datei zu ersetzen ändert sie, wie im Editor.</summary>
    private async Task<(StorageRoot Root, IStorageProvider Provider)> OpenAsync(UploadSession session)
    {
        var (root, provider, rights) = await _roots.OpenAsync(session.UserId, session.RootId)
                                       ?? throw new StorageException("root_not_found", "Storage location not found.");

        return rights.CanUpload && (rights.CanWrite || !session.Overwrite) ? (root, provider) : throw StorageException.AccessDenied();
    }

    // ---------------------------------------------------------------- Teilstücke

    /// <summary>Ein Teilstück der Seiten: passt die Stelle nicht, geschieht nichts, und der Browser bekommt die tatsächliche.</summary>
    public async Task<long> AppendAsync(Guid uploadId, long userId, long offset, Stream body, CancellationToken cancellationToken)
    {
        using var held = await _locks.EnterAsync(LockOf(uploadId), cancellationToken);
        var session = await LoadAsync(uploadId, userId);
        var length = ReceivedOf(uploadId);

        if (offset != length)
        {
            return length;
        }

        try
        {
            await WriteAsync(uploadId, body, session.Size > 0 ? session.Size : long.MaxValue, cancellationToken);
        }
        catch (StorageException)
        {
            // Mehr als angekündigt oder erlaubt: dieser Upload wird nichts mehr.
            Cleanup(uploadId);
            throw;
        }

        return ReceivedOf(uploadId);
    }

    /// <summary>
    /// Ein Teilstück einer App: was davon schon da ist, wird überlesen, der Rest angehängt - so schadet ein zweites Mal nicht, und ein halb
    /// angekommenes Stück wird vollständig. Nur eine Lücke geht nicht.
    /// </summary>
    public async Task<UploadState> AppendPieceAsync(Guid uploadId, long userId, long offset, Stream body, CancellationToken cancellationToken)
    {
        using var held = await _locks.EnterAsync(LockOf(uploadId), cancellationToken);
        var session = await LoadAsync(uploadId, userId, forApp: true);
        await OpenAsync(session);

        if (session.StoredPath is null)
        {
            var length = ReceivedOf(uploadId);
            if (offset < 0 || offset > length)
            {
                throw new StorageException("upload_gap", $"{length} bytes arrived so far.");
            }

            await body.SkipAsync(length - offset, cancellationToken);
            await WriteAsync(uploadId, body, session.Size, cancellationToken);
        }

        return StateOf(session);
    }

    public async Task<UploadState> StateAsync(Guid uploadId, long userId)
        => StateOf(await FindAsync(uploadId, userId));

    /// <summary>Der Upload einer App; ein fremder ist für sie keiner.</summary>
    public async Task<UploadSession> FindAsync(Guid uploadId, long userId)
    {
        var session = await LoadAsync(uploadId, userId, forApp: true);
        await OpenAsync(session);
        return session;
    }

    private UploadState StateOf(UploadSession session) => new(
        session.Id,
        session.Size,
        session.StoredPath is null ? ReceivedOf(session.Id) : session.Size,
        ExpiryOf(session.Id));

    /// <summary>
    /// Hängt den Datenstrom an, höchstens bis zu dieser Größe. Kommt mehr, ist nichts davon angekommen; bricht er ab, bleibt stehen,
    /// was da ist.
    /// </summary>
    private async Task WriteAsync(Guid uploadId, Stream body, long size, CancellationToken cancellationToken)
    {
        var limit = MaxBytes > 0 ? Math.Min(size, MaxBytes) : size;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

        try
        {
            await using var stream = new FileStream(PartFile(uploadId), FileMode.Append, FileAccess.Write, FileShare.Read,
                bufferSize: 0, useAsync: true);
            var start = stream.Position;

            for (int read; (read = await body.ReadAsync(buffer, cancellationToken)) > 0;)
            {
                if (stream.Position + read > limit)
                {
                    stream.SetLength(start);
                    throw limit < size ? TooLarge() : new StorageException("size_exceeded", "More data was sent than announced.");
                }

                // Was schon gelesen ist, kommt auch an, selbst wenn die Verbindung gerade endet.
                await stream.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---------------------------------------------------------------- Abschließen

    /// <summary>
    /// Schreibt die Datei in ihren Ordner. Ist es so weit, bricht nichts mehr ab: ein geschlossener Tab oder ein ungeduldiger Proxy soll nicht
    /// kosten, was schon ganz da ist. Eine App muss vorher alles geschickt haben und darf nach einer verlorenen Antwort noch einmal
    /// fragen: sie bekommt dieselbe Datei.
    /// </summary>
    public async Task<StorageEntry> FinishAsync(Guid uploadId, long userId, CancellationToken cancellationToken, bool forApp = false)
    {
        using var held = await _locks.EnterAsync(LockOf(uploadId), cancellationToken);
        var session = await LoadAsync(uploadId, userId, forApp);
        var (root, provider) = await OpenAsync(session);

        if (session.StoredPath is { } path)
        {
            return await provider.GetAsync(path, cancellationToken) ?? throw StorageException.NotFound(path);
        }

        if (forApp && ReceivedOf(uploadId) != session.Size)
        {
            throw new StorageException("upload_incomplete", "Bytes are missing.");
        }

        var entry = await StoreAsync(provider, root, session);

        if (forApp)
        {
            await SaveAsync(session with { StoredPath = entry.Path });
            Delete(PartFile(uploadId));
        }
        else
        {
            Cleanup(uploadId);
        }

        return entry;
    }

    /// <summary>
    /// Eine Datei in einem Zug. Auch sie geht über den Zwischenspeicher: bricht die Verbindung ab, liegt im Ordner keine halbe Datei.
    /// <paramref name="length"/> ist die angekündigte Größe, wenn es eine gibt.
    /// </summary>
    public async Task<StorageEntry> SaveAtOnceAsync(
        long userId, long rootId, string? path, string name, bool keepBoth, Stream body, long? length, long limit, CancellationToken cancellationToken)
    {
        if (length > limit)
        {
            throw TooLarge();
        }

        var session = new UploadSession(Guid.NewGuid(), userId, rootId, PathGuard.Normalize(path), name, length ?? 0, false) { ForApp = true, KeepBoth = keepBoth };
        var (root, provider) = await CheckAsync(session);
        using var held = await _locks.EnterAsync(LockOf(session.Id), cancellationToken);

        try
        {
            try
            {
                await WriteAsync(session.Id, body, limit, cancellationToken);
            }
            catch (StorageException exception) when (exception.Code == "size_exceeded")
            {
                throw TooLarge();
            }

            if (length is { } announced && ReceivedOf(session.Id) != announced)
            {
                throw new StorageException("body_incomplete", "The body does not have the announced length.");
            }

            return await StoreAsync(provider, root, session);
        }
        finally
        {
            Cleanup(session.Id);
        }
    }

    /// <summary>
    /// Bringt den fertigen Teil an seinen Platz. Kommt von hier ein Eintrag, liegt dort alles - erst dann darf der Teil weg, er ist bis dahin
    /// die einzige ganze Kopie.
    /// </summary>
    private async Task<StorageEntry> StoreAsync(IStorageProvider provider, StorageRoot root, UploadSession session)
    {
        var targetPath = PathGuard.Combine(session.Path, session.Name);

        try
        {
            if (session.Overwrite)
            {
                await using var part = OpenPart(session.Id);
                return await _writer.ReplaceAsync(provider, root, targetPath, part);
            }

            return _locks.RefusesRename(root)
                ? await NameAsync(provider, root, null, targetPath, session)
                : await StoreHiddenAsync(provider, root, session, targetPath);
        }
        finally
        {
            _lists.Drop(session.RootId, targetPath);
        }
    }

    /// <summary>Erst unter einem versteckten Namen: im Ordner erscheint die Datei fertig, und was nach einem Fehler weg muss, gehört sicher uns.</summary>
    private async Task<StorageEntry> StoreHiddenAsync(IStorageProvider provider, StorageRoot root, UploadSession session, string targetPath)
    {
        var hiddenPath = PathGuard.Combine(session.Path, FileWriter.HiddenName(session.Id));

        // Beim letzten Versuch blieb offen, ob die Datei ihren Namen noch bekommen hat.
        if (session.MovingTo is { } before
            && await provider.GetAsync(hiddenPath) is null
            && await provider.GetAsync(before) is { } there
            && await FileWriter.IsWholeAsync(provider, there, ReceivedOf(session.Id)))
        {
            return there;
        }

        try
        {
            // Der Name gehört diesem Upload allein: was dort liegt, ist der Rest eines abgebrochenen Versuchs.
            await CopyAsync(session.Id, provider, hiddenPath, overwrite: true);
            await FileWriter.CheckArrivedAsync(provider, hiddenPath, ReceivedOf(session.Id));
            return await NameAsync(provider, root, hiddenPath, targetPath, session);
        }
        catch
        {
            if (await _writer.RemoveAsync(provider, hiddenPath) == FileWriter.Removal.Done)
            {
                await NoteMoveAsync(session, null);
            }

            throw;
        }
    }

    private async Task CopyAsync(Guid uploadId, IStorageProvider provider, string path, bool overwrite)
    {
        await using var part = OpenPart(uploadId);
        await _writer.CopyAsync(provider, path, overwrite, part, part.Length, CancellationToken.None);
    }

    private FileStream OpenPart(Guid uploadId) => new(PartFile(uploadId), FileMode.Open, FileAccess.Read, FileShare.Read,
        bufferSize: 64 * 1024, useAsync: true);

    /// <summary>
    /// Gibt der Datei ihren Namen. Wer dabei zu spät kommt, bekommt den nächsten freien oder einen Konflikt - nie die Datei eines anderen.
    /// Ohne <paramref name="hiddenPath"/> wird sie gleich unter diesem Namen geschrieben.
    /// </summary>
    private async Task<StorageEntry> NameAsync(
        IStorageProvider provider, StorageRoot root, string? hiddenPath, string targetPath, UploadSession session)
    {
        using var held = await _locks.EnterAsync($"names:{session.RootId}:{session.Path}", CancellationToken.None);

        for (var attempt = 1; ; attempt++)
        {
            var path = session.KeepBoth ? await FileOperationService.UniquePathAsync(provider, targetPath, CancellationToken.None) : targetPath;

            if (!session.KeepBoth && await provider.GetAsync(path) is not null)
            {
                throw StorageException.Conflict(path);
            }

            if (hiddenPath is null)
            {
                return await StoreDirectlyAsync(provider, session, path);
            }

            await NoteMoveAsync(session, path);

            try
            {
                await provider.MoveAsync(hiddenPath, path, overwrite: false);
            }
            catch (Exception exception)
            {
                var there = await provider.GetAsync(path);

                if (there is null)
                {
                    _logger.LogWarning(exception, "Speicherort {RootId} benennt nicht um; die Datei wird gleich unter ihrem Namen geschrieben", session.RootId);
                    var removal = await _writer.RemoveAsync(provider, hiddenPath);
                    await NoteMoveAsync(session, null);
                    var entry = await StoreDirectlyAsync(provider, session, path);

                    // Eine Störung ist beim nächsten Mal vorbei.
                    if (FileWriter.RefusesMove(exception))
                    {
                        _locks.RenameRefused(root, forGood: removal == FileWriter.Removal.Refused);
                    }

                    return entry;
                }

                // Umbenannt, nur die Antwort ging verloren.
                if (await FileWriter.IsWholeAsync(provider, there, ReceivedOf(session.Id)) && await provider.GetAsync(hiddenPath) is null)
                {
                    return there;
                }

                // Hat jemand anders den Namen gerade eben genommen? Jede Gegenstelle meldet das auf ihre Art.
                if (!session.KeepBoth || attempt == 20)
                {
                    throw StorageException.Conflict(path);
                }

                continue;
            }

            return await FileWriter.RequireArrivedAsync(provider, path, ReceivedOf(session.Id));
        }
    }

    /// <summary>
    /// Für Gegenstellen, die Dateien annehmen, aber nicht umbenennen. Weg kommt danach nur, was weniger ist als der Teil: das hat dieser Versuch
    /// hinterlassen. Alles andere kann inzwischen jemand anderem gehören.
    /// </summary>
    private async Task<StorageEntry> StoreDirectlyAsync(IStorageProvider provider, UploadSession session, string path)
    {
        await CopyAsync(session.Id, provider, path, overwrite: false);
        var size = ReceivedOf(session.Id);

        try
        {
            return await FileWriter.RequireArrivedAsync(provider, path, size);
        }
        catch
        {
            await _writer.RemoveRestAsync(provider, path, size, isComplete: true);
            throw;
        }
    }

    /// <summary>Nur für Uploads, nach denen noch einmal gefragt werden kann.</summary>
    private Task NoteMoveAsync(UploadSession session, string? path)
        => File.Exists(MetaFile(session.Id)) ? SaveAsync(session with { MovingTo = path }) : Task.CompletedTask;

    // ---------------------------------------------------------------- Aufgeben und Aufräumen

    public async Task AbortAsync(Guid uploadId, long userId, bool forApp = false)
    {
        using var held = await _locks.EnterAsync(LockOf(uploadId), CancellationToken.None);
        await LoadAsync(uploadId, userId, forApp);
        Cleanup(uploadId);
    }

    /// <summary>Räumt weg, was seit 24 Stunden niemand angefasst hat - auch was die Seiten liegen ließen. Liefert die Zahl der Uploads.</summary>
    public int CleanExpired()
    {
        var removed = 0;
        var ids = Directory.EnumerateFiles(UploadDirectory)
            .Select(file => Guid.TryParseExact(Path.GetFileName(file).Split('.')[0], "N", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        foreach (var id in ids)
        {
            // In diesen Upload wird gerade geschrieben.
            using var held = _locks.TryEnter(LockOf(id));

            if (held is not null && ExpiryOf(id) <= DateTime.UtcNow)
            {
                Cleanup(id);
                removed++;
            }
        }

        return removed;
    }

    private static string LockOf(Guid uploadId) => $"upload:{uploadId:N}";

    private long ReceivedOf(Guid uploadId) => new FileInfo(PartFile(uploadId)) is { Exists: true } part ? part.Length : 0;

    private DateTime ExpiryOf(Guid uploadId)
    {
        // Für eine Datei, die es nicht gibt, liefert .NET das Jahr 1601.
        var part = File.GetLastWriteTimeUtc(PartFile(uploadId));
        var meta = File.GetLastWriteTimeUtc(MetaFile(uploadId));
        return (part > meta ? part : meta) + Lifetime;
    }

    /// <summary>In einem Zug ersetzt: wer gleichzeitig nach dem Stand fragt, liest nie eine halbe Notiz.</summary>
    private async Task SaveAsync(UploadSession session)
    {
        await File.WriteAllTextAsync(DraftFile(session.Id), JsonSerializer.Serialize(session));
        File.Move(DraftFile(session.Id), MetaFile(session.Id), overwrite: true);
    }

    private async Task<UploadSession> LoadAsync(Guid uploadId, long userId, bool forApp = false)
    {
        var metaFile = MetaFile(uploadId);

        if (!File.Exists(metaFile) || ExpiryOf(uploadId) <= DateTime.UtcNow)
        {
            throw UploadNotFound();
        }

        var session = JsonSerializer.Deserialize<UploadSession>(await File.ReadAllTextAsync(metaFile)) ?? throw UploadNotFound();

        if (session.ForApp != forApp || (forApp && session.UserId != userId))
        {
            throw UploadNotFound();
        }

        return session.UserId == userId ? session : throw StorageException.AccessDenied();
    }

    private static StorageException UploadNotFound() => new("upload_not_found", "Upload session not found.");

    private StorageException TooLarge() => new("upload_too_large", $"The file exceeds the limit of {_config.Settings.MaxUploadMegabytes} MB.");

    private void Cleanup(Guid uploadId)
    {
        Delete(PartFile(uploadId));
        Delete(MetaFile(uploadId));
        Delete(DraftFile(uploadId));
    }

    private void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "Temporäre Uploaddatei konnte nicht gelöscht werden: {File}", file);
        }
    }
}

/// <summary>Räumt stündlich die Uploads weg, die niemand zu Ende gebracht hat.</summary>
public sealed class UploadSweeper(IServiceScopeFactory scopes, ILogger<UploadSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));

        try
        {
            do
            {
                Sweep();
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Beim Herunterfahren ist das der normale Weg hier heraus.
        }
    }

    private void Sweep()
    {
        try
        {
            using var scope = scopes.CreateScope();
            var removed = scope.ServiceProvider.GetRequiredService<UploadService>().CleanExpired();
            if (removed > 0)
            {
                logger.LogInformation("{Count} liegen gebliebene Uploads entfernt", removed);
            }
        }
        catch (Exception exception)
        {
            // Das Aufräumen darf den Dienst nie beenden; in einer Stunde kommt der nächste Versuch.
            logger.LogWarning(exception, "Liegen gebliebene Uploads konnten nicht entfernt werden");
        }
    }
}

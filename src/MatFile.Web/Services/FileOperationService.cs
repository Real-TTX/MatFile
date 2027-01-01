using System.IO.Compression;
using System.Text.Json;
using MatFile.Web.Data;
using MatFile.Web.Storage;
using Microsoft.EntityFrameworkCore;

namespace MatFile.Web.Services;

/// <summary>
/// Dateioperationen mit Rechteprüfung. Kurze Aktionen laufen sofort,
/// länger dauernde (Kopieren, Verschieben, Löschen, Packen, Entpacken) als Job.
/// </summary>
public sealed class FileOperationService
{
    /// <summary>
    /// So viele Dateien werden beim Verschieben auf einmal mit der Liste ihres Ordners verglichen, bevor sie gelöscht werden. Einzeln nachzufragen
    /// kostet manchen Server jedes Mal die ganze Liste; bei sehr vielen läge der Vergleich lange zurück, bis die letzte an der Reihe ist.
    /// </summary>
    private const int ComparedAtOnce = 200;

    /// <summary>So heißen Archive im Zwischenspeicher, solange aus ihnen entpackt wird.</summary>
    private const string ExtractPrefix = "extract-";

    private readonly MatFileDbContext _db;
    private readonly StorageRootService _roots;
    private readonly JobService _jobs;
    private readonly FolderLists _lists;
    private readonly FileWriter _writer;
    private readonly MatFilePaths _paths;
    private readonly ILogger<FileOperationService> _logger;

    public FileOperationService(
        MatFileDbContext db,
        StorageRootService roots,
        JobService jobs,
        FolderLists lists,
        FileWriter writer,
        MatFilePaths paths,
        ILogger<FileOperationService> logger)
    {
        _db = db;
        _roots = roots;
        _jobs = jobs;
        _lists = lists;
        _writer = writer;
        _paths = paths;
        _logger = logger;
    }

    private record Access(StorageRoot Root, IStorageProvider Provider, RootPermissions Permissions);

    private async Task<Access> RequireAsync(long userId, long rootId, Func<RootPermissions, bool> check)
    {
        var opened = await _roots.OpenAsync(userId, rootId);
        if (opened is not { } value)
        {
            throw new StorageException("root_not_found", "Storage location not found.");
        }

        if (!check(value.Permissions))
        {
            throw StorageException.AccessDenied();
        }

        return new Access(value.Root, value.Provider, value.Permissions);
    }

    // ---------------------------------------------------------------- Sofortige Aktionen

    /// <param name="device">Das Gerät, von dem die Aktion kommt, für das Protokoll; null: der Browser.</param>
    public async Task<StorageEntry> CreateFolderAsync(long userId, long rootId, string? parentPath, string name, string? device = null)
    {
        var access = await RequireAsync(userId, rootId, p => p.CanWrite);
        name = FileNames.Clean(name);

        if (!PathGuard.IsValidName(name))
        {
            throw StorageException.InvalidName(name);
        }

        var entry = await access.Provider.CreateDirectoryAsync(PathGuard.Combine(parentPath, name));
        await LogAsync(userId, "CreateFolder", rootId, entry.Path, OfDevice(device));
        return entry;
    }

    /// <summary>Legt eine leere Datei an - der Inhalt kommt danach über den Editor.</summary>
    public async Task<StorageEntry> CreateFileAsync(long userId, long rootId, string? parentPath, string name)
    {
        var access = await RequireAsync(userId, rootId, p => p.CanWrite);
        name = FileNames.Clean(name);

        if (!PathGuard.IsValidName(name))
        {
            throw StorageException.InvalidName(name);
        }

        var path = PathGuard.Combine(parentPath, name);

        if (await access.Provider.GetAsync(path) is not null)
        {
            throw StorageException.Conflict(path);
        }

        // overwrite: false meldet der Provider selbst als Konflikt, falls jemand zuvorkommt.
        await using (await access.Provider.OpenWriteAsync(path, overwrite: false))
        {
            // Eine neue Datei beginnt leer.
        }

        var entry = await access.Provider.GetAsync(path)
                    ?? new StorageEntry(name, path, false, 0, DateTime.UtcNow, false, false);

        await LogAsync(userId, "CreateFile", rootId, entry.Path);
        return entry;
    }

    /// <summary>
    /// Rechte eines Eintrags. Kann das Protokoll keine (SMB, WebDAV, Windows), kommt null -
    /// der Dialog zeigt den Abschnitt dann gar nicht erst an.
    /// </summary>
    public async Task<(StoragePermissions? Permissions, bool CanChange)> GetPermissionsAsync(
        long userId, long rootId, string path)
    {
        var access = await RequireAsync(userId, rootId, p => p.CanRead);

        if (access.Provider is not IPermissionStorage storage)
        {
            return (null, false);
        }

        var permissions = await storage.GetPermissionsAsync(path);
        return (permissions, permissions is not null && access.Permissions.CanWrite);
    }

    public async Task SetPermissionsAsync(long userId, long rootId, string path, int mode)
    {
        var access = await RequireAsync(userId, rootId, p => p.CanWrite);

        if (access.Provider is not IPermissionStorage storage)
        {
            throw new StorageException("permissions_unsupported", "This storage type has no POSIX permissions.");
        }

        if (!PermissionMode.IsValid(mode))
        {
            throw new StorageException("invalid_mode", "Permissions must be between 000 and 777.");
        }

        await storage.SetPermissionsAsync(path, mode);
        await LogAsync(userId, "Permissions", rootId, PathGuard.Normalize(path),
            new { mode = PermissionMode.ToText(mode) });
    }

    public async Task<StorageEntry> RenameAsync(long userId, long rootId, string path, string newName, string? device = null)
    {
        var access = await RequireAsync(userId, rootId, p => p.CanWrite);
        path = PathGuard.Normalize(path);
        newName = FileNames.Clean(newName);

        if (!PathGuard.IsValidName(newName))
        {
            throw StorageException.InvalidName(newName);
        }

        // Derselbe Name, nur vielleicht anders zusammengesetzt: für die Person ist nichts zu tun.
        if (FileNames.Composed(NameOf(path)) == newName)
        {
            return await access.Provider.GetAsync(path) ?? throw StorageException.NotFound(path);
        }

        var entry = await RenameEntryAsync(access.Provider, path, newName, _logger);
        await LogAsync(userId, "Rename", rootId, entry.Path, OfDevice(device));
        return entry;
    }

    /// <summary>
    /// Auch aus "foto.jpg" darf "Foto.jpg" werden. Wo Groß- und Kleinschreibung nicht zählt (SMB, Windows), steht dem neuen Namen
    /// der Eintrag selbst im Weg - dann geht es über einen Zwischennamen.
    /// </summary>
    public static async Task<StorageEntry> RenameEntryAsync(IStorageProvider provider, string path, string newName, ILogger logger)
    {
        try
        {
            return await provider.RenameAsync(path, newName);
        }
        catch (StorageException exception) when (exception.Code == "conflict")
        {
            var parent = PathGuard.GetParent(path);
            var oldName = NameOf(path);

            if (!string.Equals(FileNames.Composed(oldName), newName, StringComparison.OrdinalIgnoreCase)
                || (await provider.ListAsync(parent)).Entries.Any(entry => entry.Name == newName))
            {
                throw;
            }

            var between = $".{Guid.NewGuid():N}.matfile-rename";
            await provider.RenameAsync(path, between);

            try
            {
                return await provider.RenameAsync(PathGuard.Combine(parent, between), newName);
            }
            catch
            {
                if (await RenameBackAsync(provider, parent, between, oldName, newName, logger) is { } renamed)
                {
                    return renamed;
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Der zweite Schritt ist gescheitert: der Eintrag soll nicht unter dem Zwischennamen bleiben, auch wenn die Verbindung gerade weg ist.
    /// Liefert ihn unter dem neuen Namen, falls nur die Antwort verloren ging.
    /// </summary>
    private static async Task<StorageEntry?> RenameBackAsync(
        IStorageProvider provider, string? parent, string between, string oldName, string newName, ILogger logger)
    {
        for (var pause = TimeSpan.FromMilliseconds(500); ; pause *= 2)
        {
            try
            {
                // Vorher gab es hier keinen Eintrag, der genau so heißt.
                if ((await provider.ListAsync(parent)).Entries.FirstOrDefault(entry => entry.Name == newName) is { } renamed)
                {
                    return renamed;
                }

                await provider.RenameAsync(PathGuard.Combine(parent, between), oldName);
                return null;
            }
            catch (Exception exception)
            {
                if (pause > TimeSpan.FromSeconds(2))
                {
                    logger.LogError(exception, "Umbenennen abgebrochen: {Path} heißt jetzt {Hidden}", PathGuard.Combine(parent, oldName), between);
                    return null;
                }
            }

            await Task.Delay(pause);
        }
    }

    /// <summary>Löscht einen Eintrag sofort, für immer. Ordner mit viel Inhalt gehören in einen Job.</summary>
    public async Task DeleteAsync(long userId, long rootId, string path, string? device = null)
    {
        var access = await RequireAsync(userId, rootId, p => p.CanDelete);

        await access.Provider.DeleteAsync(path);
        await LogAsync(userId, "Delete", rootId, path, OfDevice(device));
    }

    // ---------------------------------------------------------------- Jobs anlegen

    public async Task<JobTask> EnqueueDeleteAsync(long userId, long rootId, string[] paths, string? device = null)
    {
        await RequireAsync(userId, rootId, p => p.CanDelete);
        return await _jobs.CreateAsync(_db, userId, JobType.Delete, new JobPayload(rootId, paths, Device: device));
    }

    public async Task<JobTask> EnqueueTransferAsync(
        long userId, long sourceRootId, string[] paths, long targetRootId, string targetPath, bool move, bool overwrite)
    {
        await RequireAsync(userId, sourceRootId, p => MayTake(p, move, sourceRootId != targetRootId));
        await RequireAsync(userId, targetRootId, p => p.CanWrite);

        return await _jobs.CreateAsync(_db, userId, move ? JobType.Move : JobType.Copy,
            new JobPayload(sourceRootId, paths, targetRootId, targetPath, null, overwrite));
    }

    /// <summary>In einem anderen Speicherort gelten andere Rechte: was dorthin geht, ist aus der Hand gegeben wie ein Download.</summary>
    private static bool MayTake(RootPermissions rights, bool move, bool elsewhere)
        => rights.CanRead && (!move || rights.CanDelete) && (!elsewhere || rights.CanDownload);

    public async Task<JobTask> EnqueueCompressAsync(
        long userId, long rootId, string[] paths, string targetPath, string targetName)
    {
        await RequireAsync(userId, rootId, p => p.CanRead && p.CanWrite);
        targetName = FileNames.Clean(targetName);

        if (!PathGuard.IsValidName(targetName))
        {
            throw StorageException.InvalidName(targetName);
        }

        return await _jobs.CreateAsync(_db, userId, JobType.Zip,
            new JobPayload(rootId, paths, rootId, targetPath, targetName.Trim()));
    }

    public async Task<JobTask> EnqueueExtractAsync(long userId, long rootId, string path, string targetPath)
    {
        await RequireAsync(userId, rootId, p => p.CanRead && p.CanWrite);
        return await _jobs.CreateAsync(_db, userId, JobType.Unzip,
            new JobPayload(rootId, [path], rootId, targetPath));
    }

    // ---------------------------------------------------------------- Jobs abfragen

    /// <summary>
    /// Jobs des Benutzers, neueste zuerst - und alle, die noch warten oder laufen, auch wenn viele neuere dazugekommen sind:
    /// sonst erführe die Oberfläche nie, dass ein langer Job fertig ist.
    /// </summary>
    public async Task<List<JobView>> RecentJobsAsync(long userId, int take = 20)
    {
        var own = _db.JobTask.AsNoTracking().Where(j => j.UserId == userId);
        var newest = await own.OrderByDescending(j => j.Id).Take(take).ToListAsync();
        var active = await own.Where(j => j.Status == JobStatus.Pending || j.Status == JobStatus.Running).ToListAsync();

        return newest.Concat(active).DistinctBy(j => j.Id).OrderByDescending(j => j.Id).Select(JobService.ToView).ToList();
    }

    /// <summary>Ein Job des Benutzers mit seinem Stand von jetzt; ein fremder ist keiner.</summary>
    public Task<JobTask?> FindJobAsync(long userId, Guid token)
        => _db.JobTask.AsNoTracking().FirstOrDefaultAsync(j => j.Token == token && j.UserId == userId);

    /// <summary>
    /// Bricht einen Job des Benutzers ab: ein wartender wird verworfen, ein laufender angehalten.
    /// False, wenn es diesen Job für den Benutzer nicht gibt.
    /// </summary>
    public async Task<bool> CancelJobAsync(long userId, Guid token)
    {
        var job = await _db.JobTask.FirstOrDefaultAsync(j => j.Token == token && j.UserId == userId);
        if (job is null)
        {
            return false;
        }

        if (job.Status == JobStatus.Pending)
        {
            job.Status = JobStatus.Cancelled;
            job.FinishedDate = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        else
        {
            _jobs.Cancel(job.Id);
        }

        return true;
    }

    // ---------------------------------------------------------------- Jobs ausführen

    public async Task ExecuteAsync(JobTask job, Func<int, int, Task> report, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<JobPayload>(job.PayloadJson ?? "{}")
                      ?? throw new StorageException("invalid_job", "Job payload is missing.");

        try
        {
            switch (job.JobType)
            {
                case JobType.Delete:
                    await RunDeleteAsync(job.UserId, payload, report, cancellationToken);
                    break;
                case JobType.Copy:
                case JobType.Move:
                    await RunTransferAsync(job, payload, job.JobType == JobType.Move, report, cancellationToken);
                    break;
                case JobType.Zip:
                    job.ResultPath = await RunCompressAsync(job.UserId, payload, report, cancellationToken);
                    break;
                case JobType.Unzip:
                    job.ResultPath = await RunExtractAsync(job.UserId, payload, report, cancellationToken);
                    break;
                default:
                    throw new StorageException("unsupported_job", $"Job type {job.JobType} is not supported.");
            }
        }
        finally
        {
            // Auch was auf halbem Weg endet, hat schon etwas geändert.
            foreach (var path in payload.Paths)
            {
                _lists.Drop(payload.SourceRootId, path);
            }

            _lists.Drop(payload.TargetRootId, payload.TargetPath);
        }
    }

    private async Task RunDeleteAsync(long userId, JobPayload payload, Func<int, int, Task> report, CancellationToken ct)
    {
        var access = await RequireAsync(userId, payload.SourceRootId, p => p.CanDelete);

        var total = payload.Paths.Length;
        var done = 0;

        foreach (var path in payload.Paths)
        {
            ct.ThrowIfCancellationRequested();
            await access.Provider.DeleteAsync(path, ct);
            await LogAsync(userId, "Delete", payload.SourceRootId, path, OfDevice(payload.Device));
            await report(++done, total);
        }
    }

    private async Task RunTransferAsync(
        JobTask job, JobPayload payload, bool move, Func<int, int, Task> report, CancellationToken ct)
    {
        var source = await RequireAsync(job.UserId, payload.SourceRootId, p => MayTake(p, move, payload.SourceRootId != payload.TargetRootId));
        var target = await RequireAsync(job.UserId, payload.TargetRootId, p => p.CanWrite);

        var (items, isGone) = await TransferAsync((source.Root, source.Provider), (target.Root, target.Provider), payload, move, report, ct);

        foreach (var (from, to) in items)
        {
            await LogAsync(job.UserId, move ? "Move" : "Copy", target.Root.Id, to, from);
        }

        if (!isGone)
        {
            throw new StorageException("source_kept", "Something at the source changed, was added or could not be deleted; it was kept.");
        }
    }

    /// <summary>Kopiert oder verschiebt zwischen zwei Speicherorten. Liefert, was wohin kam, und ob an der Quelle nichts davon stehen blieb.</summary>
    public async Task<(List<(string From, string To)> Items, bool IsGone)> TransferAsync(
        (StorageRoot Root, IStorageProvider Provider) source,
        (StorageRoot Root, IStorageProvider Provider) target,
        JobPayload payload,
        bool move,
        Func<int, int, Task> report,
        CancellationToken ct)
    {
        // Erst zählen, damit der Fortschritt stimmt.
        var items = new List<(StorageEntry Entry, string TargetPath, bool InOneStep)>();
        var sameRoot = source.Root.Id == target.Root.Id;

        foreach (var path in payload.Paths)
        {
            ct.ThrowIfCancellationRequested();

            var entry = await source.Provider.GetAsync(path, ct)
                        ?? throw StorageException.NotFound(path);

            var name = entry.Name;
            var destination = PathGuard.Combine(payload.TargetPath, name);

            // In denselben Ordner kopieren erzeugt eine Kopie mit neuem Namen.
            if (!payload.Overwrite)
            {
                destination = await UniquePathAsync(target.Provider, destination, ct);
            }

            var inOneStep = move && sameRoot && source.Provider.CanMove(entry.Path, destination);

            // Ein Link, der nur seinen Platz wechselt, nimmt nichts mit: er darf auch in den Ordner, auf den er zeigt.
            if (IsInsideItself(source.Root, entry.Path, target.Root, destination, followLinks: !(inOneStep && entry.IsSymlink)))
            {
                throw new StorageException("target_inside_source", "The target folder is inside the source folder.");
            }

            items.Add((entry, destination, inOneStep));
        }

        var plan = new TransferPlan();
        var folders = new Dictionary<string, ILookup<string, StorageEntry>>();

        foreach (var (entry, destination, inOneStep) in items)
        {
            if (inOneStep)
            {
                plan.Steps.Add(token => source.Provider.MoveAsync(entry.Path, destination, payload.Overwrite, token));
                continue;
            }

            await BuildCopyPlanAsync(source.Provider, target.Provider, move ? await ItselfAsync(entry) : entry, destination, payload.Overwrite, move, plan, ct);
        }

        var total = Math.Max(1, plan.Steps.Count + plan.Taken.Count);
        var done = 0;

        foreach (var step in plan.Steps)
        {
            ct.ThrowIfCancellationRequested();
            await step(ct);
            await report(++done, total);
        }

        // Was kopiert wurde - über Speicherorte hinweg oder über Freigabegrenzen -
        // verschwindet an der Quelle erst, wenn das Kopieren durch ist.
        var isGone = await RemoveTakenAsync(source.Provider, plan.Taken, () => report(++done, total), ct);

        return (items.Select(item => (item.Entry.Path, item.TargetPath)).ToList(), isGone);

        // Zu einem Pfad beschreibt mancher Server das Ziel eines Links. Dass es einer ist, sagt nur die Liste - und dann bleibt, was dahinter liegt.
        async Task<StorageEntry> ItselfAsync(StorageEntry entry)
        {
            var parent = ParentOf(entry);

            if (!folders.TryGetValue(parent, out var folder))
            {
                folders[parent] = folder = await ReadFolderAsync(source.Provider, parent, ct);
            }

            return folder[entry.Name].FirstOrDefault() is { } listed
                ? listed with { IsDirectory = entry.IsDirectory, IsSymlink = listed.IsSymlink || (entry.IsDirectory && await source.Provider.IsHiddenLinkAsync(entry.Path, alone: true, ct)) }
                : entry;
        }
    }

    /// <summary>
    /// Löscht an der Quelle genau das, was kopiert wurde: erst Dateien und Links, dann die Ordner von innen nach außen. False, wenn dort etwas
    /// bleibt, weil es sich inzwischen geändert hat, dazugekommen ist oder sich nicht löschen lässt.
    /// </summary>
    private static async Task<bool> RemoveTakenAsync(IStorageProvider source, List<StorageEntry> taken, Func<Task> advance, CancellationToken ct)
    {
        var isGone = true;

        foreach (var entries in taken.Where(entry => !IsFolder(entry)).GroupBy(ParentOf).SelectMany(folder => folder.Chunk(ComparedAtOnce)))
        {
            ILookup<string, StorageEntry>? folder = null;

            foreach (var entry in entries)
            {
                await RemoveAsync(async () =>
                {
                    folder ??= await ReadFolderAsync(source, ParentOf(entry), ct);

                    // Mancher FTP-Server verschweigt in der Liste Namen mit einem Punkt davor.
                    var now = folder[entry.Name].FirstOrDefault() ?? await source.GetAsync(entry.Path, ct) ?? throw StorageException.NotFound(entry.Path);

                    if (!IsUnchanged(entry, now))
                    {
                        return false;
                    }

                    await source.DeleteAsync(entry.Path, ct);
                    return true;
                });
            }
        }

        foreach (var folder in taken.Where(IsFolder).Reverse())
        {
            await RemoveAsync(() => source.DeleteEmptyDirectoryAsync(folder.Path, ct));
        }

        return isGone;

        async Task RemoveAsync(Func<Task<bool>> remove)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                isGone &= await remove();
            }
            catch (Exception exception) when (StorageFailure.CodeOf(exception) == "not_found")
            {
                // Das hat schon jemand anders gelöscht.
            }
            catch (Exception exception) when (StorageFailure.CodeOf(exception) is "locked" or "access_denied" or "read_only")
            {
                // Dieser eine Eintrag bleibt, etwa weil ihn jemand offen hat; für die übrigen heißt das nichts.
                isGone = false;
            }

            await advance();
        }
    }

    /// <summary>Ein Link auf einen Ordner zählt nicht: er verschwindet selbst, wie eine Datei.</summary>
    private static bool IsFolder(StorageEntry entry) => entry is { IsDirectory: true, IsSymlink: false };

    /// <summary>Von einem Link auf einen Ordner zählt nur, dass er noch einer ist.</summary>
    private static bool IsUnchanged(StorageEntry before, StorageEntry now)
        => before.IsDirectory ? now.IsSymlink : !now.IsDirectory && now.Size == before.Size && now.ModifiedDate == before.ModifiedDate;

    private async Task<string> RunCompressAsync(long userId, JobPayload payload, Func<int, int, Task> report, CancellationToken ct)
    {
        var access = await RequireAsync(userId, payload.SourceRootId, p => p.CanRead && p.CanWrite);

        var name = payload.TargetName!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? payload.TargetName!
            : payload.TargetName + ".zip";

        var archivePath = await UniquePathAsync(access.Provider, PathGuard.Combine(payload.TargetPath, name), ct);

        var files = new List<(StorageEntry Entry, string EntryName)>();

        foreach (var path in payload.Paths)
        {
            ct.ThrowIfCancellationRequested();
            var entry = await access.Provider.GetAsync(path, ct) ?? throw StorageException.NotFound(path);
            await CollectFilesAsync(access.Provider, entry, entry.Name, files, ct);
        }

        var total = Math.Max(1, files.Count);
        var done = 0;

        await _writer.WriteAsync(access.Provider, archivePath, overwrite: false, async (output, token) =>
        {
            var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

            foreach (var (entry, entryName) in files)
            {
                token.ThrowIfCancellationRequested();

                await using var input = await access.Provider.OpenReadAsync(entry.Path, token);
                await using var entryStream = archive.CreateEntry(entryName, CompressionLevel.Optimal).Open();
                await CopyContentAsync(access.Provider, entry, input, entryStream, token);

                await report(++done, total);
            }

            // Schreibt das Inhaltsverzeichnis. Nach einem Fehler nicht: ein halbes Archiv soll nicht aussehen wie ein ganzes.
            archive.Dispose();
        }, ct);

        await LogAsync(userId, "Compress", payload.SourceRootId, archivePath);
        return archivePath;
    }

    private async Task<string> RunExtractAsync(long userId, JobPayload payload, Func<int, int, Task> report, CancellationToken ct)
    {
        var access = await RequireAsync(userId, payload.SourceRootId, p => p.CanRead && p.CanWrite);

        var archivePath = payload.Paths[0];
        var archiveEntry = await access.Provider.GetAsync(archivePath, ct) ?? throw StorageException.NotFound(archivePath);

        // Aus "Projekt .zip" soll kein Ordner werden, dessen Name mit einem Leerzeichen endet - damit kommt nicht jeder Server zurecht.
        var folderName = FileNames.Clean(Path.GetFileNameWithoutExtension(archiveEntry.Name));
        var targetRoot = await UniquePathAsync(access.Provider, PathGuard.Combine(payload.TargetPath, folderName), ct);

        await using var stream = await OpenArchiveAsync(access.Provider, archiveEntry, ct);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        await access.Provider.CreateDirectoryAsync(targetRoot, ct);

        var total = Math.Max(1, archive.Entries.Count);
        var done = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            // Schutz gegen Zip-Slip: Einträge dürfen das Zielverzeichnis nicht verlassen.
            var relative = PathGuard.Normalize(FileNames.Composed(entry.FullName));
            if (relative.Length == 0 || relative.Split('/').Any(segment => segment == "..") || Path.IsPathRooted(relative))
            {
                _logger.LogWarning("Eintrag im Archiv übersprungen: {Entry}", entry.FullName);
                await report(++done, total);
                continue;
            }

            var destination = PathGuard.Combine(targetRoot, relative);

            if (entry.Length == 0 && entry.FullName.EndsWith('/'))
            {
                await CreateFolderAsync(access.Provider, destination, ct);
                await report(++done, total);
                continue;
            }

            try
            {
                await UnpackAsync(access.Provider, entry, destination, ct);
            }
            catch (StorageException exception) when (exception.Code == "conflict")
            {
                // Zwei Namen im Archiv können hier derselbe sein: anders zusammengesetzt, oder nur groß statt klein geschrieben.
                await UnpackAsync(access.Provider, entry, await UniquePathAsync(access.Provider, destination, ct), ct);
            }

            await report(++done, total);
        }

        await LogAsync(userId, "Extract", payload.SourceRootId, targetRoot, archivePath);
        return targetRoot;
    }

    private async Task UnpackAsync(IStorageProvider provider, ZipArchiveEntry entry, string destination, CancellationToken ct)
    {
        await using var content = entry.Open();
        await _writer.CopyAsync(provider, destination, overwrite: false, content, entry.Length, ct);
    }

    /// <summary>
    /// ZipArchive springt im Archiv hin und her. Kann ein Strom das nicht (FTP, WebDAV), läse es ihn erst ganz in den Speicher;
    /// darum kommt er vorher in eine Datei.
    /// </summary>
    private async Task<Stream> OpenArchiveAsync(IStorageProvider provider, StorageEntry entry, CancellationToken ct)
    {
        var stream = await provider.OpenReadAsync(entry.Path, ct);

        if (stream.CanSeek)
        {
            return stream;
        }

        await using (stream)
        {
            var copy = new FileStream(Path.Combine(_paths.TempDirectory, $"{ExtractPrefix}{Guid.NewGuid():N}.zip"), FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);

            try
            {
                await FileWriter.CopyAllAsync(stream, copy, SizeOf(entry), ct);
                copy.Position = 0;
                return copy;
            }
            catch
            {
                await copy.DisposeAsync();
                throw;
            }
        }
    }

    /// <summary>Beim Start: Archive, die im Zwischenspeicher liegen blieben, weil MatFile mitten im Entpacken endete.</summary>
    public void ClearTemporary()
    {
        foreach (var file in Directory.EnumerateFiles(_paths.TempDirectory, ExtractPrefix + "*"))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "Ein altes Archiv im Zwischenspeicher ließ sich nicht löschen: {File}", file);
            }
        }
    }

    // ---------------------------------------------------------------- Hilfen

    /// <summary>Die Schritte eines Auftrags, und was danach an der Quelle weg muss: ein Ordner steht vor seinem Inhalt.</summary>
    private sealed class TransferPlan
    {
        public List<Func<CancellationToken, Task>> Steps { get; } = [];

        public List<StorageEntry> Taken { get; } = [];
    }

    /// <summary>Baut die Einzelschritte für das Kopieren eines Eintrags (Ordner rekursiv).</summary>
    /// <param name="take">Danach soll der Eintrag an der Quelle weg.</param>
    private async Task BuildCopyPlanAsync(
        IStorageProvider source,
        IStorageProvider target,
        StorageEntry entry,
        string destination,
        bool overwrite,
        bool take,
        TransferPlan plan,
        CancellationToken ct)
    {
        RequireOwnPath(entry);

        if (take)
        {
            plan.Taken.Add(entry);
        }

        if (!entry.IsDirectory)
        {
            plan.Steps.Add(async token =>
            {
                await using var input = await source.OpenReadAsync(entry.Path, token);
                await _writer.WriteAsync(target, destination, overwrite, (output, abandon) => CopyContentAsync(source, entry, input, output, abandon), token);
            });

            return;
        }

        plan.Steps.Add(token => CreateFolderAsync(target, destination, token));

        var listing = await source.ListAsync(entry.Path, ct);

        foreach (var child in listing.Entries)
        {
            ct.ThrowIfCancellationRequested();

            var isHiddenLink = take && IsFolder(child) && await source.IsHiddenLinkAsync(child.Path, alone: false, ct);

            // Hinter einem Link liegt der Inhalt eines anderen Ordners; der bleibt dort, weg kommt nur der Link.
            await BuildCopyPlanAsync(source, target, isHiddenLink ? child with { IsSymlink = true } : child, PathGuard.Combine(destination, child.Name), overwrite, take && !entry.IsSymlink, plan, ct);
        }
    }

    /// <summary>Gibt es den Ordner schon, kommt der Inhalt dort hinein.</summary>
    private static async Task CreateFolderAsync(IStorageProvider provider, string path, CancellationToken ct)
    {
        try
        {
            await provider.CreateDirectoryAsync(path, ct);
        }
        catch (StorageException exception) when (exception.Code == "conflict")
        {
        }
    }

    /// <summary>
    /// Kopiert den Inhalt einer Datei aus einer Liste. Nach ihrer Größe noch einmal zu fragen lohnt erst, wenn weniger kam: manchen FTP-Server kostet jede
    /// Frage eine Liste des ganzen Ordners.
    /// </summary>
    private static Task CopyContentAsync(IStorageProvider source, StorageEntry entry, Stream input, Stream output, CancellationToken ct)
        => FileWriter.CopyAllAsync(input, output, SizeOf(entry), ct, async () => (await source.GetAsync(entry.Path, ct))?.Size);

    /// <summary>Was in einem Ordner steht, nach Namen.</summary>
    private static async Task<ILookup<string, StorageEntry>> ReadFolderAsync(IStorageProvider provider, string path, CancellationToken ct)
        => (await provider.ListAsync(path, ct)).Entries.ToLookup(entry => entry.Name);

    private static string ParentOf(StorageEntry entry) => PathGuard.GetParent(entry.Path) ?? string.Empty;

    /// <summary>Wie viel aus einer Datei mindestens kommen muss; 0: unbekannt. Zu einem Link nennt ein FTP-Server die Länge seines Textes.</summary>
    private static long SizeOf(StorageEntry entry) => entry.IsSymlink ? 0 : entry.Size;

    /// <summary>Unter dem Pfad eines solchen Eintrags läge eine andere Datei. Ihn auszulassen fiele niemandem auf, also geht nichts davon.</summary>
    private static void RequireOwnPath(StorageEntry entry)
    {
        if (!FileNames.LeadsBack(entry))
        {
            throw StorageException.InvalidName(entry.Name);
        }
    }

    private static async Task CollectFilesAsync(
        IStorageProvider provider, StorageEntry entry, string entryName, List<(StorageEntry, string)> files, CancellationToken ct)
    {
        RequireOwnPath(entry);

        if (!entry.IsDirectory)
        {
            files.Add((entry, entryName));
            return;
        }

        var listing = await provider.ListAsync(entry.Path, ct);

        foreach (var child in listing.Entries)
        {
            ct.ThrowIfCancellationRequested();
            await CollectFilesAsync(provider, child, $"{entryName}/{child.Name}", files, ct);
        }
    }

    /// <summary>Hängt " (2)", " (3)" an, bis der Pfad frei ist.</summary>
    public static async Task<string> UniquePathAsync(IStorageProvider provider, string path, CancellationToken ct)
    {
        if (await provider.GetAsync(path, ct) is null)
        {
            return path;
        }

        var parent = PathGuard.GetParent(path) ?? string.Empty;
        var name = NameOf(path);
        // ".profil" hat keine Endung, es fängt nur mit einem Punkt an.
        var extension = name.LastIndexOf('.') > 0 ? Path.GetExtension(name) : string.Empty;
        var stem = extension.Length > 0 ? name[..^extension.Length] : name;

        for (var i = 2; i < 1000; i++)
        {
            var candidate = PathGuard.Combine(parent, $"{stem} ({i}){extension}");
            if (await provider.GetAsync(candidate, ct) is null)
            {
                return candidate;
            }
        }

        throw StorageException.Conflict(path);
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static bool IsInsideItself(StorageRoot sourceRoot, string sourcePath, StorageRoot targetRoot, string targetPath, bool followLinks)
    {
        var source = PathGuard.Normalize(sourcePath);
        var target = PathGuard.Normalize(targetPath);

        if (sourceRoot.Id == targetRoot.Id && (target == source || target.StartsWith(source + "/", StringComparison.Ordinal)))
        {
            return true;
        }

        // Zwei Speicherorte können ineinander liegen, und ein Link führt auch innerhalb eines einzigen wieder zurück.
        return followLinks && RealPathOf(sourceRoot, source) is { } from && RealPathOf(targetRoot, target) is { } to && PathGuard.IsInside(from, to);
    }

    private static string? RealPathOf(StorageRoot root, string path)
        => root.StorageType == StorageType.Local && PathGuard.TryResolve(root.BasePath, path, out var fullPath) ? PathGuard.RealPath(fullPath) : null;

    /// <summary>Protokolliert das Bearbeiten einer Textdatei im Editor.</summary>
    public Task LogEditAsync(long userId, long rootId, string path) => LogAsync(userId, "Edit", rootId, path);

    /// <summary>Was das Protokoll über das Gerät festhält, wie bei der Geräteanmeldung.</summary>
    private static object? OfDevice(string? device) => device is null ? null : new { device };

    private Task LogAsync(long userId, string action, long rootId, string path, string? source = null)
        => LogAsync(userId, action, rootId, path, source is null ? null : new { source });

    private async Task LogAsync(long userId, string action, long rootId, string path, object? details)
    {
        // Was ins Protokoll kommt, hat etwas geändert.
        _lists.Drop(rootId, path);

        _db.ActivityLog.Add(new ActivityLog
        {
            UserId = userId,
            ActionType = action,
            StorageRootId = rootId,
            TargetPath = path,
            DetailsJson = details is null ? null : JsonSerializer.Serialize(details),
            CreateUserId = userId,
            UpdateUserId = userId
        });

        await _db.SaveChangesAsync();
    }
}

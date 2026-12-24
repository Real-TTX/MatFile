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
    private const int ProgressChunk = 1;

    private readonly MatFileDbContext _db;
    private readonly StorageRootService _roots;
    private readonly JobService _jobs;
    private readonly FolderLists _lists;
    private readonly ILogger<FileOperationService> _logger;

    public FileOperationService(
        MatFileDbContext db,
        StorageRootService roots,
        JobService jobs,
        FolderLists lists,
        ILogger<FileOperationService> logger)
    {
        _db = db;
        _roots = roots;
        _jobs = jobs;
        _lists = lists;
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

        var entry = await RenameEntryAsync(access.Provider, path, newName);
        await LogAsync(userId, "Rename", rootId, entry.Path, OfDevice(device));
        return entry;
    }

    /// <summary>
    /// Auch aus "foto.jpg" darf "Foto.jpg" werden. Wo Groß- und Kleinschreibung nicht zählt (SMB, Windows), steht dem neuen Namen
    /// der Eintrag selbst im Weg - dann geht es über einen Zwischennamen.
    /// </summary>
    private static async Task<StorageEntry> RenameEntryAsync(IStorageProvider provider, string path, string newName)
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
                await provider.RenameAsync(PathGuard.Combine(parent, between), oldName);
                throw;
            }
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
        await RequireAsync(userId, sourceRootId, p => move ? p.CanRead && p.CanDelete : p.CanRead);
        await RequireAsync(userId, targetRootId, p => p.CanWrite);

        return await _jobs.CreateAsync(_db, userId, move ? JobType.Move : JobType.Copy,
            new JobPayload(sourceRootId, paths, targetRootId, targetPath, null, overwrite));
    }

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
        var source = await RequireAsync(job.UserId, payload.SourceRootId, p => move ? p.CanRead && p.CanDelete : p.CanRead);
        var target = await RequireAsync(job.UserId, payload.TargetRootId, p => p.CanWrite);

        // Erst zählen, damit der Fortschritt stimmt.
        var items = new List<(StorageEntry Entry, string TargetPath)>();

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

            if (IsInsideItself(source.Root.Id, entry.Path, target.Root.Id, destination))
            {
                throw new StorageException("target_inside_source", "The target folder is inside the source folder.");
            }

            items.Add((entry, destination));
        }

        var plan = new List<Func<CancellationToken, Task>>();
        var sameRoot = source.Root.Id == target.Root.Id;

        // Was kopiert statt verschoben wurde, muss danach an der Quelle weg.
        var kopiert = new List<StorageEntry>();

        foreach (var (entry, destination) in items)
        {
            if (move && sameRoot && source.Provider.CanMove(entry.Path, destination))
            {
                var from = entry.Path;
                var to = destination;
                plan.Add(token => source.Provider.MoveAsync(from, to, payload.Overwrite, token));
                continue;
            }

            await BuildCopyPlanAsync(source.Provider, target.Provider, entry, destination, payload.Overwrite, plan, ct);
            kopiert.Add(entry);
        }

        var total = Math.Max(1, plan.Count);
        var done = 0;

        foreach (var step in plan)
        {
            ct.ThrowIfCancellationRequested();
            await step(ct);

            done++;
            if (done % ProgressChunk == 0 || done == plan.Count)
            {
                await report(done, total);
            }
        }

        // Was kopiert wurde - über Speicherorte hinweg oder über Freigabegrenzen -
        // verschwindet an der Quelle erst, wenn das Kopieren durch ist.
        if (move)
        {
            foreach (var entry in kopiert)
            {
                await source.Provider.DeleteAsync(entry.Path, ct);
            }
        }

        foreach (var (entry, destination) in items)
        {
            await LogAsync(job.UserId, move ? "Move" : "Copy", target.Root.Id, destination, entry.Path);
        }
    }

    private async Task<string> RunCompressAsync(long userId, JobPayload payload, Func<int, int, Task> report, CancellationToken ct)
    {
        var access = await RequireAsync(userId, payload.SourceRootId, p => p.CanRead && p.CanWrite);

        var name = payload.TargetName!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? payload.TargetName!
            : payload.TargetName + ".zip";

        var archivePath = await UniquePathAsync(access.Provider, PathGuard.Combine(payload.TargetPath, name), ct);

        var files = new List<(string Path, string EntryName)>();

        foreach (var path in payload.Paths)
        {
            ct.ThrowIfCancellationRequested();
            var entry = await access.Provider.GetAsync(path, ct) ?? throw StorageException.NotFound(path);
            await CollectFilesAsync(access.Provider, entry, entry.Name, files, ct);
        }

        var total = Math.Max(1, files.Count);
        var done = 0;

        await using (var output = await access.Provider.OpenWriteAsync(archivePath, overwrite: false, ct))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (var (path, entryName) in files)
            {
                ct.ThrowIfCancellationRequested();

                var zipEntry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                await using var entryStream = zipEntry.Open();
                await using var input = await access.Provider.OpenReadAsync(path, ct);
                await input.CopyToAsync(entryStream, ct);

                await report(++done, total);
            }
        }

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

        await access.Provider.CreateDirectoryAsync(targetRoot, ct);

        await using var stream = await access.Provider.OpenReadAsync(archivePath, ct);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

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
                await access.Provider.CreateDirectoryAsync(destination, ct);
                await report(++done, total);
                continue;
            }

            await using var source = entry.Open();
            await using var output = await access.Provider.OpenWriteAsync(destination, overwrite: true, ct);
            await source.CopyToAsync(output, ct);

            await report(++done, total);
        }

        await LogAsync(userId, "Extract", payload.SourceRootId, targetRoot, archivePath);
        return targetRoot;
    }

    // ---------------------------------------------------------------- Hilfen

    /// <summary>Baut die Einzelschritte für das Kopieren eines Eintrags (Ordner rekursiv).</summary>
    private async Task BuildCopyPlanAsync(
        IStorageProvider source,
        IStorageProvider target,
        StorageEntry entry,
        string destination,
        bool overwrite,
        List<Func<CancellationToken, Task>> plan,
        CancellationToken ct)
    {
        if (!entry.IsDirectory)
        {
            plan.Add(async token =>
            {
                await using var input = await source.OpenReadAsync(entry.Path, token);
                await using var output = await target.OpenWriteAsync(destination, overwrite, token);
                await input.CopyToAsync(output, token);
            });

            return;
        }

        plan.Add(async token =>
        {
            try
            {
                await target.CreateDirectoryAsync(destination, token);
            }
            catch (StorageException exception) when (exception.Code == "conflict")
            {
                // Zielordner existiert bereits - Inhalte werden hineinkopiert.
            }
        });

        var listing = await source.ListAsync(entry.Path, ct);

        foreach (var child in listing.Entries)
        {
            ct.ThrowIfCancellationRequested();
            await BuildCopyPlanAsync(source, target, child, PathGuard.Combine(destination, child.Name), overwrite, plan, ct);
        }
    }

    private static async Task CollectFilesAsync(
        IStorageProvider provider, StorageEntry entry, string entryName, List<(string, string)> files, CancellationToken ct)
    {
        if (!entry.IsDirectory)
        {
            files.Add((entry.Path, entryName));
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

    private static bool IsInsideItself(long sourceRootId, string sourcePath, long targetRootId, string targetPath)
    {
        if (sourceRootId != targetRootId)
        {
            return false;
        }

        var source = PathGuard.Normalize(sourcePath);
        var target = PathGuard.Normalize(targetPath);

        return target == source || target.StartsWith(source + "/", StringComparison.Ordinal);
    }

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

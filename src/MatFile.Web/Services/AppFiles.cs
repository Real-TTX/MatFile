using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MatFile.Web.Api;
using MatFile.Web.Data;
using MatFile.Web.Storage;
using Microsoft.AspNetCore.StaticFiles;

namespace MatFile.Web.Services;

/// <summary>Wer fragt: die Person und das Gerät, das ihr gehört (für das Protokoll).</summary>
public sealed record AppCaller(long UserId, string? Device);

/// <summary>Ein Fehler, zu dem es mehr zu sagen gibt: das Feld, an dem es liegt, oder das Element, das im Weg steht.</summary>
public sealed class AppFileException(string code, string? field = null, AppItem? current = null) : StorageException(code, code)
{
    public string? Field { get; } = field;

    public AppItem? Current { get; } = current;
}

/// <summary>Der Inhalt einer Datei; der Strom öffnet sie erst, wenn wirklich gelesen wird.</summary>
public sealed record AppFileContent(string Name, string ContentType, string ETag, DateTime ModifiedUtc, Stream Stream);

/// <summary>
/// Die Kennung eines Elements: Speicherort und Pfad in einem Stück (base64url von "&lt;Speicherort&gt;:&lt;Pfad&gt;"). Für eine App ist sie undurchsichtig;
/// hier wird sie bei jedem Aufruf neu gelesen und geprüft, denn schicken kann man alles.
/// </summary>
public static class AppItemId
{
    private const int MaxLength = 16 * 1024;

    public static string Of(long rootId, string path)
        => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{rootId}:{path}")));

    public static bool TryRead(string? id, out long rootId, out string path)
    {
        rootId = 0;
        path = string.Empty;

        if (string.IsNullOrEmpty(id) || id.Length > MaxLength || !Base64Url.IsValid(id))
        {
            return false;
        }

        var text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(id));
        var colon = text.IndexOf(':');

        if (colon < 0 || !long.TryParse(text.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out rootId))
        {
            return false;
        }

        path = text[(colon + 1)..];

        // Nur die eine Schreibweise, die hier auch entsteht: kein "..", kein "a//b", keine Steuerzeichen für FTP.
        return Of(rootId, path) == id
               && PathGuard.Normalize(path) == path
               && !path.Any(char.IsControl)
               && (path.Length == 0 || path.Split('/').All(segment => segment is not ("" or "." or "..")));
    }

    /// <summary>
    /// Führt die Kennung wieder genau zu diesem Eintrag? Nicht bei jedem Namen, den ein Linux-Server haben kann: "a\b.txt" liest sich hier wie
    /// ein Ordner, und wer es löscht, träfe eine andere Datei.
    /// </summary>
    public static bool LeadsBack(long rootId, string path, string name)
        => TryRead(Of(rootId, path), out _, out var read) && read == path && path[(path.LastIndexOf('/') + 1)..] == name;
}

/// <summary>
/// Dateien und Ordner für Apps auf anderen Geräten (docs/APPS-API.md). Diese Klasse kennt die Formen der Schnittstelle, die Arbeit machen dieselben
/// Dienste wie für die Seiten. Jeder Aufruf löst die Kennung neu auf und prüft die Rechte der Person an diesem Speicherort.
/// </summary>
public sealed class AppFiles(
    StorageRootService roots, FileOperationService operations, UploadService uploads, SearchService search, FolderLists lists)
{
    /// <summary>So lange wartet das Löschen eines Ordners auf seinen Job, bevor die App selbst nachfragen muss.</summary>
    private static readonly TimeSpan DeleteWait = TimeSpan.FromSeconds(4);

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>Namen, wie Menschen sie ordnen: Groß- und Kleinschreibung egal, "Bild 2" vor "Bild 10".</summary>
    private static readonly StringComparer Names =
        StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    /// <summary>Ein geöffneter Speicherort mit den Rechten der Person.</summary>
    private sealed record Place(StorageRoot Root, IStorageProvider Provider, RootPermissions Rights)
    {
        public AppItem Item(StorageEntry entry) => ItemOf(Root.Id, Root.Name, entry);
    }

    public AppCapabilities Capabilities()
    {
        var max = uploads.MaxBytes;

        return new AppCapabilities(
            AppInfo.ProductName,
            AppInfo.CurrentVersion,
            AppCan.All,
            max > 0 ? max : null,
            max > 0 ? Math.Min(max, AppContract.MaxSimpleUploadBytes) : AppContract.MaxSimpleUploadBytes,
            AppContract.ChunkBytes);
    }

    // ---------------------------------------------------------------- Ansehen

    /// <summary>Der Inhalt eines Ordners; ohne Ordner die Speicherorte der Person, in ihrer eigenen Reihenfolge.</summary>
    public async Task<AppListing> ListAsync(
        AppCaller caller, string? parentId, AppSort sort, bool descending, int offset, int limit, CancellationToken cancellationToken)
    {
        (offset, limit) = Page(offset, limit);

        if (string.IsNullOrEmpty(parentId))
        {
            // Kein Speicherort wird dafür gefragt: einer, der nicht antwortet, hält die anderen nicht auf.
            var accessible = await roots.GetAccessibleRootsAsync(caller.UserId);
            var locations = accessible.Skip(offset).Take(limit).Select(root => LocationOf(root.Id, root.Name)).ToList();
            return new AppListing(null, locations, accessible.Count, offset, limit, []);
        }

        var (place, path) = await OpenAsync(caller, parentId);
        var key = new FolderLists.Key(place.Root.Id, place.Root.UpdateDate, path, sort, descending);

        // Die erste Seite zeigt den Ordner, wie er jetzt ist; die weiteren gehören zu ihr und nicht zu einem anderen Stand.
        var entries = (offset > 0 ? lists.Find(key) : null) ?? await ReadAsync(place, key, (long)offset + limit, cancellationToken);
        var isOpen = !place.Provider.HasFixedEntries(path);

        return new AppListing(
            FolderOf(place, path),
            entries.Skip(offset).Take(limit).Select(place.Item).ToList(),
            entries.Count,
            offset,
            limit,
            Can(place.Rights, canAdd: isOpen, canChange: isOpen));
    }

    /// <summary>Alles, was in dem Ordner zu sehen ist, sortiert. Geht die Liste über diese Seite hinaus, wird sie für die nächsten aufgehoben.</summary>
    private async Task<IReadOnlyList<StorageEntry>> ReadAsync(Place place, FolderLists.Key key, long shown, CancellationToken cancellationToken)
    {
        using var reading = lists.Read(key);
        StorageListing listing;

        try
        {
            listing = await place.Provider.ListAsync(key.Path, cancellationToken);
        }
        catch (StorageException exception) when (exception.Code == "not_found")
        {
            throw await MissingAsync(place, key.Path, cancellationToken);
        }

        var entries = Sorted(
            listing.Entries.Where(entry => !entry.IsHidden && AppItemId.LeadsBack(place.Root.Id, entry.Path, entry.Name)), key.Sort, key.Descending).ToList();

        if (entries.Count > shown)
        {
            reading.Keep(entries);
        }

        return entries;
    }

    public async Task<AppItem> GetAsync(AppCaller caller, string id, CancellationToken cancellationToken)
    {
        var (place, path) = await OpenAsync(caller, id);
        var entry = path.Length == 0 ? null : await RequireEntryAsync(place, path, cancellationToken);

        return entry is null
            ? LocationOf(place.Root.Id, place.Root.Name) with { Can = Can(place.Rights, canAdd: !place.Provider.HasFixedEntries(path), canChange: false) }
            : ItemWithCan(place, entry);
    }

    public async Task<AppFileContent> ContentAsync(AppCaller caller, string id, CancellationToken cancellationToken)
    {
        var (place, path) = await OpenAsync(caller, id, rights => rights.CanDownload);
        var entry = path.Length == 0 ? null : await RequireEntryAsync(place, path, cancellationToken);

        if (entry is not { IsDirectory: false })
        {
            throw StorageException.NotFound(path);
        }

        return new AppFileContent(
            entry.Name,
            ContentTypeOf(entry.Name),
            ETagOf(entry),
            Utc(entry.ModifiedDate),
            new StorageReadStream((start, token) => place.Provider.OpenReadAsync(path, start, token), entry.Size));
    }

    /// <summary>Sucht nach Namen, unter einem Ordner oder in allen Speicherorten der Person.</summary>
    public async Task<AppSearchPage> SearchAsync(
        AppCaller caller, string? query, string? parentId, int offset, int limit, CancellationToken cancellationToken)
    {
        (offset, limit) = Page(offset, limit);
        query = FileNames.Clean(query);
        var places = new List<(Place Place, string Path)>();
        var isIncomplete = false;

        if (!string.IsNullOrEmpty(parentId))
        {
            var (place, path) = await OpenAsync(caller, parentId);
            await RequireFolderAsync(place, path, cancellationToken);
            places.Add((place, path));
        }
        else
        {
            foreach (var root in await roots.GetAccessibleRootsAsync(caller.UserId))
            {
                try
                {
                    places.Add((await OpenAsync(caller, root.Id, null), string.Empty));
                }
                catch (Exception exception) when (StorageFailure.CodeOf(exception) is not null)
                {
                    // Ein falsch eingerichteter Speicherort hält die Suche in den anderen nicht auf.
                    isIncomplete = true;
                }
            }
        }

        // Ein einzelner Buchstabe steht in fast jedem Namen: dafür läuft niemand durch alle Ordner.
        if (query.Length < SearchService.MinQueryLength || places.Count == 0)
        {
            return new AppSearchPage([], 0, offset, limit, isIncomplete);
        }

        var (hits, isPartial) = await search.FindAsync(
            caller.UserId, places.Select(p => new SearchService.SearchPlace(p.Place.Root.Id, p.Place.Provider, p.Path)).ToList(), query, cancellationToken);

        var byRoot = places.ToDictionary(p => p.Place.Root.Id, p => p.Place);
        var found = hits.Where(hit => AppItemId.LeadsBack(hit.RootId, hit.Hit.Path, hit.Hit.Name)).ToList();
        var items = found
            .OrderByDescending(hit => hit.Hit.IsDirectory)
            .ThenBy(hit => hit.Hit.Name, Names)
            .ThenBy(hit => hit.RootId)
            .ThenBy(hit => hit.Hit.Path, StringComparer.Ordinal)
            .Skip(offset)
            .Take(limit)
            // Treffer kommen aus vielen Ordnern und Speicherorten: jeder sagt selbst, was die Person dort darf.
            .Select(hit => ItemWithCan(byRoot[hit.RootId],
                new StorageEntry(hit.Hit.Name, hit.Hit.Path, hit.Hit.IsDirectory, hit.Hit.Size, hit.Hit.Modified)))
            .ToList();

        return new AppSearchPage(items, found.Count, offset, limit, isPartial || isIncomplete);
    }

    // ---------------------------------------------------------------- Ändern

    public async Task<AppItem> CreateFolderAsync(AppCaller caller, string? parentId, string? name, CancellationToken cancellationToken)
    {
        var (place, path) = await OpenFolderAsync(caller, parentId, rights => rights.CanWrite, cancellationToken);
        var clean = CleanName(name);

        return place.Item(await NamingAsync(place, PathGuard.Combine(path, clean),
            () => operations.CreateFolderAsync(caller.UserId, place.Root.Id, path, clean, caller.Device)));
    }

    public async Task<AppItem> RenameAsync(AppCaller caller, string id, string? name, CancellationToken cancellationToken)
    {
        var (place, path) = await OpenEntryAsync(caller, id, rights => rights.CanWrite);
        var entry = await RequireEntryAsync(place, path, cancellationToken);
        var clean = CleanName(name);

        // Auch wenn er dort anders zusammengesetzt ist: für die Person ist es derselbe.
        if (FileNames.Composed(path[(path.LastIndexOf('/') + 1)..]) == clean)
        {
            return place.Item(entry);
        }

        var target = PathGuard.Combine(PathGuard.GetParent(path), clean);
        await NamingAsync(place, target, () => operations.RenameAsync(caller.UserId, place.Root.Id, path, clean, caller.Device));

        // Nicht jede Gegenstelle sagt beim Umbenennen, wie groß und wie alt das Element ist.
        return place.Item(await RequireEntryAsync(place, target, CancellationToken.None));
    }

    /// <summary>
    /// Löscht für immer. Eine Datei sofort; ein Ordner geht wie bei den Seiten durch die Warteschlange. Null, wenn es geschehen ist, sonst der Job,
    /// der noch läuft.
    /// </summary>
    public async Task<JobTask?> DeleteAsync(AppCaller caller, string id, CancellationToken cancellationToken)
    {
        var (place, path) = await OpenEntryAsync(caller, id, rights => rights.CanDelete);
        var entry = await RequireEntryAsync(place, path, cancellationToken);

        if (!entry.IsDirectory)
        {
            await operations.DeleteAsync(caller.UserId, place.Root.Id, path, caller.Device);
            return null;
        }

        var token = (await operations.EnqueueDeleteAsync(caller.UserId, place.Root.Id, [path], caller.Device)).Token;
        var clock = Stopwatch.StartNew();

        while (true)
        {
            var job = await JobAsync(caller, token);

            switch (job.Status)
            {
                case JobStatus.Completed:
                    return null;
                case JobStatus.Failed:
                    throw new StorageException(CodeOf(job), "The job failed.");
                case JobStatus.Pending or JobStatus.Running when clock.Elapsed < DeleteWait:
                    await Task.Delay(100, cancellationToken);
                    break;
                default:
                    return job;
            }
        }
    }

    public async Task<JobTask> JobAsync(AppCaller caller, Guid token)
        => await operations.FindJobAsync(caller.UserId, token) ?? throw new StorageException("job_not_found", "Job not found.");

    /// <summary>Woran ein Job gescheitert ist; was kein eigener Fehler eines Speicherorts war, heißt "job_failed".</summary>
    public static string CodeOf(JobTask job) => job.ErrorMessage is null or "error" or "interrupted" ? "job_failed" : job.ErrorMessage;

    // ---------------------------------------------------------------- Hochladen

    public async Task<AppItem> UploadAsync(
        AppCaller caller, string? parentId, string? name, AppNameConflict onConflict, Stream body, long? length, CancellationToken cancellationToken)
    {
        var (place, path) = await OpenFolderAsync(caller, parentId, rights => rights.CanUpload, cancellationToken);
        var clean = CleanName(name);
        var target = PathGuard.Combine(path, clean);

        try
        {
            return place.Item(await NamingAsync(place, target, () => uploads.SaveAtOnceAsync(
                caller.UserId, place.Root.Id, path, clean, onConflict == AppNameConflict.Rename, body, length, AppContract.MaxSimpleUploadBytes, cancellationToken)));
        }
        catch (AppFileException exception) when (exception.Current is { Size: { } size } && size == length && place.Rights.CanDownload)
        {
            // Vielleicht ist es dieselbe Datei, und nur die Antwort auf den ersten Versuch ging verloren: an der Prüfsumme erkennt die App sie.
            throw new AppFileException(exception.Code, exception.Field,
                exception.Current with { Sha256 = await ChecksumAsync(place, target, size, cancellationToken) });
        }
    }

    /// <summary>Null, wenn sich die Datei nicht lesen lässt oder doch anders groß ist.</summary>
    private static async Task<string?> ChecksumAsync(Place place, string path, long size, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await place.Provider.OpenReadAsync(path, cancellationToken: cancellationToken);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            var total = 0L;

            for (int read; total <= size && (read = await stream.ReadAsync(buffer, cancellationToken)) > 0;)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }

            return total == size ? Convert.ToHexStringLower(hash.GetHashAndReset()) : null;
        }
        catch (Exception exception) when (StorageFailure.CodeOf(exception) is not null)
        {
            return null;
        }
    }

    public async Task<AppUploadState> BeginUploadAsync(AppCaller caller, AppUploadRequest request, CancellationToken cancellationToken)
    {
        var (place, path) = await OpenFolderAsync(caller, request.ParentId, rights => rights.CanUpload, cancellationToken);
        var clean = CleanName(request.Name);

        if (request.Size is not { } size || size < 0)
        {
            throw new AppFileException("size_invalid", "size");
        }

        var session = await NamingAsync(place, PathGuard.Combine(path, clean), () => uploads.BeginAsync(
            caller.UserId, place.Root.Id, path, clean, size, overwrite: false, forApp: true, keepBoth: request.OnConflict == AppNameConflict.Rename));

        return StateOf(await uploads.StateAsync(session.Id, caller.UserId));
    }

    public async Task<AppUploadState> UploadStateAsync(AppCaller caller, Guid uploadId) => StateOf(await uploads.StateAsync(uploadId, caller.UserId));

    public async Task<AppUploadState> AppendAsync(AppCaller caller, Guid uploadId, long offset, Stream body, CancellationToken cancellationToken)
        => StateOf(await uploads.AppendPieceAsync(uploadId, caller.UserId, offset, body, cancellationToken));

    public async Task<AppItem> FinishUploadAsync(AppCaller caller, Guid uploadId, CancellationToken cancellationToken)
    {
        var session = await uploads.FindAsync(uploadId, caller.UserId);
        var place = await OpenAsync(caller, session.RootId, rights => rights.CanUpload);

        if (session.StoredPath is null)
        {
            // Wurde der Ordner inzwischen gelöscht, soll ihn der Upload nicht wieder anlegen.
            await RequireFolderAsync(place, session.Path, cancellationToken);
        }

        return place.Item(await NamingAsync(place, PathGuard.Combine(session.Path, session.Name),
            () => uploads.FinishAsync(uploadId, caller.UserId, cancellationToken, forApp: true)));
    }

    public Task AbortUploadAsync(AppCaller caller, Guid uploadId) => uploads.AbortAsync(uploadId, caller.UserId, forApp: true);

    private static AppUploadState StateOf(UploadState state)
        => new(state.Id, state.Size, state.Received, AppContract.ChunkBytes, Utc(state.ExpiresUtc));

    // ---------------------------------------------------------------- Auflösen und prüfen

    private async Task<(Place Place, string Path)> OpenAsync(AppCaller caller, string? id, Func<RootPermissions, bool>? right = null)
        => AppItemId.TryRead(id, out var rootId, out var path)
            ? (await OpenAsync(caller, rootId, right), path)
            : throw StorageException.NotFound(string.Empty);

    private async Task<Place> OpenAsync(AppCaller caller, long rootId, Func<RootPermissions, bool>? right)
    {
        // Ein Speicherort ohne Leserecht ist für diese Person keiner.
        if (await roots.OpenAsync(caller.UserId, rootId) is not var (root, provider, rights))
        {
            throw StorageException.NotFound(string.Empty);
        }

        return right is null || right(rights) ? new Place(root, provider, rights) : throw StorageException.AccessDenied();
    }

    /// <summary>Ein Element, das umbenannt oder gelöscht werden soll: kein Speicherort und keine Freigabe eines Servers.</summary>
    private async Task<(Place Place, string Path)> OpenEntryAsync(AppCaller caller, string id, Func<RootPermissions, bool> right)
    {
        var (place, path) = await OpenAsync(caller, id, right);

        if (path.Length == 0)
        {
            throw new AppFileException("location_fixed");
        }

        return place.Provider.HasFixedEntries(PathGuard.GetParent(path)) ? throw new AppFileException("share_level") : (place, path);
    }

    /// <summary>Ein Ordner, in den etwas Neues soll. Es muss ihn geben: die Speicherorte selbst legten ihn sonst stillschweigend an.</summary>
    private async Task<(Place Place, string Path)> OpenFolderAsync(
        AppCaller caller, string? parentId, Func<RootPermissions, bool> right, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(parentId))
        {
            throw new AppFileException("parent_missing", "parentId");
        }

        var (place, path) = await OpenAsync(caller, parentId, right);

        if (place.Provider.HasFixedEntries(path))
        {
            throw new AppFileException("share_level");
        }

        await RequireFolderAsync(place, path, cancellationToken);
        return (place, path);
    }

    private static async Task RequireFolderAsync(Place place, string path, CancellationToken cancellationToken)
    {
        if (!(await RequireEntryAsync(place, path, cancellationToken)).IsDirectory)
        {
            throw StorageException.NotFound(path);
        }
    }

    private static async Task<StorageEntry> RequireEntryAsync(Place place, string path, CancellationToken cancellationToken)
    {
        if (await place.Provider.GetAsync(path, cancellationToken) is { } entry)
        {
            return entry;
        }

        throw await MissingAsync(place, path, cancellationToken);
    }

    /// <summary>Ist der ganze Speicherort weg, ist nichts darin gelöscht - eine App würde es sonst vergessen.</summary>
    private static async Task<StorageException> MissingAsync(Place place, string path, CancellationToken cancellationToken)
        => path.Length > 0 && await place.Provider.IsAvailableAsync(cancellationToken)
            ? StorageException.NotFound(path)
            : StorageException.RootUnavailable(place.Root.Name);

    private static string CleanName(string? name)
    {
        var clean = FileNames.Clean(name);

        // 255 Bytes sind die Grenze der üblichen Dateisysteme unter Linux.
        return PathGuard.IsValidName(clean) && !clean.Any(char.IsControl) && Encoding.UTF8.GetByteCount(clean) <= 255
            ? clean
            : throw new AppFileException("invalid_name", "name");
    }

    /// <summary>Führt etwas aus, das einen Namen vergibt. Ist er belegt, kommt das Element mit, das ihn hat.</summary>
    private static async Task<T> NamingAsync<T>(Place place, string targetPath, Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (StorageException exception) when (exception.Code == "conflict")
        {
            var entry = await place.Provider.GetAsync(targetPath, CancellationToken.None);
            throw new AppFileException("conflict", "name", entry is null ? null : place.Item(entry));
        }
    }

    // ---------------------------------------------------------------- Formen

    private static (int Offset, int Limit) Page(int offset, int limit) => (Math.Max(0, offset), Math.Clamp(limit, 1, AppContract.MaxPageSize));

    private static IEnumerable<StorageEntry> Sorted(IEnumerable<StorageEntry> entries, AppSort sort, bool descending)
    {
        var folders = entries.OrderByDescending(entry => entry.IsDirectory);

        var sorted = sort switch
        {
            AppSort.Modified => By(folders, entry => entry.ModifiedDate, null, descending),
            AppSort.Size => By(folders, entry => entry.IsDirectory ? 0 : entry.Size, null, descending),
            AppSort.Type => By(folders, entry => entry.IsDirectory ? string.Empty : Path.GetExtension(entry.Name), Names, descending),
            _ => By(folders, entry => entry.Name, Names, descending)
        };

        // Bei Gleichstand der Name, dann der Pfad: so steht auf jeder Seite einer Liste etwas anderes.
        return sorted.ThenBy(entry => entry.Name, Names).ThenBy(entry => entry.Path, StringComparer.Ordinal);
    }

    private static IOrderedEnumerable<StorageEntry> By<T>(
        IOrderedEnumerable<StorageEntry> entries, Func<StorageEntry, T> key, IComparer<T>? comparer, bool descending)
        => descending ? entries.ThenByDescending(key, comparer) : entries.ThenBy(key, comparer);

    /// <summary>Ein einzelnes Element und was die Person damit darf; an einer Datei gelten Hochladen und Neuer Ordner für ihren Ordner.</summary>
    private static AppItem ItemWithCan(Place place, StorageEntry entry)
    {
        var parent = PathGuard.GetParent(entry.Path);

        return place.Item(entry) with
        {
            Can = Can(
                place.Rights,
                canAdd: !place.Provider.HasFixedEntries(entry.IsDirectory ? entry.Path : parent),
                canChange: !place.Provider.HasFixedEntries(parent))
        };
    }

    private static List<string> Can(RootPermissions rights, bool canAdd, bool canChange)
    {
        var can = new List<string>();

        // Dieselben Rechte, die auch die Seiten für jede dieser Aktionen verlangen (FileOperationService, UploadService).
        if (rights.CanDownload) { can.Add(AppCan.Download); }
        if (rights.CanUpload && canAdd) { can.Add(AppCan.Upload); }
        if (rights.CanWrite && canAdd) { can.Add(AppCan.CreateFolder); }
        if (rights.CanWrite && canChange) { can.Add(AppCan.Rename); }
        if (rights.CanDelete && canChange) { can.Add(AppCan.Delete); }

        return can;
    }

    private static AppItem LocationOf(long rootId, string name)
        => new() { Id = AppItemId.Of(rootId, string.Empty), Kind = AppItemKind.Folder, Name = name, Location = "/" };

    /// <summary>Der Ordner einer Liste, aus seinem Pfad: eine eigene Frage an die Gegenstelle ist er nicht wert.</summary>
    private static AppItem FolderOf(Place place, string path)
        => path.Length == 0
            ? LocationOf(place.Root.Id, place.Root.Name)
            : place.Item(new StorageEntry(path[(path.LastIndexOf('/') + 1)..], path, true, 0, default)) with { ModifiedAt = null };

    private static AppItem ItemOf(long rootId, string rootName, StorageEntry entry)
    {
        var parent = PathGuard.GetParent(entry.Path) ?? string.Empty;

        return new AppItem
        {
            Id = AppItemId.Of(rootId, entry.Path),
            ParentId = AppItemId.Of(rootId, parent),
            Kind = entry.IsDirectory ? AppItemKind.Folder : AppItemKind.File,
            Name = entry.Name,
            Size = entry.IsDirectory ? null : entry.Size,
            ContentType = entry.IsDirectory ? null : ContentTypeOf(entry.Name),
            ETag = entry.IsDirectory ? null : ETagOf(entry),
            ModifiedAt = Utc(entry.ModifiedDate),
            Location = parent.Length == 0 ? $"/{rootName}" : $"/{rootName}/{parent}"
        };
    }

    private static string ETagOf(StorageEntry entry) => string.Create(CultureInfo.InvariantCulture, $"\"{entry.Size:x}-{entry.ModifiedDate.Ticks:x}\"");

    private static string ContentTypeOf(string name)
        => ContentTypes.TryGetContentType(name, out var contentType) ? contentType : "application/octet-stream";

    /// <summary>Ganze Sekunden in UTC, so wie es in der Schnittstelle steht.</summary>
    private static DateTime Utc(DateTime value)
        => new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
}

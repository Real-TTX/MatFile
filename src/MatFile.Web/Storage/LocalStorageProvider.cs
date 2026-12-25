using System.Runtime.InteropServices;
using MatFile.Web.Data;

namespace MatFile.Web.Storage;

/// <summary>
/// Zugriff auf einen lokalen Pfad im Container - der Normalfall für ein per
/// Bind-Mount eingehängtes NAS-Volume.
/// </summary>
public sealed class LocalStorageProvider : IStorageProvider, IPermissionStorage, IStorageSpace
{
    private readonly string _basePath;
    private readonly string[] _protectedPaths;

    /// <param name="protectedPath">
    /// Verzeichnis, das nie ausgeliefert wird - MatFiles eigenes /data mit Datenbank und Schlüsseln.
    /// Liegt der Speicherort darüber (etwa auf "/"), bleibt es unsichtbar statt den Pfad zu verbieten.
    /// Das gilt auch für jeden Link, der dorthin führt.
    /// </param>
    public LocalStorageProvider(StorageRoot root, string? protectedPath = null)
    {
        _basePath = root.BasePath;

        // Unter /proc stehen die Umgebung von MatFile samt Schlüsseln und jede Datei noch einmal; ein Speicherort auf "/" reichte bis dorthin.
        string[] system = OperatingSystem.IsLinux() ? ["/proc"] : [];

        if (string.IsNullOrWhiteSpace(protectedPath))
        {
            _protectedPaths = system;
            return;
        }

        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedPath));
        _protectedPaths = [directory, PathGuard.RealPath(directory) ?? directory, .. system];
    }

    public StorageType StorageType => StorageType.Local;

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Directory.Exists(_basePath));

    public Task<StorageListing> ListAsync(string? relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var fullPath = Resolve(normalized);

        if (!Directory.Exists(fullPath))
        {
            throw StorageException.NotFound(normalized);
        }

        var entries = new List<StorageEntry>();
        var directory = new DirectoryInfo(fullPath);
        var realBase = PathGuard.RealPath(_basePath) ?? _basePath;
        var realFolder = PathGuard.RealPath(fullPath) ?? fullPath;

        foreach (var info in directory.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Seit dem Lesen der Namen verschwunden - sonst schlüge gleich die ganze Liste fehl.
            if (!info.Exists)
            {
                continue;
            }

            // Nur ein Link führt woandershin; dem zu folgen kostet je Eintrag mehr als alles andere hier.
            var realPath = info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                ? PathGuard.RealPath(info.FullName)
                : Path.Combine(realFolder, info.Name);

            // Was aus dem Speicherort hinausführt oder zu MatFiles eigenen Daten, wird nicht angezeigt.
            if (realPath is null || !PathGuard.IsInside(realBase, realPath) || IsProtected(info.FullName, realPath))
            {
                continue;
            }

            entries.Add(ToEntry(info, PathGuard.Combine(normalized, info.Name)));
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
        var fullPath = Resolve(normalized);

        if (Directory.Exists(fullPath))
        {
            return Task.FromResult<StorageEntry?>(ToEntry(new DirectoryInfo(fullPath), normalized));
        }

        if (File.Exists(fullPath))
        {
            return Task.FromResult<StorageEntry?>(ToEntry(new FileInfo(fullPath), normalized));
        }

        return Task.FromResult<StorageEntry?>(null);
    }

    public Task<Stream> OpenReadAsync(string relativePath, long start, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var fullPath = Resolve(normalized);

        if (!File.Exists(fullPath))
        {
            throw StorageException.NotFound(normalized);
        }

        RequireRegular(fullPath);

        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, useAsync: true);

        return stream.StartAtAsync(start, cancellationToken);
    }

    // ---------------------------------------------------------------- Schreibend

    public Task<Stream> OpenWriteAsync(string relativePath, bool overwrite, CancellationToken cancellationToken = default)
    {
        var fullPath = Resolve(relativePath);

        if (overwrite)
        {
            RequireRegular(fullPath);
        }

        return Task.FromResult(Schreibend(() =>
        {
            CreateParent(fullPath);

            try
            {
                // Ohne Überschreiben entscheidet das Dateisystem, ob der Name frei ist: zwischen Nachsehen und Schreiben kann ihn jemand nehmen.
                return (Stream)new FileStream(fullPath, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 64 * 1024, useAsync: true);
            }
            catch (Exception) when (!overwrite && Path.Exists(fullPath))
            {
                throw StorageException.Conflict(PathGuard.Normalize(relativePath));
            }
        }));
    }

    private static void CreateParent(string fullPath)
    {
        if (Path.GetDirectoryName(fullPath) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }
    }

    public Task<StorageEntry> CreateDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var fullPath = Resolve(normalized);

        if (Directory.Exists(fullPath) || File.Exists(fullPath))
        {
            throw StorageException.Conflict(normalized);
        }

        var info = Schreibend(() => Directory.CreateDirectory(fullPath));
        return Task.FromResult(ToEntry(info, normalized));
    }

    public Task<StorageEntry> RenameAsync(string relativePath, string newName, CancellationToken cancellationToken = default)
    {
        if (!PathGuard.IsValidName(newName))
        {
            throw StorageException.InvalidName(newName);
        }

        var normalized = PathGuard.Normalize(relativePath);
        var source = ResolveRemovable(normalized);
        var targetPath = PathGuard.Combine(PathGuard.GetParent(normalized), newName);
        var target = Resolve(targetPath);

        if (Path.Exists(target) && !IsSameEntry(source, target))
        {
            throw StorageException.Conflict(targetPath);
        }

        if (Directory.Exists(source))
        {
            Schreibend(() => Directory.Move(source, target));
            return Task.FromResult(ToEntry(new DirectoryInfo(target), targetPath));
        }

        if (File.Exists(source))
        {
            Schreibend(() => File.Move(source, target));
            return Task.FromResult(ToEntry(new FileInfo(target), targetPath));
        }

        throw StorageException.NotFound(normalized);
    }

    public Task MoveAsync(string sourcePath, string targetPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        var source = ResolveRemovable(sourcePath);
        var target = Resolve(targetPath);
        var isDirectory = Directory.Exists(source);

        if (!isDirectory && !File.Exists(source))
        {
            throw StorageException.NotFound(PathGuard.Normalize(sourcePath));
        }

        if (Directory.Exists(target) || (File.Exists(target) && (isDirectory || !overwrite)))
        {
            throw StorageException.Conflict(PathGuard.Normalize(targetPath));
        }

        // Ein Link als Ziel bleibt stehen: ersetzt wird die Datei, auf die er zeigt.
        var realTarget = File.Exists(target) ? PathGuard.RealPath(target)! : target;

        Schreibend(() =>
        {
            if (isDirectory)
            {
                CreateParent(target);
                Directory.Move(source, target);
            }
            else if (!File.Exists(target))
            {
                CreateParent(target);
                File.Move(source, target);
            }
            else if (PathGuard.RealPath(source) != realTarget)
            {
                Replace(source, realTarget);
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Ersetzt eine Datei in einem Zug. Auf einen anderen Datenträger kopiert .NET sie; das geht hier erst neben die alte und von dort an ihren
    /// Platz - bräche das Kopieren ab, wäre sonst von beiden nur die Hälfte da.
    /// </summary>
    private static void Replace(string source, string target)
    {
        var folder = Path.GetDirectoryName(target)!;
        var beside = Path.GetDirectoryName(source) == folder ? source : Path.Combine(folder, $".{Guid.NewGuid():N}.matfile-part");

        try
        {
            if (beside != source)
            {
                File.Move(source, beside);
            }

            KeepRights(beside, target);
            File.Move(beside, target, overwrite: true);
        }
        catch when (beside != source && File.Exists(beside))
        {
            if (File.Exists(source))
            {
                File.Delete(beside);
            }
            else
            {
                File.Move(beside, source);
            }

            throw;
        }
    }

    /// <summary>Die neue Datei bekommt Besitzer und Rechte der alten: wer sie im Netzwerk benutzt, soll das danach noch können.</summary>
    private static void KeepRights(string fullPath, string replaced)
    {
        // Bei einem Link träfe es die Datei dahinter.
        if (OperatingSystem.IsWindows() || new FileInfo(fullPath).LinkTarget is not null)
        {
            return;
        }

        if (Unix.Stat(replaced) is { } old)
        {
            // Verschenken darf eine Datei nur root; sonst bleibt sie bei dem, der sie geschrieben hat.
            Unix.chown(fullPath, old.Owner, old.Group);
        }

        try
        {
            File.SetUnixFileMode(fullPath, File.GetUnixFileMode(replaced));
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            // Die Datei gehört jemand anderem, oder das Dateisystem kennt keine Rechte: dann bleiben ihre eigenen.
        }
    }

    /// <summary>
    /// Gibt einer Datei Besitzer und Gruppe einer anderen. False, wo MatFile das nicht darf: eine Datei verschenken kann nur root,
    /// und manches Netzlaufwerk lässt auch den nicht gelten.
    /// </summary>
    public bool TryTakeOwner(string relativePath, string fromPath)
        => Unix.Stat(Resolve(fromPath)) is { } old && Unix.chown(Resolve(relativePath), old.Owner, old.Group) == 0;

    public Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);

        if (normalized.Length == 0)
        {
            throw StorageException.InvalidPath(normalized);
        }

        var fullPath = Resolve(normalized);

        if (!Directory.Exists(fullPath))
        {
            throw StorageException.NotFound(normalized);
        }

        if (Directory.EnumerateFileSystemEntries(fullPath).Any())
        {
            return Task.FromResult(false);
        }

        Schreibend(() => Directory.Delete(fullPath, recursive: false));
        return Task.FromResult(true);
    }

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var fullPath = ResolveRemovable(normalized);

        if (Directory.Exists(fullPath))
        {
            Schreibend(() => Directory.Delete(fullPath, recursive: true));
            return Task.CompletedTask;
        }

        if (File.Exists(fullPath))
        {
            Schreibend(() => File.Delete(fullPath));
            return Task.CompletedTask;
        }

        throw StorageException.NotFound(normalized);
    }

    // ---------------------------------------------------------------- Platz

    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_basePath)) ?? _basePath);

            return Task.FromResult<StorageSpace?>(drive.IsReady
                ? new StorageSpace(drive.TotalSize, drive.AvailableFreeSpace)
                : null);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Ohne Auskunft bleibt die Spalte einfach leer.
            return Task.FromResult<StorageSpace?>(null);
        }
    }

    // ---------------------------------------------------------------- Rechte

    /// <summary>
    /// Unter Linux stehen die rwx-Bits direkt am Eintrag. Unter Windows gibt es sie nicht -
    /// dann meldet der Provider "keine Rechte" und der Dialog blendet den Abschnitt aus.
    /// </summary>
    public Task<StoragePermissions?> GetPermissionsAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var fullPath = Resolve(normalized);

        if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
        {
            throw StorageException.NotFound(normalized);
        }

        if (OperatingSystem.IsWindows())
        {
            return Task.FromResult<StoragePermissions?>(null);
        }

        var mode = (int)File.GetUnixFileMode(fullPath) & PermissionMode.Mask;
        return Task.FromResult<StoragePermissions?>(new StoragePermissions(mode));
    }

    public Task SetPermissionsAsync(string relativePath, int mode, CancellationToken cancellationToken = default)
    {
        var normalized = PathGuard.Normalize(relativePath);
        var fullPath = Resolve(normalized);

        if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
        {
            throw StorageException.NotFound(normalized);
        }

        if (OperatingSystem.IsWindows())
        {
            throw new StorageException("permissions_unsupported", "This storage type has no POSIX permissions.");
        }

        try
        {
            File.SetUnixFileMode(fullPath, (UnixFileMode)(mode & PermissionMode.Mask));
        }
        catch (UnauthorizedAccessException)
        {
            throw StorageException.AccessDenied();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Schreibversuche auf einem nur lesbaren Bind-Mount (":ro") oder ohne Rechte enden
    /// sonst als unbehandelte Ausnahme, also als 500 - obwohl nichts kaputt ist. Hier
    /// werden sie zu einer Antwort, die die Oberfläche erklären kann.
    /// </summary>
    private static T Schreibend<T>(Func<T> aktion)
    {
        try
        {
            return aktion();
        }
        catch (UnauthorizedAccessException)
        {
            throw StorageException.AccessDenied();
        }
        catch (IOException exception) when (IstNurLesbar(exception))
        {
            throw StorageException.ReadOnly();
        }
    }

    private static void Schreibend(Action aktion)
        => Schreibend<object?>(() => { aktion(); return null; });

    /// <summary>EROFS trägt die Nummer 30; die Meldung nennt es zusätzlich im Klartext.</summary>
    private static bool IstNurLesbar(IOException exception)
        => (exception.HResult & 0xFFFF) == 30
           || exception.Message.Contains("Read-only file system", StringComparison.OrdinalIgnoreCase);

    private string Resolve(string? relativePath)
    {
        // Ist etwa die NAS nicht eingehängt, legte das Schreiben den Ordner sonst im Container an, und alles sähe nach Erfolg aus.
        if (!Directory.Exists(_basePath))
        {
            throw StorageException.RootUnavailable(_basePath);
        }

        if (!PathGuard.TryResolve(_basePath, relativePath, out var fullPath))
        {
            throw StorageException.InvalidPath(PathGuard.Normalize(relativePath));
        }

        // Das eigene Datenverzeichnis verhält sich, als gäbe es es nicht - auch hinter einem Link.
        if (_protectedPaths.Length > 0 && IsProtected(fullPath, PathGuard.RealPath(fullPath)))
        {
            throw StorageException.NotFound(PathGuard.Normalize(relativePath));
        }

        return fullPath;
    }

    /// <summary>
    /// Wie <see cref="Resolve"/>, für etwas, das von seinem Platz verschwinden soll. Der Speicherort selbst tut das nie, und auch kein Ordner,
    /// in dem MatFiles eigene Daten liegen: er sieht leer aus, weil die Liste sie verschweigt.
    /// </summary>
    private string ResolveRemovable(string? relativePath)
    {
        var fullPath = Resolve(relativePath);

        if (PathGuard.Normalize(relativePath).Length == 0 || Path.GetDirectoryName(fullPath) is not { } folder)
        {
            throw StorageException.InvalidPath(PathGuard.Normalize(relativePath));
        }

        // Ohne dem Eintrag selbst zu folgen: ist er ein Link, verschwindet nur der Link.
        var entry = Path.Combine(PathGuard.RealPath(folder) ?? folder, Path.GetFileName(fullPath));

        if (Array.Exists(_protectedPaths, directory => PathGuard.IsInside(fullPath, directory) || PathGuard.IsInside(entry, directory)))
        {
            throw StorageException.AccessDenied();
        }

        return fullPath;
    }

    /// <summary>Nur anders geschrieben ("foto.jpg", "Foto.jpg"), und im Ordner steht keiner, der schon genau so heißt: das ist der Eintrag selbst.</summary>
    private static bool IsSameEntry(string source, string target)
        => source != target
           && string.Equals(source, target, StringComparison.OrdinalIgnoreCase)
           && !Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target)!).Contains(target);

    /// <summary>
    /// Eine Pipe zu öffnen, wartet auf jemanden, der hineinschreibt - ohne Ende, und mit ihr jeder Auftrag danach. Ein Gerät wie /dev/zero hört nie auf.
    /// </summary>
    private static void RequireRegular(string fullPath)
    {
        if (Unix.Stat(fullPath) is { IsRegular: false } && File.Exists(fullPath))
        {
            throw StorageException.AccessDenied();
        }
    }

    /// <param name="realPath">Der Ort ohne Links; null, wenn er sich nicht klären ließ - dann lieber nicht ausliefern.</param>
    private bool IsProtected(string fullPath, string? realPath) => Array.Exists(
        _protectedPaths,
        directory => realPath is null || PathGuard.IsInside(directory, fullPath) || PathGuard.IsInside(directory, realPath));

    private static StorageEntry ToEntry(FileSystemInfo info, string relativePath)
    {
        var isLink = info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null;

        // Ausgeliefert wird die Datei hinter dem Link, also zählen auch deren Größe und Stand: die des Links sind die seines Textes.
        var shown = isLink && info is FileInfo && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true } target
            ? target
            : info;

        return new StorageEntry(
            info.Name,
            relativePath,
            info is DirectoryInfo,
            shown is FileInfo file ? file.Length : 0,
            shown.LastWriteTimeUtc,
            info.Name.StartsWith('.'),
            isLink);
    }

    /// <summary>Was .NET über eine Datei nicht verrät: ihre Art und wem sie gehört.</summary>
    private static class Unix
    {
        public readonly record struct Status(bool IsRegular, uint Owner, uint Group);

        /// <summary>Die Datei hinter einem Link. Null, wenn der Kernel nichts sagt oder es den Aufruf hier nicht gibt - dann gilt sie als gewöhnliche Datei.</summary>
        public static Status? Stat(string path)
        {
            const int here = -100, typeAndOwner = 0x1 | 0x8 | 0x10, regular = 0x8000;

            if (!OperatingSystem.IsLinux())
            {
                return null;
            }

            var answer = new byte[256];

            try
            {
                if (statx(here, path, 0, typeAndOwner, answer) != 0)
                {
                    return null;
                }
            }
            catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
            {
                return null;
            }

            // struct statx sieht auf jeder Architektur gleich aus: stx_uid ab 20, stx_gid ab 24, stx_mode ab 28.
            return new Status(
                (MemoryMarshal.Read<ushort>(answer.AsSpan(28)) & 0xF000) == regular,
                MemoryMarshal.Read<uint>(answer.AsSpan(20)),
                MemoryMarshal.Read<uint>(answer.AsSpan(24)));
        }

        [DllImport("libc")]
        private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] answer);

        [DllImport("libc")]
        public static extern int chown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint owner, uint group);
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace MatFile.Web.Api;

/// <summary>
/// Die feste Schnittstelle für Apps auf anderen Geräten (docs/APPS-API.md), in den Formen der Schnittstelle von MatDrive. Was hier steht, kennen Apps,
/// die schon auf fremden Telefonen liegen: ein Wort oder Feld kommt nur dazu, keines wird umbenannt oder verschwindet.
/// </summary>
public static class AppContract
{
    /// <summary>Alles für Apps liegt hier drunter; der Schlüssel eines Geräts gilt nirgends sonst.</summary>
    public const string Apps = "/api/apps";

    public const string Files = Apps + "/v1/files";

    /// <summary>Größer darf eine Datei nicht sein, die in einem Zug kommt.</summary>
    public const long MaxSimpleUploadBytes = 64L * 1024 * 1024;

    /// <summary>So groß soll ein Teilstück sein (das letzte ist kleiner).</summary>
    public const int ChunkBytes = 8 * 1024 * 1024;

    /// <summary>So groß darf ein Teilstück höchstens sein.</summary>
    public const int MaxChunkBytes = 2 * ChunkBytes;

    public const int DefaultPageSize = 200;

    public const int MaxPageSize = 500;

    /// <summary>camelCase, Fehlendes weggelassen, Aufzählungen mit ihrem Namen.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };
}

/// <summary>Die Wörter für das, was ein Server kann und was jemand an einer Stelle darf.</summary>
public static class AppCan
{
    public const string Download = "download";
    public const string Upload = "upload";
    public const string CreateFolder = "createFolder";
    public const string Rename = "rename";
    public const string Delete = "delete";
    public const string Search = "search";
    public const string Sort = "sort";

    public static readonly IReadOnlyList<string> All = [Download, Upload, CreateFolder, Rename, Delete, Search, Sort];
}

public enum AppItemKind
{
    Folder,
    File
}

/// <summary>Die Reihenfolge in einem Ordner; Ordner stehen immer zuerst.</summary>
public enum AppSort
{
    Name,
    Modified,
    Size,
    Type
}

/// <summary>Was geschieht, wenn es den Namen einer neuen Datei schon gibt.</summary>
public enum AppNameConflict
{
    /// <summary>409 mit dem Element, das den Namen hat.</summary>
    Fail,

    /// <summary>Der nächste freie Name: "Angebot (2).pdf".</summary>
    Rename
}

public sealed record AppCapabilities(
    string Product, string Version, IReadOnlyList<string> Can, long? MaxFileBytes, long MaxSimpleUploadBytes, int ChunkBytes);

/// <summary>Eine Datei oder ein Ordner. <see cref="Id"/> benennt den Platz, nicht die Datei: nach dem Umbenennen ist sie eine andere.</summary>
public sealed record AppItem
{
    public required string Id { get; init; }

    /// <summary>Fehlt bei einem Speicherort: darüber ist nichts.</summary>
    public string? ParentId { get; init; }

    public required AppItemKind Kind { get; init; }

    public required string Name { get; init; }

    public long? Size { get; init; }

    public string? ContentType { get; init; }

    /// <summary>Größe und Zeitpunkt der letzten Änderung, samt Anführungszeichen; nur bei Dateien.</summary>
    public string? ETag { get; init; }

    /// <summary>
    /// Kleine Hexziffern; nur in <see cref="AppError.Current"/>, wenn eine Datei in einem Zug kam und die vorhandene genauso groß ist: daran erkennt
    /// die App ihre eigene, deren Antwort verloren ging.
    /// </summary>
    public string? Sha256 { get; init; }

    public DateTime? ModifiedAt { get; init; }

    /// <summary>Der Pfad des Ordners darüber, beginnend mit dem Namen des Speicherorts.</summary>
    public required string Location { get; init; }

    /// <summary>Was die Person dort darf; nur in der Antwort zu einem einzelnen Element.</summary>
    public IReadOnlyList<string>? Can { get; init; }
}

public sealed record AppListing(
    AppItem? Folder, IReadOnlyList<AppItem> Items, int Total, int Offset, int Limit, IReadOnlyList<string> Can);

public sealed record AppSearchPage(IReadOnlyList<AppItem> Items, int Total, int Offset, int Limit, bool IsPartial);

public sealed record AppFolderRequest(string? ParentId, string? Name);

public sealed record AppRenameRequest(string? Name);

public sealed record AppUploadRequest(long? Size, string? ParentId, string? Name, AppNameConflict OnConflict = AppNameConflict.Fail);

public sealed record AppUploadState(Guid Id, long Size, long Received, int ChunkBytes, DateTime ExpiresAt);

public sealed record AppJob(Guid Id, string Status, int Percent, string? Message = null);

/// <summary>Jeder Fehler: ein Satz in der Sprache der Anfrage, das Feld dazu und bei einem vergebenen Namen das Element, das ihn hat.</summary>
public sealed record AppError(string Message, string? Field = null, AppItem? Current = null);

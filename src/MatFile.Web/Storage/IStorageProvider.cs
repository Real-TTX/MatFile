using MatFile.Web.Data;

namespace MatFile.Web.Storage;

/// <summary>
/// Einheitlicher Zugriff auf einen Speicherort. Lokale Pfade und später SMB, NFS,
/// SFTP, FTP und WebDAV arbeiten hinter derselben Schnittstelle.
/// </summary>
public interface IStorageProvider
{
    StorageType StorageType { get; }

    /// <summary>Ist der Speicherort gerade erreichbar?</summary>
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>Inhalt eines Verzeichnisses, Ordner zuerst, danach Dateien - jeweils nach Namen.</summary>
    Task<StorageListing> ListAsync(string? relativePath, CancellationToken cancellationToken = default);

    /// <summary>Einzelner Eintrag oder null, wenn er nicht existiert.</summary>
    Task<StorageEntry?> GetAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Öffnet eine Datei zum Lesen (Download, Vorschau, Streaming). Endet der Strom, dann ist die Datei zu Ende:
    /// bricht die Gegenstelle mittendrin ab, wirft das Lesen einen Fehler - sonst gälte eine halbe Datei als ganze.
    /// </summary>
    Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default)
        => OpenReadAsync(relativePath, 0, cancellationToken);

    /// <summary>Dasselbe ab einer Stelle: wer in einem Film springt, soll nicht alles davor übertragen lassen.</summary>
    Task<Stream> OpenReadAsync(string relativePath, long start, CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- Schreibend

    /// <summary>
    /// Öffnet eine Datei zum Schreiben. Fehlende Ordner darunter werden angelegt, der Speicherort selbst nie.
    /// Ohne <paramref name="overwrite"/> bleibt eine vorhandene Datei, wie sie ist ("conflict") - soweit das Protokoll es hergibt, entscheidet das der Server.
    /// Erst das Schließen sagt, ob alles angekommen ist. Ist <paramref name="cancellationToken"/> bis dahin abgebrochen, wird nichts mehr abgeschickt,
    /// was noch aussteht: so sagt, wer schreibt, dass sein Inhalt unvollständig ist.
    /// </summary>
    Task<Stream> OpenWriteAsync(string relativePath, bool overwrite, CancellationToken cancellationToken = default);

    Task<StorageEntry> CreateDirectoryAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>Benennt einen Eintrag im selben Ordner um. Ein vorhandener anderer Eintrag bleibt immer stehen ("conflict").</summary>
    Task<StorageEntry> RenameAsync(string relativePath, string newName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verschiebt innerhalb desselben Speicherorts. Mit <paramref name="overwrite"/> ersetzt eine Datei eine Datei, und zwar so, dass bei einem
    /// Fehler die alte oder die neue ganz da ist. Ein Ordner als Ziel ist immer ein "conflict" - er wird nie gelöscht, um Platz zu machen.
    /// </summary>
    Task MoveAsync(string sourcePath, string targetPath, bool overwrite, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lässt sich zwischen diesen beiden Pfaden in einem Zug verschieben?
    /// Normalerweise ja; ein SMB-Server ohne feste Freigabe kann das aber nicht
    /// über Freigabegrenzen hinweg - dort wird stattdessen kopiert und gelöscht.
    /// </summary>
    bool CanMove(string sourcePath, string targetPath) => true;

    /// <summary>
    /// Stehen die Einträge dieses Ordners fest? So ist es bei den Freigaben eines SMB-Servers:
    /// dort lässt sich nichts anlegen, umbenennen oder löschen.
    /// </summary>
    bool HasFixedEntries(string? relativePath) => false;

    /// <summary>Löscht einen Eintrag, einen Ordner mit allem darin. Ein Link wird selbst gelöscht, nie das, wohin er zeigt.</summary>
    Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Löscht einen Ordner nur, wenn wirklich nichts mehr darin ist - auch nichts, was <see cref="ListAsync"/> verschweigt.
    /// False, wenn er deshalb stehen bleibt.
    /// </summary>
    Task<bool> DeleteEmptyDirectoryAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Liegt ein Ordner in Wahrheit woanders, obwohl sein Eintrag nichts davon sagt? Samba folgt den Links auf seiner Platte stillschweigend.
    /// Mit <paramref name="alone"/> zählt auch ein Ordner, zu dem daneben noch ein zweiter Name führt: einer der beiden ist ein Link, und
    /// welcher, ist nicht zu erkennen.
    /// </summary>
    Task<bool> IsHiddenLinkAsync(string relativePath, bool alone, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

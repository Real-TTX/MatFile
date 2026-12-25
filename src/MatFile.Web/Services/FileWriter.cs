using FluentFTP.Exceptions;
using MatFile.Web.Data;
using MatFile.Web.Storage;

namespace MatFile.Web.Services;

/// <summary>
/// Schreibt Inhalte in die Dateien eines Speicherorts, für Kopieren, Packen, Entpacken, Hochladen und den Editor gleich: was nicht vollständig
/// ist, bleibt nicht liegen, und was schon da war, geht dabei nicht verloren.
/// </summary>
public sealed class FileWriter(UploadLocks locks, ILogger<FileWriter> logger)
{
    /// <summary>Was aus einer Datei wurde, die weg sollte.</summary>
    public enum Removal
    {
        Done,
        NotThere,

        /// <summary>Der Speicherort verweigert das Löschen, nicht nur gerade eben.</summary>
        Refused,

        Failed
    }

    /// <summary>Darf der Besitzer in seine Datei schreiben?</summary>
    private const int OwnerWrite = 1 << 7;

    /// <summary>Ein Name, unter dem eine Datei neben ihrem Ziel entsteht.</summary>
    public static string HiddenName(Guid id) => $".{id:N}.matfile-part";

    // ---------------------------------------------------------------- Eine neue Datei

    /// <param name="size">Wie groß der Inhalt sein muss; 0: unbekannt.</param>
    public Task CopyAsync(
        IStorageProvider target, string path, bool overwrite, Stream content, long size, CancellationToken cancellationToken)
        => WriteAsync(target, path, overwrite, (output, token) => CopyAllAsync(content, output, size, token), cancellationToken);

    /// <summary>
    /// Öffnet die Datei, lässt <paramref name="write"/> sie füllen und schließt sie. Scheitert das, ist der Inhalt unvollständig: dann wird er
    /// nicht mehr abgeschickt, und eine Datei, die hier angefangen wurde, kommt wieder weg - auch nach einem Abbruch.
    /// </summary>
    public async Task WriteAsync(
        IStorageProvider target, string path, bool overwrite, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Scheitert schon das Öffnen, liegt dort nichts von uns.
        var output = await target.OpenWriteAsync(path, overwrite, abandon.Token);
        var counted = new CountingStream(output);

        // WebDAV schickt alles erst beim Schließen. Bis dahin liegt dort nichts von uns, und den Namen kann inzwischen jemand anders genommen haben.
        var isSentLast = target.StorageType == StorageType.WebDav;

        try
        {
            await write(counted, abandon.Token);

            if (isSentLast && !overwrite && await target.GetAsync(path, abandon.Token) is not null)
            {
                throw StorageException.Conflict(path);
            }
        }
        catch
        {
            await abandon.CancelAsync();
            await CloseQuietlyAsync(output);

            if (!overwrite && !isSentLast)
            {
                await RemoveRestAsync(target, path, counted.Written, isComplete: false);
            }

            throw;
        }

        try
        {
            await output.DisposeAsync();
        }
        catch (Exception exception) when (!overwrite && exception is not StorageException { Code: "conflict" })
        {
            await RemoveRestAsync(target, path, counted.Written, isComplete: true);
            throw;
        }
    }

    /// <summary>Kopiert alles. Kommt weniger, als es sein müsste, ist die Verbindung abgerissen - auch wenn die Bibliothek es nicht sagt.</summary>
    /// <param name="sizeNow">Fragt noch einmal nach der Größe, wenn weniger kam: die Datei kann inzwischen geschrumpft sein.</param>
    public static async Task CopyAllAsync(
        Stream content, Stream output, long size, CancellationToken cancellationToken, Func<Task<long?>>? sizeNow = null)
    {
        var counted = new CountingStream(output);
        await content.CopyToAsync(counted, cancellationToken);

        if (counted.Written < size && (sizeNow is null || await sizeNow() != counted.Written))
        {
            throw new StorageException("connection_failed", $"Only {counted.Written} of {size} bytes arrived.");
        }
    }

    /// <summary>
    /// Nimmt den Rest einer Datei weg, die hier angefangen wurde. Liegt dort mehr, als geschickt wurde, gehört sie jemand anderem.
    /// Ist der Inhalt vollständig und ganz da, ging nur die Antwort verloren.
    /// </summary>
    public async Task RemoveRestAsync(IStorageProvider target, string path, long sent, bool isComplete)
    {
        try
        {
            if (await target.GetAsync(path) is { IsDirectory: false } there && (there.Size < sent || (there.Size == sent && !isComplete)))
            {
                await target.DeleteAsync(path);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Eine unvollständige Datei blieb liegen: {Path}", path);
        }
    }

    /// <summary>Entfernt eine Datei unter einem versteckten Namen, der sicher uns gehört.</summary>
    public async Task<Removal> RemoveAsync(IStorageProvider provider, string path)
    {
        try
        {
            await provider.DeleteAsync(path);
            return Removal.Done;
        }
        catch (StorageException exception) when (exception.Code == "not_found")
        {
            return Removal.NotThere;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Eine unvollständige Datei blieb liegen: {Path}", path);
            return IsRefusal(exception) ? Removal.Refused : Removal.Failed;
        }
    }

    private async Task CloseQuietlyAsync(Stream output)
    {
        try
        {
            await output.DisposeAsync();
        }
        catch (Exception exception)
        {
            // Der Grund steht schon fest; dieser hier ist nur seine Folge.
            logger.LogDebug(exception, "Eine abgebrochene Datei ließ sich nicht schließen");
        }
    }

    // ---------------------------------------------------------------- Eine vorhandene Datei

    /// <summary>
    /// Ersetzt den Inhalt einer Datei. Der neue liegt erst vollständig daneben und kommt dann in einem Zug an seinen Platz: geht etwas schief,
    /// steht dort noch der alte. Wo das nicht geht oder die Rechte an der Datei änderte, wird hineingeschrieben. Abbrechen lässt sich das nicht mehr.
    /// </summary>
    public async Task<StorageEntry> ReplaceAsync(IStorageProvider provider, StorageRoot root, string path, Stream content)
    {
        var old = await provider.GetAsync(path);

        if (old is { IsDirectory: true })
        {
            throw StorageException.Conflict(path);
        }

        Removal? refused = null;

        // Bei einem Link ersetzte das den Link und nicht die Datei dahinter.
        if (old is not { IsSymlink: true } && !locks.RefusesRename(root))
        {
            var hidden = PathGuard.Combine(PathGuard.GetParent(path), HiddenName(Guid.NewGuid()));

            if (await WriteBesideAsync(provider, hidden, content))
            {
                if (old is not null && !await KeepsRightsAsync(provider, path, hidden))
                {
                    // Dass der neue Inhalt Platz hat, steht damit fest; jetzt kommt er in die alte Datei.
                    refused = await RemoveAsync(provider, hidden) == Removal.Refused ? Removal.Refused : null;
                }
                else
                {
                    try
                    {
                        await provider.MoveAsync(hidden, path, overwrite: true);
                        return await RequireArrivedAsync(provider, path, content.Length);
                    }
                    catch (Exception exception)
                    {
                        var removal = await RemoveAsync(provider, hidden);

                        // An seinem Platz, nur die Antwort ging verloren.
                        if (removal == Removal.NotThere && await provider.GetAsync(path) is { } there && await IsWholeAsync(provider, there, content.Length))
                        {
                            return there;
                        }

                        if (RefusesMove(exception))
                        {
                            refused = removal;
                        }
                        else if (!await IsLinkAsync(provider, path))
                        {
                            throw;
                        }
                    }
                }
            }
        }

        content.Position = 0;
        await CopyAsync(provider, path, overwrite: true, content, content.Length, CancellationToken.None);
        var entry = await RequireArrivedAsync(provider, path, content.Length);

        if (refused is { } left)
        {
            locks.RenameRefused(root, forGood: left == Removal.Refused);
        }

        return entry;
    }

    /// <summary>
    /// False, wenn in diesem Ordner nichts Neues entstehen darf: in die Datei selbst lässt sich dann vielleicht trotzdem schreiben. Das sagt der
    /// Speicherort beim Öffnen, nur WebDAV erst beim Schließen. Was ein FTP-Server nach dem Inhalt meldet, ist etwas anderes: mit demselben Code
    /// nennt IIS dort ein erschöpftes Kontingent, und dann bliebe auch von der alten Datei nur ein Rest.
    /// </summary>
    private async Task<bool> WriteBesideAsync(IStorageProvider provider, string hidden, Stream content)
    {
        var isOpen = false;

        try
        {
            try
            {
                await WriteAsync(provider, hidden, overwrite: false, (output, token) =>
                {
                    isOpen = true;
                    return CopyAllAsync(content, output, content.Length, token);
                }, CancellationToken.None);
            }
            catch (Exception exception) when (IsRefusal(exception) && (!isOpen || provider.StorageType == StorageType.WebDav))
            {
                return false;
            }

            await CheckArrivedAsync(provider, hidden, content.Length);
            return true;
        }
        catch when (isOpen)
        {
            await RemoveAsync(provider, hidden);
            throw;
        }
    }

    /// <summary>
    /// Bleiben die Rechte dieselben, wenn die neue Datei an den Platz der alten tritt? Sie gehört dem, als der MatFile dort angemeldet ist, und bekam
    /// ihre Rechte vom Ordner. Nur wo Besitzer und Gruppe nachweislich übereinstimmen, sperrt der Tausch niemanden aus und öffnet sie niemandem.
    /// Eine schreibgeschützte Datei bleibt es auch hier: ob sich doch hineinschreiben lässt, entscheidet der Speicherort.
    /// </summary>
    private async Task<bool> KeepsRightsAsync(IStorageProvider provider, string path, string hidden)
    {
        if (provider is not IPermissionStorage storage)
        {
            // WebDAV kennt keine Rechte an einer Datei; an einer Freigabe (SMB) kann sie eigene haben, nur verrät sie niemand.
            return provider.StorageType == StorageType.WebDav;
        }

        try
        {
            if (await storage.GetPermissionsAsync(path) is not { } before
                || await storage.GetPermissionsAsync(hidden) is not { } now
                || (before.Mode & OwnerWrite) == 0)
            {
                return false;
            }

            var isSameOwner = before is { Owner: not null, Group: not null } && (before.Owner, before.Group) == (now.Owner, now.Group);

            // Läuft MatFile als root, übernimmt der lokale Speicherort beim Verschieben auch den Besitzer.
            if (!isSameOwner && !(provider.StorageType == StorageType.Local && Environment.IsPrivilegedProcess))
            {
                return false;
            }

            if (now.Mode != before.Mode)
            {
                await storage.SetPermissionsAsync(hidden, before.Mode);
            }

            return true;
        }
        catch (Exception exception) when (StorageFailure.CodeOf(exception) is not null)
        {
            logger.LogDebug(exception, "Die Rechte von {Path} ließen sich nicht vergleichen", path);
            return false;
        }
    }

    /// <summary>
    /// Zu einem Pfad beschreibt SFTP die Datei hinter einem Link; dass dort einer steht, sagt nur die Liste. Er kann auf einen anderen
    /// Datenträger führen, und dorthin lässt sich nichts umbenennen.
    /// </summary>
    private static async Task<bool> IsLinkAsync(IStorageProvider provider, string path)
        => (await provider.ListAsync(PathGuard.GetParent(path))).Entries.Any(entry => entry.IsSymlink && entry.Path == path);

    /// <summary>
    /// Verweigert der Speicherort das wirklich? Eine Störung sieht auf den ersten Blick genauso aus, beim nächsten Mal klappt es aber.
    /// Dass sie eine Methode nicht kennt, sagen WebDAV-Server mit 405 oder 501, FTP-Server mit einem Code ab 500 - einer davon heißt aber: kein Platz.
    /// </summary>
    public static bool IsRefusal(Exception exception) => exception switch
    {
        _ when StorageFailure.CodeOf(exception) == "space_full" => false,
        StorageException { Code: "remote_error" } => HasStatus(exception, "405", "501"),
        FtpCommandException ftp => ftp.CompletionCode.StartsWith('5'),
        _ => StorageFailure.CodeOf(exception) is "access_denied" or "read_only"
    };

    /// <summary>
    /// Verweigert er das Umbenennen? Steht vor einem WebDAV-Server ein Proxy mit TLS, passt ihm das Ziel nie: es beginnt mit "https", er selbst
    /// spricht "http". Apache antwortet dann mit 502, nginx mit 400. Ist der Proxy wirklich gestört, scheitert danach auch das Hineinschreiben.
    /// </summary>
    public static bool RefusesMove(Exception exception) => IsRefusal(exception) || HasStatus(exception, "400", "502");

    private static bool HasStatus(Exception exception, params string[] statuses)
        => exception is StorageException { Code: "remote_error" } && statuses.Contains(exception.Message.Split(' ')[0]);

    // ---------------------------------------------------------------- Ist alles angekommen?

    public static async Task<StorageEntry> RequireArrivedAsync(IStorageProvider provider, string path, long size)
        => await CheckArrivedAsync(provider, path, size)
           ?? throw new StorageException("remote_error", "The stored file is not there.");

    /// <summary>
    /// Nicht jede Gegenstelle sagt, dass sie nur einen Teil behalten hat (voller Datenträger). Null, wenn sie den Eintrag nicht zeigt, wie
    /// mancher FTP-Server Namen mit einem Punkt davor.
    /// </summary>
    public static async Task<StorageEntry?> CheckArrivedAsync(IStorageProvider provider, string path, long size)
    {
        var entry = await provider.GetAsync(path);

        if (entry is null || await IsWholeAsync(provider, entry, size))
        {
            return entry;
        }

        throw entry.Size < size
            ? StorageException.SpaceFull()
            : new StorageException("remote_error", "The stored file has another size.");
    }

    /// <summary>
    /// Ist das eine Datei dieser Größe? Null Bytes heißt zweierlei: leer, oder ein FTP-Server, der keine Größe nennt. Das erste Byte sagt, was
    /// davon stimmt - außer in einem Ordner nur zum Abgeben, wo niemand nachsehen darf.
    /// </summary>
    public static async Task<bool> IsWholeAsync(IStorageProvider provider, StorageEntry entry, long size)
    {
        if (entry.IsDirectory || entry.Size != 0 || size == 0)
        {
            return !entry.IsDirectory && entry.Size == size;
        }

        try
        {
            await using var stream = await provider.OpenReadAsync(entry.Path);
            return await stream.ReadAsync(new byte[1]) > 0;
        }
        catch (Exception exception) when (StorageFailure.CodeOf(exception) == "access_denied")
        {
            return true;
        }
    }

    // ---------------------------------------------------------------- Mitzählen

    /// <summary>
    /// Reicht alles weiter und zählt es, auch den Block, an dem es scheitert: von dem kann ein Teil angekommen sein.
    /// Schließen muss den Strom, wer ihn geöffnet hat.
    /// </summary>
    private sealed class CountingStream(Stream output) : Stream
    {
        public long Written { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => output.CanSeek;
        public override bool CanWrite => true;
        public override long Length => output.Length;

        public override long Position
        {
            get => output.Position;
            set => output.Position = value;
        }

        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => output.Seek(offset, origin);
        public override void SetLength(long value) => output.SetLength(value);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Written += buffer.Length;
            output.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Written += buffer.Length;
            return output.WriteAsync(buffer, cancellationToken);
        }
    }
}

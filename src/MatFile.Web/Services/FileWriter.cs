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
        Failed
    }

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

        try
        {
            await write(counted, abandon.Token);
        }
        catch
        {
            await abandon.CancelAsync();
            await CloseQuietlyAsync(output);

            if (!overwrite)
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
    public static async Task CopyAllAsync(Stream content, Stream output, long size, CancellationToken cancellationToken)
    {
        var counted = new CountingStream(output);
        await content.CopyToAsync(counted, cancellationToken);

        if (counted.Written < size)
        {
            throw new StorageException("connection_failed", $"Only {counted.Written} of {size} bytes arrived.");
        }
    }

    /// <summary>
    /// Nimmt den Rest einer Datei weg, die hier angefangen wurde. Liegt dort mehr, als geschickt wurde, gehört sie jemand anderem: WebDAV legt
    /// sie erst beim Schließen an. Ist der Inhalt vollständig und ganz da, ging nur die Antwort verloren.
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
            return Removal.Failed;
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
    /// steht dort noch der alte. Nur wo der Speicherort das verweigert, wird hineingeschrieben. Abbrechen lässt sich das nicht mehr.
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

            if (await WriteBesideAsync(provider, hidden, old, content))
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

                    if (!IsRefusal(exception))
                    {
                        throw;
                    }

                    refused = removal;
                }
            }
        }

        content.Position = 0;
        await CopyAsync(provider, path, overwrite: true, content, content.Length, CancellationToken.None);
        var entry = await RequireArrivedAsync(provider, path, content.Length);

        if (refused is { } left)
        {
            locks.RenameRefused(root, forGood: left == Removal.Failed);
        }

        return entry;
    }

    /// <summary>False, wenn in diesem Ordner nichts Neues entstehen darf: in die Datei selbst lässt sich dann vielleicht trotzdem schreiben.</summary>
    private async Task<bool> WriteBesideAsync(IStorageProvider provider, string hidden, StorageEntry? old, Stream content)
    {
        try
        {
            await CopyAsync(provider, hidden, overwrite: false, content, content.Length, CancellationToken.None);
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return false;
        }

        try
        {
            await CheckArrivedAsync(provider, hidden, content.Length);
        }
        catch
        {
            await RemoveAsync(provider, hidden);
            throw;
        }

        if (old is not null)
        {
            await KeepModeAsync(provider, old.Path, hidden);
        }

        return true;
    }

    /// <summary>Die neue Datei bekommt die Rechte der alten, sonst käme an sie nicht mehr heran, wer die alte lesen oder ändern durfte.</summary>
    private async Task KeepModeAsync(IStorageProvider provider, string from, string to)
    {
        if (provider is not IPermissionStorage storage)
        {
            return;
        }

        try
        {
            if (await storage.GetPermissionsAsync(from) is { } permissions)
            {
                await storage.SetPermissionsAsync(to, permissions.Mode);
            }
        }
        catch (Exception exception) when (StorageFailure.CodeOf(exception) is not null)
        {
            logger.LogWarning(exception, "Die Rechte von {Path} ließen sich nicht übernehmen", from);
        }
    }

    /// <summary>
    /// Verweigert der Speicherort das wirklich? Eine Störung sieht auf den ersten Blick genauso aus, beim nächsten Mal klappt es aber.
    /// Dass sie eine Methode nicht kennt, sagen WebDAV-Server mit 405 oder 501, FTP-Server mit einem Code ab 500 - einer davon heißt aber: kein Platz.
    /// </summary>
    public static bool IsRefusal(Exception exception) => exception switch
    {
        _ when StorageFailure.CodeOf(exception) == "space_full" => false,
        StorageException { Code: "remote_error" } remote => remote.Message.StartsWith("405 ", StringComparison.Ordinal) || remote.Message.StartsWith("501 ", StringComparison.Ordinal),
        FtpCommandException ftp => ftp.CompletionCode.StartsWith('5'),
        _ => StorageFailure.CodeOf(exception) is "access_denied" or "read_only"
    };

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

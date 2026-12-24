namespace MatFile.Web.Storage;

/// <summary>
/// Der Inhalt einer Datei, der erst beim ersten Lesen geöffnet wird: eine Antwort ohne Inhalt (304, 416, HEAD) kostet
/// den Speicherort nichts, und bis dahin lässt sich die Stelle noch wählen. Geöffnet wird gleich dort.
/// </summary>
public sealed class StorageReadStream(Func<long, CancellationToken, Task<Stream>> open, long length) : Stream
{
    private Stream? _inner;
    private long _position;

    public override bool CanRead => true;
    public override bool CanSeek => _inner is null;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => _position = _inner is null && value >= 0 ? value : throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Nie mehr als angekündigt: die Datei kann inzwischen gewachsen sein.
        var wanted = (int)Math.Min(buffer.Length, length - _position);
        if (wanted <= 0)
        {
            return 0;
        }

        _inner ??= await open(_position, cancellationToken);
        var read = await _inner.ReadAsync(buffer[..wanted], cancellationToken);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => length + offset
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (_inner is not null)
        {
            await _inner.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner?.Dispose();
        }

        base.Dispose(disposing);
    }
}

public static class StreamSkipping
{
    /// <summary>Stellt einen gerade geöffneten Strom auf diese Stelle: mit einem Sprung, wo das geht, sonst wird der Anfang gelesen und verworfen.</summary>
    public static async Task<Stream> StartAtAsync(this Stream stream, long start, CancellationToken cancellationToken)
    {
        try
        {
            if (start > 0 && stream.CanSeek)
            {
                stream.Position = start;
            }
            else
            {
                await stream.SkipAsync(start, cancellationToken);
            }

            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>Liest so viele Bytes und verwirft sie; hört früher auf, wenn der Strom zu Ende ist.</summary>
    public static async Task SkipAsync(this Stream stream, long count, CancellationToken cancellationToken)
    {
        var buffer = new byte[(int)Math.Min(64 * 1024, Math.Max(0, count))];

        while (count > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken);
            if (read == 0)
            {
                return;
            }

            count -= read;
        }
    }
}

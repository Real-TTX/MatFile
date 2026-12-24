using System.Collections.Concurrent;

namespace MatFile.Web.Services;

/// <summary>
/// Eine Sperre je Upload: zwei Anfragen zum selben Upload laufen nacheinander, nie durcheinander - und das Aufräumen fasst keinen an,
/// in den gerade geschrieben wird. Dieselben Sperren gelten je Zielordner, solange dort ein Name vergeben wird.
/// </summary>
public sealed class UploadLocks
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, DateTime> _refusals = new();

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>Wer die Sperre hält oder auf sie wartet; der Letzte räumt sie weg.</summary>
        public int Users { get; set; }
    }

    public async Task<IDisposable> EnterAsync(string key, CancellationToken cancellationToken)
    {
        var entry = Take(key);

        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(key, entry);
            throw;
        }

        return new Held(this, key, entry);
    }

    /// <summary>Die Sperre, wenn sie gerade niemand hat, sonst null.</summary>
    public IDisposable? TryEnter(string key)
    {
        var entry = Take(key);
        if (entry.Gate.Wait(0))
        {
            return new Held(this, key, entry);
        }

        Leave(key, entry);
        return null;
    }

    /// <summary>
    /// Hat dieser Speicherort eben erst verweigert, eine Datei umzubenennen? Dann bekommt sie dort gleich ihren endgültigen Namen, statt jedes
    /// Mal doppelt geschrieben zu werden. Nach einer Stunde wird es wieder versucht: das Recht kann dazugekommen sein.
    /// </summary>
    public bool RefusesRename(long rootId) => _refusals.TryGetValue(rootId, out var until) && DateTime.UtcNow < until;

    public void RenameRefused(long rootId) => _refusals[rootId] = DateTime.UtcNow + TimeSpan.FromHours(1);

    private Entry Take(string key)
    {
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                _entries[key] = entry = new Entry();
            }

            entry.Users++;
            return entry;
        }
    }

    private void Leave(string key, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users == 0)
            {
                _entries.Remove(key);
            }
        }
    }

    private sealed class Held(UploadLocks owner, string key, Entry entry) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            entry.Gate.Release();
            owner.Leave(key, entry);
        }
    }
}

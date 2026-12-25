using System.Collections.Concurrent;
using MatFile.Web.Data;

namespace MatFile.Web.Services;

/// <summary>
/// Eine Sperre je Upload: zwei Anfragen zum selben Upload laufen nacheinander, nie durcheinander - und das Aufräumen fasst keinen an,
/// in den gerade geschrieben wird. Dieselben Sperren gelten je Zielordner, solange dort ein Name vergeben wird.
/// </summary>
public sealed class UploadLocks
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, (DateTime Version, DateTimeOffset Until)> _refusals = new();

    /// <summary>Uhr der Tests.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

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
    public bool RefusesRename(StorageRoot root)
        => _refusals.TryGetValue(root.Id, out var refusal) && refusal.Version == root.UpdateDate && Clock.GetUtcNow() < refusal.Until;

    /// <param name="forGood">
    /// Der versteckte Rest ließ sich auch nicht löschen. Dann kostete jeder neue Versuch wieder eine ganze Datei, die liegen bleibt: es gilt, bis
    /// jemand den Speicherort ändert oder MatFile neu startet.
    /// </param>
    public void RenameRefused(StorageRoot root, bool forGood)
        => _refusals[root.Id] = (root.UpdateDate, forGood ? DateTimeOffset.MaxValue : Clock.GetUtcNow() + TimeSpan.FromHours(1));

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

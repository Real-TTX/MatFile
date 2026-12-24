using MatFile.Web.Api;
using MatFile.Web.Storage;

namespace MatFile.Web.Services;

/// <summary>
/// Die sortierten Listen großer Ordner, für die Seiten nach der ersten: sonst läse jede Seite den ganzen Ordner neu, bei FTP und WebDAV über
/// das Netz. Die Rechte prüft vorher, wer hier fragt; aufgehoben wird nur, was für jeden dasselbe ist.
/// </summary>
public sealed class FolderLists
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <summary>So viele Einträge bleiben höchstens im Speicher, über alle Listen: rund 50 MB.</summary>
    public const int MaxEntries = 200_000;

    private readonly Lock _lock = new();
    private readonly Dictionary<Key, Kept> _kept = [];
    private readonly HashSet<Reading> _readings = [];

    /// <summary>Uhr der Tests.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <param name="Version">Wann der Speicherort zuletzt geändert wurde: mit einer anderen Adresse ist es ein anderer Ordner.</param>
    public sealed record Key(long RootId, DateTime Version, string Path, AppSort Sort, bool Descending);

    private sealed record Kept(IReadOnlyList<StorageEntry> Entries, DateTimeOffset Until);

    public IReadOnlyList<StorageEntry>? Find(Key key)
    {
        lock (_lock)
        {
            Expire();
            return _kept.GetValueOrDefault(key)?.Entries;
        }
    }

    /// <summary>Der Ordner wird gleich gelesen. Ändert sich darin etwas, bevor die Liste fertig ist, wird sie nicht aufgehoben.</summary>
    public Reading Read(Key key)
    {
        var reading = new Reading(this, key);

        lock (_lock)
        {
            _kept.Remove(key);
            _readings.Add(reading);
        }

        return reading;
    }

    /// <summary>Dieser Eintrag ist neu, anders oder weg: die Liste seines Ordners stimmt nicht mehr, und keine unter ihm.</summary>
    public void Drop(long rootId, string? path)
    {
        var changed = PathGuard.Normalize(path);
        var parent = PathGuard.GetParent(changed);

        // Groß- und Kleinschreibung zählt nicht überall; eine Liste zu viel zu vergessen schadet nicht.
        bool IsStale(Key key) => key.RootId == rootId
                                 && (changed.Length == 0
                                     || string.Equals(key.Path, parent, StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(key.Path, changed, StringComparison.OrdinalIgnoreCase)
                                     || key.Path.StartsWith(changed + "/", StringComparison.OrdinalIgnoreCase));

        lock (_lock)
        {
            _readings.RemoveWhere(reading => IsStale(reading.Key));

            foreach (var key in _kept.Keys.Where(IsStale).ToList())
            {
                _kept.Remove(key);
            }
        }
    }

    private void Keep(Reading reading, IReadOnlyList<StorageEntry> entries)
    {
        lock (_lock)
        {
            Expire();

            if (!_readings.Contains(reading) || entries.Count > MaxEntries)
            {
                return;
            }

            while (_kept.Values.Sum(kept => kept.Entries.Count) + entries.Count > MaxEntries)
            {
                _kept.Remove(_kept.MinBy(kept => kept.Value.Until).Key);
            }

            _kept[reading.Key] = new Kept(entries, Clock.GetUtcNow() + Lifetime);
        }

        _ = ExpireLaterAsync();
    }

    /// <summary>Auch wenn niemand mehr fragt, soll der Speicher wieder frei werden.</summary>
    private async Task ExpireLaterAsync()
    {
        await Task.Delay(Lifetime + TimeSpan.FromSeconds(1));

        lock (_lock)
        {
            Expire();
        }
    }

    private void Expire()
    {
        var now = Clock.GetUtcNow();

        foreach (var key in _kept.Where(kept => kept.Value.Until <= now).Select(kept => kept.Key).ToList())
        {
            _kept.Remove(key);
        }
    }

    public sealed class Reading(FolderLists owner, Key key) : IDisposable
    {
        internal Key Key { get; } = key;

        public void Keep(IReadOnlyList<StorageEntry> entries) => owner.Keep(this, entries);

        public void Dispose()
        {
            lock (owner._lock)
            {
                owner._readings.Remove(this);
            }
        }
    }
}

using System.Reflection;
using MatFile.Web.Api;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatFile.Tests.Platform;

/// <summary>Was eine App dem Server höchstens abverlangt: aufgehobene Listen und Suchen, die nicht enden wollen.</summary>
public sealed class AppsLimitsTests
{
    private readonly FolderLists _lists = new();

    private static FolderLists.Key Key(string path, long root = 1, AppSort sort = AppSort.Name) => new(root, default, path, sort, false);

    private static StorageEntry[] Entries(int count) => Enumerable.Range(0, count).Select(n => new StorageEntry($"{n}", $"{n}", false, 0, default)).ToArray();

    private void Keep(FolderLists.Key key, int count = 1)
    {
        using var reading = _lists.Read(key);
        reading.Keep(Entries(count));
    }

    [Fact]
    public void The_kept_lists_have_an_end()
    {
        const int most = FolderLists.MaxEntries;
        Keep(Key("alt"), most / 2);
        Keep(Key("neu"), most / 2);
        Assert.NotNull(_lists.Find(Key("alt")));

        // Die älteste geht zuerst; was allein schon zu viel ist, bleibt gar nicht.
        Keep(Key("noch eine"), 10);
        Assert.Null(_lists.Find(Key("alt")));
        Assert.Equal(most / 2, _lists.Find(Key("neu"))!.Count);
        Keep(Key("riesig"), most + 1);
        Assert.Null(_lists.Find(Key("riesig")));
        Assert.Equal(10, _lists.Find(Key("noch eine"))!.Count);
    }

    [Theory]
    [InlineData("fotos/2026/a.jpg", "fotos/2026")]
    [InlineData("fotos", "|fotos|fotos/2026|Fotos/2026/Mai")]
    [InlineData("FOTOS/2026", "fotos|fotos/2026|Fotos/2026/Mai")]
    [InlineData("fotos/20", "fotos")]
    [InlineData("", "|fotos|fotos/2026|Fotos/2026/Mai|filme")]
    public void A_change_drops_the_lists_it_can_be_seen_in(string changed, string dropped)
    {
        string[] all = ["", "fotos", "fotos/2026", "Fotos/2026/Mai", "filme"];

        foreach (var path in all)
        {
            Keep(Key(path));
            Keep(Key(path, sort: AppSort.Size));
            Keep(Key(path, root: 2));
        }

        _lists.Drop(1, changed);
        Assert.Equal(dropped.Split('|'), all.Where(path => _lists.Find(Key(path)) is null));
        Assert.Equal(dropped.Split('|'), all.Where(path => _lists.Find(Key(path, sort: AppSort.Size)) is null));
        Assert.All(all, path => Assert.NotNull(_lists.Find(Key(path, root: 2))));
    }

    [Fact]
    public void A_list_that_was_outdated_while_it_was_read_is_not_kept()
    {
        using (var reading = _lists.Read(Key("fotos")))
        {
            _lists.Drop(1, "fotos/neu.jpg");
            reading.Keep(Entries(3));
        }

        Assert.Null(_lists.Find(Key("fotos")));

        // Wer die erste Seite neu liest, meint die alte Liste nicht mehr.
        Keep(Key("fotos"));
        using (_lists.Read(Key("fotos")))
        {
            Assert.Null(_lists.Find(Key("fotos")));
        }
    }

    // ---------------------------------------------------------------- Suche

    [Fact]
    public async Task Searches_that_do_not_end_are_counted_too()
    {
        // Eine Gegenstelle, die sich beim Verbinden nicht abbrechen lässt.
        var stuck = new TaskCompletionSource<StorageListing>();
        var provider = Stuck.At(stuck.Task);
        var search = new SearchService(null!, NullLogger<SearchService>.Instance);
        Task<(IReadOnlyList<SearchService.PlacedHit> Hits, bool IsPartial)> Find(long user) => search.FindAsync(user, [new(1, provider, "")], "abc", default);

        var hanging = new List<Task<(IReadOnlyList<SearchService.PlacedHit> Hits, bool IsPartial)>>();
        for (var number = 1; number <= 20; number++)
        {
            hanging.Add(Find(1));
            Assert.True(SpinWait.SpinUntil(() => ((Stuck)(object)provider).Asked == number, TimeSpan.FromSeconds(5)));
        }

        Assert.All(await Task.WhenAll(hanging[..16]).WaitAsync(TimeSpan.FromSeconds(5)), answer => Assert.True(answer.IsPartial));
        Assert.Equal("too_many_searches", (await Assert.ThrowsAsync<StorageException>(() => Find(1))).Code);

        // Eine andere Person sucht weiter, und danach geht es auch hier wieder.
        var other = Find(2);
        stuck.SetResult(new StorageListing("", null, [new StorageEntry("abc.txt", "abc.txt", false, 1, default)]));
        Assert.Single((await other).Hits);
        await Task.WhenAll(hanging);

        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                Assert.Single((await Find(1)).Hits);
                return;
            }
            catch (StorageException)
            {
                await Task.Delay(20);
            }
        }

        Assert.Fail("Die Plätze wurden nicht wieder frei.");
    }

    /// <summary>Ein Speicherort, von dem nur die Liste gefragt ist; so hängt der Test nicht an jeder Methode der Schnittstelle.</summary>
    public class Stuck : DispatchProxy
    {
        private Task<StorageListing> _listing = null!;
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public static IStorageProvider At(Task<StorageListing> listing)
        {
            var provider = Create<IStorageProvider, Stuck>();
            ((Stuck)(object)provider)._listing = listing;
            return provider;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IStorageProvider.ListAsync))
            {
                throw new NotSupportedException(method.Name);
            }

            Interlocked.Increment(ref _asked);
            return _listing;
        }
    }
}

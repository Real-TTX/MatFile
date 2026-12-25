using System.Reflection;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.Extensions.Logging;

namespace MatFile.Tests;

/// <summary>Nur groß statt klein geschrieben, auf einem Server, dem beides derselbe Name ist und der mittendrin wegbleibt.</summary>
public sealed class RenameTests
{
    private readonly IStorageProvider _provider = DispatchProxy.Create<IStorageProvider, Folder>();
    private readonly Errors _log = new();

    private Folder Server => (Folder)(object)_provider;

    [Fact]
    public async Task A_name_that_differs_only_in_case_is_possible()
    {
        Assert.Equal("Foto.jpg", (await RenameAsync("Foto.jpg")).Name);
        Assert.Equal(["Foto.jpg"], Server.Names);

        // Der eigene Eintrag steht im Weg, ein anderer bleibt ein anderer.
        Server.Names.Add("bild.jpg");
        Assert.Equal("conflict", (await Assert.ThrowsAsync<StorageException>(() => RenameAsync("Bild.jpg", "Foto.jpg"))).Code);
        Assert.Equal(["Foto.jpg", "bild.jpg"], Server.Names);
    }

    [Fact]
    public async Task What_does_not_get_its_new_name_gets_the_old_one_back()
    {
        Server.Before = call => call is 3 or 4 ? Gone() : null;
        Assert.Equal("connection_failed", (await Assert.ThrowsAsync<StorageException>(() => RenameAsync("Foto.jpg"))).Code);
        Assert.Equal(["foto.jpg"], Server.Names);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task A_new_name_whose_answer_got_lost_stays()
    {
        Server.After = call => call == 3 ? Gone() : null;
        Assert.Equal("Foto.jpg", (await RenameAsync("Foto.jpg")).Name);
        Assert.Equal(["Foto.jpg"], Server.Names);
    }

    [Fact]
    public async Task When_the_server_stays_away_the_log_says_where_the_file_is()
    {
        Server.Before = call => call > 2 ? Gone() : null;
        Assert.Equal("connection_failed", (await Assert.ThrowsAsync<StorageException>(() => RenameAsync("Foto.jpg"))).Code);
        var hidden = Assert.Single(Server.Names);
        Assert.EndsWith(".matfile-rename", hidden, StringComparison.Ordinal);
        Assert.Contains($"foto.jpg heißt jetzt {hidden}", Assert.Single(_log.Lines), StringComparison.Ordinal);
    }

    private Task<StorageEntry> RenameAsync(string newName, string path = "foto.jpg") => FileOperationService.RenameEntryAsync(_provider, path, newName, _log);

    private static StorageException Gone() => new("connection_failed", "weg");

    /// <summary>Ein Ordner, in dem Groß- und Kleinschreibung nicht zählt; gefragt sind nur Liste und Umbenennen.</summary>
    public class Folder : DispatchProxy
    {
        private int _calls;

        public List<string> Names { get; } = ["foto.jpg"];

        /// <summary>Der Fehler, bevor das Umbenennen mit dieser Nummer geschieht - oder danach, dann ist es trotzdem geschehen.</summary>
        public Func<int, Exception?>? Before { get; set; }

        public Func<int, Exception?>? After { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IStorageProvider.ListAsync) => Task.FromResult(new StorageListing("", null, [.. Names.Select(EntryOf)])),
            nameof(IStorageProvider.RenameAsync) => RenameAsync((string)args![0]!, (string)args[1]!),
            _ => throw new NotSupportedException(method.Name)
        };

        private Task<StorageEntry> RenameAsync(string path, string newName)
        {
            var call = ++_calls;

            if (Before?.Invoke(call) is { } before)
            {
                return Task.FromException<StorageEntry>(before);
            }

            if (Names.Contains(newName, StringComparer.OrdinalIgnoreCase))
            {
                return Task.FromException<StorageEntry>(StorageException.Conflict(newName));
            }

            Names[Names.IndexOf(path)] = newName;
            return After?.Invoke(call) is { } after ? Task.FromException<StorageEntry>(after) : Task.FromResult(EntryOf(newName));
        }

        private static StorageEntry EntryOf(string name) => new(name, name, false, 1, default);
    }

    private sealed class Errors : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Lines.Add(formatter(state, exception));
            }
        }
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MatFile.Tests.Platform;
using MatFile.Web.Data;
using MatFile.Web.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatFile.Tests;

/// <summary>WebDAV gegen einen Server, dessen Antworten jeder Test selbst schreibt: langsam, gesperrt, ohne Längen, ohne Bereiche.</summary>
public sealed class WebDavStorageTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _methods = new();
    private readonly HttpClient _client = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private WebApplication _server = null!;
    private RequestDelegate _answer = _ => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<KestrelServerOptions>(options =>
        {
            options.Limits.MaxRequestBodySize = null;
            options.Limits.MinRequestBodyDataRate = null;
        });
        _server = builder.Build();
        _server.Run(http =>
        {
            _methods.Enqueue(http.Request.Method);
            return _answer(http);
        });
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task A_slow_upload_arrives_as_long_as_it_moves()
    {
        long received = 0;
        _answer = async http =>
        {
            if (http.Request.Method != "PUT")
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // Mit jedem Stück kürzer als die Grenze, zusammen viel länger.
            var block = new byte[1024 * 1024];
            int read;
            var pause = DateTime.UtcNow;

            while ((read = await http.Request.Body.ReadAsync(block)) > 0)
            {
                received += read;

                if (received / (4 * 1024 * 1024) != (received - read) / (4 * 1024 * 1024))
                {
                    await Task.Delay(250);
                }
            }

            Assert.True(DateTime.UtcNow - pause > TimeSpan.FromSeconds(1.5));
            http.Response.StatusCode = StatusCodes.Status201Created;
        };

        await WriteAsync(Storage(workLimit: 1.5), new byte[40 * 1024 * 1024]);
        Assert.Equal(40 * 1024 * 1024, received);
    }

    [Fact]
    public async Task An_upload_that_stands_still_ends()
    {
        var release = new TaskCompletionSource();
        _answer = async http =>
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            await (http.Request.Method == "PUT" ? release.Task : Task.CompletedTask);
        };

        var error = await Assert.ThrowsAsync<StorageException>(() => WriteAsync(Storage(workLimit: 0.5), new byte[40 * 1024 * 1024]));
        Assert.Equal("connection_failed", error.Code);
        release.SetResult();
    }

    [Fact]
    public async Task Moving_and_deleting_wait_longer_than_a_question_but_not_for_ever()
    {
        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status201Created;
            return Task.Delay(600);
        };

        await Storage(answerLimit: 0.2).MoveAsync("a.txt", "b.txt", overwrite: false);
        await Storage(answerLimit: 0.2).DeleteAsync("a.txt");

        Func<IStorageProvider, Task>[] calls =
            [storage => storage.MoveAsync("a.txt", "b.txt", overwrite: false), storage => storage.DeleteAsync("a.txt"), storage => storage.ListAsync("")];

        foreach (var call in calls)
        {
            Assert.Equal("connection_failed", (await Assert.ThrowsAsync<StorageException>(() => call(Storage(0.2, 0.2)))).Code);
        }
    }

    [Fact]
    public async Task What_somebody_cancelled_is_not_sent()
    {
        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        };

        using var cancellation = new CancellationTokenSource();
        var stream = await Storage().OpenWriteAsync("halb.bin", overwrite: true, cancellation.Token);
        await stream.WriteAsync(new byte[1000], cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.DisposeAsync());
        Assert.DoesNotContain("PUT", _methods);
    }

    [Fact]
    public async Task A_locked_file_is_locked_and_not_a_taken_name()
    {
        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status423Locked;
            return Task.CompletedTask;
        };

        Assert.Equal("locked", (await Assert.ThrowsAsync<StorageException>(() => Storage().DeleteAsync("offen.docx"))).Code);
        Assert.Equal("locked", (await Assert.ThrowsAsync<StorageException>(() => Storage().MoveAsync("offen.docx", "neu.docx", false))).Code);
    }

    [Theory]
    [InlineData("Urlaub (2025)", "/Urlaub%20(2025)/")]
    [InlineData("Urlaub (2025)", "/Urlaub%20%282025%29/")]
    [InlineData("Müller & Söhne, Köln+", "/M%C3%BCller%20&amp;%20S%c3%b6hne,%20K%C3%B6ln+/")]
    public async Task A_folder_does_not_list_itself(string name, string href)
    {
        _answer = http => MultiStatusAsync(http, Folder(href), FileAt(href + "a.txt", "<D:getcontentlength>5</D:getcontentlength>"));

        var entry = Assert.Single((await Storage().ListAsync(name)).Entries);
        Assert.Equal((name + "/a.txt", 5), (entry.Path, entry.Size));
    }

    [Fact]
    public async Task A_name_that_ends_with_a_space_keeps_its_space_all_the_way()
    {
        _answer = http => http.Request.Method == "DELETE"
            ? Task.CompletedTask
            : MultiStatusAsync(http, Folder("/"), FileAt("/a.txt", string.Empty), FileAt("/a.txt%20", string.Empty));
        var paths = new ConcurrentQueue<string>();
        var inner = _answer;
        _answer = http =>
        {
            paths.Enqueue(http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget);
            return inner(http);
        };

        var listed = (await Storage().ListAsync("")).Entries.Select(entry => entry.Path).ToList();
        Assert.Equal(["a.txt", "a.txt "], listed.Order(StringComparer.Ordinal));

        await Storage().DeleteAsync("a.txt ");
        Assert.Equal("/a.txt%20", paths.Last());
    }

    [Fact]
    public async Task A_file_without_a_length_in_the_answer_is_asked_for_it()
    {
        _answer = http =>
        {
            if (http.Request.Method == "HEAD")
            {
                http.Response.ContentLength = 77;
                return Task.CompletedTask;
            }

            return MultiStatusAsync(http, FileAt("/a.txt", string.Empty));
        };

        var entry = await Storage().GetAsync("a.txt");
        Assert.Equal((77, DateTime.UnixEpoch), (entry!.Size, entry.ModifiedDate));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reading_from_a_position_works_with_and_without_ranges(bool knowsRanges)
    {
        var content = Enumerable.Range(0, 200_000).Select(n => (byte)(n * 3)).ToArray();
        long sent = 0;
        _answer = async http =>
        {
            var from = 0;

            if (knowsRanges && http.Request.GetTypedHeaders().Range?.Ranges.Single().From is { } start)
            {
                from = (int)start;
                http.Response.StatusCode = StatusCodes.Status206PartialContent;
                http.Response.Headers.ContentRange = $"bytes {from}-{content.Length - 1}/{content.Length}";
            }

            sent = content.Length - from;
            await http.Response.Body.WriteAsync(content.AsMemory(from));
        };

        IStorageProvider storage = Storage();
        await using var stream = new StorageReadStream((start, token) => storage.OpenReadAsync("Film.mp4", start, token), content.Length);
        stream.Position = 150_000;
        var rest = new MemoryStream();
        await stream.CopyToAsync(rest);

        Assert.Equal(content[150_000..], rest.ToArray());
        Assert.Equal(knowsRanges ? 50_000 : content.Length, sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_server_that_stands_still_is_given_up(bool silent)
    {
        var content = Enumerable.Range(0, 60_000).Select(n => (byte)n).ToArray();
        var list = Encoding.UTF8.GetBytes(MultiStatus(Folder("/"), FileAt("/a.txt", string.Empty)));
        _answer = async http =>
        {
            var body = http.Request.Method == "GET" ? content : list;
            http.Response.StatusCode = (int)(http.Request.Method == "GET" ? HttpStatusCode.OK : HttpStatusCode.MultiStatus);
            http.Response.ContentLength = body.Length;

            // Acht Stücke, jedes schneller als die Grenze, zusammen länger - oder nach dem dritten nichts mehr.
            foreach (var (index, piece) in body.Chunk(body.Length / 8 + 1).Index())
            {
                await Task.Delay(silent && index == 3 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(250), http.RequestAborted);
                await http.Response.Body.WriteAsync(piece);
                await http.Response.Body.FlushAsync();
            }
        };

        IStorageProvider storage = Storage(answerLimit: silent ? 0.5 : 1.5);

        if (!silent)
        {
            Assert.Equal(content, await ReadAsync(storage));
            Assert.Single((await storage.ListAsync("")).Entries);
            return;
        }

        Func<Task>[] calls =
        [
            () => ReadAsync(storage),
            // Ein ZIP liest ohne await.
            async () =>
            {
                await using var stream = await storage.OpenReadAsync("a.txt");
                stream.CopyTo(Stream.Null);
            },
            () => storage.ListAsync(""),
            () => storage.GetAsync("a.txt")
        ];

        foreach (var call in calls)
        {
            Assert.Equal("connection_failed", (await Assert.ThrowsAsync<StorageException>(() => call().WaitAsync(TimeSpan.FromSeconds(10)))).Code);
        }
    }

    [Fact]
    public async Task A_write_that_failed_is_never_sent()
    {
        _answer = NothingThereAsync;

        // Stellvertretend für die volle Platte: ein Stück kommt nicht im Puffer an, und wer schreibt, schließt den Strom trotzdem.
        var stream = await Storage().OpenWriteAsync("Bericht.docx", overwrite: true);
        await stream.WriteAsync(new byte[100_000]);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await stream.WriteAsync(new byte[100_000], new CancellationToken(canceled: true)));

        Assert.Same(error, await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.DisposeAsync()));
        Assert.DoesNotContain("PUT", _methods);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_name_taken_during_the_upload_is_not_replaced_unasked(bool overwrite)
    {
        string? condition = null;
        _answer = async http =>
        {
            if (http.Request.Method != "PUT")
            {
                await NothingThereAsync(http);
                return;
            }

            // Inzwischen hat jemand anders dort gespeichert.
            condition = http.Request.Headers.IfNoneMatch;
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.StatusCode = condition == "*" ? StatusCodes.Status412PreconditionFailed : StatusCodes.Status204NoContent;
        };

        var stream = await Storage().OpenWriteAsync("Video.mp4", overwrite);
        await stream.WriteAsync(new byte[1000]);

        if (overwrite)
        {
            await stream.DisposeAsync();
            Assert.Null(condition);
        }
        else
        {
            Assert.Equal("conflict", (await Assert.ThrowsAsync<StorageException>(async () => await stream.DisposeAsync())).Code);
        }
    }

    [Theory]
    // Der gesperrte Eintrag zählt, nicht der Ordner darüber, der nur seinetwegen stehen blieb.
    [InlineData("locked", 424, 423, 403)]
    [InlineData("access_denied", 204, 403)]
    [InlineData("space_full", 507)]
    [InlineData("remote_error", 424)]
    // Nichts gesagt heißt nicht: erledigt.
    [InlineData("remote_error")]
    [InlineData(null, 204, 200)]
    public async Task What_was_left_behind_is_not_done(string? code, params int[] statuses)
    {
        _answer = http => MultiStatusAsync(http, statuses.Select((status, index)
            => $"<D:response><D:href>/Projekt/{index}</D:href><D:status>HTTP/1.1 {status} Grund</D:status></D:response>").ToArray());
        var storage = Storage();

        foreach (var call in new[] { () => storage.DeleteAsync("Projekt"), () => storage.MoveAsync("Projekt", "Neu", overwrite: false) })
        {
            Assert.Equal(code, (await Record.ExceptionAsync(call) as StorageException)?.Code);
        }
    }

    [Fact]
    public async Task An_answer_nobody_can_read_is_not_done()
    {
        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status207MultiStatus;
            return http.Response.WriteAsync("<html>Wartung");
        };

        Assert.NotNull(StorageFailure.CodeOf(await Assert.ThrowsAnyAsync<Exception>(() => Storage().DeleteAsync("Projekt"))));
    }

    [Theory]
    [InlineData("Datei", "Datei", true)]
    [InlineData("Datei", "Ordner", false)]
    [InlineData("Ordner", "Datei", false)]
    [InlineData("Ordner", "Ordner", false)]
    [InlineData("Ordner", null, true)]
    public async Task Only_a_file_replaces_only_a_file(string source, string? target, bool moves)
    {
        _answer = http =>
        {
            if (http.Request.Method == "MOVE")
            {
                http.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            }

            var kind = http.Request.Path == "/von" ? source : target;
            return kind is null
                ? NothingThereAsync(http)
                : MultiStatusAsync(http, kind == "Ordner" ? Folder(http.Request.Path) : FileAt(http.Request.Path, "<D:getcontentlength>5</D:getcontentlength>"));
        };

        var error = await Record.ExceptionAsync(() => Storage().MoveAsync("von", "nach", overwrite: true));
        Assert.Equal(moves ? null : "conflict", (error as StorageException)?.Code);
        Assert.Equal(moves, _methods.Contains("MOVE"));
    }

    [Theory]
    [InlineData(true, "/Alt/")]
    [InlineData(true, "/Alt")]
    [InlineData(false, "/Alt/", "/Alt/.htaccess")]
    // Zählt der Server etwas anderes auf als den Ordner, weiß niemand, was darin ist.
    [InlineData(false, "/anderswo/")]
    [InlineData(false)]
    public async Task Only_an_empty_folder_is_deleted_as_an_empty_one(bool deletes, params string[] hrefs)
    {
        _answer = http =>
        {
            if (http.Request.Method == "DELETE")
            {
                // Wie nginx: ein Ordner heißt nur mit Schrägstrich so.
                http.Response.StatusCode = http.Request.Path == "/Alt/" ? StatusCodes.Status204NoContent : StatusCodes.Status409Conflict;
                return Task.CompletedTask;
            }

            Assert.Equal("1", http.Request.Headers["Depth"]);
            return MultiStatusAsync(http, hrefs.Select((href, index) => index == 0 ? Folder(href) : FileAt(href, string.Empty)).ToArray());
        };

        Assert.Equal(deletes, await Storage().DeleteEmptyDirectoryAsync("Alt"));
        Assert.Equal(deletes, _methods.Contains("DELETE"));
    }

    [Theory]
    [InlineData(true)]
    // Ein echter Konflikt bleibt einer.
    [InlineData(false)]
    public async Task A_folder_is_deleted_where_only_its_address_with_a_slash_counts(bool isFolder)
    {
        _answer = http =>
        {
            http.Response.StatusCode = isFolder && http.Request.Path == "/Alt/" ? StatusCodes.Status204NoContent : StatusCodes.Status409Conflict;
            return Task.CompletedTask;
        };

        var failure = await Record.ExceptionAsync(() => Storage().DeleteAsync("Alt"));
        Assert.Equal(isFolder ? null : "conflict", (failure as StorageException)?.Code);
    }

    [Fact]
    public async Task What_is_no_folder_is_not_deleted_as_an_empty_one()
    {
        _answer = http => MultiStatusAsync(http, FileAt("/Alt", string.Empty));
        Assert.False(await Storage().DeleteEmptyDirectoryAsync("Alt"));

        _answer = NothingThereAsync;
        Assert.Equal("not_found", (await Assert.ThrowsAsync<StorageException>(() => Storage().DeleteEmptyDirectoryAsync("Alt"))).Code);
        Assert.Equal("invalid_path", (await Assert.ThrowsAsync<StorageException>(() => Storage().DeleteEmptyDirectoryAsync("/"))).Code);
        Assert.DoesNotContain("DELETE", _methods);
    }

    /// <summary>Die Grenze von HttpClient gälte auch für den Inhalt; sie darf nicht wiederkommen.</summary>
    [Fact]
    public async Task The_client_of_the_app_does_not_limit_the_whole_transfer()
    {
        await using var site = new MatFileFactory();
        var client = site.Services.GetRequiredService<IHttpClientFactory>().CreateClient(StorageProviderFactory.WebDavClient);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    private WebDavStorageProvider Storage(double answerLimit = 10, double workLimit = 10) => new(
        new StorageRoot { Name = "dav", StorageType = StorageType.WebDav, BasePath = string.Empty },
        new ConnectionSettings { Url = _server.Urls.Single() },
        null,
        _client)
    {
        AnswerLimit = TimeSpan.FromSeconds(answerLimit),
        WorkLimit = TimeSpan.FromSeconds(workLimit)
    };

    private static async Task WriteAsync(IStorageProvider storage, byte[] content)
    {
        await using var stream = await storage.OpenWriteAsync("gross.bin", overwrite: true);
        await stream.WriteAsync(content);
    }

    private static async Task<byte[]> ReadAsync(IStorageProvider storage)
    {
        await using var stream = await storage.OpenReadAsync("a.txt");
        var content = new MemoryStream();
        await stream.CopyToAsync(content);
        return content.ToArray();
    }

    private static Task NothingThereAsync(HttpContext http)
    {
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    private static Task MultiStatusAsync(HttpContext http, params string[] responses)
    {
        http.Response.StatusCode = (int)HttpStatusCode.MultiStatus;
        return http.Response.WriteAsync(MultiStatus(responses));
    }

    private static string MultiStatus(params string[] responses)
        => $"""<?xml version="1.0"?><D:multistatus xmlns:D="DAV:">{string.Concat(responses)}</D:multistatus>""";

    private static string Folder(string href) => Response(href, "<D:resourcetype><D:collection/></D:resourcetype>");

    private static string FileAt(string href, string properties) => Response(href, "<D:resourcetype/>" + properties);

    private static string Response(string href, string properties)
        => $"<D:response><D:href>{href}</D:href><D:propstat><D:prop>{properties}</D:prop></D:propstat></D:response>";
}

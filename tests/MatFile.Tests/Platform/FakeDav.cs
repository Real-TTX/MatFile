using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MatFile.Tests.Platform;

/// <summary>Gerade so viel WebDAV, wie MatFile spricht.</summary>
internal sealed class FakeDav : IAsyncDisposable
{
    private WebApplication? _server;

    public ConcurrentDictionary<string, byte[]> Files { get; } = new();

    public ConcurrentDictionary<string, byte> Folders { get; } = new() { [""] = 0 };

    /// <summary>Behält bei jedem PUT nur die Hälfte und antwortet mit diesem Status.</summary>
    public HttpStatusCode? HalfWrites { get; set; }

    /// <summary>Behält von jeder Datei höchstens so viel, sagt es aber nicht.</summary>
    public int? KeepsAtMost { get; set; }

    /// <summary>Behauptet, jede Datei sei um so viel größer, als sie ist: so sieht eine Übertragung aus, die vorzeitig endet.</summary>
    public int ClaimsMore { get; set; }

    /// <summary>Nennt bei keiner Datei ihre Größe.</summary>
    public bool HidesSizes { get; set; }

    /// <summary>Antwortet auf PROPFIND mit etwas, das kein XML ist.</summary>
    public bool Garbles { get; set; }

    /// <summary>Lehnt eine Anfrage (Methode, Pfad) mit diesem Status ab; null: sie wird ausgeführt.</summary>
    public Func<string, string, HttpStatusCode?>? Refuse { get; set; }

    /// <summary>Benennt um und antwortet dann damit statt mit 201.</summary>
    public Func<HttpStatusCode>? AfterMove { get; set; }

    /// <summary>Solange es dieses Tor gibt und es zu ist, warten die Listen.</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Wohin geschrieben wurde.</summary>
    public ConcurrentQueue<string> Puts { get; } = new();

    private int _lists;
    private int _looks;

    /// <summary>Wie oft der Inhalt eines Ordners gelesen wurde.</summary>
    public int Lists => Volatile.Read(ref _lists);

    /// <summary>Wie oft nach einem einzelnen Eintrag gefragt wurde.</summary>
    public int Looks => Volatile.Read(ref _looks);

    public int Reads { get; private set; }

    public string Address { get; private set; } = string.Empty;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _server = builder.Build();
        _server.Run(AnswerAsync);
        await _server.StartAsync();
        Address = _server.Urls.Single();
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is { } server)
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    private async Task AnswerAsync(HttpContext http)
    {
        var path = http.Request.Path.Value!.Trim('/');

        if (Refuse?.Invoke(http.Request.Method, path) is { } refused)
        {
            http.Response.StatusCode = (int)refused;
            return;
        }

        if (http.Request.Headers["Depth"] == "1")
        {
            Interlocked.Increment(ref _lists);
            await (Gate?.Task.WaitAsync(http.RequestAborted) ?? Task.CompletedTask);
        }
        else if (http.Request.Method == "PROPFIND")
        {
            Interlocked.Increment(ref _looks);
        }

        switch (http.Request.Method)
        {
            case "PROPFIND" when Garbles:
                http.Response.StatusCode = StatusCodes.Status207MultiStatus;
                await http.Response.WriteAsync("<html>Wartung");
                break;
            case "PROPFIND" when Files.ContainsKey(path) || Folders.ContainsKey(path):
                var paths = http.Request.Headers["Depth"] == "1" ? Files.Keys.Concat(Folders.Keys).Where(p => p.Length > 0 && Parent(p) == path).Prepend(path) : [path];
                http.Response.StatusCode = StatusCodes.Status207MultiStatus;
                XNamespace dav = "DAV:";
                await http.Response.WriteAsync(new XDocument(new XElement(dav + "multistatus", paths.Select(p => new XElement(dav + "response",
                    new XElement(dav + "href", "/" + string.Join('/', p.Split('/').Select(Uri.EscapeDataString))),
                    new XElement(dav + "propstat", new XElement(dav + "prop",
                        new XElement(dav + "resourcetype", Folders.ContainsKey(p) ? new XElement(dav + "collection") : null),
                        Files.TryGetValue(p, out var file) && !HidesSizes ? new XElement(dav + "getcontentlength", file.Length + ClaimsMore) : null,
                        new XElement(dav + "getlastmodified", new DateTime(2026, 12, 24, 20, 15, 0, DateTimeKind.Utc).ToString("R", CultureInfo.InvariantCulture)))))))).ToString());
                break;
            case "GET" when Files.TryGetValue(path, out var content):
                Reads++;
                await http.Response.Body.WriteAsync(content);
                break;
            case "PUT":
                using (var body = new MemoryStream())
                {
                    await http.Request.Body.CopyToAsync(body);
                    Puts.Enqueue(path);
                    var kept = Math.Min(HalfWrites is null ? body.Length : body.Length / 2, KeepsAtMost ?? long.MaxValue);
                    Files[path] = body.ToArray()[..(int)kept];
                    http.Response.StatusCode = (int)(HalfWrites ?? HttpStatusCode.Created);
                }

                break;
            case "MOVE":
                var target = Uri.UnescapeDataString(new Uri(http.Request.Headers["Destination"]!).AbsolutePath).Trim('/');

                if (http.Request.Headers["Overwrite"] != "T" && Files.ContainsKey(target))
                {
                    http.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
                    break;
                }

                http.Response.StatusCode = Files.TryRemove(path, out var moved) ? 201 : 404;

                if (moved is not null)
                {
                    Files[target] = moved;
                }

                if (http.Response.StatusCode == StatusCodes.Status201Created && AfterMove is { } after)
                {
                    http.Response.StatusCode = (int)after();
                }

                break;
            case "MKCOL":
                http.Response.StatusCode = Folders.TryAdd(path, 0) ? 201 : 405;
                break;
            case "DELETE":
                http.Response.StatusCode = Files.TryRemove(path, out _) ? 204 : 404;
                break;
            default:
                http.Response.StatusCode = 404;
                break;
        }
    }

    private static string Parent(string path) => path.LastIndexOf('/') is >= 0 and var index ? path[..index] : string.Empty;
}

using System.Globalization;
using System.Text.Json;
using MatFile.Web.Data;
using MatFile.Web.Security;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using MatPlatform;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Net.Http.Headers;

namespace MatFile.Web.Api;

/// <summary>
/// Die Aufrufe der Schnittstelle für Apps (<see cref="AppContract"/>, docs/APPS-API.md). Hier steht nur, was HTTP angeht; die Arbeit macht <see cref="AppFiles"/>.
/// Werte liest jeder Aufruf selbst: die automatische Bindung antwortet auf einen falschen Wert ohne Satz und ohne Feld.
/// </summary>
public static class AppEndpoints
{
    private const long MaxJsonBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapAppEndpoints(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup(AppContract.Files)
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(MatDeviceSignIn.Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(MatFileClaims.PermissionClaim, nameof(Permission.UseExplorer)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxJsonBytes))
            .AddEndpointFilter(AnswerAsync);

        files.MapGet("/capabilities", (AppFiles app) => Json(app.Capabilities()));

        // ---------------------------------------------------------------- Ansehen

        files.MapGet("/items", async (HttpContext http, AppFiles app) => Json(await app.ListAsync(
            CallerOf(http), Text(http, "parentId"), Choice(http, "sort", AppSort.Name), Flag(http, "descending"),
            Number(http, "offset", 0), Number(http, "limit", AppContract.DefaultPageSize), http.RequestAborted)));

        files.MapGet("/items/{id}", async (HttpContext http, string id, AppFiles app)
            => Json(await app.GetAsync(CallerOf(http), id, http.RequestAborted)));

        files.MapMethods("/items/{id}/content", [HttpMethods.Get, HttpMethods.Head], async (HttpContext http, string id, AppFiles app)
            => new ContentResult(await app.ContentAsync(CallerOf(http), id, http.RequestAborted)));

        files.MapGet("/search", async (HttpContext http, AppFiles app) => Json(await app.SearchAsync(
            CallerOf(http), Text(http, "q"), Text(http, "parentId"),
            Number(http, "offset", 0), Number(http, "limit", AppContract.DefaultPageSize), http.RequestAborted)));

        // ---------------------------------------------------------------- Ändern

        files.MapPost("/folders", async (HttpContext http, AppFiles app) =>
        {
            var request = await BodyAsync<AppFolderRequest>(http);
            return Json(await app.CreateFolderAsync(CallerOf(http), request.ParentId, request.Name, http.RequestAborted), StatusCodes.Status201Created);
        });

        files.MapPost("/items/{id}/rename", async (HttpContext http, string id, AppFiles app) =>
        {
            var request = await BodyAsync<AppRenameRequest>(http);
            return Json(await app.RenameAsync(CallerOf(http), id, request.Name, http.RequestAborted));
        });

        files.MapDelete("/items/{id}", async (HttpContext http, string id, AppFiles app, IStringLocalizer<SharedResource> text)
            => await app.DeleteAsync(CallerOf(http), id, http.RequestAborted) is { } job
                ? Json(ToJob(job, text), StatusCodes.Status202Accepted)
                : Results.NoContent());

        files.MapGet("/jobs/{id}", async (HttpContext http, string id, AppFiles app, IStringLocalizer<SharedResource> text)
            => Json(ToJob(await app.JobAsync(CallerOf(http), Token(id, "job_not_found")), text)));

        // ---------------------------------------------------------------- Hochladen

        files.MapPost("/files", async (HttpContext http, AppFiles app) => Json(
                await app.UploadAsync(
                    CallerOf(http), Text(http, "parentId"), Text(http, "name"), Choice(http, "onConflict", AppNameConflict.Fail),
                    http.Request.Body, http.Request.ContentLength, http.RequestAborted),
                StatusCodes.Status201Created))
            .WithMetadata(new RequestSizeLimitAttribute(AppContract.MaxSimpleUploadBytes));

        files.MapPost("/uploads", async (HttpContext http, AppFiles app)
            => Json(await app.BeginUploadAsync(CallerOf(http), await BodyAsync<AppUploadRequest>(http), http.RequestAborted), StatusCodes.Status201Created));

        files.MapGet("/uploads/{id}", async (HttpContext http, string id, AppFiles app)
            => Json(await app.UploadStateAsync(CallerOf(http), Token(id, "upload_not_found"))));

        files.MapPut("/uploads/{id}/chunk", async (HttpContext http, string id, AppFiles app) =>
            {
                if (http.Request.ContentLength > AppContract.MaxChunkBytes)
                {
                    throw new StorageException("piece_too_large", "The piece is too large.");
                }

                var offset = LongNumber(http, "offset") ?? throw new AppFileException("invalid_value", "offset");
                return Json(await app.AppendAsync(CallerOf(http), Token(id, "upload_not_found"), offset, http.Request.Body, http.RequestAborted));
            })
            .WithMetadata(new RequestSizeLimitAttribute(AppContract.MaxChunkBytes));

        files.MapPost("/uploads/{id}/finish", async (HttpContext http, string id, AppFiles app)
            => Json(await app.FinishUploadAsync(CallerOf(http), Token(id, "upload_not_found"), http.RequestAborted), StatusCodes.Status201Created));

        files.MapDelete("/uploads/{id}", async (HttpContext http, string id, AppFiles app) =>
        {
            await app.AbortUploadAsync(CallerOf(http), Token(id, "upload_not_found"));
            return Results.NoContent();
        });

        // Was es nicht gibt, beantwortet sonst die Fehlerseite - oder die Anmeldung mit 401, und die App hielte sich für abgemeldet.
        files.Map("/{**rest}", IResult () => throw new StorageException("unknown_call", "Unknown call."));

        return app;
    }

    /// <summary>Die Antwort der Bremse unter /api/apps; Status und Wartezeit stehen schon.</summary>
    public static Task TooManyRequestsAsync(HttpContext http)
        => http.Response.WriteAsJsonAsync(new AppError(TextsOf(http)["Apps.TooManyRequests"]), AppContract.Json, http.RequestAborted);

    // ---------------------------------------------------------------- Antworten

    /// <summary>
    /// Führt einen Aufruf samt seiner Antwort aus und macht aus jedem Fehler das JSON der Schnittstelle. Was im Server geschah, steht nur im Log.
    /// </summary>
    private static async ValueTask<object?> AnswerAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;

        // Nie die HTML-Fehlerseite, auch nicht für eine Antwort ohne Inhalt.
        if (http.Features.Get<IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }

        http.Response.Headers.CacheControl = "no-store";

        try
        {
            if (await next(context) is IResult result)
            {
                await result.ExecuteAsync(http);
            }
        }
        catch (Exception exception)
        {
            var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AppEndpoints));

            if (http.RequestAborted.IsCancellationRequested)
            {
                log.LogDebug(exception, "Die App hat {Method} {Path} abgebrochen", http.Request.Method, http.Request.Path);
            }
            else if (http.Response.HasStarted)
            {
                // Der Inhalt ist schon unterwegs: nur eine abgerissene Verbindung sagt der App noch, dass er nicht vollständig ist.
                log.LogWarning(exception, "Die Antwort auf {Path} brach ab", http.Request.Path);
                http.Abort();
            }
            else
            {
                await FailAsync(http, exception, log);
            }
        }

        return Results.Empty;
    }

    private static Task FailAsync(HttpContext http, Exception exception, ILogger log)
    {
        var (status, text, field) = Describe(CodeOf(exception));

        if (status == StatusCodes.Status500InternalServerError)
        {
            log.LogError(exception, "{Method} {Path} ist fehlgeschlagen", http.Request.Method, http.Request.Path);
        }
        else if (status is StatusCodes.Status503ServiceUnavailable or StatusCodes.Status507InsufficientStorage)
        {
            log.LogWarning(exception, "Speicherort bei {Method} {Path} nicht verfügbar", http.Request.Method, http.Request.Path);
        }

        var known = exception as AppFileException;

        http.Response.Clear();
        http.Response.Headers.CacheControl = "no-store";

        if (status == StatusCodes.Status429TooManyRequests)
        {
            http.Response.Headers.RetryAfter = "60";
        }

        return Json(new AppError(TextsOf(http)[text], known?.Field ?? field, known?.Current), status).ExecuteAsync(http);
    }

    private static string? CodeOf(Exception exception) => exception switch
    {
        // Kestrel: mehr als die Grenze dieses Aufrufs, oder ein Körper, der mittendrin endet.
        BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } => "upload_too_large",
        BadHttpRequestException => "body_incomplete",
        // Die Anfrage selbst wurde nicht abgebrochen, also war es die Zeitgrenze zur Gegenstelle.
        OperationCanceledException => "root_unavailable",
        _ => StorageFailure.CodeOf(exception)
    };

    /// <summary>Status, Satz und Feld zu einem Fehlercode. Diese Liste ist Teil der Schnittstelle.</summary>
    public static (int Status, string Text, string? Field) Describe(string? code) => code switch
    {
        "invalid_value" => (StatusCodes.Status400BadRequest, "Apps.ValueInvalid", null),
        "invalid_name" => (StatusCodes.Status400BadRequest, "Apps.NameInvalid", "name"),
        "parent_missing" => (StatusCodes.Status400BadRequest, "Apps.ParentMissing", "parentId"),
        "size_invalid" or "size_exceeded" => (StatusCodes.Status400BadRequest, "Apps.SizeInvalid", "size"),
        "upload_gap" => (StatusCodes.Status400BadRequest, "Apps.UploadGap", "offset"),
        "upload_incomplete" => (StatusCodes.Status400BadRequest, "Apps.UploadIncomplete", "offset"),
        "body_incomplete" => (StatusCodes.Status400BadRequest, "Apps.UploadIncomplete", null),

        "access_denied" => (StatusCodes.Status403Forbidden, "Apps.NotAllowed", null),
        "read_only" => (StatusCodes.Status403Forbidden, "Apps.ReadOnly", null),
        "location_fixed" => (StatusCodes.Status403Forbidden, "Apps.LocationFixed", null),
        "share_level" => (StatusCodes.Status403Forbidden, "Apps.LevelFixed", null),

        // Eine Kennung, die aus dem Speicherort hinausführt, führt nirgendwohin.
        "not_found" or "root_not_found" or "invalid_path" => (StatusCodes.Status404NotFound, "Apps.NotFound", null),
        "upload_not_found" => (StatusCodes.Status404NotFound, "Apps.UploadNotFound", null),
        "job_not_found" => (StatusCodes.Status404NotFound, "Apps.JobNotFound", null),
        "unknown_call" => (StatusCodes.Status404NotFound, "Apps.UnknownCall", null),

        "conflict" => (StatusCodes.Status409Conflict, "Apps.NameTaken", "name"),
        "upload_too_large" => (StatusCodes.Status413PayloadTooLarge, "Apps.TooLarge", "size"),
        "piece_too_large" => (StatusCodes.Status413PayloadTooLarge, "Apps.PieceTooLarge", "size"),
        "range_invalid" => (StatusCodes.Status416RangeNotSatisfiable, "Apps.RangeInvalid", null),
        "locked" => (StatusCodes.Status423Locked, "Apps.Locked", null),
        "too_many_searches" => (StatusCodes.Status429TooManyRequests, "Apps.TooManyRequests", null),

        "root_unavailable" or "connection_failed" or "remote_error" or "provider_not_supported"
            or "share_missing" or "share_not_found" or "share_list_failed" => (StatusCodes.Status503ServiceUnavailable, "Apps.Unavailable", null),
        "space_full" => (StatusCodes.Status507InsufficientStorage, "Apps.SpaceFull", null),

        _ => (StatusCodes.Status500InternalServerError, "Apps.Failed", null)
    };

    private static AppJob ToJob(JobTask job, IStringLocalizer<SharedResource> text) => new(
        job.Token,
        job.Status.ToString(),
        job.ProgressPercent,
        job.Status == JobStatus.Failed ? text[Describe(AppFiles.CodeOf(job)).Text].Value : null);

    private static IResult Json<T>(T value, int status = StatusCodes.Status200OK) => Results.Json(value, AppContract.Json, statusCode: status);

    private static IStringLocalizer<SharedResource> TextsOf(HttpContext http)
        => http.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();

    /// <summary>Die Bytes einer Datei. ETag, 304, If-Range und Bereiche macht ASP.NET Core; nur der Bereich hinter dem Ende braucht noch seinen Satz.</summary>
    private sealed class ContentResult(AppFileContent content) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            http.Response.Headers.CacheControl = "private, no-cache";
            http.Response.Headers.XContentTypeOptions = "nosniff";

            await Results.Stream(
                    content.Stream, content.ContentType, content.Name, content.ModifiedUtc, EntityTagHeaderValue.Parse(content.ETag), enableRangeProcessing: true)
                .ExecuteAsync(http);

            if (http.Response.StatusCode != StatusCodes.Status416RangeNotSatisfiable)
            {
                return;
            }

            http.Response.ContentLength = null;
            http.Response.Headers.Remove(HeaderNames.ContentDisposition);
            await Json(new AppError(TextsOf(http)[Describe("range_invalid").Text]), StatusCodes.Status416RangeNotSatisfiable).ExecuteAsync(http);
        }
    }

    // ---------------------------------------------------------------- Anfragen lesen

    /// <summary>Person und Gerät der Anfrage; ohne beides kommt niemand durch die Anmeldung.</summary>
    private static AppCaller CallerOf(HttpContext http)
        => new(http.User.GetUserId() ?? throw new InvalidOperationException("No user."), http.MatDevice()?.DeviceName);

    private static string? Text(HttpContext http, string name) => http.Request.Query[name].ToString() is { Length: > 0 } value ? value : null;

    private static long? LongNumber(HttpContext http, string name)
        => Text(http, name) is not { } text ? null
            : long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number
            : throw new AppFileException("invalid_value", name);

    private static int Number(HttpContext http, string name, int otherwise)
        => (int)Math.Clamp(LongNumber(http, name) ?? otherwise, int.MinValue, int.MaxValue);

    private static bool Flag(HttpContext http, string name)
        => Text(http, name) is { } text && (bool.TryParse(text, out var value) ? value : throw new AppFileException("invalid_value", name));

    private static T Choice<T>(HttpContext http, string name, T otherwise) where T : struct, Enum
    {
        if (Text(http, name) is not { } text)
        {
            return otherwise;
        }

        // Nur die Wörter der Schnittstelle, keine Zahlen.
        foreach (var value in Enum.GetValues<T>())
        {
            if (string.Equals(value.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        throw new AppFileException("invalid_value", name);
    }

    private static Guid Token(string id, string otherwise)
        => Guid.TryParse(id, out var token) ? token : throw new StorageException(otherwise, "Not an id.");

    private static async Task<T> BodyAsync<T>(HttpContext http) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Request.Body, AppContract.Json, http.RequestAborted)
                   ?? throw new AppFileException("invalid_value");
        }
        catch (JsonException exception)
        {
            // Der Pfad im JSON ist das Feld: "$.onConflict".
            throw new AppFileException("invalid_value", exception.Path is ['$', '.', .. var field] ? field : null);
        }
    }
}

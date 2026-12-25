using System.Security.Claims;
using MatFile.Web.Security;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.AspNetCore.StaticFiles;

namespace MatFile.Web.Api;

/// <summary>
/// JSON-Schnittstelle für den Explorer. Alle Antworten sind relativ zum jeweiligen Root -
/// der echte Pfad im Container verlässt die Anwendung nie.
/// </summary>
public static class FileSystemEndpoints
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public record RootResponse(long Id, string Name, string Type, string? Icon, int SortOrder, RootPermissions Permissions);

    /// <param name="IsUnusable">Der Pfad führt zu einem anderen Eintrag (<see cref="FileNames.LeadsBack"/>): zeigen ja, etwas damit tun nein.</param>
    public record EntryResponse(
        string Name, string Path, bool IsDirectory, long Size, DateTime Modified,
        bool IsHidden, bool IsSymlink, string Preview, bool IsUnusable);

    public record ListResponse(
        long RootId,
        string RootName,
        string Path,
        string? ParentPath,
        RootPermissions Permissions,
        IReadOnlyList<EntryResponse> Entries);

    public static IEndpointRouteBuilder MapFileSystemEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/fs").RequireAuthorization(MatFilePolicies.UseExplorer);

        group.MapGet("/roots", async (StorageRootService roots, ClaimsPrincipal user) =>
        {
            var accessible = await roots.GetAccessibleRootsAsync(user);

            return Results.Ok(accessible.Select(r => new RootResponse(
                r.Id, r.Name, r.StorageType.ToString(), r.DisplayIcon, r.SortOrder, r.Permissions)));
        });

        // Erreichbarkeit einer Freigabe - wird von der Seitenleiste nachgeladen,
        // damit der erste Aufbau nicht auf die Gegenstellen warten muss.
        group.MapGet("/status", async (
            long rootId,
            StorageRootService roots,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            var opened = await roots.OpenAsync(user, rootId);
            if (opened is not { } access)
            {
                return Results.Json(new { error = "root_not_found" }, statusCode: StatusCodes.Status404NotFound);
            }

            try
            {
                return Results.Ok(new { rootId, available = await access.Provider.IsAvailableAsync(cancellationToken) });
            }
            catch (StorageException)
            {
                return Results.Ok(new { rootId, available = false });
            }
        });

        // Belegung eines Speicherorts - für die Übersicht "Dieser PC".
        group.MapGet("/space", async (
            long rootId,
            StorageRootService roots,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            var opened = await roots.OpenAsync(user, rootId);
            if (opened is not { } access)
            {
                return Results.Json(new { error = "root_not_found" }, statusCode: StatusCodes.Status404NotFound);
            }

            if (access.Provider is not IStorageSpace provider)
            {
                return Results.Ok(new { supported = false });
            }

            try
            {
                var space = await provider.GetSpaceAsync(cancellationToken);

                return space is null
                    ? Results.Ok(new { supported = false })
                    : Results.Ok(new
                    {
                        supported = true,
                        space.Total,
                        space.Free,
                        space.Used,
                        percent = space.UsedPercent
                    });
            }
            catch (StorageException)
            {
                // Eine Gegenstelle, die gerade nicht antwortet, ist kein Fehler der Übersicht.
                return Results.Ok(new { supported = false });
            }
        });

        group.MapGet("/list", async (
            long rootId,
            string? path,
            StorageRootService roots,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            var opened = await roots.OpenAsync(user, rootId);
            if (opened is not { } access)
            {
                return Results.Json(new { error = "root_not_found" }, statusCode: StatusCodes.Status404NotFound);
            }

            try
            {
                var listing = await access.Provider.ListAsync(path, cancellationToken);

                return Results.Ok(new ListResponse(
                    access.Root.Id,
                    access.Root.Name,
                    listing.Path,
                    listing.ParentPath,
                    access.Permissions,
                    listing.Entries.Select(e => new EntryResponse(
                        e.Name, e.Path, e.IsDirectory, e.Size, e.ModifiedDate, e.IsHidden, e.IsSymlink,
                        e.IsDirectory ? "none" : PreviewPolicy.KindOf(e.Name).ToString().ToLowerInvariant(), !FileNames.LeadsBack(e))).ToList()));
            }
            catch (StorageException exception)
            {
                var status = exception.Code switch
                {
                    "not_found" => StatusCodes.Status404NotFound,
                    "invalid_path" => StatusCodes.Status400BadRequest,
                    "root_unavailable" => StatusCodes.Status503ServiceUnavailable,
                    _ => StatusCodes.Status400BadRequest
                };

                return Results.Json(new { error = exception.Code }, statusCode: status);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { error = "access_denied" }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        group.MapGet("/download", async (
            long rootId,
            string path,
            StorageRootService roots,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            var opened = await roots.OpenAsync(user, rootId);
            if (opened is not { } access)
            {
                return Results.Json(new { error = "root_not_found" }, statusCode: StatusCodes.Status404NotFound);
            }

            if (!access.Permissions.CanDownload)
            {
                return Results.Json(new { error = "access_denied" }, statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                var entry = await access.Provider.GetAsync(path, cancellationToken);
                if (entry is null || entry.IsDirectory)
                {
                    return Results.Json(new { error = "not_found" }, statusCode: StatusCodes.Status404NotFound);
                }

                var stream = await access.Provider.OpenReadAsync(path, cancellationToken);

                if (!ContentTypes.TryGetContentType(entry.Name, out var contentType))
                {
                    contentType = "application/octet-stream";
                }

                return Results.File(stream, contentType, entry.Name, entry.ModifiedDate, enableRangeProcessing: true);
            }
            catch (StorageException exception)
            {
                var status = exception.Code == "not_found"
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest;

                return Results.Json(new { error = exception.Code }, statusCode: status);
            }
        });

        return app;
    }
}

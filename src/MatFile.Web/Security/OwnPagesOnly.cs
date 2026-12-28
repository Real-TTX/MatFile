namespace MatFile.Web.Security;

/// <summary>
/// Änderungen unter /api, die nur das Cookie ausweist, kommen von einer Seite von MatFile selbst. SameSite=Lax reicht dafür nicht: andere Brücken derselben
/// MatCloud (<c>https://andere.&lt;Domäne&gt;</c>) sind für den Browser dieselbe Site, und ein POST ohne Inhalt braucht keine Vorabfrage.
/// Razor Pages haben ihr eigenes Token; Apps, Skripte und die Plattform weisen sich nicht mit dem Cookie aus oder sind kein Browser.
/// </summary>
public static class OwnPagesOnly
{
    /// <summary>Hinter UseAuthentication und vor UseAuthorization: angemeldet ist hier nur, wen das Cookie ausweist.</summary>
    public static IApplicationBuilder UseOwnPagesOnly(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (context.User.Identity?.IsAuthenticated == true && context.Request.Path.StartsWithSegments("/api") && IsForeign(context.Request))
        {
            await Results.Json(new { error = "foreign_page" }, statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
            return;
        }

        await next(context);
    });

    /// <summary>
    /// Eine Änderung, die ein Browser für eine fremde Seite schickt. Über https und auf localhost sagt er es selbst (Sec-Fetch-Site), sonst nennt er die Herkunft; hinter
    /// einem Proxy, der den Host ändert, steht der richtige in X-Forwarded-Host. Nur der Name zählt: Cookies gelten ohnehin für alle Ports eines Hosts.
    /// </summary>
    public static bool IsForeign(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        {
            return false;
        }

        if (request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } site)
        {
            return site is not ("same-origin" or "none");
        }

        if (request.Headers.Origin.ToString() is not { Length: > 0 } origin)
        {
            return false;
        }

        return !Uri.TryCreate(origin, UriKind.Absolute, out var from)
            || !(IsHost(from, request.Host) || request.Headers["X-Forwarded-Host"].ToString().Split(',').Any(host => IsHost(from, new HostString(host.Trim()))));
    }

    private static bool IsHost(Uri origin, HostString host) => host.HasValue && string.Equals(origin.Host, host.Host, StringComparison.OrdinalIgnoreCase);
}

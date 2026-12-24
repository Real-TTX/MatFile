using MatFile.Web.Data;
using MatFile.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatFile.Web.Pages;

/// <summary>Der Explorer. Die Oberfläche wird hier gerahmt, die Interaktion läuft über /api.</summary>
public class IndexModel : PageModel
{
    public bool CanExplore => User.HasPermission(Permission.UseExplorer);

    public bool CanManageRoots => User.HasPermission(Permission.ManageRoots);

    /// <param name="admin">Alte Adressen der Verwaltung (/?admin=users): sie führen zu den Seiten von heute.</param>
    public IActionResult OnGet(string? admin) => admin?.ToLowerInvariant() switch
    {
        "users" => Redirect("/Admin/Users"),
        "roles" => Redirect("/Admin/Roles"),
        "roots" => Redirect("/Admin/Locations"),
        "activity" => Redirect("/Admin/Activity"),
        "system" => Redirect("/Admin/System"),
        _ => Page()
    };
}

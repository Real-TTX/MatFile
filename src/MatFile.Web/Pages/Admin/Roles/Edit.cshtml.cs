using MatFile.Web.Data;
using MatFile.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin.Roles;

/// <summary>Eine Rolle anlegen oder bearbeiten. Bei einer Systemrolle lässt sich nur die Beschreibung ändern.</summary>
public sealed class EditModel(RoleService roles, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    private const string ListUrl = "/Admin/Roles";

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string? Name { get; set; }

    [BindProperty] public string? Description { get; set; }

    [BindProperty] public List<Permission> Granted { get; set; } = [];

    public string Heading { get; private set; } = string.Empty;

    public bool IsSystem { get; private set; }

    public bool IsNew => Id is null;

    public IReadOnlyList<Permission> Permissions => RoleService.AllPermissions;

    public string PermissionLabel(Permission permission) => roles.PermissionLabel(permission);

    public async Task<IActionResult> OnGetAsync() => await PrepareAsync(fill: true) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await PrepareAsync(fill: false))
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            AddError(nameof(Name), T("Role.Error.NameRequired"));
            return Page();
        }

        var permissions = Granted.Aggregate(Permission.None, (all, one) => all | one);
        var result = await roles.SaveAsync(Id, Name, Description, permissions);

        if (!result.Success)
        {
            AddError(nameof(Name), result.Error);
            return Page();
        }

        Flash(T("Common.Saved"));
        return Redirect(ListUrl);
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        var result = Id is { } id ? await roles.DeleteAsync(id) : new SaveResult(false, T("Common.NotFound"));
        if (!result.Success)
        {
            FlashError(result.Error ?? T("Common.NotFound"));
            return Redirect($"{ListUrl}/Edit?id={Id}");
        }

        Flash(T("Role.DeletedOne"));
        return Redirect(ListUrl);
    }

    private async Task<bool> PrepareAsync(bool fill)
    {
        Heading = T("Role.New.Title");

        if (Id is not { } id)
        {
            return true;
        }

        if (await roles.GetAsync(id) is not { } role)
        {
            return false;
        }

        Heading = role.Name;
        IsSystem = role.IsSystem;

        if (fill || role.IsSystem)
        {
            Name = role.Name;
            Granted = Permissions.Where(p => role.Permissions.HasFlag(p)).ToList();
        }

        if (fill)
        {
            Description = role.Description;
        }

        return true;
    }
}

using MatFile.Web.Services;
using MatUi.Razor;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin.Roles;

/// <summary>Die Rollen; angelegt und bearbeitet wird auf der eigenen Seite.</summary>
public sealed class IndexModel(RoleService roles, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    public IReadOnlyList<RoleService.RoleListItem> Items { get; private set; } = [];

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public async Task OnGetAsync()
    {
        var query = ListFromRequest();
        var result = await roles.ListAsync(query);
        Items = result.Items;

        Toolbar = new ToolbarModel
        {
            Id = "roles",
            Action = "/Admin/Roles",
            Label = T("Admin.Roles"),
            Search = query.Search,
            SearchPlaceholder = T("Role.Search"),
            SortOptions = [new("name", T("Role.Name")), new("description", T("Role.Description"))],
            Sort = query.Sort,
            Descending = query.Descending,
            DefaultSort = "name",
            AscendingLabel = T("List.Ascending"),
            DescendingLabel = T("List.Descending"),
            Total = await roles.CountAsync(),
            Matching = result.TotalCount,
            Noun = T("Role.Many"),
            NounOne = T("Role.One")
        };
        Pager = new PagerModel { Page = query.NormalizedPage, PageSize = PageSize, Total = result.TotalCount, Url = Toolbar.UrlWithPage };
    }

    /// <summary>Die Rechte einer Rolle in Worten, bei allen Rechten nur „Alle“.</summary>
    public string PermissionText(Data.Permission permissions)
    {
        var granted = RoleService.AllPermissions.Where(p => permissions.HasFlag(p)).ToList();
        return granted.Count == 0 ? "–"
            : granted.Count == RoleService.AllPermissions.Count ? T("Common.All")
            : string.Join(", ", granted.Select(roles.PermissionLabel));
    }
}

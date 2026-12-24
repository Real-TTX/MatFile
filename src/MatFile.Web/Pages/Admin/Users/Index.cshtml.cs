using MatFile.Web.Services;
using MatUi.Razor;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin.Users;

/// <summary>Die Benutzer mit Suche, Filter und Sortierung; angelegt und bearbeitet wird auf der eigenen Seite.</summary>
public sealed class IndexModel(UserService users, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    public IReadOnlyList<UserService.UserListItem> Items { get; private set; } = [];

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public async Task OnGetAsync()
    {
        var query = ListFromRequest();
        var state = MatUi.Razor.ListQuery.Choice(Request, "state", ["active", "inactive"]);
        var result = await users.ListAsync(query, state is null ? null : state == "active");
        Items = result.Items;

        Toolbar = new ToolbarModel
        {
            Id = "users",
            Action = "/Admin/Users",
            Label = T("Admin.Users"),
            Search = query.Search,
            SearchPlaceholder = T("User.Search"),
            Filters = [new FilterField("state", T("User.Status"), [new("active", T("User.Active")), new("inactive", T("User.Inactive"))], state)],
            SortOptions =
            [
                new("username", T("User.Username")), new("displayname", T("User.DisplayName")),
                new("email", T("User.Email")), new("lastlogin", T("User.LastLogin"))
            ],
            Sort = query.Sort,
            Descending = query.Descending,
            DefaultSort = "username",
            AscendingLabel = T("List.Ascending"),
            DescendingLabel = T("List.Descending"),
            Total = await users.CountAsync(),
            Matching = result.TotalCount,
            Noun = T("User.Many"),
            NounOne = T("User.One")
        };
        Pager = new PagerModel { Page = query.NormalizedPage, PageSize = PageSize, Total = result.TotalCount, Url = Toolbar.UrlWithPage };
    }
}

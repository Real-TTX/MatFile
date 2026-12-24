using MatFile.Web.Data;
using MatFile.Web.Services;
using MatUi.Razor;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin.Locations;

/// <summary>Die Speicherorte; angelegt und bearbeitet wird auf der eigenen Seite.</summary>
public sealed class IndexModel(StorageRootService roots, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    public IReadOnlyList<StorageRootService.RootListItem> Items { get; private set; } = [];

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public async Task OnGetAsync()
    {
        var query = ListFromRequest();
        var result = await roots.ListAsync(query);
        Items = result.Items;

        Toolbar = new ToolbarModel
        {
            Id = "locations",
            Action = "/Admin/Locations",
            Label = T("Admin.Roots"),
            Search = query.Search,
            SearchPlaceholder = T("Root.Search"),
            SortOptions =
            [
                new("order", T("Root.SortOrder")), new("name", T("Root.Name")),
                new("type", T("Root.Type")), new("path", T("Root.Path"))
            ],
            Sort = query.Sort,
            Descending = query.Descending,
            DefaultSort = "order",
            AscendingLabel = T("List.Ascending"),
            DescendingLabel = T("List.Descending"),
            Total = await roots.CountAsync(),
            Matching = result.TotalCount,
            Noun = T("Root.Many"),
            NounOne = T("Root.One")
        };
        Pager = new PagerModel { Page = query.NormalizedPage, PageSize = PageSize, Total = result.TotalCount, Url = Toolbar.UrlWithPage };
    }

    public static string Icon(StorageType type) => type switch
    {
        StorageType.Smb => "server",
        StorageType.Sftp => "terminal",
        StorageType.Ftp => "exchange",
        StorageType.WebDav => "cloud",
        _ => "folder"
    };

    public string TypeName(StorageType type) => type switch
    {
        StorageType.Local => T("Explorer.TypeLocal"),
        StorageType.WebDav => "WebDAV",
        _ => type.ToString().ToUpperInvariant()
    };
}

using System.Globalization;
using System.Text.Json;
using MatFile.Web.Services;
using MatUi.Razor;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin;

/// <summary>Das Protokoll über alle Speicherorte, neueste zuerst, mit Suche und Filtern.</summary>
public sealed class ActivityModel(ActivityLogService activity, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    private readonly IStringLocalizer<SharedResource> _text = text;
    private Dictionary<long, string> _roots = [];

    public IReadOnlyList<ActivityItem> Items { get; private set; } = [];

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public async Task OnGetAsync()
    {
        var query = ListFromRequest();
        var action = MatUi.Razor.ListQuery.Text(Request, "what");
        var root = long.TryParse(MatUi.Razor.ListQuery.Text(Request, "location"), CultureInfo.InvariantCulture, out var id) ? id : (long?)null;
        var result = await activity.SearchAsync(query.Search, action, root, query, Ct);
        Items = result.Items;
        _roots = result.Roots.ToDictionary(r => r.Id, r => r.Name);

        Toolbar = new ToolbarModel
        {
            Id = "activity",
            Action = "/Admin/Activity",
            Label = T("Activity.Title"),
            Search = query.Search,
            SearchPlaceholder = T("Activity.Search"),
            Filters =
            [
                new FilterField("what", T("Activity.What"), result.Actions.Select(a => new FilterOption(a, ActionLabel(a))).ToList(), action),
                new FilterField("location", T("Activity.Where"),
                    result.Roots.Select(r => new FilterOption(r.Id.ToString(CultureInfo.InvariantCulture), r.Name)).ToList(),
                    root?.ToString(CultureInfo.InvariantCulture))
            ],
            Total = await activity.CountAsync(Ct),
            Matching = result.Total,
            Noun = T("Activity.Many"),
            NounOne = T("Activity.One")
        };
        Pager = new PagerModel { Page = query.NormalizedPage, PageSize = PageSize, Total = result.Total, Url = Toolbar.UrlWithPage };
    }

    public string ActionLabel(string action)
    {
        var label = _text["Explorer.Action" + action];
        return label.ResourceNotFound ? action : label.Value;
    }

    /// <summary>Das Gerät, von dem die Aktion kam; null: aus dem Browser.</summary>
    public static string? DeviceOf(ActivityItem item)
    {
        if (string.IsNullOrEmpty(item.Details))
        {
            return null;
        }

        try
        {
            using var details = JsonDocument.Parse(item.Details);
            return details.RootElement.ValueKind == JsonValueKind.Object
                   && details.RootElement.TryGetProperty("device", out var device)
                   && device.ValueKind == JsonValueKind.String
                ? device.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string? RootName(long? id) => id is { } root && _roots.TryGetValue(root, out var name) ? name : null;
}

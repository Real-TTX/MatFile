using MatFile.Web.Data;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin.Locations;

/// <summary>
/// Einen Speicherort anlegen oder bearbeiten: Art, Ziel, Anmeldung und die Rechte je Rolle.
/// „Durchsuchen“ und „Verbindung testen“ laufen über /api/roots (js/location.js).
/// </summary>
public sealed class EditModel(StorageRootService roots, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    private const string ListUrl = "/Admin/Locations";

    /// <summary>Die fünf Rechte einer Rolle, in der Reihenfolge der Spalten.</summary>
    public static readonly string[] Rights = ["CanRead", "CanWrite", "CanDelete", "CanUpload", "CanDownload"];

    public static readonly StorageType[] Types = [StorageType.Local, StorageType.Smb, StorageType.Sftp, StorageType.Ftp, StorageType.WebDav];

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string? Name { get; set; }

    [BindProperty] public StorageType Type { get; set; } = StorageType.Local;

    [BindProperty] public string? Path { get; set; }

    [BindProperty] public string? Host { get; set; }

    [BindProperty] public int? Port { get; set; }

    [BindProperty] public string? Share { get; set; }

    [BindProperty] public new string? Url { get; set; }

    [BindProperty] public string? Login { get; set; }

    [BindProperty] public string? Password { get; set; }

    [BindProperty] public bool ClearPassword { get; set; }

    [BindProperty] public bool UseTls { get; set; }

    [BindProperty] public bool Passive { get; set; } = true;

    [BindProperty] public bool IsEnabled { get; set; } = true;

    [BindProperty] public int? SortOrder { get; set; } = 0;

    /// <summary>Die angehakten Rechte als „RollenId:Recht“, zum Beispiel „3:CanRead“.</summary>
    [BindProperty] public List<string> Access { get; set; } = [];

    /// <summary>Wohin es nach dem Speichern zurückgeht (der Explorer schickt „/“ mit).</summary>
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }

    public List<(long Id, string Name)> Roles { get; private set; } = [];

    public string Heading { get; private set; } = string.Empty;

    public bool HasPassword { get; private set; }

    public bool IsNew => Id is null;

    public string BackUrl => !string.IsNullOrEmpty(ReturnUrl) && base.Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : ListUrl;

    public async Task<IActionResult> OnGetAsync() => await PrepareAsync(fill: true) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await PrepareAsync(fill: false))
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            AddError(nameof(Name), T("Root.Error.NameRequired"));
        }

        if (!ModelState.IsValid)
        {
            return PageWithErrors(Password);
        }

        var access = Roles.Select(role => new StorageRootService.RoleAccess(role.Id, role.Name, new RootPermissions(
            Has(role.Id, Rights[0]), Has(role.Id, Rights[1]), Has(role.Id, Rights[2]), Has(role.Id, Rights[3]), Has(role.Id, Rights[4])))).ToList();

        var connection = new ConnectionSettings
        {
            Host = Host?.Trim() ?? string.Empty,
            Port = Math.Clamp(Port ?? 0, 0, 65535),
            Share = Blank(Share),
            Url = Blank(Url),
            Username = Blank(Login),
            UseTls = UseTls,
            Passive = Passive
        };

        var icon = Id is { } id ? (await roots.GetAsync(id))?.DisplayIcon : null;
        var result = await roots.SaveAsync(
            Id, Name!, Type, Path ?? string.Empty, icon, SortOrder ?? 0, IsEnabled, access, connection, Password, ClearPassword);

        if (!result.Success)
        {
            AddError(result.Field, result.Error);
            return PageWithErrors(Password);
        }

        Flash(T("Explorer.LocationSaved"));
        return Redirect(BackUrl);
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        var result = Id is { } id ? await roots.DeleteAsync(id) : new SaveResult(false, T("Common.NotFound"));
        if (!result.Success)
        {
            FlashError(result.Error ?? T("Common.NotFound"));
            return Redirect($"{ListUrl}/Edit?id={Id}");
        }

        Flash(T("Explorer.LocationRemoved"));
        return Redirect(BackUrl);
    }

    public bool Has(long roleId, string right) => Access.Contains($"{roleId}:{right}");

    public static string TypeLabel(StorageType type, string local) => type switch
    {
        StorageType.Local => local,
        StorageType.WebDav => "WebDAV",
        _ => type.ToString().ToUpperInvariant()
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<bool> PrepareAsync(bool fill)
    {
        Heading = T("Explorer.AddLocation");

        var access = await roots.GetRoleAccessAsync(Id);
        Roles = access.Select(a => (a.RoleId, a.RoleName)).ToList();

        if (Id is not { } id)
        {
            return true;
        }

        if (await roots.GetAsync(id) is not { } root)
        {
            return false;
        }

        Heading = root.Name;
        HasPassword = !string.IsNullOrEmpty(root.SecretEncrypted);

        if (!fill)
        {
            return true;
        }

        var connection = ConnectionSettings.Parse(root.SettingsJson);
        Name = root.Name;
        Type = root.StorageType;
        Path = root.BasePath;
        Host = connection.Host;
        Port = connection.Port > 0 ? connection.Port : null;
        Share = connection.Share;
        Url = connection.Url;
        Login = connection.Username;
        UseTls = connection.UseTls;
        Passive = connection.Passive;
        IsEnabled = root.IsEnabled;
        SortOrder = root.SortOrder;
        Access = access.SelectMany(a => new[]
        {
            (Rights[0], a.Permissions.CanRead), (Rights[1], a.Permissions.CanWrite), (Rights[2], a.Permissions.CanDelete),
            (Rights[3], a.Permissions.CanUpload), (Rights[4], a.Permissions.CanDownload)
        }.Where(r => r.Item2).Select(r => $"{a.RoleId}:{r.Item1}")).ToList();

        return true;
    }
}

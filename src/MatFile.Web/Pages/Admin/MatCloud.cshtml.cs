using System.Globalization;
using MatFile.Web.Security;
using MatFile.Web.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin;

/// <summary>
/// Die Verbindung mit MatCloud: verbinden mit einem Code, den ein Konto dort bestätigt, und die Brücke - MatFile unter einer eigenen Adresse
/// von MatCloud, ohne etwas am Router zu öffnen (MatDesign docs/BRIDGE.md).
/// </summary>
public sealed class MatCloudModel(MatCloudConnection cloud, MatCloudBridge bridge, CloudBridgeService service, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    [BindProperty] public string? Server { get; set; }

    [BindProperty] public string? Name { get; set; }

    public MatCloudStatus Status { get; private set; } = new(MatCloudState.NotConnected);

    public MatCloudBridgeState Bridge { get; private set; } = new();

    /// <summary>Solange sich ohne Zutun etwas ändern kann (der Code wird bestätigt, der Tunnel kommt oder geht), sieht die Seite selbst nach.</summary>
    public string? Watch => Status.State == MatCloudState.Pending || Bridge.Wanted ? KeyOf(Status, Bridge) : null;

    public Task OnGetAsync() => LoadAsync();

    /// <summary>Der Stand als kurzer Text, ohne MatCloud zu fragen; matcloud.js lädt die Seite neu, wenn er sich ändert.</summary>
    public async Task<IActionResult> OnGetStateAsync()
    {
        Response.Headers.CacheControl = "no-store";
        return Content(KeyOf(await cloud.GetStatusAsync(Ct), bridge.Current));
    }

    public async Task<IActionResult> OnPostConnectAsync()
    {
        if (MatCloudConnection.NormalizeServer(Server) is null)
        {
            AddError(nameof(Server), T("MatCloud.ServerInvalid"));
        }
        else
        {
            try
            {
                await cloud.ConnectAsync(Server!, ct: Ct);
                return RedirectToPage();
            }
            catch (MatCloudException ex)
            {
                AddError(nameof(Server), Sentence(ex.Status is null ? MatCloudBridgeCodes.Unreachable : MatCloudBridgeCodes.Failed, ex.Message));
            }
        }

        await LoadAsync();
        return Page();
    }

    public IActionResult OnPostCancel()
    {
        cloud.CancelConnect();
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDisconnectAsync()
    {
        await service.DisconnectAsync(User.GetUserId(), Ip);
        Flash(T("MatCloud.Disconnected"));
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostOpenAsync()
    {
        try
        {
            await service.OpenAsync(Name ?? string.Empty, User.GetUserId(), Ip, Ct);
            return RedirectToPage();
        }
        catch (MatCloudException ex)
        {
            AddError(nameof(Name), Sentence(MatCloudBridge.CodeOf(ex), ex.Message));
            await LoadAsync();
            return Page();
        }
    }

    public async Task<IActionResult> OnPostCloseAsync()
    {
        await service.CloseAsync(User.GetUserId(), Ip);
        return RedirectToPage();
    }

    /// <summary>Warum die Brücke gerade nicht geht: dass es sie für dieses Konto nicht gibt, was MatFile selbst dagegen hat, dann was MatCloud sagt.</summary>
    public string? Hindrance => Bridge switch
    {
        { Wanted: false, Available: false, ReasonCode: { } code } => Sentence(code, Bridge.Reason),
        { ProblemCode: MatCloudBridgeCodes.App, Problem: { } key } => T(key),
        { ProblemCode: { } code } => Sentence(code, Bridge.Problem),
        { Connected: true } => null,
        { LastErrorCode: { } code } => Sentence(code, Bridge.LastError),
        { ReasonCode: { } code } => Sentence(code, Bridge.Reason),
        _ => null
    };

    /// <summary>Warum es keine Verbindung (mehr) gibt.</summary>
    public string? ConnectionMessage => Status switch
    {
        { State: MatCloudState.Lost } => T("MatCloud.Error." + MatCloudBridgeCodes.Lost),
        { State: MatCloudState.NotConnected, Message: { Length: > 0 } message } => IsGerman ? message : T("MatCloud.NotConfirmed"),
        _ => null
    };

    private static bool IsGerman => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";

    private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();

    private static string KeyOf(MatCloudStatus status, MatCloudBridgeState state)
        => string.Join('|', status.State, state.Wanted, state.Connected, state.ProblemCode, state.Problem, state.LastErrorCode, state.Address);

    /// <summary>
    /// Der Satz zu einem Code der Brücke, in der Sprache der Seite. Wo MatCloud mehr weiß als der Code (die Regeln für Namen, die Grenze des Kontos),
    /// gilt auf Deutsch ihr eigener Satz; einen englischen hat sie nicht.
    /// </summary>
    private string Sentence(string code, string? german)
        => IsGerman && german is { Length: > 0 } && code is (MatCloudBridgeCodes.NotAllowed or MatCloudBridgeCodes.NameInvalid or MatCloudBridgeCodes.Failed)
            ? german
            : T("MatCloud.Error." + code);

    private async Task LoadAsync()
    {
        Status = await cloud.GetStatusAsync(Ct);
        Bridge = Status.IsConnected ? await bridge.GetStateAsync(Ct) : bridge.Current;
        if (Status.IsConnected)
        {
            // MatCloud kann das Gerät eben abgelehnt haben.
            Status = await cloud.GetStatusAsync(Ct);
        }

        Server ??= Status.Server?.TrimEnd('/') ?? MatCloudOptions.DefaultServer;
        Name ??= Bridge.Name;
    }
}

// MatPlatform 2.8.0 – a copy from MatDesign, do not edit here
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace MatPlatform;

/// <summary>
/// The page of the devices (docs/PLATFORM.md "Devices"), the same in every app: while a device waits (<c>?code=</c>) the question whether to connect it, else the devices
/// of the person, each with Disconnect, and the field for a code. Drawn on the server with the classes of MatUi, no script needed. An app puts <c>&lt;mat-devices /&gt;</c>
/// on the page at <see cref="MatDeviceSignInOptions.PagePath"/>, behind its normal sign-in (with <c>@addTagHelper *, &lt;its assembly&gt;</c>).
/// </summary>
[HtmlTargetElement("mat-devices", TagStructure = TagStructure.WithoutEndTag)]
public sealed class MatDevicesTagHelper(MatDeviceSignIn devices, IMatDeviceStore store, MatDeviceSignInOptions options, IAntiforgery antiforgery) : TagHelper
{
    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = null!;

    public override async Task ProcessAsync(TagHelperContext context, TagHelperOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var http = ViewContext.HttpContext;
        output.TagName = "div";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("class", "mat-stack");
        output.Attributes.SetAttribute("data-devices", string.Empty);

        if (http.MatDevice() is not null || options.UserId(http.User) is not { Length: > 0 } userId)
        {
            output.SuppressOutput();
            return;
        }

        // Nobody else shows this page in a frame, not even another port of the same host: a click meant for something else would allow a device.
        // MAT_FRAME_ANCESTORS adds its origins to this at the end (MatFrameAncestors).
        if (!http.Response.HasStarted)
        {
            http.Response.Headers.ContentSecurityPolicy = MatFrameAncestors.Apply(http.Response.Headers.ContentSecurityPolicy.ToString(), []);
        }

        var tokens = antiforgery.GetAndStoreTokens(http);
        var html = new Render(options, options.IsGerman(http), http.Request.PathBase, tokens.FormFieldName, tokens.RequestToken ?? string.Empty);
        var code = http.Request.Query["code"].ToString();
        if (devices.Find(code) is { } request)
        {
            html.Question(request);
        }
        else
        {
            html.Result(code.Length > 0 ? "unknown" : http.Request.Query["result"].ToString());
            html.List(await store.ListAsync(userId, http.RequestAborted));
            html.Code();
        }

        output.Content.SetHtmlContent(html.ToString());
    }

    /// <summary>The markup, written with the encoder of HTML (every text is encoded: a device names itself).</summary>
    private sealed class Render(MatDeviceSignInOptions options, bool german, string pathBase, string tokenField, string token)
    {
        private readonly StringBuilder _html = new();
        private readonly HtmlEncoder _encode = HtmlEncoder.Default;

        public override string ToString() => _html.ToString();

        private string T(string de, string en) => _encode.Encode(german ? de : en);

        private string E(string? text) => _encode.Encode(text ?? string.Empty);

        public void Result(string result)
        {
            var (kind, text) = result switch
            {
                "allowed" => ("success", T("Das Gerät ist verbunden. Du kannst in die App zurückkehren.", "The device is connected. You can go back to the app.")),
                "refused" => ("info", T("Das Gerät wurde nicht verbunden.", "The device was not connected.")),
                "disconnected" => ("success", T("Das Gerät ist getrennt.", "The device is disconnected.")),
                "toomany" => ("danger", T($"Mehr als {options.MaxPerPerson} Geräte gehen nicht. Trenne zuerst eines, dann starte die Verbindung in der App neu.",
                    $"You cannot have more than {options.MaxPerPerson} devices. Disconnect one first, then connect again in the app.")),
                "unknown" => ("danger", T("Dieser Code gilt nicht mehr. Starte die Verbindung in der App neu.", "This code is no longer valid. Connect again in the app.")),
                _ => (string.Empty, string.Empty),
            };
            if (kind.Length > 0)
            {
                _html.Append("<div class=\"mat-alert mat-alert--").Append(kind).Append("\" role=\"").Append(kind == "danger" ? "alert" : "status").Append("\" data-device-result><div class=\"mat-alert__body\">")
                    .Append(text).Append("</div></div>");
            }
        }

        public void Question(MatDeviceRequest request)
        {
            Form("mat-form");
            _html.Append("<input type=\"hidden\" name=\"code\" value=\"").Append(E(request.UserCode)).Append("\" />")
                .Append("<div class=\"mat-card\" data-device-question><div class=\"mat-card__head\"><h2 class=\"mat-card__title\">").Append(T("Dieses Gerät verbinden?", "Connect this device?")).Append("</h2></div>")
                .Append("<div class=\"mat-card__body mat-stack\"><div class=\"mat-stat\"><div class=\"mat-stat__label\">").Append(T("Code", "Code"))
                .Append("</div><div class=\"mat-stat__value\" data-device-code>").Append(E(request.UserCode)).Append("</div></div><dl class=\"mat-kv\">")
                .Append("<dt>").Append(T("App", "App")).Append("</dt><dd>").Append(E(options.NameOf(request.Client))).Append("</dd>")
                .Append("<dt>").Append(T("Gerät", "Device")).Append("</dt><dd>").Append(E(request.DeviceName)).Append("</dd>");
            if (request.Address is { Length: > 0 } address)
            {
                _html.Append("<dt>").Append(T("Adresse", "Address")).Append("</dt><dd>").Append(E(address)).Append("</dd>");
            }

            _html.Append("</dl><p>").Append(T(
                    $"Erlaube es nur, wenn du die Verbindung gerade selbst gestartet hast und die App denselben Code zeigt. Das Gerät bekommt deine Rechte in {options.AppName}.",
                    $"Allow it only if you started this yourself just now and the app shows the same code. The device gets your rights in {options.AppName}."))
                .Append("</p></div></div><div class=\"mat-btn-row\"><button type=\"submit\" class=\"mat-btn mat-btn--primary\" name=\"do\" value=\"allow\">").Append(T("Erlauben", "Allow"))
                .Append("</button><button type=\"submit\" class=\"mat-btn mat-btn--secondary\" name=\"do\" value=\"refuse\">").Append(T("Ablehnen", "Refuse")).Append("</button></div></form>");
        }

        public void List(IReadOnlyList<MatDevice> all)
        {
            if (all.Count == 0)
            {
                _html.Append("<div class=\"mat-empty mat-empty--framed\"><p class=\"mat-empty__title\">").Append(T("Noch kein Gerät verbunden", "No device connected yet")).Append("</p><p>")
                    .Append(T("Melde dich in der App an, dann erscheint es hier.", "Sign in in the app, then it shows up here.")).Append("</p></div>");
                return;
            }

            var device = T("Gerät", "Device");
            var app = T("App", "App");
            var since = T("Verbunden", "Connected");
            var used = T("Zuletzt benutzt", "Last used");
            _html.Append("<table class=\"mat-table\"><thead><tr><th>").Append(device).Append("</th><th>").Append(app).Append("</th><th class=\"mat-hide-sm\">").Append(since).Append("</th><th>").Append(used)
                .Append("</th><th></th></tr></thead><tbody>");
            foreach (var entry in all)
            {
                _html.Append("<tr data-device=\"").Append(E(entry.Id)).Append("\"><td data-label=\"").Append(device).Append("\"><strong>").Append(E(entry.DeviceName)).Append("</strong></td><td data-label=\"").Append(app)
                    .Append("\">").Append(E(options.NameOf(entry.Client))).Append("</td><td class=\"mat-hide-sm\" data-label=\"").Append(since).Append("\">").Append(Time(entry.Created))
                    .Append("</td><td data-label=\"").Append(used).Append("\">").Append(Time(entry.LastUsed)).Append("</td><td data-label=\"\">");
                Form("mat-actions");
                _html.Append("<input type=\"hidden\" name=\"id\" value=\"").Append(E(entry.Id)).Append("\" /><button type=\"submit\" class=\"mat-btn mat-btn--sm mat-btn--danger\" name=\"do\" value=\"disconnect\" data-confirm=\"")
                    .Append(T($"„{entry.DeviceName}“ trennen? Die App dort muss sich danach neu anmelden.", $"Disconnect \"{entry.DeviceName}\"? The app there has to sign in again afterwards.")).Append("\">")
                    .Append(T("Trennen", "Disconnect")).Append("</button></form></td></tr>");
            }

            _html.Append("</tbody></table>");
        }

        public void Code()
            => _html.Append("<form class=\"mat-form\" method=\"get\" action=\"").Append(E(pathBase + options.PagePath)).Append("\" novalidate><div class=\"mat-field\"><label class=\"mat-label\" for=\"mat-device-code\">")
                .Append(T("Code aus der App", "Code from the app"))
                .Append("</label><input class=\"mat-input\" id=\"mat-device-code\" name=\"code\" type=\"text\" maxlength=\"12\" autocomplete=\"off\" autocapitalize=\"characters\" spellcheck=\"false\" placeholder=\"WXYZ-1234\" required /></div>")
                .Append("<div class=\"mat-btn-row\"><button type=\"submit\" class=\"mat-btn mat-btn--secondary\">").Append(T("Gerät verbinden", "Connect a device")).Append("</button></div></form>");

        private void Form(string css)
            => _html.Append("<form class=\"").Append(css).Append("\" method=\"post\" action=\"").Append(E(pathBase + MatDeviceSignIn.Root)).Append("/form\"><input type=\"hidden\" name=\"").Append(E(tokenField))
                .Append("\" value=\"").Append(E(token)).Append("\" />");

        private string Time(DateTimeOffset? time)
            => time is not { } t ? "–" : $"<time datetime=\"{t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}\">{E(t.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))}</time>";
    }
}

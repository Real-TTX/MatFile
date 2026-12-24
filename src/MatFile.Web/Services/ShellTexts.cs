using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Html;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Services;

/// <summary>Die Attribute von <c>&lt;html&gt;</c>: Sprache, App, Look und die Wörter, die das Skript des Toolkits in seinen Dialogen zeigt.</summary>
public static class ShellTexts
{
    private static readonly (string Name, string Key)[] Words =
    [
        ("data-dlg-ok", "Shell.DialogOk"), ("data-dlg-cancel", "Explorer.Cancel"), ("data-dlg-close", "Explorer.Close"),
        ("data-dlg-confirm", "Shell.DialogConfirm"), ("data-dlg-notice", "Shell.DialogNotice"), ("data-dlg-input", "Shell.DialogInput"),
        ("data-msg-required", "Shell.Required"), ("data-copied", "Shell.Copied"),
    ];

    public static IHtmlContent RootAttributes(IStringLocalizer<SharedResource> text)
    {
        var html = new StringBuilder($"lang=\"{CultureInfo.CurrentUICulture.TwoLetterISOLanguageName}\" data-app=\"matfile\" data-look=\"airy\"");
        foreach (var (name, key) in Words)
        {
            html.Append(' ').Append(name).Append("=\"").Append(WebUtility.HtmlEncode(text[key].Value)).Append('"');
        }

        return new HtmlString(html.ToString());
    }
}

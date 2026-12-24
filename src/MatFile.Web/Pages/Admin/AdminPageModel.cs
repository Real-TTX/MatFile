using MatUi.Razor;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using ListQuery = MatFile.Web.Controls.ListQuery;

namespace MatFile.Web.Pages.Admin;

/// <summary>Basis der Verwaltungsseiten: Texte und die Abfrage einer Liste aus der Adresse (q, sort, dir, page).</summary>
public abstract class AdminPageModel(IStringLocalizer<SharedResource> text) : UiPageModel
{
    protected const int PageSize = ListQuery.DefaultPageSize;

    protected string T(string key, params object[] args) => text[key, args].Value;

    protected ListQuery ListFromRequest() => new()
    {
        Search = MatUi.Razor.ListQuery.Text(Request, "q"),
        Sort = MatUi.Razor.ListQuery.Text(Request, "sort"),
        Dir = MatUi.Razor.ListQuery.Text(Request, "dir"),
        Page = MatUi.Razor.ListQuery.Page(Request),
        PageSize = PageSize
    };

    /// <summary>
    /// Die Seite noch einmal, mit ihren Fehlern. Ein Kennwortfeld kommt dabei immer leer zurück; war etwas eingetippt, steht das am Feld -
    /// sonst ginge das Kennwort beim nächsten Speichern still verloren.
    /// </summary>
    protected PageResult PageWithErrors(string? password)
    {
        if (!string.IsNullOrEmpty(password) && ModelState["Password"]?.Errors.Count is null or 0)
        {
            AddError("Password", T("Common.PasswordAgain"));
        }

        return Page();
    }
}

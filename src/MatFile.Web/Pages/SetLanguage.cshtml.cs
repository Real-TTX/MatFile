using MatFile.Web.Security;
using MatFile.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatFile.Web.Pages;

/// <summary>Wechselt die Oberflächensprache. Für angemeldete Benutzer wird die Wahl gespeichert.</summary>
[AllowAnonymous]
public class SetLanguageModel : PageModel
{
    private readonly ExplorerStateService _state;

    public SetLanguageModel(ExplorerStateService state) => _state = state;

    public IActionResult OnGet() => RedirectToPage("/Index");

    public async Task<IActionResult> OnPostAsync(string culture, string? returnUrl)
    {
        var selected = MatFileCultures.Normalize(culture);
        MatFileCultures.SetCookie(Response, selected);

        if (User.GetUserId() is { } userId)
        {
            await _state.SaveLanguageAsync(userId, selected);
        }

        return Redirect(!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : "/");
    }
}

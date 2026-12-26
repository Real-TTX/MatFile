using System.ComponentModel.DataAnnotations;
using MatFile.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatFile.Web.Pages;

/// <summary>
/// Der erste Aufruf: solange es kein Konto gibt, führt die Anmeldung hierher, und wer die Seite ausfüllt, wird Administrator.
/// Danach führt sie nur noch zur Anmeldung.
/// </summary>
[AllowAnonymous]
public class SetupModel : PageModel
{
    private readonly AuthService _auth;
    private readonly UserService _users;
    private readonly MatFileConfigStore _config;

    public SetupModel(AuthService auth, UserService users, MatFileConfigStore config)
    {
        _auth = auth;
        _users = users;
        _config = config;
    }

    [BindProperty]
    public SetupInput Input { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string? ErrorMessage { get; private set; }
    public int MinPasswordLength => _config.Settings.MinPasswordLength;

    public class SetupInput
    {
        [Required(ErrorMessage = "User.Error.EmailInvalid")]
        [EmailAddress(ErrorMessage = "User.Error.EmailInvalid")]
        [StringLength(200, ErrorMessage = "User.Error.EmailInvalid")]
        public string Email { get; set; } = string.Empty;

        [Required(ErrorMessage = "Login.PasswordRequired")]
        public string Password { get; set; } = string.Empty;

        [Required(ErrorMessage = "Setup.ConfirmRequired")]
        [Compare(nameof(Password), ErrorMessage = "ChangePassword.Mismatch")]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    public async Task<IActionResult> OnGetAsync()
        => await _users.NeedsSetupAsync(HttpContext.RequestAborted) ? Page() : ToLogin();

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await _users.NeedsSetupAsync(HttpContext.RequestAborted))
        {
            return ToLogin();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await _users.CreateFirstAdministratorAsync(Input.Email, Input.Password, HttpContext.RequestAborted);
        if (!result.Success)
        {
            // Ohne Satz: jemand anderes war schneller, das Konto gibt es schon.
            if (result.Error is null)
            {
                return ToLogin();
            }

            ErrorMessage = result.Error;
            return Page();
        }

        await _auth.StartSessionAsync(HttpContext, result.Id);
        return Redirect(!string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : "/");
    }

    private IActionResult ToLogin() => RedirectToPage("/Login", new { returnUrl = ReturnUrl });
}

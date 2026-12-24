using MatFile.Web.Data;
using MatFile.Web.Security;
using MatFile.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin.Users;

/// <summary>Einen Benutzer anlegen oder bearbeiten (ohne <c>id</c>: neu).</summary>
public sealed class EditModel(UserService users, MatFileConfigStore config, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    private const string ListUrl = "/Admin/Users";

    private Permission _limit;

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string? Username { get; set; }

    [BindProperty] public string? DisplayName { get; set; }

    [BindProperty] public string? Email { get; set; }

    [BindProperty] public string? Password { get; set; }

    [BindProperty] public bool MustChangePassword { get; set; }

    [BindProperty] public bool IsActive { get; set; } = true;

    [BindProperty] public List<long> RoleIds { get; set; } = [];

    public List<Role> Roles { get; private set; } = [];

    public string Heading { get; private set; } = string.Empty;

    public bool IsLocked { get; private set; }

    public bool IsNew => Id is null;

    public bool IsSelf => Id == User.GetUserId();

    /// <summary>Das Konto darf mehr als der, der es ansieht: die Seite zeigt es nur.</summary>
    public bool ReadOnly { get; private set; }

    /// <summary>Darf die Rolle hier vergeben werden? Geprüft wird es beim Speichern in <see cref="UserService"/>.</summary>
    public bool CanGrant(Role role) => UserService.IsWithin(role.Permissions, _limit);

    public int MinPasswordLength => config.Settings.MinPasswordLength;

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await PrepareAsync(fill: true))
        {
            return NotFound();
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await PrepareAsync(fill: false))
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(Username))
        {
            AddError(nameof(Username), T("User.Error.UsernameRequired"));
        }

        if (!string.IsNullOrWhiteSpace(Email) && !Email.Contains('@'))
        {
            AddError(nameof(Email), T("User.Error.EmailInvalid"));
        }

        if (IsNew && string.IsNullOrEmpty(Password))
        {
            AddError(nameof(Password), T("User.Error.PasswordRequired"));
        }

        if (!ModelState.IsValid)
        {
            return PageWithErrors(Password);
        }

        var result = await users.SaveAsync(
            Id, Username!, DisplayName ?? string.Empty, Email, IsActive, Password, MustChangePassword, RoleIds, User.GetUserId() ?? 0);

        if (!result.Success)
        {
            AddError(result.Field, result.Error);
            return PageWithErrors(Password);
        }

        Flash(T("Common.Saved"));
        return Redirect(ListUrl);
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        var result = Id is { } id ? await users.DeleteAsync(id, User.GetUserId() ?? 0) : new SaveResult(false, T("Common.NotFound"));
        if (!result.Success)
        {
            FlashError(result.Error ?? T("Common.NotFound"));
            return Redirect($"{ListUrl}/Edit?id={Id}");
        }

        Flash(T("User.DeletedOne"));
        return Redirect(ListUrl);
    }

    public async Task<IActionResult> OnPostUnlockAsync()
    {
        var result = Id is { } id ? await users.UnlockAsync(id, User.GetUserId() ?? 0) : new SaveResult(false, T("Common.NotFound"));
        if (result.Success)
        {
            Flash(T("User.Unlocked"));
        }
        else
        {
            FlashError(result.Error ?? T("Common.NotFound"));
        }

        return Redirect($"{ListUrl}/Edit?id={Id}");
    }

    private async Task<bool> PrepareAsync(bool fill)
    {
        Roles = await users.GetAllRolesAsync();
        _limit = await users.GetLimitAsync(User.GetUserId() ?? 0);
        Heading = T("User.New.Title");

        if (Id is not { } id)
        {
            return true;
        }

        if (await users.GetAsync(id) is not { } user)
        {
            return false;
        }

        Heading = user.DisplayName;
        IsLocked = user.LockoutUntil > DateTime.UtcNow;
        ReadOnly = !await users.CanManageAsync(id, _limit);

        if (fill)
        {
            Username = user.Username;
            DisplayName = user.DisplayName;
            Email = user.Email;
            IsActive = user.IsActive;
            MustChangePassword = user.MustChangePassword;
            RoleIds = user.UserRoles.Select(r => r.RoleId).ToList();
        }

        return true;
    }
}

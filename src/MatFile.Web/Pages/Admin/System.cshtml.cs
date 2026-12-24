using MatFile.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Pages.Admin;

/// <summary>Die Einstellungen aus matfile.json. Die Grenzen sind dieselben wie an /api/system.</summary>
public sealed class SystemModel(MatFileConfigStore config, MatFilePaths paths, IStringLocalizer<SharedResource> text) : AdminPageModel(text)
{
    [BindProperty] public int SessionLifetimeDays { get; set; }

    [BindProperty] public int LoginMaxFailedAttempts { get; set; }

    [BindProperty] public int LoginLockoutMinutes { get; set; }

    [BindProperty] public int LoginAttemptsPerMinute { get; set; }

    [BindProperty] public int MinPasswordLength { get; set; }

    [BindProperty] public int MaxUploadMegabytes { get; set; }

    [BindProperty] public bool RequireSecureCookie { get; set; }

    [BindProperty] public bool RequirePasswordChangeOnFirstLogin { get; set; }

    public string ConfigFile => paths.ConfigFile;

    public void OnGet()
    {
        var settings = config.Settings;
        SessionLifetimeDays = settings.SessionLifetimeDays;
        LoginMaxFailedAttempts = settings.LoginMaxFailedAttempts;
        LoginLockoutMinutes = settings.LoginLockoutMinutes;
        LoginAttemptsPerMinute = settings.LoginAttemptsPerMinute;
        MinPasswordLength = settings.MinPasswordLength;
        MaxUploadMegabytes = settings.MaxUploadMegabytes;
        RequireSecureCookie = settings.RequireSecureCookie;
        RequirePasswordChangeOnFirstLogin = settings.RequirePasswordChangeOnFirstLogin;
    }

    public IActionResult OnPost()
    {
        Check(nameof(SessionLifetimeDays), SessionLifetimeDays, 1, 365);
        Check(nameof(LoginMaxFailedAttempts), LoginMaxFailedAttempts, 1, 50);
        Check(nameof(LoginLockoutMinutes), LoginLockoutMinutes, 1, 1440);
        Check(nameof(LoginAttemptsPerMinute), LoginAttemptsPerMinute, 3, 1000);
        Check(nameof(MinPasswordLength), MinPasswordLength, 4, 128);
        Check(nameof(MaxUploadMegabytes), MaxUploadMegabytes, 0, 1_048_576);

        if (!ModelState.IsValid)
        {
            return Page();
        }

        // Frisch von der Platte lesen: Einstellungen, die diese Seite nicht kennt, bleiben stehen.
        var settings = config.Load();
        settings.SessionLifetimeDays = SessionLifetimeDays;
        settings.LoginMaxFailedAttempts = LoginMaxFailedAttempts;
        settings.LoginLockoutMinutes = LoginLockoutMinutes;
        settings.LoginAttemptsPerMinute = LoginAttemptsPerMinute;
        settings.MinPasswordLength = MinPasswordLength;
        settings.MaxUploadMegabytes = MaxUploadMegabytes;
        settings.RequireSecureCookie = RequireSecureCookie;
        settings.RequirePasswordChangeOnFirstLogin = RequirePasswordChangeOnFirstLogin;
        config.Save(settings);

        Flash(T("Common.Saved"));
        return RedirectToPage();
    }

    private void Check(string field, int value, int min, int max)
    {
        if (ModelState.TryGetValue(field, out var state) && state.Errors.Count > 0)
        {
            state.Errors.Clear();
            AddError(field, T("System.Range", min, max));
        }
        else if (value < min || value > max)
        {
            AddError(field, T("System.Range", min, max));
        }
    }
}

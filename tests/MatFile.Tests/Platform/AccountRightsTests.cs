using System.Net;
using System.Net.Http.Json;
using MatFile.Web.Data;
using MatFile.Web.Services;

namespace MatFile.Tests.Platform;

/// <summary>Was jemand mit „Benutzer verwalten“ darf, der keine Rollen verwaltet - und ab wann eine Änderung gilt.</summary>
public sealed class AccountRightsTests(MatFileFactory site) : IClassFixture<MatFileFactory>
{
    private const string Password = "Start12345";

    [Fact]
    public async Task Helpdesk_cannot_hand_out_more_than_it_has()
    {
        var (helpdesk, role) = AddHelpdesk("helpdesk-roles");
        var user = site.RoleId(DbSeeder.UserRole);

        var refused = await SaveAsync(helpdesk, "helpdesk-roles", [role, site.RoleId(DbSeeder.AdministratorRole)], caller: helpdesk);
        Assert.False(refused.Success);
        Assert.Equal("You can only assign roles whose permissions you have yourself.", refused.Error);
        Assert.Equal(["helpdesk-roles"], SignIn.Roles(site, helpdesk));

        // Auch nicht über ein neues Konto oder die API.
        Assert.False((await SaveAsync(null, "helpdesk-new-admin", [site.RoleId(DbSeeder.AdministratorRole)], caller: helpdesk, Password)).Success);
        var browser = await site.SignedInAsync(helpdesk);
        var api = await browser.PutAsJsonAsync($"/api/users/{helpdesk}", new
        {
            username = "helpdesk-roles", isActive = true, roleIds = new[] { role, site.RoleId(DbSeeder.AdministratorRole) }
        });
        Assert.Equal(HttpStatusCode.BadRequest, api.StatusCode);
        Assert.Equal(["helpdesk-roles"], SignIn.Roles(site, helpdesk));

        // Bis zu den eigenen Rechten geht alles.
        var created = await SaveAsync(null, "helpdesk-new-user", [user, role], caller: helpdesk, Password);
        Assert.True(created.Success, created.Error);
        Assert.True((await SaveAsync(created.Id, "helpdesk-new-user", [user], caller: helpdesk)).Success);
        Assert.True((await site.UseAsync<UserService, SaveResult>(s => s.DeleteAsync(created.Id, helpdesk))).Success);
    }

    [Fact]
    public async Task Someone_who_only_manages_users_manages_ordinary_accounts()
    {
        var role = site.Db(db =>
        {
            var added = new Role { Name = "only-users", Permissions = Permission.ManageUsers };
            db.Role.Add(added);
            db.SaveChanges();
            return added.Id;
        });
        var clerk = SignIn.AddUser(site, "only-users", Password, null, "only-users");
        var user = site.RoleId(DbSeeder.UserRole);

        var created = await SaveAsync(null, "only-users-new", [user], caller: clerk, Password);
        Assert.True(created.Success, created.Error);
        Assert.True((await SaveAsync(created.Id, "only-users-new", [user, role], caller: clerk, "Neu-1234567")).Success);
        Assert.False((await SaveAsync(created.Id, "only-users-new", [site.RoleId(DbSeeder.AdministratorRole)], caller: clerk)).Success);
    }

    [Fact]
    public async Task Helpdesk_cannot_touch_an_account_with_more_rights()
    {
        var (helpdesk, _) = AddHelpdesk("helpdesk-accounts");
        var admin = site.RoleId(DbSeeder.AdministratorRole);
        var boss = SignIn.AddUser(site, "boss", Password, null, DbSeeder.AdministratorRole);
        var before = site.Db(db => db.User.Single(u => u.Id == boss).PasswordHash);
        site.Db(db =>
        {
            db.User.Single(u => u.Id == boss).LockoutUntil = DateTime.UtcNow.AddHours(1);
            return db.SaveChanges();
        });

        const string expected = "This account has more permissions than you. Only someone who manages roles can change it.";
        Assert.Equal(expected, (await SaveAsync(boss, "boss", [admin], caller: helpdesk, "Neu-1234567")).Error);
        Assert.Equal(expected, (await SaveAsync(boss, "boss", [], caller: helpdesk)).Error);
        Assert.Equal(expected, (await site.UseAsync<UserService, SaveResult>(s => s.UnlockAsync(boss, helpdesk))).Error);
        Assert.Equal(expected, (await site.UseAsync<UserService, SaveResult>(s => s.DeleteAsync(boss, helpdesk))).Error);

        var after = site.Db(db => db.User.Single(u => u.Id == boss));
        Assert.Equal(before, after.PasswordHash);
        Assert.NotNull(after.LockoutUntil);
        Assert.Equal([DbSeeder.AdministratorRole], SignIn.Roles(site, boss));

        // Der Administrator darf alles davon.
        Assert.True((await site.UseAsync<UserService, SaveResult>(s => s.UnlockAsync(boss, site.AdminId()))).Success);
        Assert.True((await SaveAsync(boss, "boss", [admin], caller: site.AdminId(), "Neu-1234567")).Success);
        Assert.True((await site.UseAsync<UserService, SaveResult>(s => s.DeleteAsync(boss, site.AdminId()))).Success);
    }

    [Fact]
    public async Task The_last_one_who_manages_roles_stays()
    {
        // Jemand mit „Benutzer verwalten“ ist noch da, könnte die Rolle Administrator aber nicht zurückgeben.
        var (helpdesk, role) = AddHelpdesk("helpdesk-last");
        var admin = site.AdminId();

        var refused = await SaveAsync(admin, "admin", [role], caller: admin);
        Assert.Equal("The last active administrator must keep their permissions.", refused.Error);
        Assert.Contains(DbSeeder.AdministratorRole, SignIn.Roles(site, admin));
        Assert.True((await SaveAsync(helpdesk, "helpdesk-last", [site.RoleId(DbSeeder.UserRole)], caller: admin)).Success);
    }

    [Fact]
    public async Task The_last_role_that_manages_roles_keeps_that_right()
    {
        // Eine eigene Instanz: hier gibt „admin“ die Rolle Administrator ab und behält nur eine selbst angelegte.
        using var own = new MatFileFactory();
        const Permission full = Permission.UseExplorer | Permission.ManageUsers | Permission.ManageRoles;
        var role = own.AddRole("it", full);
        var admin = own.AdminId();
        Assert.True((await own.UseAsync<UserService, SaveResult>(s => s.SaveAsync(admin, "admin", "admin", null, true, null, false, [role], admin))).Success);

        Task<SaveResult> Change(Permission permissions) => own.UseAsync<RoleService, SaveResult>(s => s.SaveAsync(role, "it", null, permissions));

        Assert.Equal("The last active administrator must keep their permissions.", (await Change(Permission.UseExplorer | Permission.ManageUsers)).Error);
        Assert.Equal(full, own.Db(db => db.Role.Single(r => r.Id == role).Permissions));
        Assert.True((await Change(full | Permission.ViewActivityLog)).Success);

        // Verwaltet noch jemand anders die Rollen, darf das Recht weg.
        SignIn.AddUser(own, "second", Password, null, DbSeeder.AdministratorRole);
        Assert.True((await Change(Permission.UseExplorer)).Success);
    }

    [Fact]
    public async Task The_page_disables_what_is_not_allowed()
    {
        var (helpdesk, role) = AddHelpdesk("helpdesk-page");
        var adminRole = site.RoleId(DbSeeder.AdministratorRole);
        var browser = await site.SignedInAsync(helpdesk);

        var own = await browser.GetStringAsync($"/Admin/Users/Edit?id={helpdesk}");
        Assert.Matches($"""<input type="checkbox" name="RoleIds" value="{adminRole}" disabled="disabled" />""", own);
        Assert.Matches($"""<input type="checkbox" name="RoleIds" value="{role}" checked="checked" />""", own);
        Assert.Contains("You can only assign roles", own);

        var url = $"/Admin/Users/Edit?id={site.AdminId()}";
        var foreign = await browser.GetStringAsync(url);
        Assert.Contains("This account has more permissions than you.", foreign);
        Assert.DoesNotContain("<span>Save</span>", foreign);
        Assert.DoesNotContain("handler=Delete", foreign);

        // Abgeschickt wird es trotzdem abgelehnt.
        var posted = await browser.PostPageAsync(url, [("Username", "admin"), ("IsActive", "true"), ("Password", "Neu-1234567"), ("RoleIds", $"{adminRole}")]);
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Contains("This account has more permissions than you.", await posted.Content.ReadAsStringAsync());

        // Wer Rollen verwaltet, sieht davon nichts.
        var administrator = await site.SignedInAsync(site.AdminId());
        var free = await administrator.GetStringAsync($"/Admin/Users/Edit?id={helpdesk}");
        Assert.DoesNotContain("disabled=\"disabled\"", free);
        Assert.DoesNotContain("You can only assign roles", free);
    }

    [Fact]
    public async Task A_role_taken_away_counts_from_the_next_request()
    {
        var id = SignIn.AddUser(site, "former-admin", Password, null, DbSeeder.AdministratorRole);
        var browser = await site.SignedInAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Admin/Users")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/roles")).StatusCode);

        Assert.True((await SaveAsync(id, "former-admin", [site.RoleId(DbSeeder.UserRole)], caller: site.AdminId())).Success);

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/Admin/Users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task A_changed_role_counts_from_the_next_request()
    {
        var role = site.AddRole("log-reader", Permission.UseExplorer | Permission.ViewActivityLog);
        var id = SignIn.AddUser(site, "log-reader", Password, null, "log-reader");
        var browser = await site.SignedInAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/activity")).StatusCode);

        Assert.True((await site.UseAsync<RoleService, SaveResult>(s => s.SaveAsync(role, "log-reader", null, Permission.UseExplorer))).Success);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/activity")).StatusCode);

        Assert.True((await site.UseAsync<RoleService, SaveResult>(s => s.SaveAsync(role, "log-reader", null, Permission.UseExplorer | Permission.ManageSettings))).Success);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/system")).StatusCode);
    }

    [Fact]
    public async Task A_password_set_by_someone_else_ends_the_sessions()
    {
        var user = site.RoleId(DbSeeder.UserRole);
        var id = SignIn.AddUser(site, "compromised", Password, null, DbSeeder.UserRole);
        var browser = await site.SignedInAsync(id);

        // Ohne neues Kennwort bleibt die Sitzung.
        Assert.True((await SaveAsync(id, "compromised", [user], caller: site.AdminId())).Success);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);

        Assert.True((await SaveAsync(id, "compromised", [user], caller: site.AdminId(), "Neu-1234567")).Success);
        var next = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
        Assert.StartsWith("/Login", SignIn.Path(next));

        // Wer sein eigenes setzt, bleibt dort angemeldet, wo es geschieht.
        var (helpdesk, role) = AddHelpdesk("helpdesk-own-password");
        var own = await site.SignedInAsync(helpdesk);
        var saved = await own.PostPageAsync($"/Admin/Users/Edit?id={helpdesk}",
            [("Username", "helpdesk-own-password"), ("IsActive", "true"), ("Password", "Neu-1234567"), ("RoleIds", $"{role}")]);
        Assert.Equal("/Admin/Users", SignIn.Path(saved));
        Assert.Equal(HttpStatusCode.OK, (await own.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task The_forced_password_change_leads_into_the_app()
    {
        var id = SignIn.AddUser(site, "forced", Password, null, DbSeeder.UserRole);
        site.Db(db =>
        {
            db.User.Single(u => u.Id == id).MustChangePassword = true;
            return db.SaveChanges();
        });

        // Wer über MatIdentity kam, hat hier kein Kennwort zu ändern; daran ändert die Prüfung der Sitzung nichts.
        Assert.Equal(HttpStatusCode.OK, (await (await site.SignedInAsync(id, throughIdentity: true)).GetAsync("/")).StatusCode);

        const string page = "/Account/ChangePassword";
        var browser = await site.SignedInAsync(id);
        Assert.Equal(page, SignIn.Path(await browser.GetAsync("/")));

        var html = await browser.GetStringAsync(page);
        Assert.Contains("form=\"logout-form\"", html);
        Assert.Matches("""<form method="post" id="logout-form" action="/Logout">""", html);
        Assert.DoesNotContain("href=\"\"", html);

        var changed = await browser.PostPageAsync(page,
            [("Input.CurrentPassword", Password), ("Input.NewPassword", "Neu-1234567"), ("Input.ConfirmPassword", "Neu-1234567")]);
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Equal("/", SignIn.Path(changed));

        var index = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Contains("The password was changed.", await index.Content.ReadAsStringAsync());
        Assert.DoesNotContain("logout-form", await browser.GetStringAsync(page));
    }

    [Fact]
    public async Task Unlock_is_a_form_of_its_own()
    {
        var id = SignIn.AddUser(site, "locked", Password, null, DbSeeder.UserRole);
        site.Db(db =>
        {
            db.User.Single(u => u.Id == id).LockoutUntil = DateTime.UtcNow.AddHours(1);
            return db.SaveChanges();
        });

        var browser = await site.SignedInAsync(site.AdminId());
        var url = $"/Admin/Users/Edit?id={id}";
        var html = await browser.GetStringAsync(url);

        // Der erste Knopf, der zum Bearbeiten-Formular gehört, bekommt die Eingabetaste: das ist „Speichern“.
        Assert.Matches("""<button type="submit" class="[^"]*" form="unlock-form">Unlock</button>""", html);
        Assert.Contains("id=\"unlock-form\"", html);

        var unlocked = await browser.PostPageAsync(url, [], $"{url}&handler=Unlock");
        Assert.Equal(HttpStatusCode.Redirect, unlocked.StatusCode);
        Assert.Null(site.Db(db => db.User.Single(u => u.Id == id).LockoutUntil));
        Assert.DoesNotContain("unlock-form", await browser.GetStringAsync(url));
    }

    [Fact]
    public async Task A_password_lost_with_an_error_is_asked_for_again()
    {
        var id = SignIn.AddUser(site, "renamed", Password, null, DbSeeder.UserRole);
        var browser = await site.SignedInAsync(site.AdminId());

        var taken = await browser.PostPageAsync($"/Admin/Users/Edit?id={id}", [("Username", "admin"), ("IsActive", "true"), ("Password", "Neu-1234567")]);
        var html = await taken.Content.ReadAsStringAsync();
        Assert.Contains("This username is already taken.", html);
        Assert.Contains("aria-live=\"polite\">Please enter the password again.</span>", html);

        // Ohne Kennwort ist auch keines verloren gegangen; ein abgelehntes nennt seinen eigenen Grund.
        var without = await browser.PostPageAsync($"/Admin/Users/Edit?id={id}", [("Username", "admin"), ("IsActive", "true")]);
        Assert.DoesNotContain("Please enter the password again.", await without.Content.ReadAsStringAsync());
        var tooShort = await browser.PostPageAsync($"/Admin/Users/Edit?id={id}", [("Username", "renamed"), ("IsActive", "true"), ("Password", "kurz")]);
        Assert.Contains("aria-live=\"polite\">The new password must be at least 8 characters long.</span>", await tooShort.Content.ReadAsStringAsync());
    }

    private (long UserId, long RoleId) AddHelpdesk(string name)
    {
        var role = site.AddRole(name, Permission.UseExplorer | Permission.ManageUsers);
        return (SignIn.AddUser(site, name, Password, null, name), role);
    }

    private Task<SaveResult> SaveAsync(long? id, string username, long[] roles, long caller, string? password = null)
        => site.UseAsync<UserService, SaveResult>(s => s.SaveAsync(id, username, username, null, true, password, false, roles, caller));
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatFile.Tests.Platform;

/// <summary>Die Geräteanmeldung in MatFile: die Seite, die Tabelle, und wann ein Gerät endet. (Codes, Grenzen, Sätze: MatPlatform.Tests in MatDesign.)</summary>
public sealed partial class DeviceTests(MatFileFactory site) : IClassFixture<MatFileFactory>
{
    private const string Password = "Start12345";
    private const string Form = MatDeviceSignIn.Root + "/form";

    [Fact]
    public async Task A_device_is_allowed_on_the_page_and_shows_up_there()
    {
        var anna = SignIn.AddUser(site, "device-anna", Password, "device-anna@example.com", DbSeeder.UserRole);
        var browser = await site.SignedInAsync(anna);
        var start = await site.StartDeviceAsync("iPhone von Anna");

        var question = await browser.GetStringAsync(new Uri(start.VerificationUrl).PathAndQuery);
        Assert.Contains(start.UserCode, question, StringComparison.Ordinal);
        Assert.Contains("MatDrive (iOS)", question, StringComparison.Ordinal);
        Assert.Contains("iPhone von Anna", question, StringComparison.Ordinal);

        var key = await site.ConnectDeviceAsync(browser, start);
        Assert.Contains("iPhone von Anna", await browser.GetStringAsync("/Account/Devices"), StringComparison.Ordinal);
        Assert.True(site.Db(db => db.ActivityLog.Any(a => a.UserId == anna && a.ActionType == "DeviceConnected")));

        // In der Datenbank steht nur der Hash.
        var device = site.Db(db => db.UserDevice.Single(d => d.UserId == anna));
        Assert.Equal(MatDeviceSignIn.Hash(key), device.KeyHash);
        Assert.NotNull(device.LastUsedDate);

        var gone = await browser.PostAsync(Form, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(await browser.GetStringAsync("/Account/Devices")), ["do"] = "disconnect", ["id"] = $"{device.Id}"
        }));
        Assert.Equal("/Account/Devices?result=disconnected", SignIn.Path(gone));
        Assert.False(await site.DeviceWorksAsync(key));
        Assert.True(site.Db(db => db.ActivityLog.Any(a => a.UserId == anna && a.ActionType == "DeviceDisconnected")));
    }

    [Fact]
    public async Task A_device_ends_where_the_sessions_end()
    {
        var admin = site.AdminId();
        var role = site.RoleId(DbSeeder.UserRole);
        var bert = SignIn.AddUser(site, "device-bert", Password, null, DbSeeder.UserRole);

        // Jemand anders setzt ein neues Kennwort.
        var key = await site.DeviceKeyAsync(bert);
        Assert.True(await site.DeviceWorksAsync(key));
        Assert.True((await SaveAsync(bert, "device-bert", true, "Neu-1234567", role, admin)).Success);
        Assert.False(await site.DeviceWorksAsync(key));

        // Eine Änderung ohne Kennwort lässt es in Ruhe.
        key = await site.DeviceKeyAsync(bert);
        Assert.True((await SaveAsync(bert, "device-bert", true, null, role, admin)).Success);
        Assert.True(await site.DeviceWorksAsync(key));

        // Die Person ändert ihr Kennwort selbst.
        var browser = await site.SignedInAsync(bert);
        var changed = await browser.PostPageAsync("/Account/ChangePassword",
            [("Input.CurrentPassword", "Neu-1234567"), ("Input.NewPassword", "Neuer-1234567"), ("Input.ConfirmPassword", "Neuer-1234567")]);
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.False(await site.DeviceWorksAsync(key));

        // Ein neues Kennwort am eigenen Konto in der Verwaltung: es bleibt nur die Sitzung, aus der heraus es geschieht.
        var boss = SignIn.AddUser(site, "device-boss", Password, null, DbSeeder.AdministratorRole);
        var other = await site.SignedInAsync(boss);
        var own = await site.SignedInAsync(boss);
        key = await site.DeviceKeyAsync(boss);
        var saved = await own.PostPageAsync($"/Admin/Users/Edit?id={boss}",
            [("Username", "device-boss"), ("DisplayName", "Boss"), ("IsActive", "true"), ("Password", "Neu-1234567"), ("RoleIds", $"{site.RoleId(DbSeeder.AdministratorRole)}")]);
        Assert.Equal("/Admin/Users", SignIn.Path(saved));
        Assert.False(await site.DeviceWorksAsync(key));
        Assert.Equal(HttpStatusCode.OK, (await own.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/")).StatusCode);

        // Gesperrt und wieder freigegeben: das Gerät kommt nicht von selbst zurück.
        key = await site.DeviceKeyAsync(bert);
        Assert.True((await SaveAsync(bert, "device-bert", false, null, role, admin)).Success);
        Assert.False(await site.DeviceWorksAsync(key));
        Assert.True((await SaveAsync(bert, "device-bert", true, null, role, admin)).Success);
        Assert.False(await site.DeviceWorksAsync(key));

        // Gelöscht: mit dem Konto.
        key = await site.DeviceKeyAsync(bert);
        Assert.True((await site.UseAsync<UserService, SaveResult>(s => s.DeleteAsync(bert, admin))).Success);
        Assert.False(await site.DeviceWorksAsync(key));
        Assert.False(site.Db(db => db.UserDevice.Any(d => d.UserId == bert)));
    }

    [Fact]
    public async Task A_new_password_also_ends_what_was_allowed_but_not_fetched_yet()
    {
        var cleo = SignIn.AddUser(site, "device-cleo", Password, null, DbSeeder.UserRole);
        var start = await site.StartDeviceAsync("iPad");
        await site.AllowDeviceAsync(await site.SignedInAsync(cleo), start);
        Assert.True((await SaveAsync(cleo, "device-cleo", true, "Neu-1234567", site.RoleId(DbSeeder.UserRole), site.AdminId())).Success);

        var poll = await site.Browser().PostAsJsonAsync(MatDeviceSignIn.Root + "/poll", new { deviceCode = start.DeviceCode });
        Assert.Equal(HttpStatusCode.Gone, poll.StatusCode);
        Assert.False(site.Db(db => db.UserDevice.Any(d => d.UserId == cleo)));
    }

    [Fact]
    public async Task Nobody_takes_the_address_another_account_signs_in_with()
    {
        var role = site.RoleId(DbSeeder.UserRole);
        var admin = site.AdminId();
        SignIn.AddUser(site, "device-gina", Password, "gina@example.com", DbSeeder.UserRole);
        var hugo = SignIn.AddUser(site, "hugo@example.com", Password, null, DbSeeder.UserRole);

        async Task<SaveResult> AsAsync(long? id, string username, string? email) => await site.UseAsync<UserService, SaveResult>(
            s => s.SaveAsync(id, username, username, email, true, id is null ? "Neu-1234567" : null, false, [role], admin));

        Assert.Equal("Email", (await AsAsync(null, "device-ida", "Gina@Example.com")).Field);
        Assert.Equal("Email", (await AsAsync(null, "device-ida", "hugo@example.com")).Field);
        Assert.Equal("Username", (await AsAsync(null, "gina@example.com", null)).Field);
        Assert.True((await AsAsync(hugo, "hugo@example.com", "hugo@example.com")).Success);

        // Zwei Konten, die schon dieselbe Adresse haben, bleiben bearbeitbar.
        var twin = SignIn.AddUser(site, "device-twin", Password, "gina@example.com", DbSeeder.UserRole);
        Assert.True((await AsAsync(twin, "device-twin", "gina@example.com")).Success);
    }

    [Fact]
    public async Task The_key_opens_nothing_but_the_interface_for_apps()
    {
        var key = await site.DeviceKeyAsync(site.AdminId());
        var app = site.Browser();
        app.DefaultRequestHeaders.Authorization = new("Bearer", key);
        foreach (var path in new[] { "/api/fs/roots", "/api/users", "/api/jobs", "/api/settings", "/api/state" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync(path)).StatusCode);
        }

        Assert.StartsWith("/Login", SignIn.Path(await app.GetAsync("/Account/Devices")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_question_survives_the_sign_in_and_a_forced_password_change()
    {
        var dora = SignIn.AddUser(site, "device-dora", Password, null, DbSeeder.UserRole);
        site.Db(db =>
        {
            db.User.Single(u => u.Id == dora).MustChangePassword = true;
            return db.SaveChanges();
        });
        var start = await site.StartDeviceAsync("iPhone");
        var page = new Uri(start.VerificationUrl).PathAndQuery;
        var browser = site.Browser();

        var login = SignIn.Path(await browser.GetAsync(page));
        Assert.StartsWith("/Login?returnUrl=", login, StringComparison.Ordinal);
        var change = SignIn.Path(await SignIn.PostLocalFormAsync(browser, login, await browser.GetStringAsync(login), "device-dora", Password));
        Assert.StartsWith("/Account/ChangePassword?returnUrl=", change, StringComparison.Ordinal);

        // Vor dem neuen Kennwort lässt sich nichts erlauben.
        Assert.StartsWith("/Account/ChangePassword", SignIn.Path(await browser.GetAsync(page)), StringComparison.Ordinal);

        var done = await browser.PostPageAsync(change,
            [("ReturnUrl", page), ("Input.CurrentPassword", Password), ("Input.NewPassword", "Neu-1234567"), ("Input.ConfirmPassword", "Neu-1234567")]);
        Assert.Equal(page, SignIn.Path(done));
        Assert.Contains(start.UserCode, await browser.GetStringAsync(page), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("//evil.example.com")]
    [InlineData("https://evil.example.com/")]
    public async Task The_way_back_after_a_password_change_stays_here(string returnUrl)
    {
        var name = "device-emil-" + returnUrl.Length;
        var emil = SignIn.AddUser(site, name, Password, null, DbSeeder.UserRole);
        var browser = await site.SignedInAsync(emil);
        var done = await browser.PostPageAsync("/Account/ChangePassword",
            [("ReturnUrl", returnUrl), ("Input.CurrentPassword", Password), ("Input.NewPassword", "Neu-1234567"), ("Input.ConfirmPassword", "Neu-1234567")]);
        Assert.Equal("/", SignIn.Path(done));
    }

    [Fact]
    public async Task Signing_in_works_with_the_e_mail_address_when_it_is_clear_whose_it_is()
    {
        SignIn.AddUser(site, "mail-one", Password, "Mail.One@example.com", DbSeeder.UserRole);
        SignIn.AddUser(site, "mail-two-a", Password, "mail-two@example.com", DbSeeder.UserRole);
        SignIn.AddUser(site, "mail-two-b", Password, "mail-two@example.com", DbSeeder.UserRole);
        var off = SignIn.AddUser(site, "mail-off", Password, "mail-off@example.com", DbSeeder.UserRole);
        site.Db(db => { db.User.Single(u => u.Id == off).IsActive = false; return db.SaveChanges(); });

        async Task<bool> WorksAsync(string name)
            => (await site.UseAsync<AuthService, LoginResult>(s => s.CheckPasswordAsync(new Microsoft.AspNetCore.Http.DefaultHttpContext(), name, Password))).Success;

        Assert.True(await WorksAsync("mail-one"));
        Assert.True(await WorksAsync("mail.one@EXAMPLE.com"));
        Assert.True(await WorksAsync("mail-two-a"));
        Assert.False(await WorksAsync("mail-two@example.com"));
        Assert.False(await WorksAsync("mail-off@example.com"));
        Assert.False(await WorksAsync("nobody@example.com"));
    }

    private Task<SaveResult> SaveAsync(long id, string name, bool isActive, string? password, long role, long caller)
        => site.UseAsync<UserService, SaveResult>(s => s.SaveAsync(id, name, name, null, isActive, password, false, [role], caller));

    private static string Token(string html) => TokenRegex().Match(html).Groups[1].Value;

    [GeneratedRegex("name=\"__RequestVerificationToken\" (?:type=\"hidden\" )?value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();
}

/// <summary>Ein Gerät für die Tests: über die Seite erlaubt, wie es eine Person tut.</summary>
internal static partial class TestDevices
{
    public static async Task<MatDeviceStart> StartDeviceAsync(this MatFileFactory site, string name = "iPhone")
    {
        // Direkt am Dienst: die Bremse je Adresse gilt sonst allen Tests zusammen.
        using var scope = site.Services.CreateScope();
        var start = scope.ServiceProvider.GetRequiredService<MatDeviceSignIn>().Start("matdrive-ios", name, "http://localhost", Guid.NewGuid().ToString());
        return start!;
    }

    public static async Task AllowDeviceAsync(this MatFileFactory site, HttpClient browser, MatDeviceStart start)
    {
        var html = await browser.GetStringAsync(new Uri(start.VerificationUrl).PathAndQuery);
        var answer = await browser.PostAsync(MatDeviceSignIn.Root + "/form", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = TokenRegex().Match(html).Groups[1].Value, ["do"] = "allow", ["code"] = start.UserCode
        }));
        Assert.Equal("/Account/Devices?result=allowed", SignIn.Path(answer));
    }

    public static async Task<string> ConnectDeviceAsync(this MatFileFactory site, HttpClient browser, MatDeviceStart start)
    {
        await site.AllowDeviceAsync(browser, start);
        var poll = await site.UseAsync<MatDeviceSignIn, MatDevicePoll>(s => s.PollAsync(start.DeviceCode, "127.0.0.1"));
        Assert.Equal(MatDevicePollState.Done, poll.State);
        return poll.Token!;
    }

    /// <summary>Der Schlüssel eines neuen Geräts dieses Kontos.</summary>
    public static async Task<string> DeviceKeyAsync(this MatFileFactory site, long userId)
        => await site.ConnectDeviceAsync(await site.SignedInAsync(userId), await site.StartDeviceAsync());

    /// <summary>Ein Aufrufer mit dem Schlüssel eines Geräts dieses Kontos.</summary>
    public static async Task<HttpClient> DeviceAsync(this MatFileFactory site, long userId)
    {
        var client = site.Browser();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await site.DeviceKeyAsync(userId));
        return client;
    }

    public static Task<bool> DeviceWorksAsync(this MatFileFactory site, string key)
        => site.UseAsync<IMatDeviceStore, bool>(async store =>
            await store.FindAsync(MatDeviceSignIn.Hash(key), default) is { } device && await store.AccountAsync(device.UserId, default) is not null);

    [GeneratedRegex("name=\"__RequestVerificationToken\" (?:type=\"hidden\" )?value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();
}

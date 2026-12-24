using System.Globalization;
using System.Net;
using MatFile.Web.Data;
using MatFile.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MatFile.Tests.Platform;

/// <summary>Hilfen für Tests an der ganzen App: Dienste, Rollen und Browser, die schon angemeldet sind.</summary>
internal static class TestSite
{
    /// <summary>Arbeitet mit einem Dienst der App, in einem eigenen Bereich und auf Englisch wie eine Anfrage.</summary>
    public static async Task<T> UseAsync<TService, T>(this MatFileFactory site, Func<TService, Task<T>> work) where TService : notnull
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        using var scope = site.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public static long AddRole(this MatFileFactory site, string name, Permission permissions) => site.Db(db =>
    {
        var role = new Role { Name = name, Permissions = permissions };
        db.Role.Add(role);
        db.SaveChanges();
        return role.Id;
    });

    public static long RoleId(this MatFileFactory site, string name) => site.Db(db => db.Role.Single(r => r.Name == name).Id);

    public static long AdminId(this MatFileFactory site) => site.Db(db => db.User.Single(u => u.Username == "admin").Id);

    /// <summary>Ein Browser mit einer Sitzung dieses Kontos; ohne Anmeldeseite, damit die Bremse für Anmeldeversuche nicht mitzählt.</summary>
    public static async Task<HttpClient> SignedInAsync(this MatFileFactory site, long userId, bool throughIdentity = false)
    {
        using var scope = site.Services.CreateScope();
        var http = site.Context(scope);
        await scope.ServiceProvider.GetRequiredService<AuthService>().StartSessionAsync(http, userId, throughIdentity: throughIdentity);

        var cookies = new CookieContainer();
        foreach (var header in http.Response.Headers.SetCookie)
        {
            cookies.SetCookies(new Uri("http://localhost"), header!);
        }

        return site.Browser(cookies);
    }

    /// <summary>Lädt eine Seite und schickt ihr Formular mit diesen Feldern ab.</summary>
    public static async Task<HttpResponseMessage> PostPageAsync(this HttpClient browser, string page, IEnumerable<(string Name, string Value)> fields, string? action = null)
    {
        var html = await browser.GetStringAsync(page);
        var form = fields.Append(("__RequestVerificationToken", SignIn.AntiforgeryToken(html)));
        return await browser.PostAsync(action ?? page, new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Item1, f.Item2))));
    }
}

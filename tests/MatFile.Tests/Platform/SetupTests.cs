using System.Net;
using MatFile.Web.Data;

namespace MatFile.Tests.Platform;

/// <summary>Der erste Aufruf einer frischen Installation: die Einrichtungsseite legt den Administrator an, und nur einmal.</summary>
public sealed class SetupTests
{
    private static Task<HttpResponseMessage> PostAsync(HttpClient browser, string html, string email, string password, string? repeated = null)
        => browser.PostAsync("/Setup", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(html),
            ["Input.Email"] = email,
            ["Input.Password"] = password,
            ["Input.ConfirmPassword"] = repeated ?? password,
        }));

    [Fact]
    public async Task The_first_visitor_creates_the_administrator_and_nobody_after_that()
    {
        using var site = new FirstRunFactory();
        var browser = site.Browser();

        Assert.Equal(0, site.Db(db => db.User.Count()));
        var login = await browser.GetAsync("/Login");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.StartsWith("/Setup", SignIn.Path(login));

        var html = await (await browser.GetAsync("/Setup")).Content.ReadAsStringAsync();
        Assert.Contains("id=\"setup-form\"", html);

        // Nichts davon legt ein Konto an.
        foreach (var (email, password, repeated) in new[] { ("anna", "Start12345", "Start12345"), ("anna@example.com", "kurz", "kurz"), ("anna@example.com", "Start12345", "Start12346") })
        {
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(browser, html, email, password, repeated)).StatusCode);
        }

        Assert.Equal(0, site.Db(db => db.User.Count()));

        // Eine zweite Person hat die Seite auch schon offen.
        var other = site.Browser();
        var otherHtml = await (await other.GetAsync("/Setup")).Content.ReadAsStringAsync();

        var created = await PostAsync(browser, html, " anna@example.com ", "Start12345");
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        Assert.Equal("/", SignIn.Path(created));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Admin/Users")).StatusCode);

        var user = site.Db(db => db.User.Single());
        Assert.Equal(("anna", "anna@example.com", true), (user.Username, user.Email, user.IsActive));
        Assert.Equal([DbSeeder.AdministratorRole], SignIn.Roles(site, user.Id));

        var late = await PostAsync(other, otherHtml, "eve@example.com", "Start12345");
        Assert.Equal(HttpStatusCode.Redirect, late.StatusCode);
        Assert.StartsWith("/Login", SignIn.Path(late));
        Assert.StartsWith("/Login", SignIn.Path(await other.GetAsync("/Setup")));
        Assert.Equal(1, site.Db(db => db.User.Count()));

        // Und die Anmeldung geht mit der E-Mail-Adresse.
        var again = site.Browser();
        var form = await (await again.GetAsync("/Login")).Content.ReadAsStringAsync();
        var signedIn = await SignIn.PostLocalFormAsync(again, "/Login", form, "anna@example.com", "Start12345");
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
    }

    [Fact]
    public async Task Two_first_visitors_at_once_create_one_account()
    {
        using var site = new FirstRunFactory();
        var visits = await Task.WhenAll(Enumerable.Range(0, 4).Select(async number =>
        {
            var browser = site.Browser();
            var html = await (await browser.GetAsync("/Setup")).Content.ReadAsStringAsync();
            return (browser, html, number);
        }));

        await Task.WhenAll(visits.Select(v => PostAsync(v.browser, v.html, $"person{v.number}@example.com", "Start12345")));
        Assert.Equal(1, site.Db(db => db.User.Count()));
    }

    [Fact]
    public async Task With_MatIdentity_the_setup_comes_first_too()
    {
        using var site = new FirstRunIdentityFactory();
        Assert.StartsWith("/Setup", SignIn.Path(await site.Browser().GetAsync("/Login?returnUrl=%2FAdmin")));
    }
}

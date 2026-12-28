using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatPlatform;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace MatFile.Tests.Platform;

/// <summary>Die ganze App auf einem echten Port von Kestrel, mit dem Tunnel als einzigem Hintergrunddienst (und kurzen Zeiten).</summary>
public class BridgeSite : MatFileFactory
{
    private readonly string? _publicUrl;

    public BridgeSite()
        : this(null)
    {
    }

    protected BridgeSite(string? publicUrl)
    {
        _publicUrl = publicUrl;
        UseKestrel(0);
        Environment.SetEnvironmentVariable(MatPlatformSettings.PublicUrlVariable, publicUrl);
    }

    public MatCloudBridge Bridge => Services.GetRequiredService<MatCloudBridge>();

    /// <summary>Ein Aufrufer im eigenen Netz, nicht über die Brücke.</summary>
    public HttpClient Local() => new() { BaseAddress = ClientOptions.BaseAddress };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        Environment.SetEnvironmentVariable(MatPlatformSettings.PublicUrlVariable, _publicUrl);
        builder.ConfigureTestServices(services =>
        {
            var options = services.Select(s => s.ImplementationInstance).OfType<MatCloudBridgeOptions>().Single();
            options.Times = new MatCloudBridgeTimes
            {
                Backoff = [TimeSpan.FromMilliseconds(50)],
                Check = TimeSpan.FromMilliseconds(100)
            };
            services.AddHostedService(provider => provider.GetRequiredService<MatCloudBridge>());
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Environment.SetEnvironmentVariable(MatPlatformSettings.PublicUrlVariable, null);
    }
}

/// <summary>Dasselbe mit <c>MAT_PUBLIC_URL</c>.</summary>
public sealed class NamedBridgeSite() : BridgeSite("https://files.example.com");

internal static class BridgeSteps
{
    public const string AdminPassword = "Start12345";

    public static async Task ConnectAsync(this MatFileFactory site, BridgeCloud cloud)
    {
        var connection = site.Services.GetRequiredService<MatCloudConnection>();
        await connection.ConnectAsync(cloud.Url, pollInBackground: false);
        Assert.Equal(MatCloudState.Connected, (await connection.PollAsync()).State);
    }

    public static void SetPassword(this MatFileFactory site, long userId, string password, bool mustChange = false) => site.Db(db =>
    {
        var user = db.User.Single(u => u.Id == userId);
        user.PasswordHash = site.Services.GetRequiredService<PasswordHasher>().Hash(password);
        user.MustChangePassword = mustChange;
        return db.SaveChanges();
    });

    public static async Task UntilAsync(Func<bool> done, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Zu lange gewartet: " + what);
            await Task.Delay(10);
        }
    }

    /// <summary>MatFile, dessen Tunnel zu <paramref name="cloud"/> steht.</summary>
    public static async Task OpenBridgeAsync(this BridgeSite site, BridgeCloud cloud)
    {
        site.SetPassword(site.AdminId(), AdminPassword);
        await site.ConnectAsync(cloud);
        await site.Bridge.OpenAsync("zuhause");
        await UntilAsync(() => site.Bridge.Current.Connected, "der Tunnel steht");
    }
}

/// <summary>Verwaltung › MatCloud: wer die Seite öffnen darf, verbinden, einschalten, ausschalten, trennen.</summary>
public sealed class BridgePageTests(MatFileFactory site) : IClassFixture<MatFileFactory>
{
    private const string Url = "/Admin/MatCloud";

    [Fact]
    public async Task Only_who_manages_the_settings_opens_the_page()
    {
        Assert.StartsWith("/Login", SignIn.Path(await site.Browser().GetAsync(Url)));
        Assert.StartsWith("/Login", SignIn.Path(await site.Browser().GetAsync(Url + "?handler=State")));

        site.AddRole("matcloud-nearly", Permission.All & ~Permission.ManageSettings);
        var nearly = await site.SignedInAsync(SignIn.AddUser(site, "matcloud-nearly", "Start12345", null, "matcloud-nearly"));
        Assert.Equal(HttpStatusCode.Forbidden, (await nearly.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nearly.GetAsync(Url + "?handler=State")).StatusCode);
        var users = await nearly.GetStringAsync("/Admin/Users");
        Assert.DoesNotContain(Url, users, StringComparison.Ordinal);
        foreach (var handler in new[] { "Connect", "Open", "Close", "Disconnect", "Cancel" })
        {
            var refused = await nearly.PostAsync($"{Url}?handler={handler}", new FormUrlEncodedContent([KeyValuePair.Create("__RequestVerificationToken", SignIn.AntiforgeryToken(users))]));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        site.AddRole("matcloud-only", Permission.ManageSettings);
        var only = await site.SignedInAsync(SignIn.AddUser(site, "matcloud-only", "Start12345", null, "matcloud-only"));
        Assert.Contains($"href=\"{Url}\"", await only.GetStringAsync(Url), StringComparison.Ordinal);
    }

    [Fact]
    public async Task From_the_code_to_the_address_and_back()
    {
        await using var cloud = await BridgeCloud.StartAsync();
        cloud.Confirmed = false;
        var admin = await site.SignedInAsync(site.AdminId());
        var connection = site.Services.GetRequiredService<MatCloudConnection>();

        // Eine Adresse, die keine ist, bleibt am Feld stehen.
        var wrong = await admin.PostPageAsync(Url, [("Server", "ftp://nirgends")], Url + "?handler=Connect");
        Assert.Contains("Enter the address of the MatCloud", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Contains("value=\"https://matcloud.info\"", await admin.GetStringAsync(Url), StringComparison.Ordinal);
        Assert.Equal(Url, SignIn.Path(await admin.PostPageAsync(Url, [("Server", cloud.Url)], Url + "?handler=Connect")));
        var page = await admin.GetStringAsync(Url);
        Assert.Contains("ABCD-EFGH", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"{cloud.Url}/Connect\"", page, StringComparison.Ordinal);
        Assert.Equal("matfile", cloud.Link.GetProperty("app").GetString());
        Assert.Equal(AppInfo.CurrentVersion, cloud.Link.GetProperty("appVersion").GetString());
        Assert.StartsWith("MatFile (", cloud.Link.GetProperty("deviceName").GetString());

        // Die Seite sieht selbst nach: derselbe Stand, bis der Code bestätigt ist.
        var watched = Watched(page);
        Assert.Equal(watched, await admin.GetStringAsync(Url + "?handler=State"));
        cloud.Confirmed = true;
        await connection.PollAsync();
        Assert.NotEqual(watched, await admin.GetStringAsync(Url + "?handler=State"));

        page = await admin.GetStringAsync(Url);
        Assert.Contains("Familie Test", page, StringComparison.Ordinal);
        Assert.Contains("https://name." + BridgeCloud.Domain, page, StringComparison.Ordinal);
        Assert.Contains("could read it", page, StringComparison.Ordinal);
        Assert.Empty(Watched(page));

        // Eine Absage steht am Feld, in der Sprache der Seite.
        var taken = await admin.PostPageAsync(Url, [("Name", BridgeCloud.TakenName)], Url + "?handler=Open");
        Assert.Contains("This name is taken", await taken.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(Url, SignIn.Path(await admin.PostPageAsync(Url, [("Name", " Zuhause ")], Url + "?handler=Open")));
        page = await admin.GetStringAsync(Url);
        Assert.Contains("data-copy=\"https://zuhause.bridge.example\"", page, StringComparison.Ordinal);
        // Der Administrator der Entwicklung hat noch admin/admin.
        Assert.Contains("Change the start password", page, StringComparison.Ordinal);
        Assert.Contains("Not reachable", page, StringComparison.Ordinal);

        Assert.Equal(Url, SignIn.Path(await admin.PostPageAsync(Url, [], Url + "?handler=Close")));
        page = await admin.GetStringAsync(Url);
        Assert.DoesNotContain("data-copy", page, StringComparison.Ordinal);
        Assert.Contains("value=\"zuhause\"", page, StringComparison.Ordinal);
        Assert.Null(cloud.Name);

        // Ein Konto, das keine Adresse haben darf: der Grund statt des Feldes.
        cloud.Allowed = false;
        page = await admin.GetStringAsync(Url);
        Assert.Contains("MatCloud does not offer your account an address", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Name\"", page, StringComparison.Ordinal);

        Assert.Equal(Url, SignIn.Path(await admin.PostPageAsync(Url, [], Url + "?handler=Disconnect")));
        Assert.Contains("name=\"Server\"", await admin.GetStringAsync(Url), StringComparison.Ordinal);
        Assert.False(connection.IsConnected);
        Assert.Equal(["BridgeOpened", "BridgeClosed", "MatCloudDisconnected"],
            site.Db(db => db.ActivityLog.Where(a => a.ActionType.StartsWith("Bridge") || a.ActionType.StartsWith("MatCloud")).OrderBy(a => a.Id).Select(a => a.ActionType).ToList()));
        Assert.Contains("Made reachable through MatCloud", await admin.GetStringAsync("/Admin/Activity"), StringComparison.Ordinal);
    }

    private static string Watched(string page) => WebUtility.HtmlDecode(Regex.Match(page, "data-matcloud-state(?:=\"([^\"]*)\")?").Groups[1].Value);
}

/// <summary>Wann MatFile noch nicht aus dem Internet erreichbar sein darf.</summary>
public sealed class BridgeProblemTests
{
    private static Task<string?> ProblemAsync(MatFileFactory site) => site.UseAsync<CloudBridgeService, string?>(s => s.FindProblemAsync());

    [Fact]
    public async Task Without_an_account_the_first_visitor_would_be_the_administrator()
    {
        using var site = new FirstRunFactory();
        Assert.Equal(CloudBridgeService.NoAccount, await ProblemAsync(site));

        Assert.True((await site.UseAsync<UserService, SaveResult>(s => s.CreateFirstAdministratorAsync("anna@example.com", "Start12345"))).Success);
        Assert.Null(await ProblemAsync(site));
    }

    [Fact]
    public async Task The_password_of_the_development_lets_everybody_in()
    {
        using var site = new MatFileFactory();
        var admin = site.AdminId();
        Assert.Equal(CloudBridgeService.SeededPassword, await ProblemAsync(site));

        // Mit und ohne erzwungenen Wechsel.
        site.SetPassword(admin, DbSeeder.DefaultAdminPassword, mustChange: true);
        Assert.Equal(CloudBridgeService.SeededPassword, await ProblemAsync(site));

        // Ein eigenes Startkennwort (MATFILE_ADMIN_PASSWORD), das noch zu ändern ist, kennt niemand sonst.
        site.SetPassword(admin, "Start12345", mustChange: true);
        Assert.Null(await ProblemAsync(site));

        // Es geht um jeden aktiven Administrator, nicht um andere Konten.
        SignIn.AddUser(site, "user", DbSeeder.DefaultAdminPassword, null, DbSeeder.UserRole);
        Assert.Null(await ProblemAsync(site));
        var second = SignIn.AddUser(site, "second", DbSeeder.DefaultAdminPassword, null, DbSeeder.AdministratorRole);
        Assert.Equal(CloudBridgeService.SeededPassword, await ProblemAsync(site));
        site.Db(db =>
        {
            db.User.Single(u => u.Id == second).IsActive = false;
            return db.SaveChanges();
        });
        Assert.Null(await ProblemAsync(site));
    }

    [Fact]
    public async Task The_tunnel_waits_for_it_and_ends_with_it()
    {
        await using var cloud = await BridgeCloud.StartAsync();
        using var site = new BridgeSite();
        site.StartServer();
        await site.ConnectAsync(cloud);

        await site.Bridge.OpenAsync("zuhause");
        await BridgeSteps.UntilAsync(() => site.Bridge.Current.Problem == CloudBridgeService.SeededPassword, "das Startkennwort hält auf");
        Assert.Equal(0, cloud.ControlAttempts);

        site.SetPassword(site.AdminId(), BridgeSteps.AdminPassword);
        await BridgeSteps.UntilAsync(() => site.Bridge.Current.Connected, "der Tunnel steht");

        site.SetPassword(site.AdminId(), DbSeeder.DefaultAdminPassword);
        await BridgeSteps.UntilAsync(() => site.Bridge.Current is { Connected: false, ProblemCode: MatCloudBridgeCodes.App }, "der Tunnel ist wieder zu");
    }
}

/// <summary>Eine andere Brücke derselben MatCloud ist für den Browser dieselbe Site: das Cookie geht mit, wenn ihre Seite etwas an MatFile schickt.</summary>
public sealed class ForeignPageTests(MatFileFactory site) : IClassFixture<MatFileFactory>
{
    [Theory]
    [InlineData("same-site", "https://evil.bridge.example", null, false)]
    [InlineData("cross-site", "https://evil.example", null, false)]
    [InlineData(null, "https://evil.bridge.example", null, false)] // ein Browser über http schickt kein Sec-Fetch-Site
    [InlineData(null, "null", null, false)]
    [InlineData("same-origin", "http://localhost", null, true)]
    [InlineData(null, "http://localhost", null, true)]
    [InlineData(null, "http://nas:8080", "nas", true)] // hinter einem Proxy, der den Host ändert
    [InlineData(null, null, null, true)] // ein Skript mit dem Cookie, kein Browser
    public async Task Only_a_page_of_MatFile_changes_something_with_the_cookie(string? fetchSite, string? origin, string? forwardedHost, bool allowed)
    {
        var name = "locked-" + Guid.NewGuid().ToString("N");
        var locked = SignIn.AddUser(site, name, "Start12345", null, DbSeeder.UserRole);
        site.Db(db =>
        {
            db.User.Single(u => u.Id == locked).LockoutUntil = DateTime.UtcNow.AddMinutes(10);
            return db.SaveChanges();
        });
        var admin = await site.SignedInAsync(site.AdminId());
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/users/{locked}/unlock");
        foreach (var (header, value) in new[] { ("Sec-Fetch-Site", fetchSite), ("Origin", origin), ("X-Forwarded-Host", forwardedHost) })
        {
            if (value is not null)
            {
                request.Headers.TryAddWithoutValidation(header, value);
            }
        }

        using var answer = await admin.SendAsync(request);
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal(allowed, site.Db(db => db.User.Single(u => u.Id == locked).LockoutUntil is null));

        // Lesen bleibt, wie es war.
        var read = new HttpRequestMessage(HttpMethod.Get, "/api/users/");
        read.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(read)).StatusCode);
    }
}

/// <summary>Ein Besucher aus dem Internet, durch den Tunnel bis in die App - alles auf echten Sockets.</summary>
public sealed class BridgeTunnelTests
{
    [Fact]
    public async Task A_visitor_signs_in_and_downloads_a_file()
    {
        await using var cloud = await BridgeCloud.StartAsync();
        using var site = new BridgeSite();
        site.StartServer();
        await site.OpenBridgeAsync(cloud);

        var folder = Directory.CreateTempSubdirectory("matfile-bridge-");
        try
        {
            var content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 7);
            File.WriteAllBytes(Path.Combine(folder.FullName, "urlaub.bin"), content);
            var root = site.Db(db =>
            {
                var added = db.StorageRoot.Add(new StorageRoot { Name = "Bridge", StorageType = StorageType.Local, BasePath = folder.FullName });
                db.SaveChanges();
                return added.Entity.Id;
            });

            using var visitor = cloud.Visitor("203.0.113.5");
            var unsigned = await visitor.GetAsync("/");
            Assert.StartsWith("https://zuhause.bridge.example/Login", unsigned.Headers.Location!.OriginalString, StringComparison.Ordinal);

            var signedIn = await SignIn.PostLocalFormAsync(visitor, "/Login", await visitor.GetStringAsync("/Login"), "admin", BridgeSteps.AdminPassword);
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
            // MatFile weiß, dass draußen https gilt, und wer da ist.
            Assert.Contains(signedIn.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SignIn.SessionCookie, StringComparison.Ordinal) && c.Contains("secure", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("203.0.113.5", site.Db(db => db.ActivityLog.Single(a => a.ActionType == "Login").IpAddress));

            var file = await visitor.GetAsync($"/api/fs/download?rootId={root}&path=urlaub.bin");
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal(SHA256.HashData(content), SHA256.HashData(await file.Content.ReadAsByteArrayAsync()));

            var part = new HttpRequestMessage(HttpMethod.Get, $"/api/fs/download?rootId={root}&path=urlaub.bin");
            part.Headers.Range = new(100, 199);
            var answer = await visitor.SendAsync(part);
            Assert.Equal(HttpStatusCode.PartialContent, answer.StatusCode);
            Assert.Equal(content[100..200], await answer.Content.ReadAsByteArrayAsync());

            // Der Administrator schaltet die Adresse ab, während er selbst über sie kommt: seine Antwort geht unter, die Brücke nicht wieder auf.
            var close = visitor.PostPageAsync("/Admin/MatCloud", [], "/Admin/MatCloud?handler=Close");
            await Assert.ThrowsAnyAsync<Exception>(() => close);
            await BridgeSteps.UntilAsync(() => site.Db(db => db.ActivityLog.Any(a => a.ActionType == "BridgeClosed")), "das Ausschalten steht im Protokoll");
            Assert.False(site.Bridge.Current.Wanted);
            Assert.True(cloud.Streams > 0);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_brake_of_the_sign_in_counts_each_visitor_who_cannot_choose_an_address(bool careless)
    {
        await using var cloud = await BridgeCloud.StartAsync();
        using var site = new BridgeSite();
        site.StartServer();
        await site.OpenBridgeAsync(cloud);
        var limit = site.Services.GetRequiredService<MatFileConfigStore>().Settings.LoginAttemptsPerMinute;

        // Immer dieselbe Person, die bei jedem Versuch eine andere Adresse vorgibt.
        using var guesser = cloud.Visitor("203.0.113.5", careless);
        var last = HttpStatusCode.OK;
        for (var i = 0; i <= limit; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, last);
            last = await TryAsync(guesser, $"198.51.100.{i + 1}");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last);
        Assert.Equal(HttpStatusCode.TooManyRequests, await TryAsync(guesser, "127.0.0.1"));

        // Wer von woanders kommt, ist nicht mitgefangen - auch nicht die vorgegebenen Adressen und das eigene Netz.
        using var other = cloud.Visitor("203.0.113.6", careless);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await TryAsync(other, null));
        using var pretended = cloud.Visitor("198.51.100.1", careless);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await TryAsync(pretended, null));
        using var local = site.Local();
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await TryAsync(local, null));
    }

    [Fact]
    public async Task The_brake_of_the_sign_in_counts_a_whole_connection_of_IPv6()
    {
        await using var cloud = await BridgeCloud.StartAsync();
        using var site = new BridgeSite();
        site.StartServer();
        await site.OpenBridgeAsync(cloud);
        var limit = site.Services.GetRequiredService<MatFileConfigStore>().Settings.LoginAttemptsPerMinute;
        for (var i = 1; i <= limit; i++)
        {
            using var visitor = cloud.Visitor($"2001:db8:1:2::{i:x}");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await TryAsync(visitor, null));
        }

        using var last = cloud.Visitor("2001:db8:1:2:ffff::1");
        Assert.Equal(HttpStatusCode.TooManyRequests, await TryAsync(last, null));
        using var other = cloud.Visitor("2001:db8:1:3::1");
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await TryAsync(other, null));
    }

    [Fact]
    public async Task A_device_gets_the_address_of_the_bridge_while_it_stands()
    {
        await using var cloud = await BridgeCloud.StartAsync();
        using var site = new BridgeSite();
        site.StartServer();
        using var local = site.Local();
        Assert.StartsWith(local.BaseAddress!.ToString(), await PageForDeviceAsync(local), StringComparison.Ordinal);

        await site.OpenBridgeAsync(cloud);
        Assert.StartsWith("https://zuhause.bridge.example/Account/Devices", await PageForDeviceAsync(local), StringComparison.Ordinal);

        await site.Bridge.CloseAsync();
        Assert.StartsWith(local.BaseAddress!.ToString(), await PageForDeviceAsync(local), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_public_address_set_by_hand_wins()
    {
        await using var cloud = await BridgeCloud.StartAsync();
        using var site = new NamedBridgeSite();
        site.StartServer();
        await site.OpenBridgeAsync(cloud);
        using var local = site.Local();
        Assert.StartsWith("https://files.example.com/Account/Devices", await PageForDeviceAsync(local), StringComparison.Ordinal);
        Assert.Equal("MatFile (files.example.com)", cloud.Link.GetProperty("deviceName").GetString());
    }

    private static async Task<HttpStatusCode> TryAsync(HttpClient client, string? pretended)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/Login") { Content = new FormUrlEncodedContent([KeyValuePair.Create("Input.Username", "niemand")]) };
        if (pretended is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", pretended);
        }

        using var answer = await client.SendAsync(request);
        return answer.StatusCode;
    }

    private static async Task<string> PageForDeviceAsync(HttpClient client)
    {
        var answer = await client.PostAsJsonAsync(MatDeviceSignIn.Root + "/start", new { client = "matdrive-ios", deviceName = "iPhone" });
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("verificationUrl").GetString()!;
    }
}

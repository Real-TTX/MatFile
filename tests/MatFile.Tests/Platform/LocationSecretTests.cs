using System.Net;
using System.Net.Http.Json;
using MatFile.Web.Data;
using MatFile.Web.Services;
using MatFile.Web.Storage;

namespace MatFile.Tests.Platform;

/// <summary>Das hinterlegte Kennwort eines Speicherorts: es bleibt bei seinem Server, und ein eingetipptes geht nie still verloren.</summary>
public sealed class LocationSecretTests(MatFileFactory site) : IClassFixture<MatFileFactory>
{
    private const string Secret = "Geheim-2026";

    [Fact]
    public async Task The_stored_password_stays_with_its_server()
    {
        var id = await AddAsync("ftp-target");

        // Alles, was nicht zum Ziel gehört, lässt sich ohne Kennwort ändern.
        Assert.True((await SaveAsync(id, "ftp-renamed", Ftp())).Success);
        Assert.True((await SaveAsync(id, "ftp-target", Ftp(c => c.Port = 21))).Success);
        Assert.Equal(Secret, await SecretAsync(id));

        foreach (var elsewhere in new[] { Ftp(c => c.Host = "evil.example"), Ftp(c => c.Port = 2121), Ftp(c => c.Username = "other") })
        {
            var refused = await SaveAsync(id, "ftp-target", elsewhere);
            Assert.False(refused.Success);
            Assert.Equal("Password", refused.Field);
            Assert.Equal("The server or user has changed. Please enter the password again.", refused.Error);
        }

        Assert.False((await SaveAsync(id, "ftp-target", Ftp(), type: StorageType.Sftp)).Success);
        var stored = site.Db(db => db.StorageRoot.Single(r => r.Id == id));
        Assert.Equal(StorageType.Ftp, stored.StorageType);
        Assert.Equal("nas.example", ConnectionSettings.Parse(stored.SettingsJson).Host);
        Assert.Equal(Secret, await SecretAsync(id));

        // Mit einem Kennwort oder dem Schalter „entfernen“ geht es weiter, danach ist nichts mehr zu schützen.
        Assert.True((await SaveAsync(id, "ftp-target", Ftp(c => c.Host = "new.example"), "Neu-2026")).Success);
        Assert.Equal("Neu-2026", await SecretAsync(id));
        Assert.True((await SaveAsync(id, "ftp-target", Ftp(c => c.Host = "third.example"), clear: true)).Success);
        Assert.Null(await SecretAsync(id));
        Assert.True((await SaveAsync(id, "ftp-target", Ftp(c => c.Host = "fourth.example"))).Success);
    }

    [Fact]
    public async Task Fields_the_type_does_not_use_are_no_other_server()
    {
        // Der alte Dialog hat auch die ausgeblendeten Felder gespeichert, die Seite schickt sie nicht mit.
        var before = new ConnectionSettings { Host = "nas.example", Port = 445, Url = "https://dav.example/files/", Username = "matthias" };
        var id = await AddAsync("dav-rest", before, StorageType.WebDav);

        var renamed = await SaveAsync(id, "dav-renamed", new ConnectionSettings { Url = "https://dav.example/files", Username = "matthias" }, type: StorageType.WebDav);
        Assert.True(renamed.Success, renamed.Error);
        Assert.Equal(Secret, await SecretAsync(id));

        Assert.False((await SaveAsync(id, "dav-renamed", new ConnectionSettings { Url = "http://dav.example/files", Username = "matthias" }, type: StorageType.WebDav)).Success);
    }

    [Fact]
    public async Task A_typed_password_goes_before_removing_the_stored_one()
    {
        var id = await AddAsync("ftp-replace");

        Assert.True((await SaveAsync(id, "ftp-replace", Ftp(), "Neu-2026", clear: true)).Success);
        Assert.Equal("Neu-2026", await SecretAsync(id));

        Assert.True((await SaveAsync(id, "ftp-replace", Ftp(), clear: true)).Success);
        Assert.Null(await SecretAsync(id));
    }

    [Fact]
    public async Task The_api_refuses_another_server_as_well()
    {
        var id = await AddAsync("ftp-api");
        var browser = await site.SignedInAsync(site.AdminId());

        var answer = await browser.PutAsJsonAsync($"/api/roots/{id}", new { name = "ftp-api", type = "Ftp", host = "evil.example", username = "matthias", isEnabled = true });

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Contains("Please enter the password again.", await answer.Content.ReadAsStringAsync());
        Assert.Equal(Secret, await SecretAsync(id));
    }

    [Fact]
    public async Task The_page_says_at_the_password_field_what_is_missing()
    {
        await AddAsync("ftp-taken");
        var id = await AddAsync("ftp-page");
        var browser = await site.SignedInAsync(site.AdminId());
        var url = $"/Admin/Locations/Edit?id={id}";

        (string, string)[] Fields(string name, string host, string password) =>
            [("Name", name), ("Type", "Ftp"), ("Host", host), ("Login", "matthias"), ("Password", password), ("IsEnabled", "true"), ("SortOrder", "")];

        var elsewhere = await browser.PostPageAsync(url, Fields("ftp-page", "evil.example", ""));
        Assert.Contains("aria-live=\"polite\">The server or user has changed. Please enter the password again.</span>", await elsewhere.Content.ReadAsStringAsync());

        var taken = await browser.PostPageAsync(url, Fields("ftp-taken", "nas.example", "Neu-2026"));
        Assert.Contains("aria-live=\"polite\">Please enter the password again.</span>", await taken.Content.ReadAsStringAsync());
        Assert.Equal(Secret, await SecretAsync(id));

        // Eine leere Sortierung ist 0 und kein Fehler.
        var saved = await browser.PostPageAsync(url, Fields("ftp-page", "nas.example", "Neu-2026"));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("Neu-2026", await SecretAsync(id));
        Assert.Equal(0, site.Db(db => db.StorageRoot.Single(r => r.Id == id).SortOrder));
    }

    private static ConnectionSettings Ftp(Action<ConnectionSettings>? change = null)
    {
        var connection = new ConnectionSettings { Host = "nas.example", Username = "matthias" };
        change?.Invoke(connection);
        return connection;
    }

    private async Task<long> AddAsync(string name, ConnectionSettings? connection = null, StorageType type = StorageType.Ftp)
    {
        var added = await SaveAsync(null, name, connection ?? Ftp(), Secret, type: type);
        Assert.True(added.Success, added.Error);
        return added.Id;
    }

    private Task<SaveResult> SaveAsync(
        long? id, string name, ConnectionSettings connection, string? password = null, bool clear = false, StorageType type = StorageType.Ftp)
        => site.UseAsync<StorageRootService, SaveResult>(s => s.SaveAsync(id, name, type, string.Empty, null, 3, true, [], connection, password, clear));

    private Task<string?> SecretAsync(long id)
        => site.UseAsync<SecretProtector, string?>(p => Task.FromResult(p.Unprotect(site.Db(db => db.StorageRoot.Single(r => r.Id == id).SecretEncrypted))));
}

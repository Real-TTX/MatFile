using MatFile.Web.Data;
using MatFile.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MatFile.Tests;

/// <summary>Zwei Sitzungen desselben Benutzers speichern dieselbe Einstellung im selben Moment zum ersten Mal.</summary>
public class UserSettingTests
{
    [Fact]
    public async Task Die_zweite_Sitzung_scheitert_nicht_an_der_ersten()
    {
        var file = Path.Combine(Path.GetTempPath(), $"matfile-setting-{Guid.NewGuid():N}.db");

        try
        {
            long userId;
            await using (var db = Context(file))
            {
                await db.Database.MigrateAsync();
                var user = new User { Username = "doppelt", DisplayName = "Doppelt", PasswordHash = "-" };
                db.User.Add(user);
                await db.SaveChangesAsync();
                userId = user.Id;
            }

            // Zwischen Nachsehen und Speichern der einen Sitzung legt die andere die Einstellung an.
            var rival = new Rival(async () =>
            {
                await using var other = Context(file);
                await new ExplorerStateService(other, null!).SaveLanguageAsync(userId, "en");
            });

            await using (var db = Context(file, rival))
            {
                await new ExplorerStateService(db, null!).SaveLanguageAsync(userId, "de");
            }

            Assert.True(rival.Ran);

            await using var check = Context(file);
            var setting = Assert.Single(await check.UserSetting.Where(s => s.UserId == userId).ToListAsync());
            Assert.Equal("de", setting.SettingValue);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    private static MatFileDbContext Context(string file, params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<MatFileDbContext>().UseSqlite("Data Source=" + file).AddInterceptors(interceptors).Options);

    private sealed class Rival(Func<Task> act) : SaveChangesInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await act();
            }

            return result;
        }
    }
}

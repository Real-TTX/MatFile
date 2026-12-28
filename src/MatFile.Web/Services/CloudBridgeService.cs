using System.Text.Json;
using MatFile.Web.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;

namespace MatFile.Web.Services;

/// <summary>
/// Die Brücke von MatCloud (MatDesign docs/BRIDGE.md) in MatFile: einschalten, ausschalten, trennen - je mit einem Eintrag im Protokoll -
/// und die Regel, ob MatFile schon aus dem Internet erreichbar sein darf. Den Tunnel selbst hält <see cref="MatCloudBridge"/>.
/// </summary>
public sealed class CloudBridgeService(
    MatFileDbContext db, UserService users, PasswordHasher hasher, MatCloudBridge bridge, MatCloudConnection connection)
{
    /// <summary>Texte zu <see cref="FindProblemAsync"/>: die Brücke fragt im Hintergrund, übersetzt wird erst auf der Seite.</summary>
    public const string NoAccount = "MatCloud.NoAccount";
    public const string SeededPassword = "MatCloud.SeededPassword";

    /// <summary>Die zuletzt geprüften Kennwort-Hashes: die Frage kommt alle 30 Sekunden, ein PBKDF2-Lauf ist dafür zu teuer.</summary>
    private static volatile Dictionary<string, bool> _checked = [];

    /// <summary>
    /// Warum MatFile noch nicht erreichbar sein darf (der Schlüssel des Textes), sonst null: ohne Konto würde der erste Besucher Administrator,
    /// und mit dem Kennwort aus der Entwicklung (admin/admin) käme jeder hinein - auch, um es bei der ersten Anmeldung selbst zu ändern.
    /// </summary>
    public async Task<string?> FindProblemAsync(CancellationToken cancellationToken = default)
    {
        if (await users.NeedsSetupAsync(cancellationToken))
        {
            return NoAccount;
        }

        var hashes = await db.User.AsNoTracking()
            .Where(u => u.IsActive && u.PasswordHash != "" && u.UserRoles.Any(ur => ur.Role!.Name == DbSeeder.AdministratorRole))
            .Select(u => u.PasswordHash)
            .Distinct()
            .ToListAsync(cancellationToken);

        var before = _checked;
        var now = hashes.ToDictionary(hash => hash, hash => before.TryGetValue(hash, out var known) ? known : hasher.Verify(DbSeeder.DefaultAdminPassword, hash));
        _checked = now;

        return now.ContainsValue(true) ? SeededPassword : null;
    }

    /// <summary>Holt den Namen und öffnet den Tunnel. Eine Absage von MatCloud ist eine <see cref="MatCloudException"/>.</summary>
    public async Task OpenAsync(string name, long? userId, string? ip, CancellationToken cancellationToken)
    {
        var state = await bridge.OpenAsync(name, cancellationToken);
        await LogAsync("BridgeOpened", state.Address, userId, ip);
    }

    /// <summary>Schließt den Tunnel. Ohne Abbruch durch die Anfrage: kam sie selbst durch die Brücke, endet ihre Verbindung dabei.</summary>
    public async Task CloseAsync(long? userId, string? ip)
    {
        var address = bridge.Address;
        await bridge.CloseAsync(CancellationToken.None);
        await LogAsync("BridgeClosed", address, userId, ip);
    }

    /// <summary>Trennt MatFile von MatCloud; die Brücke endet damit auch.</summary>
    public async Task DisconnectAsync(long? userId, string? ip)
    {
        var server = (await connection.GetStatusAsync()).Server;
        await bridge.CloseAsync(CancellationToken.None);
        await connection.DisconnectAsync(CancellationToken.None);
        await LogAsync("MatCloudDisconnected", server, userId, ip);
    }

    /// <summary>
    /// Die Adresse, unter der andere MatFile finden: MAT_PUBLIC_URL, sonst die der Brücke, solange sie steht; null: die der Anfrage.
    /// Eine Brücke, die gerade nicht verbunden ist, zählt nicht - ihre Adresse führte ins Leere.
    /// </summary>
    public static string? PublicAddress(string? configured, MatCloudBridgeState state)
        => configured ?? (state.Connected ? state.Address : null);

    private async Task LogAsync(string action, string? address, long? userId, string? ip)
    {
        db.ActivityLog.Add(new ActivityLog
        {
            UserId = userId,
            ActionType = action,
            DetailsJson = JsonSerializer.Serialize(new { address }),
            IpAddress = ip,
            CreateUserId = userId,
            UpdateUserId = userId
        });

        await db.SaveChangesAsync(CancellationToken.None);
    }
}

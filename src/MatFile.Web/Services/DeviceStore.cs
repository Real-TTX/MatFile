using System.Globalization;
using System.Text.Json;
using MatFile.Web.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;

namespace MatFile.Web.Services;

/// <summary>
/// Beendet alle Geräte einer Person - dort, wo auch ihre Sitzungen enden: Konto gesperrt, neues Kennwort. Ein Gerät, das gerade erst erlaubt
/// wurde und seinen Schlüssel noch nicht abgeholt hat, bekommt dann keinen mehr. Immer erst die Sitzungen beenden, dann die Geräte: eine alte
/// Sitzung könnte sonst dazwischen noch eines erlauben.
/// </summary>
public sealed class DeviceRevocation(MatFileDbContext db, MatDeviceRequests requests)
{
    public async Task EndAllAsync(long userId, CancellationToken cancellationToken = default)
    {
        requests.Forget(userId.ToString(CultureInfo.InvariantCulture));
        await db.UserDevice.Where(d => d.UserId == userId).ExecuteDeleteAsync(cancellationToken);
    }
}

/// <summary>Die Geräte in MatFiles Datenbank, für die Geräteanmeldung aus MatPlatform (<see cref="MatDeviceSignIn"/>).</summary>
public sealed class DeviceStore(MatFileDbContext db, AuthService auth, IHttpContextAccessor accessor) : IMatDeviceStore
{
    /// <summary>Die Person mit den Rechten von jetzt; ein gesperrtes oder gelöschtes Konto hat keine Geräte mehr.</summary>
    public async Task<MatDeviceAccount?> AccountAsync(string userId, CancellationToken ct)
    {
        if (!TryId(userId, out var id) || await db.User.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && u.IsActive, ct) is not { } user)
        {
            return null;
        }

        // Das Kennwort (und ein nötiger Wechsel) ist Sache der Anmeldung im Browser, in der das Gerät erlaubt wurde.
        var principal = await auth.BuildPrincipalAsync(user, Guid.Empty, throughIdentity: true);
        return new MatDeviceAccount(userId, user.DisplayName, user.Email, principal);
    }

    public async Task AddAsync(MatDevice device, string keyHash, CancellationToken ct)
    {
        if (!TryId(device.UserId, out var userId))
        {
            throw new ArgumentException("Unknown user.", nameof(device));
        }

        db.UserDevice.Add(new UserDevice
        {
            UserId = userId,
            KeyHash = keyHash,
            Client = device.Client,
            DeviceName = device.DeviceName,
            LastUsedDate = device.LastUsed?.UtcDateTime,
            LastIpAddress = device.LastAddress,
            CreateUserId = userId,
            UpdateUserId = userId
        });
        Log(userId, "DeviceConnected", device.DeviceName, device.LastAddress);
        await db.SaveChangesAsync(ct);
    }

    public async Task<MatDevice?> FindAsync(string keyHash, CancellationToken ct)
        => await db.UserDevice.AsNoTracking().FirstOrDefaultAsync(d => d.KeyHash == keyHash, ct) is { } device ? ToDevice(device) : null;

    public async Task<IReadOnlyList<MatDevice>> ListAsync(string userId, CancellationToken ct)
    {
        if (!TryId(userId, out var id))
        {
            return [];
        }

        var devices = await db.UserDevice.AsNoTracking().Where(d => d.UserId == id).OrderByDescending(d => d.CreateDate).ToListAsync(ct);
        return [.. devices.Select(ToDevice)];
    }

    public async Task<bool> RemoveAsync(string userId, string id, CancellationToken ct)
    {
        if (!TryId(userId, out var owner) || !TryId(id, out var deviceId)
            || await db.UserDevice.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == owner, ct) is not { } device
            // Zwei Klicks auf "Trennen" sind einer: der zweite findet nichts mehr.
            || await db.UserDevice.Where(d => d.Id == deviceId).ExecuteDeleteAsync(ct) == 0)
        {
            return false;
        }

        Log(owner, "DeviceDisconnected", device.DeviceName, accessor.HttpContext?.Connection.RemoteIpAddress?.ToString());
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Nur diese zwei Felder: "zuletzt benutzt" ist keine Änderung durch eine Person.</summary>
    public async Task TouchAsync(string id, DateTimeOffset now, string? address, CancellationToken ct)
    {
        if (TryId(id, out var deviceId))
        {
            DateTime? used = now.UtcDateTime;
            await db.UserDevice.Where(d => d.Id == deviceId)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.LastUsedDate, used).SetProperty(d => d.LastIpAddress, address), ct);
        }
    }

    private void Log(long userId, string action, string deviceName, string? address)
        => db.ActivityLog.Add(new ActivityLog
        {
            UserId = userId,
            ActionType = action,
            DetailsJson = JsonSerializer.Serialize(new { device = deviceName }),
            IpAddress = address,
            CreateUserId = userId,
            UpdateUserId = userId
        });

    private static MatDevice ToDevice(UserDevice device) => new(
        device.Id.ToString(CultureInfo.InvariantCulture),
        device.UserId.ToString(CultureInfo.InvariantCulture),
        device.Client,
        device.DeviceName,
        new DateTimeOffset(device.CreateDate, TimeSpan.Zero),
        device.LastUsedDate is { } used ? new DateTimeOffset(used, TimeSpan.Zero) : null,
        device.LastIpAddress);

    private static bool TryId(string text, out long id) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id);
}

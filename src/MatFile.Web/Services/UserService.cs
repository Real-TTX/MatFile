using System.Text.Json;
using MatFile.Web.Controls;
using MatFile.Web.Data;
using MatFile.Web.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Services;

/// <summary>Ergebnis eines Speicherns; <see cref="Field"/>: das Feld, an das der Fehler gehört (sonst gilt er dem ganzen Formular).</summary>
public record SaveResult(bool Success, string? Error = null, long Id = 0, string? Field = null);

/// <summary>Eine Person, die MatIdentity angemeldet hat: Kennung (sub), E-Mail, Name, Benutzername und - wenn MatIdentity die Rolle bestimmt - die Rolle.</summary>
public record ExternalIdentity(string Subject, string? Email, string? Name, string? PreferredUserName, string? Role);

/// <summary>
/// Ergebnis von <see cref="UserService.SignInExternalAsync"/>: das Konto (<see cref="UserId"/>), oder das Konto, das erst nach seinem Kennwort
/// verknüpft wird (<see cref="LinkUserId"/>), oder eine Ablehnung (<see cref="Error"/>).
/// </summary>
public record ExternalSignIn(long? UserId, long? LinkUserId = null, string? Error = null)
{
    public static ExternalSignIn Refused(string error) => new(null, null, error);
}

/// <summary>Benutzerverwaltung für den Administrationsbereich und die Konten der Anmeldung über MatIdentity.</summary>
public sealed class UserService
{
    /// <summary>Die Rollen, die MatIdentity im Claim <c>role</c> vergibt (MatApiDefinition, roles): admin und user.</summary>
    public const string IdentityAdminRole = "admin";
    public const string IdentityUserRole = "user";

    private readonly MatFileDbContext _db;
    private readonly PasswordHasher _hasher;
    private readonly MatFileConfigStore _config;
    private readonly DeviceRevocation _devices;
    private readonly IHttpContextAccessor _http;
    private readonly IStringLocalizer<SharedResource> _text;
    private readonly ILogger<UserService> _logger;

    public UserService(
        MatFileDbContext db,
        PasswordHasher hasher,
        MatFileConfigStore config,
        DeviceRevocation devices,
        IHttpContextAccessor http,
        IStringLocalizer<SharedResource> text,
        ILogger<UserService> logger)
    {
        _db = db;
        _hasher = hasher;
        _config = config;
        _devices = devices;
        _http = http;
        _text = text;
        _logger = logger;
    }

    // ---------------------------------------------------------------- Der erste Aufruf

    /// <summary>Zwei gleichzeitige erste Aufrufe legen nicht zwei Administratoren an.</summary>
    private static readonly SemaphoreSlim FirstAdministrator = new(1, 1);

    /// <summary>Gibt es noch gar kein Konto? Dann legt die Einrichtungsseite den Administrator an.</summary>
    public async Task<bool> NeedsSetupAsync(CancellationToken cancellationToken = default)
        => !await _db.User.AnyAsync(cancellationToken);

    /// <summary>
    /// Legt das erste Konto an, einen Administrator; der Benutzername ist der Teil der Adresse vor dem @. Gibt es schon ein Konto,
    /// scheitert es ohne Satz (<see cref="SaveResult.Error"/> ist null).
    /// </summary>
    public async Task<SaveResult> CreateFirstAdministratorAsync(string email, string password, CancellationToken cancellationToken = default)
    {
        if (password.Length < _config.Settings.MinPasswordLength)
        {
            return new SaveResult(false, _text["Setup.TooShort", _config.Settings.MinPasswordLength]);
        }

        email = email.Trim();

        await FirstAdministrator.WaitAsync(cancellationToken);
        try
        {
            if (!await NeedsSetupAsync(cancellationToken))
            {
                return new SaveResult(false);
            }

            var role = await _db.Role.FirstAsync(r => r.Name == DbSeeder.AdministratorRole, cancellationToken);
            var username = await UniqueUsernameAsync(email.Split('@')[0], cancellationToken);
            var user = new User
            {
                Username = username,
                DisplayName = username,
                Email = email,
                PasswordHash = _hasher.Hash(password),
                IsActive = true,
                // Konto und Rolle in einem Zug: ein Konto ohne Rechte sperrte alle aus.
                UserRoles = [new UserRole { RoleId = role.Id }]
            };

            _db.User.Add(user);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Erster Aufruf: Administrator '{Username}' angelegt", user.Username);
            return new SaveResult(true, null, user.Id);
        }
        finally
        {
            FirstAdministrator.Release();
        }
    }

    // ---------------------------------------------------------------- Anmeldung über MatIdentity

    /// <summary>
    /// Das Konto zu einer Person von MatIdentity: (1) das Konto mit ihrer Kennung (sub); (2) sonst, wenn genau ein aktives, noch nicht verknüpftes
    /// Konto mit Kennwort dieselbe E-Mail-Adresse hat (ohne Treffer: denselben Benutzernamen), wird es NICHT verknüpft: die Adresse beweist nichts,
    /// die Person meldet sich einmal mit dem Kennwort dieses Kontos an (<see cref="LinkExternalAsync"/>); (3) sonst ein neues Konto ohne Kennwort.
    /// Abgelehnt: ein deaktiviertes Konto, mehrere Treffer, ein Treffer, der schon mit einer anderen Kennung verknüpft ist.
    /// Die Rolle folgt dem Claim, wenn MatIdentity sie bestimmt (<see cref="ApplyIdentityRoleAsync"/>).
    /// </summary>
    public async Task<ExternalSignIn> SignInExternalAsync(ExternalIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (string.IsNullOrWhiteSpace(identity.Subject))
        {
            return ExternalSignIn.Refused("MatIdentity sent no subject (sub).");
        }

        var subject = identity.Subject.Trim();
        var user = await _db.User.FirstOrDefaultAsync(u => u.ExternalSubject == subject, cancellationToken);

        if (user is not null)
        {
            if (!user.IsActive)
            {
                return ExternalSignIn.Refused("The account is disabled in MatFile.");
            }

            await ApplyIdentityRoleAsync(user, identity.Role, false, cancellationToken);
            return new ExternalSignIn(user.Id);
        }

        var email = Normalize(identity.Email);
        var preferredName = Normalize(identity.PreferredUserName);

        var matches = email is null
            ? []
            : await _db.User.Where(u => u.Email != null && u.Email.ToLower() == email).ToListAsync(cancellationToken);

        if (matches.Count == 0 && preferredName is not null)
        {
            matches = await _db.User.Where(u => u.Username.ToLower() == preferredName).ToListAsync(cancellationToken);
        }

        if (matches.Count > 0)
        {
            var active = matches.Where(u => u.IsActive).ToList();

            if (active.Count == 0)
            {
                return ExternalSignIn.Refused("The matching account is disabled in MatFile.");
            }

            if (active.Count > 1)
            {
                _logger.LogWarning("MatIdentity-Kennung {Subject} passt zu {Count} Konten - keine Anmeldung", subject, active.Count);
                return ExternalSignIn.Refused("Several accounts match this person.");
            }

            var match = active[0];
            if (match.ExternalSubject is not null)
            {
                _logger.LogWarning("MatIdentity-Kennung {Subject} passt zu Konto {UserId}, das schon mit einer anderen Kennung verknüpft ist", subject, match.Id);
                return ExternalSignIn.Refused("The matching account is linked with another person.");
            }

            if (!string.IsNullOrEmpty(match.PasswordHash))
            {
                // Nicht über die Adresse verknüpfen: die Person beweist das Konto erst mit seinem Kennwort.
                _logger.LogInformation("MatIdentity-Kennung {Subject} passt zu Konto {UserId}; die Verknüpfung wartet auf dessen Kennwort", subject, match.Id);
                return new ExternalSignIn(null, match.Id);
            }

            // Ein Konto ohne Kennwort kann sich nicht beweisen: ein eigenes Konto daneben, die Adresse bleibt beim alten.
        }

        var emailTaken = email is not null && await _db.User.AnyAsync(u => u.Email != null && u.Email.ToLower() == email, cancellationToken);
        var username = await UniqueUsernameAsync(identity.PreferredUserName ?? email?.Split('@')[0] ?? identity.Name ?? "user", cancellationToken);
        var displayName = FirstNonEmpty(identity.Name, identity.PreferredUserName, username)!;

        user = new User
        {
            Username = username,
            DisplayName = displayName.Length > 128 ? displayName[..128] : displayName,
            Email = emailTaken || email is null ? null : identity.Email!.Trim(),
            // Kein Kennwort: die Anmeldung geht über MatIdentity (ein Administrator kann eines vergeben).
            PasswordHash = string.Empty,
            IsActive = true,
            ExternalSubject = subject
        };

        _db.User.Add(user);
        await _db.SaveChangesAsync(cancellationToken);
        await ApplyIdentityRoleAsync(user, identity.Role, true, cancellationToken);

        _db.ActivityLog.Add(new ActivityLog
        {
            UserId = user.Id,
            ActionType = "UserCreatedMatIdentity",
            DetailsJson = JsonSerializer.Serialize(new { user.Username }),
            CreateUserId = user.Id,
            UpdateUserId = user.Id
        });
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Konto '{Username}' für MatIdentity-Kennung {Subject} angelegt", user.Username, subject);
        return new ExternalSignIn(user.Id);
    }

    /// <summary>
    /// Verknüpft ein Konto mit MatIdentity, nachdem sich genau dieses Konto mit seinem Kennwort angemeldet hat (die wartende Verknüpfung von
    /// <see cref="SignInExternalAsync"/>): setzt die Kennung, folgt dem Claim der Rolle wie bei einer Anmeldung über MatIdentity und schreibt
    /// "LinkedMatIdentity" ins Protokoll. Abgelehnt, wenn das Konto fehlt, deaktiviert oder inzwischen verknüpft ist oder ein anderes die Kennung hat.
    /// </summary>
    public async Task<SaveResult> LinkExternalAsync(long userId, ExternalIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (string.IsNullOrWhiteSpace(identity.Subject))
        {
            return new SaveResult(false, "MatIdentity sent no subject (sub).");
        }

        var subject = identity.Subject.Trim();
        var user = await _db.User.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user is null || !user.IsActive)
        {
            return new SaveResult(false, "The account is disabled in MatFile.");
        }

        if (user.ExternalSubject is not null || await _db.User.AnyAsync(u => u.ExternalSubject == subject, cancellationToken))
        {
            _logger.LogWarning("Konto {UserId} nicht mit MatIdentity-Kennung {Subject} verknüpft: eines von beiden ist schon verknüpft", userId, subject);
            return new SaveResult(false, "The account is already linked with MatIdentity.");
        }

        user.ExternalSubject = subject;
        await _db.SaveChangesAsync(cancellationToken);
        await ApplyIdentityRoleAsync(user, identity.Role, false, cancellationToken);

        _db.ActivityLog.Add(new ActivityLog
        {
            UserId = user.Id,
            ActionType = "LinkedMatIdentity",
            DetailsJson = JsonSerializer.Serialize(new { message = "linked with MatIdentity after the password of the account" }),
            CreateUserId = user.Id,
            UpdateUserId = user.Id
        });
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Konto {UserId} nach seinem Kennwort mit MatIdentity-Kennung {Subject} verknüpft", user.Id, subject);
        return new SaveResult(true, null, user.Id);
    }

    /// <summary>
    /// Der Claim <c>role</c> von MatIdentity: <c>admin</c> gibt die Systemrolle Administrator, <c>user</c> nimmt sie (nie dem letzten aktiven
    /// Administrator) und gibt die Systemrolle User. Andere Rollen des Kontos bleiben. Ohne Claim bestimmt MatFile selbst; ein neues Konto bekommt User.
    /// </summary>
    private async Task ApplyIdentityRoleAsync(User user, string? claim, bool created, CancellationToken cancellationToken)
    {
        var wanted = claim?.Trim().ToLowerInvariant() switch
        {
            IdentityAdminRole => IdentityAdminRole,
            IdentityUserRole => IdentityUserRole,
            _ => created ? IdentityUserRole : null
        };

        if (wanted is null)
        {
            return;
        }

        var admin = await _db.Role.FirstAsync(r => r.Name == DbSeeder.AdministratorRole, cancellationToken);
        var plain = await _db.Role.FirstAsync(r => r.Name == DbSeeder.UserRole, cancellationToken);
        var current = await _db.UserRole.Where(ur => ur.UserId == user.Id).ToListAsync(cancellationToken);

        if (wanted == IdentityAdminRole)
        {
            if (current.All(ur => ur.RoleId != admin.Id))
            {
                _db.UserRole.Add(new UserRole { UserId = user.Id, RoleId = admin.Id });
            }
        }
        else
        {
            var adminEntry = current.FirstOrDefault(ur => ur.RoleId == admin.Id);
            if (adminEntry is not null)
            {
                if (await IsLastAdministratorAsync(user.Id))
                {
                    _logger.LogWarning("MatIdentity verlangt die Rolle user für Konto {UserId}, den letzten Administrator - die Rolle bleibt", user.Id);
                }
                else
                {
                    _db.UserRole.Remove(adminEntry);
                }
            }

            if (current.All(ur => ur.RoleId != plain.Id))
            {
                _db.UserRole.Add(new UserRole { UserId = user.Id, RoleId = plain.Id });
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Ein freier Benutzername aus <paramref name="wish"/>: höchstens 64 Zeichen, bei Bedarf mit -2, -3 ...</summary>
    private async Task<string> UniqueUsernameAsync(string wish, CancellationToken cancellationToken)
    {
        var name = string.IsNullOrWhiteSpace(wish) ? "user" : wish.Trim();
        name = name.Length > 56 ? name[..56] : name;

        var candidate = name;
        for (var number = 2;
            await _db.User.AnyAsync(u => u.Username.ToLower() == candidate.ToLower() || (u.Email != null && u.Email.ToLower() == candidate.ToLower()), cancellationToken);
            number++)
        {
            candidate = $"{name}-{number}";
        }

        return candidate;
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    public record UserListItem(
        long Id,
        string Username,
        string DisplayName,
        string? Email,
        bool IsActive,
        bool IsLocked,
        DateTime? LastLoginDate,
        IReadOnlyList<string> Roles);

    public async Task<PagedResult<UserListItem>> ListAsync(ListQuery query, bool? isActive)
    {
        var users = _db.User.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            users = users.Where(u => EF.Functions.Like(u.Username, $"%{search}%")
                                     || EF.Functions.Like(u.DisplayName, $"%{search}%")
                                     || (u.Email != null && EF.Functions.Like(u.Email, $"%{search}%")));
        }

        if (isActive is { } active)
        {
            users = users.Where(u => u.IsActive == active);
        }

        users = query.Sort?.ToLowerInvariant() switch
        {
            "displayname" => query.Descending ? users.OrderByDescending(u => u.DisplayName) : users.OrderBy(u => u.DisplayName),
            "email" => query.Descending ? users.OrderByDescending(u => u.Email) : users.OrderBy(u => u.Email),
            "active" => query.Descending ? users.OrderByDescending(u => u.IsActive) : users.OrderBy(u => u.IsActive),
            "lastlogin" => query.Descending ? users.OrderByDescending(u => u.LastLoginDate) : users.OrderBy(u => u.LastLoginDate),
            _ => query.Descending ? users.OrderByDescending(u => u.Username) : users.OrderBy(u => u.Username)
        };

        var total = await users.CountAsync();
        var now = DateTime.UtcNow;

        var page = await users
            .Skip(query.Skip)
            .Take(query.NormalizedPageSize)
            .Select(u => new
            {
                u.Id,
                u.Username,
                u.DisplayName,
                u.Email,
                u.IsActive,
                IsLocked = u.LockoutUntil != null && u.LockoutUntil > now,
                u.LastLoginDate,
                Roles = u.UserRoles.Select(r => r.Role!.Name).ToList()
            })
            .ToListAsync();

        return new PagedResult<UserListItem>
        {
            Items = page.Select(u => new UserListItem(
                u.Id, u.Username, u.DisplayName, u.Email, u.IsActive, u.IsLocked, u.LastLoginDate, u.Roles)).ToList(),
            Page = query.NormalizedPage,
            PageSize = query.NormalizedPageSize,
            TotalCount = total
        };
    }

    public Task<int> CountAsync() => _db.User.CountAsync();

    public Task<User?> GetAsync(long id)
        => _db.User.Include(u => u.UserRoles).FirstOrDefaultAsync(u => u.Id == id);

    public Task<List<Role>> GetAllRolesAsync()
        => _db.Role.AsNoTracking().OrderBy(r => r.Name).ToListAsync();

    /// <summary>
    /// Bis zu welchen Rechten jemand Konten verwaltet: mit „Rollen verwalten“ (das hat auch der Administrator) ohne Grenze, sonst nur bis zu
    /// den eigenen. Ohne diese Grenze machte sich jeder mit „Benutzer verwalten“ selbst zum Administrator.
    /// </summary>
    public async Task<Permission> GetLimitAsync(long currentUserId)
    {
        var own = await PermissionsOfAsync(currentUserId);
        return own.HasFlag(Permission.ManageRoles) ? Permission.All : own;
    }

    /// <summary>
    /// Darf jemand mit dieser Grenze (<see cref="GetLimitAsync"/>) eine Rolle mit <paramref name="permissions"/> vergeben?
    /// „Explorer benutzen“ zählt nicht: das hat jedes gewöhnliche Konto, und wer nur Benutzer verwaltet, soll genau die verwalten können.
    /// </summary>
    public static bool IsWithin(Permission permissions, Permission limit)
        => (permissions & Permission.All & ~(limit | Permission.UseExplorer)) == Permission.None;

    /// <summary>Darf jemand mit dieser Grenze dieses Konto ändern?</summary>
    public async Task<bool> CanManageAsync(long id, Permission limit)
        => IsWithin(await PermissionsOfAsync(id), limit);

    public async Task<SaveResult> SaveAsync(
        long? id,
        string username,
        string displayName,
        string? email,
        bool isActive,
        string? newPassword,
        bool mustChangePassword,
        IReadOnlyList<long> roleIds,
        long currentUserId)
    {
        username = username.Trim();
        displayName = string.IsNullOrWhiteSpace(displayName) ? username : displayName.Trim();

        var limit = await GetLimitAsync(currentUserId);
        if (id is { } target && !await CanManageAsync(target, limit))
        {
            return new SaveResult(false, _text["User.Error.MoreRights"]);
        }

        if (!IsWithin(await PermissionsOfRolesAsync(roleIds), limit))
        {
            return new SaveResult(false, _text["User.Error.RoleMoreRights"]);
        }

        if (await _db.User.AnyAsync(u => u.Username == username && u.Id != id))
        {
            return new SaveResult(false, _text["User.Error.UsernameTaken"]);
        }

        email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        if (await FindClashAsync(id, username, email) is { } clash)
        {
            return clash;
        }

        if (!string.IsNullOrEmpty(newPassword) && newPassword.Length < _config.Settings.MinPasswordLength)
        {
            return new SaveResult(false, _text["ChangePassword.TooShort", _config.Settings.MinPasswordLength], Field: "Password");
        }

        User user;

        if (id is { } userId)
        {
            var existing = await GetAsync(userId);
            if (existing is null)
            {
                return new SaveResult(false, _text["Common.NotFound"]);
            }

            // Sich selbst nicht aussperren, und der letzte Administrator bleibt handlungsfähig.
            if (userId == currentUserId && !isActive)
            {
                return new SaveResult(false, _text["User.Error.SelfDeactivate"]);
            }

            if (await IsLastAdministratorAsync(userId, isActive ? await PermissionsOfRolesAsync(roleIds) : Permission.None))
            {
                return new SaveResult(false, _text["User.Error.LastAdministrator"]);
            }

            user = existing;
        }
        else
        {
            if (string.IsNullOrEmpty(newPassword))
            {
                return new SaveResult(false, _text["User.Error.PasswordRequired"]);
            }

            user = new User();
            _db.User.Add(user);
        }

        user.Username = username;
        user.DisplayName = displayName;
        user.Email = email;
        user.IsActive = isActive;

        if (!string.IsNullOrEmpty(newPassword))
        {
            user.PasswordHash = _hasher.Hash(newPassword);
            user.MustChangePassword = mustChangePassword;
            user.FailedLoginCount = 0;
            user.LockoutUntil = null;
        }
        else if (id is not null)
        {
            user.MustChangePassword = mustChangePassword;
        }

        await _db.SaveChangesAsync();

        await UpdateRolesAsync(user, roleIds);

        // Laufende Sitzungen und Geräte enden sofort, wenn das Konto deaktiviert oder ein neues Kennwort gesetzt wird.
        // Am eigenen Konto bleibt nur die Sitzung, aus der heraus es geschieht.
        if (!isActive || !string.IsNullOrEmpty(newPassword))
        {
            await RevokeSessionsAsync(user.Id, user.Id == currentUserId ? _http.HttpContext?.User.GetSessionToken() : null);
        }

        return new SaveResult(true, null, user.Id);
    }

    public async Task<SaveResult> DeleteAsync(long id, long currentUserId)
    {
        if (id == currentUserId)
        {
            return new SaveResult(false, _text["User.Error.SelfDelete"]);
        }

        var user = await _db.User.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return new SaveResult(false, _text["Common.NotFound"]);
        }

        if (!await CanManageAsync(id, await GetLimitAsync(currentUserId)))
        {
            return new SaveResult(false, _text["User.Error.MoreRights"]);
        }

        if (await IsLastAdministratorAsync(id))
        {
            return new SaveResult(false, _text["User.Error.LastAdministrator"]);
        }

        _db.User.Remove(user);
        await _db.SaveChangesAsync();
        return new SaveResult(true);
    }

    public async Task<SaveResult> UnlockAsync(long id, long currentUserId)
    {
        var user = await _db.User.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return new SaveResult(false, _text["Common.NotFound"]);
        }

        if (!await CanManageAsync(id, await GetLimitAsync(currentUserId)))
        {
            return new SaveResult(false, _text["User.Error.MoreRights"]);
        }

        user.LockoutUntil = null;
        user.FailedLoginCount = 0;
        await _db.SaveChangesAsync();
        return new SaveResult(true, null, id);
    }

    private async Task UpdateRolesAsync(User user, IReadOnlyList<long> roleIds)
    {
        var current = await _db.UserRole.Where(ur => ur.UserId == user.Id).ToListAsync();

        var removed = current.Where(ur => !roleIds.Contains(ur.RoleId)).ToList();
        if (removed.Count > 0)
        {
            _db.UserRole.RemoveRange(removed);
        }

        foreach (var roleId in roleIds.Where(roleId => current.All(ur => ur.RoleId != roleId)))
        {
            _db.UserRole.Add(new UserRole { UserId = user.Id, RoleId = roleId });
        }

        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Mit Benutzername und E-Mail-Adresse meldet man sich an: was ein anderes Konto schon hat, sperrte dieses aus. Bestehende Doppelte lassen sich
    /// weiter bearbeiten, solange sich an ihnen nichts ändert.
    /// </summary>
    private async Task<SaveResult?> FindClashAsync(long? id, string username, string? email)
    {
        var before = await _db.User.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.Username, u.Email }).FirstOrDefaultAsync();
        var name = username.ToLowerInvariant();

        if (before?.Username != username && await _db.User.AnyAsync(u => u.Id != id && u.Email != null && u.Email.ToLower() == name))
        {
            return new SaveResult(false, _text["User.Error.UsernameTaken"], Field: "Username");
        }

        if (email is not null && !string.Equals(before?.Email, email, StringComparison.OrdinalIgnoreCase))
        {
            var address = email.ToLowerInvariant();
            if (await _db.User.AnyAsync(u => u.Id != id && ((u.Email != null && u.Email.ToLower() == address) || u.Username.ToLower() == address)))
            {
                return new SaveResult(false, _text["User.Error.EmailTaken"], Field: "Email");
            }
        }

        return null;
    }

    private async Task RevokeSessionsAsync(long userId, Guid? except)
    {
        var sessions = await _db.UserSession.Where(s => s.UserId == userId && !s.IsRevoked && s.Token != except).ToListAsync();
        sessions.ForEach(s => s.IsRevoked = true);
        await _db.SaveChangesAsync();
        await _devices.EndAllAsync(userId);
    }

    /// <summary>Die Rechte aller Rollen eines Kontos zusammen.</summary>
    private async Task<Permission> PermissionsOfAsync(long userId)
        => Combine(await _db.UserRole.Where(ur => ur.UserId == userId).Select(ur => ur.Role!.Permissions).ToListAsync());

    private async Task<Permission> PermissionsOfRolesAsync(IReadOnlyList<long> roleIds)
        => Combine(await _db.Role.Where(r => roleIds.Contains(r.Id)).Select(r => r.Permissions).ToListAsync());

    private static Permission Combine(IEnumerable<Permission> permissions)
        => permissions.Aggregate(Permission.None, (all, one) => all | one);

    /// <summary>
    /// Verlöre MatFile mit diesem Benutzer den letzten aktiven Administrator? Es braucht jemanden, der Benutzer verwaltet, und jemanden, der
    /// Rollen verwaltet - ohne den ließe sich ein volles Recht nie wieder vergeben (<see cref="GetLimitAsync"/>).
    /// <paramref name="kept"/>: die Rechte, die der Benutzer behält.
    /// </summary>
    private async Task<bool> IsLastAdministratorAsync(long userId, Permission kept = Permission.None)
    {
        foreach (var permission in new[] { Permission.ManageUsers, Permission.ManageRoles })
        {
            if (kept.HasFlag(permission))
            {
                continue;
            }

            var holders = _db.UserRole.Where(ur => (ur.Role!.Permissions & permission) == permission);
            if (await holders.AnyAsync(ur => ur.UserId == userId)
                && !await holders.AnyAsync(ur => ur.UserId != userId && ur.User!.IsActive))
            {
                return true;
            }
        }

        return false;
    }
}

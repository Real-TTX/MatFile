using System.Security.Claims;
using MatFile.Web.Data;
using MatFile.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatFile.Web.Services;

/// <summary>Ergebnis einer Kennwortprüfung oder Anmeldung; <see cref="UserId"/> ist bei Erfolg das angemeldete Konto.</summary>
public record LoginResult(bool Success, string? Error = null, bool MustChangePassword = false, long UserId = 0);

public record PasswordChangeResult(bool Success, string? Error = null);

/// <summary>
/// Anmeldung, Abmeldung, Sitzungsprüfung und Kennwortänderung.
/// Sitzungen liegen in der Tabelle UserSession und überstehen einen Neustart des Containers.
/// </summary>
public sealed class AuthService
{
    private readonly MatFileDbContext _db;
    private readonly PasswordHasher _hasher;
    private readonly MatFileConfigStore _config;
    private readonly DeviceRevocation _devices;
    private readonly IStringLocalizer<SharedResource> _text;
    private readonly ILogger<AuthService> _logger;

    public AuthService(
        MatFileDbContext db,
        PasswordHasher hasher,
        MatFileConfigStore config,
        DeviceRevocation devices,
        IStringLocalizer<SharedResource> text,
        ILogger<AuthService> logger)
    {
        _db = db;
        _hasher = hasher;
        _config = config;
        _devices = devices;
        _text = text;
        _logger = logger;
    }

    /// <summary>Lokale Anmeldung: Kennwort prüfen und, wenn es stimmt, die Sitzung beginnen.</summary>
    public async Task<LoginResult> SignInAsync(HttpContext http, string username, string password)
    {
        var result = await CheckPasswordAsync(http, username, password);
        if (result.Success)
        {
            await StartSessionAsync(http, result.UserId);
        }

        return result;
    }

    /// <summary>
    /// Prüft Benutzername oder E-Mail-Adresse und Kennwort samt Kontosperre, beginnt aber noch keine Sitzung (<see cref="StartSessionAsync"/>):
    /// dazwischen verknüpft die Anmeldeseite ein Konto mit MatIdentity, wenn genau dieses Konto auf die Verknüpfung wartet.
    /// </summary>
    public async Task<LoginResult> CheckPasswordAsync(HttpContext http, string username, string password)
    {
        var settings = _config.Settings;
        var now = DateTime.UtcNow;

        var user = await FindBySignInNameAsync(username);
        if (user is null || !user.IsActive)
        {
            // Gleiche Meldung für alle Fälle, damit keine Benutzernamen ausgelesen werden können.
            _logger.LogWarning("Fehlgeschlagene Anmeldung für '{Username}' von {Ip}", username, http.Connection.RemoteIpAddress);
            return new LoginResult(false, _text["Login.Invalid"]);
        }

        if (user.LockoutUntil is { } lockout && lockout > now)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((lockout - now).TotalMinutes));
            return new LoginResult(false, _text["Login.Locked", minutes]);
        }

        if (!_hasher.Verify(password, user.PasswordHash))
        {
            user.FailedLoginCount++;
            if (user.FailedLoginCount >= settings.LoginMaxFailedAttempts)
            {
                user.LockoutUntil = now.AddMinutes(settings.LoginLockoutMinutes);
                user.FailedLoginCount = 0;
                _logger.LogWarning("Konto '{Username}' nach zu vielen Fehlversuchen gesperrt", username);
            }

            await _db.SaveChangesAsync();
            _logger.LogWarning("Fehlgeschlagene Anmeldung für '{Username}' von {Ip}", username, http.Connection.RemoteIpAddress);
            return new LoginResult(false, _text["Login.Invalid"]);
        }

        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        await _db.SaveChangesAsync();

        return new LoginResult(true, MustChangePassword: user.MustChangePassword, UserId: user.Id);
    }

    /// <summary>
    /// Das Konto zu dem, was jemand in das Feld der Anmeldung schreibt: der Benutzername, sonst die E-Mail-Adresse - die aber nur,
    /// wenn genau ein aktives Konto sie hat (sie ist in MatFile nicht eindeutig).
    /// </summary>
    private async Task<User?> FindBySignInNameAsync(string name)
    {
        if (await _db.User.FirstOrDefaultAsync(u => u.Username == name) is { } user)
        {
            return user;
        }

        if (!name.Contains('@'))
        {
            return null;
        }

        var email = name.ToLowerInvariant();
        var matches = await _db.User.Where(u => u.IsActive && u.Email != null && u.Email.ToLower() == email).Take(2).ToListAsync();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>
    /// Beginnt die Sitzung eines Kontos und setzt das Cookie. <paramref name="identityToken"/>: das ID-Token von MatIdentity, mit der
    /// Sitzung gespeichert für die Abmeldung dort. <paramref name="throughIdentity"/>: die Person kam über MatIdentity und hat kein
    /// Kennwort eingegeben - dann gilt auch kein erzwungener Kennwortwechsel. <paramref name="identitySessionId"/>: die Sitzung bei
    /// MatIdentity (<c>sid</c>), damit eine Abmeldung dort genau diese Sitzung beendet (<see cref="EndIdentitySessionsAsync"/>).
    /// </summary>
    public async Task StartSessionAsync(
        HttpContext http, long userId, string? identityToken = null, bool throughIdentity = false, string? identitySessionId = null)
    {
        var settings = _config.Settings;
        var now = DateTime.UtcNow;
        var user = await _db.User.FirstAsync(u => u.Id == userId);

        user.LastLoginDate = now;

        var session = new UserSession
        {
            Token = Guid.NewGuid(),
            UserId = user.Id,
            ExpiresDate = now.AddDays(settings.SessionLifetimeDays),
            LastActivityDate = now,
            IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Truncate(http.Request.Headers.UserAgent.ToString(), 512),
            IdToken = string.IsNullOrEmpty(identityToken) ? null : identityToken,
            IdentitySessionId = string.IsNullOrEmpty(identitySessionId) ? null : identitySessionId,
            CreateUserId = user.Id,
            UpdateUserId = user.Id
        };

        _db.UserSession.Add(session);
        await _db.SaveChangesAsync();

        var principal = await BuildPrincipalAsync(user, session.Token, throughIdentity);
        await http.SignInAsync(MatFileClaims.AuthenticationScheme, principal, new AuthenticationProperties
        {
            IsPersistent = true,
            IssuedUtc = now,
            ExpiresUtc = session.ExpiresDate
        });

        await LogAsync(user.Id, throughIdentity ? "LoginMatIdentity" : "Login", http);
        _logger.LogInformation("Benutzer '{Username}' angemeldet{Via}", user.Username, throughIdentity ? " (über MatIdentity)" : string.Empty);

        // Gespeicherte Sprachwahl des Benutzers übernehmen.
        var language = await _db.UserSetting
            .Where(s => s.UserId == user.Id && s.SettingKey == MatFileCultures.UserSettingKey)
            .Select(s => s.SettingValue)
            .FirstOrDefaultAsync();

        if (MatFileCultures.IsSupported(language))
        {
            MatFileCultures.SetCookie(http.Response, language!);
        }
    }

    /// <summary>
    /// Beendet die Sitzung. Antwortet mit dem ID-Token von MatIdentity, wenn die Sitzung über MatIdentity begann
    /// (oder bei der Anmeldung verknüpft wurde) - dann meldet die Abmeldeseite die Person auch dort ab.
    /// </summary>
    public async Task<string?> SignOutAsync(HttpContext http)
    {
        string? identityToken = null;
        var token = http.User.GetSessionToken();
        if (token is { } value)
        {
            var session = await _db.UserSession.FirstOrDefaultAsync(s => s.Token == value);
            if (session is not null)
            {
                identityToken = session.IdToken;
                session.IsRevoked = true;
                session.IdToken = null;
                await _db.SaveChangesAsync();
                await LogAsync(session.UserId, "Logout", http);
            }
        }

        await http.SignOutAsync(MatFileClaims.AuthenticationScheme);
        return identityToken;
    }

    /// <summary>
    /// MatIdentity hat eine Person abgemeldet (Back-Channel-Logout). <paramref name="identitySessionId"/> gesetzt: nur die Sitzungen, die mit
    /// dieser Sitzung bei MatIdentity begannen; sonst jede Sitzung des Kontos, das mit <paramref name="subject"/> verknüpft ist. Eine unbekannte
    /// Sitzung oder Person beendet nichts (kein Fehler). Die nächste Anfrage einer beendeten Sitzung ist abgemeldet (<see cref="ValidatePrincipalAsync"/>).
    /// Ohne Sitzung ist die ganze Person gemeint (gesperrt, Zugang oder Rolle geändert): dann enden auch ihre Geräte - auch wenn gerade keine
    /// Sitzung offen ist. Antwortet mit der Zahl der beendeten Sitzungen.
    /// </summary>
    public async Task<int> EndIdentitySessionsAsync(string? subject, string? identitySessionId, CancellationToken cancellationToken = default)
    {
        IQueryable<UserSession> query;
        if (!string.IsNullOrEmpty(identitySessionId))
        {
            query = _db.UserSession.Where(s => s.IdentitySessionId == identitySessionId);
        }
        else if (!string.IsNullOrEmpty(subject))
        {
            query = _db.UserSession.Where(s => s.User!.ExternalSubject == subject);
        }
        else
        {
            return 0;
        }

        var sessions = await query.Where(s => !s.IsRevoked).ToListAsync(cancellationToken);
        foreach (var session in sessions)
        {
            session.IsRevoked = true;
            session.IdToken = null;
        }

        foreach (var userId in sessions.Select(s => s.UserId).Distinct())
        {
            _db.ActivityLog.Add(new ActivityLog
            {
                UserId = userId,
                ActionType = "LogoutMatIdentity",
                CreateUserId = userId,
                UpdateUserId = userId
            });
        }

        await _db.SaveChangesAsync(cancellationToken);

        if (string.IsNullOrEmpty(identitySessionId))
        {
            foreach (var userId in await _db.User.Where(u => u.ExternalSubject == subject).Select(u => u.Id).ToListAsync(cancellationToken))
            {
                await _devices.EndAllAsync(userId, cancellationToken);
            }
        }

        _logger.LogInformation(
            "MatIdentity hat {Count} Sitzung(en) beendet (sub {Subject}, sid {SessionId})", sessions.Count, subject, identitySessionId);
        return sessions.Count;
    }

    public async Task<PasswordChangeResult> ChangePasswordAsync(HttpContext http, string currentPassword, string newPassword)
    {
        if (http.User.GetUserId() is not { } userId)
        {
            return new PasswordChangeResult(false, _text["ChangePassword.NotSignedIn"]);
        }

        var user = await _db.User.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null)
        {
            return new PasswordChangeResult(false, _text["ChangePassword.UserNotFound"]);
        }

        if (!_hasher.Verify(currentPassword, user.PasswordHash))
        {
            return new PasswordChangeResult(false, _text["ChangePassword.CurrentWrong"]);
        }

        if (newPassword.Length < _config.Settings.MinPasswordLength)
        {
            return new PasswordChangeResult(false, _text["ChangePassword.TooShort", _config.Settings.MinPasswordLength]);
        }

        if (_hasher.Verify(newPassword, user.PasswordHash))
        {
            return new PasswordChangeResult(false, _text["ChangePassword.SameAsOld"]);
        }

        user.PasswordHash = _hasher.Hash(newPassword);
        user.MustChangePassword = false;

        // Andere Sitzungen und alle Geräte beenden, die aktuelle Sitzung bleibt bestehen.
        var sessionToken = http.User.GetSessionToken();
        var currentToken = sessionToken ?? Guid.Empty;
        var others = await _db.UserSession
            .Where(s => s.UserId == user.Id && !s.IsRevoked && s.Token != currentToken)
            .ToListAsync();
        others.ForEach(s => s.IsRevoked = true);

        await _db.SaveChangesAsync();
        await _devices.EndAllAsync(user.Id);
        await LogAsync(user.Id, "PasswordChanged", http);

        // Claims neu ausstellen, damit der Hinweis auf den Kennwortwechsel verschwindet.
        if (sessionToken is { } token)
        {
            var principal = await BuildPrincipalAsync(user, token);
            await http.SignInAsync(MatFileClaims.AuthenticationScheme, principal, new AuthenticationProperties
            {
                IsPersistent = true
            });
        }

        return new PasswordChangeResult(true);
    }

    public async Task<ClaimsPrincipal> BuildPrincipalAsync(User user, Guid sessionToken, bool throughIdentity = false)
    {
        var roles = await _db.UserRole
            .Where(ur => ur.UserId == user.Id)
            .Select(ur => new { ur.Role!.Name, ur.Role.Permissions })
            .ToListAsync();

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.GivenName, user.DisplayName),
            new(MatFileClaims.UserIdClaim, user.Id.ToString()),
            new(MatFileClaims.SessionTokenClaim, sessionToken.ToString())
        };

        // Wer über MatIdentity kam, hat hier kein Kennwort eingegeben: der erzwungene Wechsel gilt der lokalen Anmeldung.
        if (user.MustChangePassword && !throughIdentity)
        {
            claims.Add(new Claim(MatFileClaims.MustChangePasswordClaim, "true"));
        }

        var permissions = Permission.None;
        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role.Name));
            permissions |= role.Permissions;
        }

        foreach (var permission in MatFilePolicies.SinglePermissions.Where(p => permissions.HasFlag(p)))
        {
            claims.Add(new Claim(MatFileClaims.PermissionClaim, permission.ToString()));
        }

        var identity = new ClaimsIdentity(claims, MatFileClaims.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role);
        return new ClaimsPrincipal(identity);
    }

    /// <summary>
    /// Prüft bei jeder Anfrage, ob die Sitzung in der Datenbank noch gültig ist,
    /// verlängert sie gleitend und liest die Rechte neu.
    /// </summary>
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        var services = context.HttpContext.RequestServices;
        var db = services.GetRequiredService<MatFileDbContext>();
        var config = services.GetRequiredService<MatFileConfigStore>();

        if (context.Principal.GetSessionToken() is not { } token)
        {
            await Reject(context);
            return;
        }

        var session = await db.UserSession
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.Token == token);

        var now = DateTime.UtcNow;
        if (session is null || session.IsRevoked || session.ExpiresDate <= now
            || session.User is null || !session.User.IsActive)
        {
            await Reject(context);
            return;
        }

        var lifetime = TimeSpan.FromDays(config.Settings.SessionLifetimeDays);
        var changed = false;

        // Schreiblast klein halten: Aktivität höchstens einmal pro Minute festhalten.
        if (now - session.LastActivityDate > TimeSpan.FromMinutes(1))
        {
            session.LastActivityDate = now;
            changed = true;
        }

        // Gleitende Verlängerung, sobald die halbe Lebensdauer erreicht ist.
        if (session.ExpiresDate - now < lifetime / 2)
        {
            session.ExpiresDate = now.Add(lifetime);
            context.ShouldRenew = true;
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync();
        }

        // Die Rechte im Cookie sind die der Anmeldung; gelten sollen die von jetzt, damit eine entzogene Rolle sofort wirkt.
        // Den Kennwortwechsel hat die Anmeldung entschieden (wer über MatIdentity kam, muss keinen machen): was sie nicht verlangt hat, kommt nicht dazu.
        var auth = services.GetRequiredService<AuthService>();
        context.ReplacePrincipal(await auth.BuildPrincipalAsync(
            session.User, token, throughIdentity: !context.Principal.RequiresPasswordChange()));
    }

    private static async Task Reject(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(MatFileClaims.AuthenticationScheme);
    }

    private async Task LogAsync(long? userId, string actionType, HttpContext http)
    {
        _db.ActivityLog.Add(new ActivityLog
        {
            UserId = userId,
            ActionType = actionType,
            IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            CreateUserId = userId,
            UpdateUserId = userId
        });

        await _db.SaveChangesAsync();
    }

    private static string? Truncate(string? value, int maxLength)
        => string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength];
}

// MatPlatform 2.8.0 – a copy from MatDesign, do not edit here
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatPlatform;

/// <summary>A device that is signed in (a phone, a desktop program): its key works until the person disconnects it or the account ends.</summary>
/// <param name="Id">The app's own id of the entry, for the list and to disconnect it.</param>
/// <param name="UserId">Whose device it is.</param>
/// <param name="Client">What the program calls itself (<c>matdrive-ios</c>).</param>
/// <param name="DeviceName">What the person sees in the list ("iPhone of Anna").</param>
public sealed record MatDevice(string Id, string UserId, string Client, string DeviceName, DateTimeOffset Created, DateTimeOffset? LastUsed = null, string? LastAddress = null);

/// <summary>The person a device belongs to, as the app knows them now: <see cref="Principal"/> is what a request of the device acts as (the roles of this moment).</summary>
public sealed record MatDeviceAccount(string UserId, string Name, string? Email, ClaimsPrincipal Principal);

/// <summary>
/// What an app keeps of its devices (its own table) and knows about their people. Registered with <see cref="MatDeviceSignInExtensions.AddMatDeviceSignIn{TStore}"/>
/// as a scoped service. Of the key only the hash is ever handed over.
/// </summary>
public interface IMatDeviceStore
{
    /// <summary>The person, as they are now; <c>null</c> when they may not sign in any more (deleted, switched off): the device is refused at its next request.</summary>
    Task<MatDeviceAccount?> AccountAsync(string userId, CancellationToken ct);

    /// <summary>Keeps a new device (<see cref="MatDevice.Id"/> is empty: the app gives it one) with the hash of its key. Write it to the activity log here.</summary>
    Task AddAsync(MatDevice device, string keyHash, CancellationToken ct);

    /// <summary>The device with this key, <c>null</c> when there is none (never connected, disconnected).</summary>
    Task<MatDevice?> FindAsync(string keyHash, CancellationToken ct);

    /// <summary>The devices of a person, the newest first.</summary>
    Task<IReadOnlyList<MatDevice>> ListAsync(string userId, CancellationToken ct);

    /// <summary>Forgets a device of this person: its key stops working at once. <c>false</c> when it is not theirs.</summary>
    Task<bool> RemoveAsync(string userId, string id, CancellationToken ct);

    /// <summary>The device made a request (told at most once a minute).</summary>
    Task TouchAsync(string id, DateTimeOffset now, string? address, CancellationToken ct);
}

/// <summary>How the sign-in of devices looks and works in an app (<see cref="MatDeviceSignInExtensions.AddMatDeviceSignIn{TStore}"/>).</summary>
public sealed class MatDeviceSignInOptions
{
    /// <summary>The name of the app in the sentences ("It gets your rights in MatFile.").</summary>
    public string AppName { get; set; } = string.Empty;

    /// <summary>The page with <c>&lt;mat-devices /&gt;</c>, behind the normal sign-in of the app: the list, and the question while a device waits.</summary>
    public string PagePath { get; set; } = "/Account/Devices";

    /// <summary>The names of the programs the app knows (<c>matdrive-ios</c> → "MatDrive (iOS)"); any other one is shown as it calls itself.</summary>
    public IDictionary<string, string> Clients { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The public address of the app (behind a proxy), without a trailing slash; <c>null</c>: the address of the request.</summary>
    public Func<HttpContext, string?>? PublicUrl { get; set; }

    /// <summary>The id of the person who is signed in in the browser; default: <see cref="ClaimTypes.NameIdentifier"/>.</summary>
    public Func<ClaimsPrincipal, string?> UserId { get; set; } = user => user.FindFirstValue(ClaimTypes.NameIdentifier);

    /// <summary>The language of the sentences, <c>de</c> or <c>en</c>; default: the UI culture of the request.</summary>
    public Func<HttpContext, string> Language { get; set; } = _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

    /// <summary>The most devices a person has connected at a time.</summary>
    public int MaxPerPerson { get; set; } = 20;

    /// <summary>Seconds a device waits between two polls.</summary>
    public int Interval { get; set; } = 3;

    /// <summary>How long a code waits for its person.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The most starts a minute per address (a start is anonymous).</summary>
    public int StartsPerMinute { get; set; } = 15;

    /// <summary>The most polls a minute per address: several devices behind one router ask every <see cref="Interval"/> seconds.</summary>
    public int PollsPerMinute { get; set; } = 240;

    internal string NameOf(string client) => Clients.TryGetValue(client, out var name) ? name : client;

    internal bool IsGerman(HttpContext http) => string.Equals(Language(http), "de", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A device that waits for its person, as the page shows it.</summary>
/// <param name="UserCode">The code both show (<c>WXYZ-1234</c>).</param>
/// <param name="Address">Where the request came from.</param>
public sealed record MatDeviceRequest(string UserCode, string Client, string DeviceName, string? Address);

/// <summary>What a device gets when it starts.</summary>
public sealed record MatDeviceStart(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

/// <summary>What became of the decision of the person.</summary>
public enum MatDeviceDecision
{
    Allowed,
    Refused,

    /// <summary>The code waits for nobody: unknown, expired, decided already.</summary>
    Unknown,

    /// <summary>The person has <see cref="MatDeviceSignInOptions.MaxPerPerson"/> devices already.</summary>
    TooMany,
}

/// <summary>What polling gives.</summary>
public enum MatDevicePollState
{
    Pending,

    /// <summary>The key, this once.</summary>
    Done,

    Refused,

    /// <summary>Unknown, expired, fetched already, or the account ended in between.</summary>
    Expired,
}

public sealed record MatDevicePoll(MatDevicePollState State, string? Token = null, MatDeviceAccount? Account = null);

/// <summary>
/// The devices that wait for their person: ten minutes each, in memory only. A start is anonymous, so nothing of it reaches the database, and there is a limit to how
/// many wait; after a restart of the app a device simply starts again.
/// </summary>
public sealed class MatDeviceRequests(MatDeviceSignInOptions options, TimeProvider clock)
{
    /// <summary>How many wait at a time, and how many of them from one address.</summary>
    public const int MaxWaiting = 1000, MaxPerAddress = 20;

    // no 0/O, 1/I/L: what a person reads off a screen and types
    private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _waiting = [];

    // how often all devices of a person were ended (see Forget)
    private readonly Dictionary<string, int> _ended = [];

    private sealed class Entry
    {
        public required MatDeviceRequest Request { get; init; }

        public required DateTimeOffset Expires { get; init; }

        /// <summary>The address it counts for (<see cref="Neighbours"/>).</summary>
        public required string Neighbours { get; init; }

        /// <summary>Who decided; <c>null</c> while it waits.</summary>
        public string? UserId { get; set; }

        public bool Allowed { get; set; }

        /// <summary><see cref="Mark"/> of the person when they decided.</summary>
        public int Mark { get; set; }
    }

    /// <summary>
    /// A new request with its secret; <c>null</c> when too many wait from this address. When all places are taken, the address with the most waiting devices gives its
    /// oldest one: a stranger who fills the places drives out their own.
    /// </summary>
    internal (string DeviceCode, MatDeviceRequest Request)? Add(string client, string deviceName, string? address)
    {
        lock (_lock)
        {
            Purge();
            var neighbours = Neighbours(address);
            if (_waiting.Values.Count(e => e.Neighbours == neighbours) >= MaxPerAddress)
            {
                return null;
            }

            if (_waiting.Count >= MaxWaiting)
            {
                var crowd = _waiting.GroupBy(e => e.Value.Neighbours).OrderByDescending(g => g.Count()).ThenBy(g => g.Min(e => e.Value.Expires)).First();
                _waiting.Remove(crowd.MinBy(e => e.Value.Expires).Key);
            }

            string code;
            do
            {
                code = $"{RandomNumberGenerator.GetString(Letters, 4)}-{RandomNumberGenerator.GetInt32(10_000):D4}";
            }
            while (_waiting.Values.Any(e => e.Request.UserCode == code));

            var secret = MatDeviceSignIn.NewSecret();
            var request = new MatDeviceRequest(code, client, deviceName, address);
            _waiting[MatDeviceSignIn.Hash(secret)] = new Entry { Request = request, Neighbours = neighbours, Expires = clock.GetUtcNow() + options.Lifetime };
            return (secret, request);
        }
    }

    /// <summary>The request that waits under this code (case, blanks and the dash do not matter).</summary>
    internal MatDeviceRequest? Find(string? userCode)
    {
        lock (_lock)
        {
            return Waiting(userCode)?.Request;
        }
    }

    /// <summary>
    /// Which life of the person's devices this is. Whoever acts for a person takes it first and shows it at the end: a request that began before all their devices were
    /// ended (a new password) changes nothing any more, however long it was held open.
    /// </summary>
    internal int Mark(string userId)
    {
        lock (_lock)
        {
            return _ended.GetValueOrDefault(userId);
        }
    }

    internal MatDeviceRequest? Decide(string? userCode, string userId, bool allow, int mark)
    {
        lock (_lock)
        {
            if (Waiting(userCode) is not { } entry || _ended.GetValueOrDefault(userId) != mark)
            {
                return null;
            }

            entry.UserId = userId;
            entry.Allowed = allow;
            entry.Mark = mark;
            return entry.Request;
        }
    }

    /// <summary>What the device with this secret gets; a decision is handed out once, so two polls at the same moment cannot both get a key.</summary>
    internal (MatDevicePollState State, string? UserId, MatDeviceRequest? Request, int Mark) Take(string? deviceCode)
    {
        if (string.IsNullOrEmpty(deviceCode) || deviceCode.Length > 200)
        {
            return (MatDevicePollState.Expired, null, null, 0);
        }

        lock (_lock)
        {
            Purge();
            var hash = MatDeviceSignIn.Hash(deviceCode);
            if (!_waiting.TryGetValue(hash, out var entry))
            {
                return (MatDevicePollState.Expired, null, null, 0);
            }

            if (entry.UserId is null)
            {
                return (MatDevicePollState.Pending, null, null, 0);
            }

            _waiting.Remove(hash);
            return entry.Allowed ? (MatDevicePollState.Done, entry.UserId, entry.Request, entry.Mark) : (MatDevicePollState.Refused, null, null, 0);
        }
    }

    /// <summary>
    /// Forgets what this person allowed and no device has fetched yet, and what is being allowed right now. An app that ends all devices of a person (somebody set a new
    /// password) calls it <b>before</b> it removes them, or a device allowed a moment before would still get its key.
    /// </summary>
    public void Forget(string userId)
    {
        lock (_lock)
        {
            _ended[userId] = _ended.GetValueOrDefault(userId) + 1;
            foreach (var hash in _waiting.Where(e => e.Value.UserId == userId).Select(e => e.Key).ToList())
            {
                _waiting.Remove(hash);
            }
        }
    }

    /// <summary>Who counts as one address: an IPv4 address, or the /64 a provider gives to one customer.</summary>
    internal static string Neighbours(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return "unknown";
        }

        return ip.IsIPv4MappedToIPv6 || ip.AddressFamily != AddressFamily.InterNetworkV6
            ? ip.MapToIPv4().ToString()
            : Convert.ToHexStringLower(ip.GetAddressBytes().AsSpan(0, 8));
    }

    private Entry? Waiting(string? userCode)
    {
        Purge();
        var code = new string((userCode ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return code.Length != 8 ? null : _waiting.Values.FirstOrDefault(e => e.UserId is null && e.Request.UserCode == $"{code[..4]}-{code[4..]}");
    }

    private void Purge()
    {
        var now = clock.GetUtcNow();
        foreach (var hash in _waiting.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList())
        {
            _waiting.Remove(hash);
        }
    }
}

/// <summary>
/// The sign-in of a device in the browser (RFC 8628 in short; docs/PLATFORM.md "Devices"): the program shows a code and opens <see cref="MatDeviceStart.VerificationUrl"/>,
/// the person signs in there as always (a password, a second factor, MatIdentity), compares the code and allows the device; the program, polling with its secret, gets a
/// key once. The words of the answers are those of the RFC (<c>code</c>), so MatDesktop's <c>MatDeviceClient</c> and MatKit's <c>DeviceSignIn</c> both understand them. The key acts as the person with the roles they have at each request (<see cref="IMatDeviceStore.AccountAsync"/>).
/// </summary>
public sealed class MatDeviceSignIn(MatDeviceRequests requests, IMatDeviceStore store, MatDeviceSignInOptions options, TimeProvider clock, ILogger<MatDeviceSignIn> logger)
{
    /// <summary>The scheme an API for apps names in its policy (<c>policy.AddAuthenticationSchemes(MatDeviceSignIn.Scheme)</c>); the key is good nowhere else.</summary>
    public const string Scheme = "MatDevice";

    /// <summary>The paths: <c>start</c>, <c>poll</c> (both anonymous), <c>logout</c> (the device forgets itself) and the form of the page.</summary>
    public const string Root = "/api/apps/v1/device";

    /// <summary>How a key begins, so nobody takes it for a token of MatIdentity.</summary>
    public const string KeyPrefix = "mdk_";

    /// <summary>Starts the sign-in of a device; <c>null</c> when too many wait already.</summary>
    public MatDeviceStart? Start(string? client, string? deviceName, string origin, string? address)
    {
        if (requests.Add(Clean(client, 40, "app"), Clean(deviceName, 80, "?"), address) is not var (secret, request))
        {
            return null;
        }

        var url = $"{origin.TrimEnd('/')}{options.PagePath}?code={request.UserCode}";
        return new MatDeviceStart(secret, request.UserCode, url, options.Interval, (int)options.Lifetime.TotalSeconds);
    }

    public async Task<MatDevicePoll> PollAsync(string? deviceCode, string? address, CancellationToken ct = default)
    {
        var (state, userId, request, mark) = requests.Take(deviceCode);
        if (state != MatDevicePollState.Done)
        {
            return new MatDevicePoll(state);
        }

        if (await store.AccountAsync(userId!, ct) is not { } account)
        {
            return new MatDevicePoll(MatDevicePollState.Expired);
        }

        var now = clock.GetUtcNow();
        var key = KeyPrefix + NewSecret();
        await store.AddAsync(new MatDevice(string.Empty, account.UserId, request!.Client, request.DeviceName, now, now, address), Hash(key), ct);
        if (requests.Mark(userId!) != mark)
        {
            // all devices of this person ended while this one came in
            if (await store.FindAsync(Hash(key), CancellationToken.None) is { } late)
            {
                await store.RemoveAsync(late.UserId, late.Id, CancellationToken.None);
            }

            return new MatDevicePoll(MatDevicePollState.Expired);
        }

        logger.LogInformation("{Client} on {Device} was connected to the account {UserId}", request.Client, request.DeviceName, account.UserId);
        return new MatDevicePoll(MatDevicePollState.Done, key, account);
    }

    /// <summary>The device that waits under this code.</summary>
    public MatDeviceRequest? Find(string? userCode) => requests.Find(userCode);

    /// <summary>What <see cref="DecideAsync"/> wants to see again: taken before anything of the request is waited for.</summary>
    public int Mark(string userId) => requests.Mark(userId);

    /// <summary>The person allows or refuses the device that shows this code, for their own account.</summary>
    /// <param name="mark"><see cref="Mark"/> from the beginning of the request; when all devices of the person were ended since, nothing is allowed.</param>
    public async Task<MatDeviceDecision> DecideAsync(string userId, string? userCode, bool allow, int mark, CancellationToken ct = default)
    {
        if (allow && (await store.ListAsync(userId, ct)).Count >= options.MaxPerPerson)
        {
            return requests.Find(userCode) is null ? MatDeviceDecision.Unknown : MatDeviceDecision.TooMany;
        }

        return requests.Decide(userCode, userId, allow, mark) is null ? MatDeviceDecision.Unknown : allow ? MatDeviceDecision.Allowed : MatDeviceDecision.Refused;
    }

    internal static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The SHA-256 of a key, lowercase hex: all an app keeps of it.</summary>
    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>What a program says about itself, for a page: no control or direction characters, not longer than <paramref name="max"/>.</summary>
    private static string Clean(string? text, int max, string otherwise)
    {
        var value = new StringBuilder();
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                && value.Length + rune.Utf16SequenceLength <= max)
            {
                value.Append(rune.ToString());
            }
        }

        var clean = value.ToString().Trim();
        return clean.Length == 0 ? otherwise : clean;
    }
}

/// <summary>Registers and maps the sign-in of devices.</summary>
public static class MatDeviceSignInExtensions
{
    internal const string StartLimit = "matplatform-device-start", PollLimit = "matplatform-device-poll";

    /// <summary>The most bytes of a body: anybody may send one to <c>start</c> and <c>poll</c>, and to the form before its sign-in is checked.</summary>
    internal const int MaxBody = 4 * 1024, MaxForm = 16 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// <c>authentication.AddMatDeviceSignIn&lt;FileDevices&gt;(o => { o.AppName = "MatFile"; })</c>: the services and the scheme <see cref="MatDeviceSignIn.Scheme"/>.
    /// The app needs <c>UseRateLimiter()</c>, <see cref="MapMatDeviceSignIn"/> and a page with <c>&lt;mat-devices /&gt;</c> at <see cref="MatDeviceSignInOptions.PagePath"/>.
    /// </summary>
    public static AuthenticationBuilder AddMatDeviceSignIn<TStore>(this AuthenticationBuilder authentication, Action<MatDeviceSignInOptions> configure)
        where TStore : class, IMatDeviceStore
    {
        ArgumentNullException.ThrowIfNull(authentication);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new MatDeviceSignInOptions();
        configure(options);

        var services = authentication.Services;
        services.AddSingleton(options);
        services.AddSingleton(sp => new MatDeviceRequests(options, sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddScoped<IMatDeviceStore, TStore>();
        services.AddScoped(sp => new MatDeviceSignIn(sp.GetRequiredService<MatDeviceRequests>(), sp.GetRequiredService<IMatDeviceStore>(), options,
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<ILogger<MatDeviceSignIn>>()));
        services.AddAntiforgery();
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            Limit(limiter, StartLimit, options.StartsPerMinute);
            Limit(limiter, PollLimit, options.PollsPerMinute);
        });
        return authentication.AddScheme<AuthenticationSchemeOptions, MatDeviceHandler>(MatDeviceSignIn.Scheme, null);
    }

    private static void Limit(RateLimiterOptions limiter, string policy, int permits)
        => limiter.AddPolicy(policy, http => RateLimitPartition.GetFixedWindowLimiter(MatDeviceRequests.Neighbours(http.Connection.RemoteIpAddress?.ToString()),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    /// <summary>The device a request came from (<c>null</c>: it came with a browser's session), for the activity log.</summary>
    public static MatDevice? MatDevice(this HttpContext http) => http?.Items[typeof(MatDevice)] as MatDevice;

    /// <summary>Maps <c>start</c>, <c>poll</c>, <c>logout</c> and the form of the page below <see cref="MatDeviceSignIn.Root"/>.</summary>
    public static IEndpointRouteBuilder MapMatDeviceSignIn(this IEndpointRouteBuilder app)
    {
        var device = app.MapGroup(MatDeviceSignIn.Root);

        device.MapPost("/start", async (HttpContext http, MatDeviceSignIn devices, MatDeviceSignInOptions options) =>
        {
            NoStore(http);
            if (await BodyAsync<StartBody>(http) is not { } body)
            {
                return BadBody(http, options);
            }

            var origin = options.PublicUrl?.Invoke(http) ?? $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";
            return devices.Start(body.Client, body.DeviceName, origin, http.Connection.RemoteIpAddress?.ToString()) is { } start
                ? Results.Json(start, Json)
                : Answer(StatusCodes.Status429TooManyRequests, null, options.IsGerman(http)
                    ? "Gerade warten zu viele Geräte. Bitte in ein paar Minuten noch einmal versuchen."
                    : "Too many devices are waiting. Please try again in a few minutes.");
        }).AllowAnonymous().DisableAntiforgery().RequireRateLimiting(StartLimit);

        device.MapPost("/poll", async (HttpContext http, MatDeviceSignIn devices, MatDeviceSignInOptions options) =>
        {
            NoStore(http);
            if (await BodyAsync<PollBody>(http) is not { } body)
            {
                return BadBody(http, options);
            }

            var poll = await devices.PollAsync(body.DeviceCode, http.Connection.RemoteIpAddress?.ToString(), http.RequestAborted);
            var german = options.IsGerman(http);
            return poll.State switch
            {
                MatDevicePollState.Pending => Results.Json(new { code = "authorization_pending" }, Json, statusCode: StatusCodes.Status202Accepted),
                MatDevicePollState.Done => Results.Json(new { token = poll.Token, accountName = poll.Account!.Name, email = poll.Account.Email }, Json),
                MatDevicePollState.Refused => Answer(StatusCodes.Status403Forbidden, "access_denied", german ? "Die Verbindung wurde abgelehnt." : "The connection was refused."),
                _ => Answer(StatusCodes.Status410Gone, "expired_token", german ? "Der Code gilt nicht mehr. Bitte noch einmal verbinden." : "The code is no longer valid. Please connect again."),
            };
        }).AllowAnonymous().DisableAntiforgery().RequireRateLimiting(PollLimit);

        // the program signs out: its key is worth nothing afterwards
        device.MapPost("/logout", async (HttpContext http, IMatDeviceStore store) =>
        {
            var signedIn = http.MatDevice()!;
            await store.RemoveAsync(signedIn.UserId, signedIn.Id, http.RequestAborted);
            return Results.NoContent();
        }).RequireAuthorization(policy => policy.AddAuthenticationSchemes(MatDeviceSignIn.Scheme).RequireAuthenticatedUser()).DisableAntiforgery();

        // the form of <mat-devices />: the session of the browser and the anti-forgery token, never a key of a device
        device.MapPost("/form", async (HttpContext http, MatDeviceSignIn devices, IMatDeviceStore store, MatDeviceSignInOptions options, IAntiforgery antiforgery) =>
        {
            var page = http.Request.PathBase + options.PagePath;
            var userId = http.MatDevice() is null && http.User.Identity?.IsAuthenticated == true ? options.UserId(http.User) : null;

            // before the body: whoever sends it decides how long that takes
            var mark = string.IsNullOrEmpty(userId) ? 0 : devices.Mark(userId);
            IFormCollection form;
            try
            {
                form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : FormCollection.Empty;
            }
            catch (Exception ex) when (ex is BadHttpRequestException or InvalidDataException)
            {
                return Results.StatusCode((ex as BadHttpRequestException)?.StatusCode ?? StatusCodes.Status400BadRequest);
            }

            var code = form["code"].ToString();
            if (string.IsNullOrEmpty(userId))
            {
                // the session ended meanwhile: the page asks for the sign-in and comes back with the code
                return Results.Redirect(code.Length == 0 ? page : $"{page}?code={Uri.EscapeDataString(code)}");
            }

            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            }

            switch (form["do"].ToString())
            {
                case "disconnect":
                    var gone = await store.RemoveAsync(userId, form["id"].ToString(), http.RequestAborted);
                    return Results.Redirect(gone ? $"{page}?result=disconnected" : page.ToString());
                case "allow" or "refuse":
                    var decision = await devices.DecideAsync(userId, code, form["do"] == "allow", mark, http.RequestAborted);
                    return Results.Redirect(decision switch
                    {
                        MatDeviceDecision.Allowed => $"{page}?result=allowed",
                        MatDeviceDecision.Refused => $"{page}?result=refused",
                        MatDeviceDecision.TooMany => $"{page}?result=toomany",
                        _ => $"{page}?code={Uri.EscapeDataString(code)}",
                    });
                default:
                    return Results.Redirect(page);
            }
        }).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(MaxForm));

        return app;
    }

    /// <summary>What a device sends to start: what it calls itself and its name.</summary>
    private sealed record StartBody(string? Client, string? DeviceName);

    private sealed record PollBody(string? DeviceCode);

    private static async Task<T?> BodyAsync<T>(HttpContext http)
        where T : class
    {
        try
        {
            // counted here: a body that comes in chunks does not say how long it is
            var buffer = new byte[MaxBody + 1];
            var length = await http.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, http.RequestAborted);
            return !http.Request.HasJsonContentType() || length > MaxBody ? null : JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), Json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return null;
        }
    }

    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    private static IResult BadBody(HttpContext http, MatDeviceSignInOptions options)
        => Answer(StatusCodes.Status400BadRequest, null, options.IsGerman(http) ? "Die Anfrage ist unvollständig." : "The request is incomplete.");

    internal static IResult Answer(int statusCode, string? code, string message)
        => code is null ? Results.Json(new { message }, Json, statusCode: statusCode) : Results.Json(new { code, message }, Json, statusCode: statusCode);
}

/// <summary>
/// Signs a request in by the key of a device (<c>Authorization: Bearer mdk_…</c>): the key, then the person as they are now. Only for endpoints whose policy names
/// <see cref="MatDeviceSignIn.Scheme"/>. A refusal is a JSON with a sentence, never a redirect.
/// </summary>
[SuppressMessage("Performance", "CA1812", Justification = "Made by the authentication services.")]
internal sealed class MatDeviceHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IMatDeviceStore store, MatDeviceSignInOptions devices)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string Bearer = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Bearer + MatDeviceSignIn.KeyPrefix, StringComparison.OrdinalIgnoreCase) || header.Length > 200)
        {
            return AuthenticateResult.NoResult();
        }

        var device = await store.FindAsync(MatDeviceSignIn.Hash(header[Bearer.Length..].Trim()), Context.RequestAborted);
        if (device is null || await store.AccountAsync(device.UserId, Context.RequestAborted) is not { } account)
        {
            return AuthenticateResult.Fail("The device is not connected.");
        }

        var now = TimeProvider.GetUtcNow();
        if (device.LastUsed is not { } used || now - used > TimeSpan.FromMinutes(1))
        {
            await store.TouchAsync(device.Id, now, Context.Connection.RemoteIpAddress?.ToString(), Context.RequestAborted);
        }

        Context.Items[typeof(MatDevice)] = device;
        return AuthenticateResult.Success(new AuthenticationTicket(account.Principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return MatDeviceSignInExtensions.Answer(StatusCodes.Status401Unauthorized, null,
            devices.IsGerman(Context) ? "Dieses Gerät ist nicht mehr verbunden. Bitte neu anmelden." : "This device is no longer connected. Please sign in again.").ExecuteAsync(Context);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        => MatDeviceSignInExtensions.Answer(StatusCodes.Status403Forbidden, null, devices.IsGerman(Context) ? "Dafür fehlt dir das Recht." : "You do not have the right to do this.").ExecuteAsync(Context);
}

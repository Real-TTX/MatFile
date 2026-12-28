// MatPlatform 2.9.0 – a copy from MatDesign, do not edit here
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatPlatform;

/// <summary>How a Mat app connects to MatCloud (docs/CLOUD.md section 4); set with <see cref="MatCloudConnectionExtensions.AddMatCloudConnection"/>.</summary>
public sealed class MatCloudOptions
{
    /// <summary>The address MatCloud's main instance answers at; the Connections area suggests it.</summary>
    public const string DefaultServer = "https://matcloud.info";

    /// <summary>The app id of the app in MatCloud's <c>CloudApps</c> (<c>matbill</c>, <c>matpaper</c>): one line there, no code per app.</summary>
    public string App { get; set; } = string.Empty;

    /// <summary>The name of the app in the user agent (<c>MatBill</c>).</summary>
    public string AppName { get; set; } = string.Empty;

    /// <summary>The version of the app (shown with the device in MatCloud).</summary>
    public string AppVersion { get; set; } = "0.0.0";

    /// <summary>
    /// The data folder of the app (<c>/data</c>): the connection is kept there (<c>matplatform/matcloud.json</c>, the token protected with ASP.NET Core Data Protection).
    /// Null: the app cannot connect.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>The name of this instance as a device in MatCloud (the account's devices list); null: the host of <see cref="PublicUrl"/>, else the machine name.</summary>
    public string? DeviceName { get; set; }

    /// <summary>The public address of the app, for the default device name.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The time a normal request may take.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The time an upload or download of a backup may take.</summary>
    public TimeSpan BackupTimeout { get; set; } = TimeSpan.FromHours(2);

    /// <summary>The device name this instance uses.</summary>
    public string ResolveDeviceName()
    {
        if (!string.IsNullOrWhiteSpace(DeviceName))
        {
            return DeviceName.Trim();
        }

        var host = Uri.TryCreate(PublicUrl, UriKind.Absolute, out var uri) ? uri.Host : null;
        return $"{AppName} ({(string.IsNullOrWhiteSpace(host) ? Environment.MachineName : host)})";
    }
}

/// <summary>Where the connection stands.</summary>
public enum MatCloudState
{
    /// <summary>Not connected (or never was).</summary>
    NotConnected,

    /// <summary>A code is shown: the administrator confirms it in MatCloud.</summary>
    Pending,

    /// <summary>Connected: mail and backups go to the account.</summary>
    Connected,

    /// <summary>The token is no longer valid (the device was removed in MatCloud, or the app was switched off there): connect again.</summary>
    Lost,
}

/// <summary>The state for the Connections area: the server, the account, a running sign-in, what went wrong.</summary>
public sealed record MatCloudStatus(
    MatCloudState State,
    string? Server = null,
    string? UserName = null,
    string? DisplayName = null,
    string? DeviceName = null,
    DateTimeOffset? Since = null,
    string? Code = null,
    string? VerificationUrl = null,
    DateTimeOffset? ExpiresAt = null,
    string? Message = null)
{
    public bool IsConnected => State == MatCloudState.Connected;
}

/// <summary>The start of the sign-in in the browser: the code to show and the page of MatCloud that confirms it.</summary>
public sealed record MatCloudLinkStart(string Code, string VerificationUrl, DateTimeOffset ExpiresAt);

/// <summary>What MatCloud offers for mail to this account (<c>GET /api/v1/mail</c>).</summary>
public sealed record MatCloudMailStatus(bool Available, string? SenderAddress, int MaxRecipients, int MaxMessageBytes, int DailyLimit, int SentToday,
    int? MonthlyLimit = null, int SentMonth = 0, string? Note = null);

/// <summary>An attachment of a mail.</summary>
public sealed record MatCloudMailAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>A mail through MatCloud: from the cloud's sender address with <see cref="SenderName"/>, replies to <see cref="ReplyTo"/>.</summary>
public sealed record MatCloudMail
{
    public IReadOnlyList<string> To { get; init; } = [];

    public IReadOnlyList<string>? Cc { get; init; }

    public IReadOnlyList<string>? Bcc { get; init; }

    public string Subject { get; init; } = string.Empty;

    public string Text { get; init; } = string.Empty;

    public string? Html { get; init; }

    /// <summary>The name in From (the company); null: the display name of the account.</summary>
    public string? SenderName { get; init; }

    /// <summary>Where replies go (the company's address). Never the sender: SPF and DKIM of that domain would fail.</summary>
    public string? ReplyTo { get; init; }

    public IReadOnlyList<MatCloudMailAttachment>? Attachments { get; init; }
}

/// <summary>A mail MatCloud accepted.</summary>
public sealed record MatCloudMailSent(long Id, DateTimeOffset SentAt);

/// <summary>A backup in MatCloud (of this app in the account, of every device).</summary>
public sealed record MatCloudBackup(string Id, string Name, long Size, DateTimeOffset CreatedAt, string DeviceName, bool Encrypted, string Sha256, bool OwnDevice = false);

/// <summary>The backups of this app in the account, the newest first, and the space.</summary>
public sealed record MatCloudBackupList(IReadOnlyList<MatCloudBackup> Items, long UsedBytes, long? QuotaBytes, int Keep);

/// <summary>A refusal of MatCloud (or no connection): <see cref="Exception.Message"/> is German and meant for the person.</summary>
public sealed class MatCloudException(string message, HttpStatusCode? status = null, string? field = null, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The status code of MatCloud's answer; null when it could not be reached or the app is not connected.</summary>
    public HttpStatusCode? Status { get; } = status;

    /// <summary>The field MatCloud named (<c>to[1]</c>, <c>name</c>).</summary>
    public string? Field { get; } = field;
}

/// <summary>
/// The connection of a Mat app (a web app) with one account of MatCloud (docs/CLOUD.md section 4, MatCloud docs/CONTRACT.md "Sign-in", "Mail", "Backups"): the app signs in
/// like a device, with the sign-in in the browser (a code, confirmed in MatCloud), keeps the token in its data folder and then sends mail and keeps backups in that account.
/// Self-contained: it needs neither the rest of MatPlatform nor a copy of MatCloud's contract, so an app that is not on the platform yet can use it too.
/// </summary>
public sealed class MatCloudConnection : IDisposable
{
    public const string HttpClientName = "MatPlatform.MatCloud";
    public const string Folder = "matplatform";
    public const string FileName = "matcloud.json";
    public const string ProtocolHeader = "X-MatCloud-Protocol";
    public const int ProtocolVersion = 1;
    public const string Platform = "server";

    private const string Purpose = "MatPlatform.MatCloud";
    private const string DeviceRemoved = "Die Verbindung wurde in MatCloud beendet (das Gerät wurde entfernt). Bitte neu verbinden.";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly MatCloudOptions _options;
    private readonly IHttpClientFactory _http;
    private readonly IDataProtector _protector;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly string? _path;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private StoredConnection? _stored;
    private bool _loaded;
    private PendingLink? _pending;
    private string? _lastMessage;

    public MatCloudConnection(MatCloudOptions options, IHttpClientFactory http, IDataProtectionProvider protection, ILogger<MatCloudConnection>? logger = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.App);
        _options = options;
        _http = http;
        _protector = protection.CreateProtector(Purpose);
        _logger = logger ?? NullLogger<MatCloudConnection>.Instance;
        _clock = clock ?? TimeProvider.System;
        _path = string.IsNullOrWhiteSpace(options.DataDirectory) ? null : Path.Combine(options.DataDirectory, Folder, FileName);
    }

    /// <summary>True when the app named a data folder: it can connect.</summary>
    public bool Enabled => _path is not null;

    public MatCloudOptions Options => _options;

    // ---- the state -----------------------------------------------------------------------------------------------------------------

    /// <summary>Where the connection stands, for the Connections area.</summary>
    public async Task<MatCloudStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var stored = await LoadAsync(ct);
        var pending = _pending;
        if (pending is not null && pending.ExpiresAt <= _clock.GetUtcNow())
        {
            pending.Cancel();
            Interlocked.CompareExchange(ref _pending, null, pending);
            _lastMessage = "Der Code ist abgelaufen. Bitte noch einmal verbinden.";
            pending = null;
        }

        if (pending is not null)
        {
            return new MatCloudStatus(MatCloudState.Pending, pending.Server, Code: pending.Code, VerificationUrl: pending.VerificationUrl, ExpiresAt: pending.ExpiresAt,
                DeviceName: _options.ResolveDeviceName(), Message: _lastMessage);
        }

        if (stored is null)
        {
            return new MatCloudStatus(MatCloudState.NotConnected, Message: _lastMessage);
        }

        return new MatCloudStatus(stored.Token is null ? MatCloudState.Lost : MatCloudState.Connected, stored.Server, stored.UserName, stored.DisplayName,
            stored.DeviceName, stored.Since, Message: stored.Token is null ? stored.LostReason : null);
    }

    /// <summary>True when a token is kept (mail and backups can be tried).</summary>
    public async Task<bool> IsConnectedAsync(CancellationToken ct = default) => (await LoadAsync(ct))?.Token is not null;

    /// <summary>The same as <see cref="IsConnectedAsync"/> for a property of a page (the file is read once, then kept).</summary>
    public bool IsConnected => (_loaded ? _stored : LoadAsync(CancellationToken.None).GetAwaiter().GetResult())?.Token is not null;

    // ---- sign-in in the browser ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the sign-in in the browser at <paramref name="server"/> (<c>POST /api/v1/devices/link</c>): the Connections area shows the code and opens
    /// <see cref="MatCloudLinkStart.VerificationUrl"/>. A background task asks MatCloud until the administrator confirmed or refused it, or the code expired
    /// (<paramref name="pollInBackground"/>; tests call <see cref="PollAsync"/> themselves).
    /// </summary>
    public async Task<MatCloudLinkStart> ConnectAsync(string server, bool pollInBackground = true, CancellationToken ct = default)
    {
        if (!Enabled)
        {
            throw new MatCloudException("Diese App hat keinen Datenordner und kann sich nicht mit MatCloud verbinden.");
        }

        var baseUrl = NormalizeServer(server) ?? throw new MatCloudException("Bitte die Adresse der MatCloud angeben, z. B. https://matcloud.info.", field: "server");
        var request = new { deviceName = _options.ResolveDeviceName(), platform = Platform, appVersion = _options.AppVersion, app = _options.App };
        var start = await SendAsync<LinkStartBody>(baseUrl, null, HttpMethod.Post, "api/v1/devices/link", JsonContent.Create(request, options: Json), _options.RequestTimeout, ct)
            ?? throw new MatCloudException("MatCloud hat keinen Code geschickt.");
        var expires = _clock.GetUtcNow().AddSeconds(Math.Max(30, start.ExpiresInSeconds));
        var pending = new PendingLink(baseUrl, start.Code, start.VerificationUrl, start.PollToken, expires, TimeSpan.FromSeconds(Math.Clamp(start.IntervalSeconds, 1, 30)));
        Interlocked.Exchange(ref _pending, pending)?.Cancel();
        _lastMessage = null;
        if (pollInBackground)
        {
            _ = Task.Run(() => PollUntilDecidedAsync(pending), CancellationToken.None);
        }

        return new MatCloudLinkStart(pending.Code, pending.VerificationUrl, pending.ExpiresAt);
    }

    /// <summary>Asks MatCloud once whether the running sign-in was decided (and keeps the token when it was confirmed). The state afterwards.</summary>
    public async Task<MatCloudStatus> PollAsync(CancellationToken ct = default)
    {
        var pending = _pending;
        if (pending is not null)
        {
            await PollOnceAsync(pending, ct);
        }

        return await GetStatusAsync(ct);
    }

    /// <summary>Stops a running sign-in (the code is not used).</summary>
    public void CancelConnect()
    {
        Interlocked.Exchange(ref _pending, null)?.Cancel();
        _lastMessage = null;
    }

    /// <summary>
    /// Ends the connection: signs the device out in MatCloud (when it can be reached) and forgets the token. Once begun it is finished whatever <paramref name="ct"/> says:
    /// the sign-out ends the bridge, and with it the request of an administrator who came through it.
    /// </summary>
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        CancelConnect();
        var stored = await LoadAsync(ct);
        if (stored?.Token is { } token)
        {
            try
            {
                await SendAsync<object>(stored.Server, Unprotect(token), HttpMethod.Post, "api/v1/devices/logout", null, _options.RequestTimeout, CancellationToken.None, expectBody: false);
            }
            catch (MatCloudException ex)
            {
                _logger.LogInformation("MatCloud could not sign the device out ({Message}); the token is forgotten anyway.", ex.Message);
            }
        }

        await SaveAsync(null, CancellationToken.None);
    }

    /// <summary>Asks MatCloud for the account (<c>GET /api/v1/account</c>): checks the connection and updates the names. The state afterwards.</summary>
    public async Task<MatCloudStatus> CheckAsync(CancellationToken ct = default)
    {
        var account = await CallAsync<AccountBody>(HttpMethod.Get, "api/v1/account", null, ct);
        if (account is not null)
        {
            await ChangeAsync(s =>
            {
                s.UserName = account.UserName;
                s.DisplayName = account.DisplayName;
                s.DeviceName = account.DeviceName;
            }, ct);
        }

        return await GetStatusAsync(ct);
    }

    // ---- mail ------------------------------------------------------------------------------------------------------------------------

    /// <summary>Whether MatCloud sends mail for the account (<c>GET /api/v1/mail</c>). The app offers "über MatCloud" only when it is <c>available</c>.</summary>
    public async Task<MatCloudMailStatus> GetMailStatusAsync(CancellationToken ct = default)
        => await CallAsync<MatCloudMailStatus>(HttpMethod.Get, "api/v1/mail", null, ct) ?? throw new MatCloudException("MatCloud hat nicht geantwortet.");

    /// <summary>Sends <paramref name="mail"/> through MatCloud (<c>POST /api/v1/mail/send</c>); a refusal is a <see cref="MatCloudException"/> with MatCloud's German message.</summary>
    public async Task<MatCloudMailSent> SendMailAsync(MatCloudMail mail, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mail);
        return await CallAsync<MatCloudMailSent>(HttpMethod.Post, "api/v1/mail/send", JsonContent.Create(mail, options: Json), ct)
            ?? throw new MatCloudException("MatCloud hat nicht geantwortet.");
    }

    // ---- backups ---------------------------------------------------------------------------------------------------------------------

    /// <summary>The backups of this app in the account (of every device of it), the newest first.</summary>
    public async Task<MatCloudBackupList> ListBackupsAsync(CancellationToken ct = default)
        => await CallAsync<MatCloudBackupList>(HttpMethod.Get, "api/v1/backups", null, ct) ?? throw new MatCloudException("MatCloud hat nicht geantwortet.");

    /// <summary>
    /// Uploads <paramref name="content"/> as the backup <paramref name="name"/> (streamed, up to 2 GB). MatCloud keeps the last <paramref name="keep"/> (1–10) of this
    /// app and device; <paramref name="encrypted"/> says the app encrypted it (MatCloud never sees a password).
    /// </summary>
    public async Task<MatCloudBackup> UploadBackupAsync(string name, Stream content, int? keep = null, bool encrypted = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(content);
        var body = new StreamContent(new KeepOpen(content), 81920);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (content.CanSeek)
        {
            body.Headers.ContentLength = content.Length - content.Position;
        }

        var path = $"api/v1/backups/{Uri.EscapeDataString(name)}?keep={Math.Clamp(keep ?? 10, 1, 10)}&encrypted={(encrypted ? "true" : "false")}";
        return await CallAsync<MatCloudBackup>(HttpMethod.Put, path, body, ct, _options.BackupTimeout) ?? throw new MatCloudException("MatCloud hat nicht geantwortet.");
    }

    /// <summary>Copies the backup <paramref name="id"/> into <paramref name="destination"/>.</summary>
    public async Task DownloadBackupAsync(string id, Stream destination, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(destination);
        var (server, token) = await TokenAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.BackupTimeout);
        using var request = NewRequest(server, token, HttpMethod.Get, $"api/v1/backups/{Uri.EscapeDataString(id)}", null);
        HttpResponseMessage response;
        try
        {
            response = await Client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw Unreachable(server, ex);
        }

        using (response)
        {
            await ThrowIfFailedAsync(response, timeout.Token);
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            await body.CopyToAsync(destination, timeout.Token);
        }
    }

    /// <summary>Removes the backup <paramref name="id"/>.</summary>
    public Task DeleteBackupAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return CallAsync<object>(HttpMethod.Delete, $"api/v1/backups/{Uri.EscapeDataString(id)}", null, ct, expectBody: false);
    }

    public void Dispose()
    {
        CancelConnect();
        _lock.Dispose();
    }

    // ---- for MatCloudBridge (the token does not leave the package) ----------------------------------------------------------------------

    /// <summary>Raised after the token changed: connected (again), disconnected or lost. The handler must not block.</summary>
    internal event Action? Changed;

    internal string UserAgent => $"{(string.IsNullOrWhiteSpace(_options.AppName) ? _options.App : _options.AppName)}/{_options.AppVersion} ({Platform})";

    /// <summary>The kept connection with its token in the clear; null when the app is not connected, without a token when the connection is lost.</summary>
    internal async Task<MatCloudAccess?> GetAccessAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } stored)
        {
            return null;
        }

        var token = stored.Token is null ? null : Unprotect(stored.Token);
        if (token is { Length: 0 })
        {
            await LoseAsync(null, "Der Schlüssel der Verbindung lässt sich nicht mehr lesen. Bitte neu verbinden.", ct);
            token = null;
        }

        return new MatCloudAccess(stored.Server, token, stored.DeviceId, stored.UserName, stored.LostReason);
    }

    /// <summary>MatCloud answered <c>401</c> to <paramref name="token"/>: the connection is lost, unless a newer sign-in has replaced the token meanwhile.</summary>
    internal Task RefuseTokenAsync(string token, CancellationToken ct) => LoseAsync(token, DeviceRemoved, ct);

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------

    /// <summary><c>matcloud.info</c> → <c>https://matcloud.info/</c>; null for anything that is not an address.</summary>
    public static string? NormalizeServer(string? server)
    {
        var text = server?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{uri.Authority}{path}/";
    }

    private async Task PollUntilDecidedAsync(PendingLink pending)
    {
        try
        {
            while (!pending.Token.IsCancellationRequested && _pending == pending && pending.ExpiresAt > _clock.GetUtcNow())
            {
                await Task.Delay(pending.Interval, pending.Token);
                if (await PollOnceAsync(pending, pending.Token))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The sign-in at MatCloud stopped.");
            if (Interlocked.CompareExchange(ref _pending, null, pending) == pending)
            {
                _lastMessage = ex is MatCloudException ? ex.Message : "Die Anmeldung bei MatCloud ist fehlgeschlagen.";
            }
        }
    }

    /// <summary>One poll; true when the sign-in is decided (and no longer pending).</summary>
    private async Task<bool> PollOnceAsync(PendingLink pending, CancellationToken ct)
    {
        LinkPollBody? answer;
        try
        {
            answer = await SendAsync<LinkPollBody>(pending.Server, null, HttpMethod.Post, "api/v1/devices/link/poll",
                JsonContent.Create(new { pollToken = pending.PollToken }, options: Json), _options.RequestTimeout, ct);
        }
        catch (MatCloudException ex) when (ex.Status is null)
        {
            // Not reachable for a moment: the next poll tries again.
            _logger.LogInformation("MatCloud could not be asked about the sign-in: {Message}", ex.Message);
            return false;
        }

        switch (answer?.State)
        {
            case "Approved" when answer.Login is { } login:
                if (_pending != pending)
                {
                    return true;
                }

                // The new token is kept BEFORE the sign-in stops being pending: until then every caller waits for it instead of using the old token, which MatCloud
                // has just replaced (same device name, platform and app), and whose 401 must not throw away the new one.
                await SaveAsync(new StoredConnection
                {
                    Server = pending.Server,
                    Token = _protector.Protect(login.Token),
                    DeviceId = login.DeviceId,
                    UserName = login.Account?.UserName,
                    DisplayName = login.Account?.DisplayName,
                    DeviceName = login.Account?.DeviceName ?? _options.ResolveDeviceName(),
                    Since = _clock.GetUtcNow(),
                }, ct);
                Interlocked.CompareExchange(ref _pending, null, pending);
                _lastMessage = null;
                pending.Cancel();
                return true;
            case "Denied":
                Finish(pending, "Die Anmeldung wurde in MatCloud abgelehnt.");
                return true;
            case "Expired":
                Finish(pending, "Der Code ist abgelaufen. Bitte noch einmal verbinden.");
                return true;
            default:
                return false;
        }
    }

    private void Finish(PendingLink pending, string message)
    {
        if (Interlocked.CompareExchange(ref _pending, null, pending) == pending)
        {
            _lastMessage = message;
        }

        pending.Cancel();
    }

    internal async Task<T?> CallAsync<T>(HttpMethod method, string path, HttpContent? body, CancellationToken ct, TimeSpan? timeout = null, bool expectBody = true)
    {
        var (server, token) = await TokenAsync(ct);
        return await SendAsync<T>(server, token, method, path, body, timeout ?? _options.RequestTimeout, ct, expectBody);
    }

    private async Task<(string Server, string Token)> TokenAsync(CancellationToken ct)
    {
        var stored = await LoadAsync(ct);
        if (stored?.Token is null)
        {
            throw new MatCloudException(stored is null ? "Diese App ist nicht mit MatCloud verbunden." : stored.LostReason ?? "Die Verbindung mit MatCloud wurde getrennt. Bitte neu verbinden.");
        }

        var token = Unprotect(stored.Token);
        if (string.IsNullOrEmpty(token))
        {
            await LoseAsync(null, "Der Schlüssel der Verbindung lässt sich nicht mehr lesen. Bitte neu verbinden.", ct);
            throw new MatCloudException("Der Schlüssel der Verbindung lässt sich nicht mehr lesen. Bitte neu verbinden.");
        }

        return (stored.Server, token);
    }

    private async Task<T?> SendAsync<T>(string server, string? token, HttpMethod method, string path, HttpContent? body, TimeSpan timeout, CancellationToken ct, bool expectBody = true)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var request = NewRequest(server, token, method, path, body);
        HttpResponseMessage response;
        try
        {
            response = await Client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw Unreachable(server, ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized && token is not null)
            {
                await LoseAsync(token, DeviceRemoved, ct);
            }

            try
            {
                await ThrowIfFailedAsync(response, limit.Token);
                if (!expectBody || response.StatusCode == HttpStatusCode.NoContent)
                {
                    return default;
                }

                return await response.Content.ReadFromJsonAsync<T>(Json, limit.Token);
            }
            catch (JsonException ex)
            {
                throw new MatCloudException("Die Antwort von MatCloud ist nicht lesbar. Stimmt die Adresse?", response.StatusCode, inner: ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // The connection broke (or the time was up) between the headers and the end of the answer.
                throw Unreachable(server, ex);
            }
        }
    }

    private HttpRequestMessage NewRequest(string server, string? token, HttpMethod method, string path, HttpContent? body)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(server), path)) { Content = body };
        request.Headers.TryAddWithoutValidation(ProtocolHeader, ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        ErrorBody? error = null;
        try
        {
            if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                error = await response.Content.ReadFromJsonAsync<ErrorBody>(Json, ct);
            }
        }
        catch (JsonException)
        {
        }

        var message = !string.IsNullOrWhiteSpace(error?.Message) ? error.Message : response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Die Verbindung mit MatCloud ist nicht mehr gültig. Bitte neu verbinden.",
            HttpStatusCode.Forbidden => "MatCloud erlaubt das dieser App nicht (die App ist dort ausgeschaltet).",
            HttpStatusCode.NotFound => "Das gibt es in MatCloud nicht (mehr). Ist die MatCloud aktuell?",
            HttpStatusCode.RequestEntityTooLarge => "Das ist zu groß für MatCloud.",
            HttpStatusCode.TooManyRequests => "MatCloud hat ein Limit erreicht. Bitte später noch einmal.",
            HttpStatusCode.InsufficientStorage => "Der Speicher für Sicherungen in MatCloud ist voll.",
            _ => $"MatCloud hat mit {(int)response.StatusCode} geantwortet.",
        };
        throw new MatCloudException(message, response.StatusCode, error?.Field);
    }

    private static MatCloudException Unreachable(string server, Exception ex)
        => new($"MatCloud ({new Uri(server).Authority}) ist nicht erreichbar.", null, null, ex);

    private HttpClient Client()
    {
        var client = _http.CreateClient(HttpClientName);
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    private string Unprotect(string value)
    {
        try
        {
            return _protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return string.Empty;
        }
    }

    /// <summary>Forgets the token after MatCloud refused <paramref name="refused"/> – only while it is still the kept one (a newer sign-in may have replaced it meanwhile).</summary>
    private async Task LoseAsync(string? refused, string reason, CancellationToken ct)
    {
        var lost = false;
        await ChangeAsync(s =>
        {
            if (refused is not null && (s.Token is null || Unprotect(s.Token) != refused))
            {
                return;
            }

            s.Token = null;
            s.LostReason = reason;
            lost = true;
        }, ct);
        if (lost)
        {
            Changed?.Invoke();
        }
    }

    private async Task<StoredConnection?> LoadAsync(CancellationToken ct)
    {
        if (_path is null)
        {
            return null;
        }

        if (_loaded)
        {
            return _stored;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (!_loaded)
            {
                _stored = await ReadFileAsync(ct);
                _loaded = true;
            }

            return _stored;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Changes the kept connection under the lock (read, change and write in one step, so a sign-in saved meanwhile is never written over).</summary>
    private async Task ChangeAsync(Action<StoredConnection> change, CancellationToken ct)
    {
        if (_path is null)
        {
            return;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (!_loaded)
            {
                _stored = await ReadFileAsync(ct);
                _loaded = true;
            }

            if (_stored is null)
            {
                return;
            }

            change(_stored);
            await WriteFileAsync(_stored, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SaveAsync(StoredConnection? connection, CancellationToken ct)
    {
        if (_path is null)
        {
            return;
        }

        await _lock.WaitAsync(ct);
        try
        {
            await WriteFileAsync(connection, ct);
            _stored = connection;
            _loaded = true;
        }
        finally
        {
            _lock.Release();
        }

        Changed?.Invoke();
    }

    private async Task<StoredConnection?> ReadFileAsync(CancellationToken ct)
        => File.Exists(_path) ? JsonSerializer.Deserialize<StoredConnection>(await File.ReadAllTextAsync(_path!, ct), FileJson) : null;

    private async Task WriteFileAsync(StoredConnection? connection, CancellationToken ct)
    {
        if (connection is null)
        {
            File.Delete(_path!);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(connection, FileJson), ct);
        File.Move(temp, _path!, overwrite: true);
    }

    private sealed class StoredConnection
    {
        public string Server { get; set; } = string.Empty;

        /// <summary>The device token, protected with Data Protection; null after MatCloud refused it (<see cref="LostReason"/>).</summary>
        public string? Token { get; set; }

        public long DeviceId { get; set; }

        public string? UserName { get; set; }

        public string? DisplayName { get; set; }

        public string? DeviceName { get; set; }

        public DateTimeOffset Since { get; set; }

        public string? LostReason { get; set; }
    }

    private sealed class PendingLink(string server, string code, string verificationUrl, string pollToken, DateTimeOffset expiresAt, TimeSpan interval)
    {
        private readonly CancellationTokenSource _cts = new();

        public string Server { get; } = server;

        public string Code { get; } = code;

        public string VerificationUrl { get; } = verificationUrl;

        public string PollToken { get; } = pollToken;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public TimeSpan Interval { get; } = interval;

        public CancellationToken Token => _cts.Token;

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed record LinkStartBody(string Code, string VerificationUrl, string PollToken, int ExpiresInSeconds, int IntervalSeconds);

    private sealed record LinkPollBody(string State, LoginBody? Login);

    private sealed record LoginBody(string Token, long DeviceId, AccountBody? Account);

    private sealed record AccountBody(string UserName, string DisplayName, string DeviceName, string App, string? ServerVersion);

    private sealed record ErrorBody(string? Message, string? Field);

    /// <summary>The stream of a backup belongs to the caller: the request must not dispose it.</summary>
    private sealed class KeepOpen(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>What <c>MatCloudBridge</c> needs of the connection. No record: its text would show the token.</summary>
internal sealed class MatCloudAccess(string server, string? token, long deviceId, string? userName, string? lostReason)
{
    public string Server { get; } = server;

    /// <summary>The device token; null when the connection is lost.</summary>
    public string? Token { get; } = token;

    public long DeviceId { get; } = deviceId;

    public string? UserName { get; } = userName;

    public string? LostReason { get; } = lostReason;
}

/// <summary>Registers <see cref="MatCloudConnection"/>.</summary>
public static class MatCloudConnectionExtensions
{
    /// <summary>
    /// Adds <see cref="MatCloudConnection"/> as a singleton (with its <see cref="HttpClient"/> and Data Protection). <paramref name="configure"/> sets at least
    /// <see cref="MatCloudOptions.App"/> and <see cref="MatCloudOptions.DataDirectory"/>.
    /// </summary>
    public static IServiceCollection AddMatCloudConnection(this IServiceCollection services, Action<MatCloudOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new MatCloudOptions();
        configure(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.App);
        services.AddSingleton(options);
        services.AddDataProtection();
        services.AddHttpClient(MatCloudConnection.HttpClientName);
        services.AddSingleton<MatCloudConnection>();
        return services;
    }
}

// MatPlatform 2.9.0 – a copy from MatDesign, do not edit here
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatPlatform;

/// <summary>How the app becomes reachable through MatCloud (docs/BRIDGE.md); set with <see cref="MatCloudBridgeExtensions.AddMatCloudBridge"/>.</summary>
public sealed class MatCloudBridgeOptions
{
    /// <summary>
    /// The http address of the app's own web server the visitors are handed to (<c>http://127.0.0.1:4810</c>). Null: the first http address the server listens on
    /// (<c>[::]</c>, <c>0.0.0.0</c>, <c>+</c> and <c>*</c> become loopback).
    /// </summary>
    public string? LocalUrl { get; set; }

    /// <summary>
    /// A sentence why the app must not be reachable <b>yet</b> (no account: the first visitor would become the administrator), null when it may be. Asked with a scope of its own
    /// before every connect and every 30 seconds; the tunnel is open only while it answers null. An exception counts as "not yet".
    /// </summary>
    public Func<IServiceProvider, CancellationToken, Task<string?>>? Problem { get; set; }

    /// <summary>Opens a WebSocket to MatCloud (address, headers); tests put their own here.</summary>
    internal Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<WebSocket>> Connect { get; set; } = MatCloudBridgeTunnel.ConnectAsync;

    internal MatCloudBridgeTimes Times { get; set; } = new();
}

/// <summary>The times of the tunnel (docs/BRIDGE.md "The tunnel").</summary>
internal sealed class MatCloudBridgeTimes
{
    /// <summary>The pauses between two attempts; the last one for good.</summary>
    public IReadOnlyList<TimeSpan> Backoff { get; set; } = [.. new[] { 1, 2, 5, 10, 30, 60 }.Select(s => TimeSpan.FromSeconds(s))];

    /// <summary>What a pause grows by at random, so that a restart of MatCloud does not bring everybody at the same second.</summary>
    public double Jitter { get; set; } = 0.2;

    /// <summary>The pause after a refusal (<c>401</c>, <c>403</c>).</summary>
    public TimeSpan Refused { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often <see cref="MatCloudBridgeOptions.Problem"/> is asked.</summary>
    public TimeSpan Check { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest silence of the control connection (MatCloud pings every 30 s).</summary>
    public TimeSpan Silence { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>A connection that lived this long starts the back-off anew; a shorter one counts as another failure.</summary>
    public TimeSpan Stable { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan Connect { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan LocalConnect { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The time a question for the page may take.</summary>
    public TimeSpan Ask { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long the app may still be idle after MatCloud ended its direction of a stream.</summary>
    public TimeSpan Linger { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long MatCloud may take after the app ended: the last bytes of a download still lie there while the visitor pauses, and ending the stream would throw them away.
    /// Longer than MatCloud's own idle limit (10 minutes), so MatCloud decides.
    /// </summary>
    public TimeSpan Drain { get; set; } = TimeSpan.FromMinutes(11);

    public TimeSpan BackoffFor(int failures) => Backoff[Math.Clamp(failures, 0, Backoff.Count - 1)] * (1 + (Random.Shared.NextDouble() * Jitter));
}

/// <summary>What went wrong, for an app that shows its own words (the sentences of the bridge are German, like the rest of <see cref="MatCloudConnection"/>).</summary>
public static class MatCloudBridgeCodes
{
    /// <summary>The app is not connected to MatCloud.</summary>
    public const string NotConnected = "not-connected";

    /// <summary>MatCloud refused the token (the device was removed there): connect again.</summary>
    public const string Lost = "lost";

    /// <summary>MatCloud cannot be reached.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>MatCloud stopped answering on the open connection.</summary>
    public const string Silent = "silent";

    /// <summary>MatCloud closed the connection.</summary>
    public const string Closed = "closed";

    /// <summary>The account or the app may not have a bridge, or the account has as many as it may.</summary>
    public const string NotAllowed = "not-allowed";

    /// <summary>This MatCloud does not know bridges yet.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>The bridge was removed in MatCloud; it is switched off here too.</summary>
    public const string Removed = "removed";

    /// <summary>The app was connected to another account of MatCloud meanwhile; the bridge is switched off until it is opened there.</summary>
    public const string OtherAccount = "other-account";

    public const string NameInvalid = "name-invalid";

    public const string NameTaken = "name-taken";

    /// <summary>The app's own <see cref="MatCloudBridgeOptions.Problem"/>.</summary>
    public const string App = "app";

    /// <summary><see cref="MatCloudBridgeOptions.Problem"/> itself failed.</summary>
    public const string CheckFailed = "check-failed";

    /// <summary>The app listens on https only.</summary>
    public const string HttpsOnly = "https-only";

    /// <summary>The app has no http address (a socket file, a test server).</summary>
    public const string NoAddress = "no-address";

    /// <summary>Anything else.</summary>
    public const string Failed = "failed";
}

/// <summary>The state of the bridge for a page.</summary>
public sealed record MatCloudBridgeState
{
    /// <summary>The switch is on: the tunnel is kept while nothing speaks against it.</summary>
    public bool Wanted { get; init; }

    /// <summary>The name of the bridge, or the last one while it is off (to fill the field).</summary>
    public string? Name { get; init; }

    /// <summary>The public address while the bridge is wanted (<c>https://name.example.com</c>, no slash at the end).</summary>
    public string? Address { get; init; }

    public bool Connected { get; init; }

    public DateTimeOffset? ConnectedSince { get; init; }

    /// <summary>Why the app may not be reachable yet: the app's own sentence, or an address the bridge cannot use. <see cref="ProblemCode"/> tells them apart.</summary>
    public string? Problem { get; init; }

    public string? ProblemCode { get; init; }

    /// <summary>Why the tunnel is down (German) and its code of <see cref="MatCloudBridgeCodes"/>; null once it is up.</summary>
    public string? LastError { get; init; }

    public string? LastErrorCode { get; init; }

    public DateTimeOffset? LastErrorAt { get; init; }

    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>Whether MatCloud offers this account a bridge; null when it was not asked yet or did not answer.</summary>
    public bool? Available { get; init; }

    /// <summary>Why <see cref="Available"/> is not true (German, MatCloud's own words where it has some) and its code.</summary>
    public string? Reason { get; init; }

    public string? ReasonCode { get; init; }

    /// <summary>The bridge domain: the address becomes <c>https://&lt;name&gt;.&lt;domain&gt;</c>.</summary>
    public string? Domain { get; init; }

    /// <summary>The connections that go through the tunnel right now.</summary>
    public int Streams { get; init; }
}

/// <summary>
/// Makes the app reachable at an address of MatCloud although it stands behind a router (docs/BRIDGE.md): while the bridge is wanted, it keeps a control WebSocket to MatCloud and,
/// for every connection of a visitor, opens a stream WebSocket and a connection to the app's own web server and copies the bytes between them. Only the app opens connections.
/// The visitors arrive from loopback with one <c>X-Forwarded-For</c>/<c>-Proto</c>/<c>-Host</c>; the app's own sign-in guards it.
/// </summary>
public sealed class MatCloudBridge : BackgroundService
{
    public const string FileName = "bridge.json";

    /// <summary>More than MatCloud opens per bridge (128).</summary>
    private const int MaxStreams = 256;

    private const string Route = "api/v1/bridge";

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly MatCloudBridgeOptions _options;
    private readonly MatCloudConnection _connection;
    private readonly IServiceProvider _services;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger _logger;
    private readonly string? _path;

    /// <summary>One change of the bridge at MatCloud at a time (open, close, taking the name again).</summary>
    private readonly SemaphoreSlim _changing = new(1, 1);
    private readonly Lock _gate = new();

    // Under _gate.
    private Kept? _kept;

    /// <summary>Counts what a PUT brought: an answer that was asked for before it is older and changes nothing.</summary>
    private int _takes;
    private CancellationTokenSource _wake = new();
    private DateTimeOffset? _connectedSince;
    private Fault? _problem;
    private Fault? _error;
    private DateTimeOffset? _errorAt;
    private DateTimeOffset? _nextAttemptAt;
    private Answer? _answer;
    private int _streams;

    public MatCloudBridge(MatCloudBridgeOptions options, MatCloudConnection connection, IServiceProvider services, IHostApplicationLifetime lifetime, ILogger<MatCloudBridge>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(lifetime);
        _options = options;
        _connection = connection;
        _services = services;
        _lifetime = lifetime;
        _logger = logger ?? NullLogger<MatCloudBridge>.Instance;
        _path = string.IsNullOrWhiteSpace(connection.Options.DataDirectory) ? null : Path.Combine(connection.Options.DataDirectory, MatCloudConnection.Folder, FileName);
        _connection.Changed += OnConnectionChanged;
    }

    // ---- for the app -----------------------------------------------------------------------------------------------------------------

    /// <summary>The public address of the app while the bridge is wanted (connected or not), without a slash at the end; else null. Cheap: the file is read once.</summary>
    public string? Address
    {
        get
        {
            lock (_gate)
            {
                return Read() is { Wanted: true } kept ? kept.Address : null;
            }
        }
    }

    /// <summary>The state without asking MatCloud (for a page that looks again every few seconds); <see cref="MatCloudBridgeState.Available"/> is the last answer.</summary>
    public MatCloudBridgeState Current
    {
        get
        {
            lock (_gate)
            {
                var kept = Read();
                var since = kept.Wanted ? _connectedSince : null;
                return new MatCloudBridgeState
                {
                    Wanted = kept.Wanted,
                    Name = kept.Name ?? _answer?.Name,
                    Address = kept.Wanted ? kept.Address : null,
                    Connected = since is not null,
                    ConnectedSince = since,
                    Problem = _problem?.Message,
                    ProblemCode = _problem?.Code,
                    LastError = _error?.Message,
                    LastErrorCode = _error?.Code,
                    LastErrorAt = _error is null ? null : _errorAt,
                    NextAttemptAt = kept.Wanted ? _nextAttemptAt : null,
                    Available = _answer?.Available,
                    Reason = _answer?.Reason?.Message,
                    ReasonCode = _answer?.Reason?.Code,
                    Domain = _answer?.Domain,
                    Streams = _streams,
                };
            }
        }
    }

    /// <summary>The state for a page: asks MatCloud whether the account may have a bridge, and the app whether it may be reachable. Never throws because of MatCloud.</summary>
    public async Task<MatCloudBridgeState> GetStateAsync(CancellationToken ct = default)
    {
        await AskAsync(ct);
        var problem = await FindProblemAsync(ct);
        lock (_gate)
        {
            _problem = problem;
        }

        return Current;
    }

    /// <summary>
    /// Takes <paramref name="name"/> for this app (or renames its bridge) and opens the tunnel. A refusal is a <see cref="MatCloudException"/> with MatCloud's German sentence;
    /// <see cref="CodeOf"/> gives its code. While the app's <see cref="MatCloudBridgeOptions.Problem"/> speaks against it, the tunnel stays closed and the state says why.
    /// <paramref name="ct"/> counts only until MatCloud is asked: a rename ends the old tunnel, and with it the very request of an administrator who came through it.
    /// </summary>
    public async Task<MatCloudBridgeState> OpenAsync(string name, CancellationToken ct = default)
    {
        var wanted = name?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(wanted))
        {
            throw new MatCloudException("Bitte einen Namen angeben.", HttpStatusCode.BadRequest, "name");
        }

        await _changing.WaitAsync(ct);
        try
        {
            var access = await _connection.GetAccessAsync(ct);
            var before = Current;
            ct.ThrowIfCancellationRequested();
            await TakeAsync(wanted, access, CancellationToken.None);
            if (!before.Connected || before.Name != Current.Name)
            {
                Wake();
            }
        }
        finally
        {
            _changing.Release();
        }

        return Current;
    }

    /// <summary>
    /// Ends the bridge: the tunnel and every connection through it close at once, and MatCloud is told (when it can be reached). The name stays with the account.
    /// Once begun it is finished whatever <paramref name="ct"/> says: the request of an administrator who came through the tunnel ends with it.
    /// </summary>
    public async Task<MatCloudBridgeState> CloseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        TurnOff(null);
        await _changing.WaitAsync(CancellationToken.None);
        try
        {
            // Once more: an OpenAsync that was under way has just finished.
            TurnOff(null);
            await _connection.CallAsync<object>(HttpMethod.Delete, Route, null, CancellationToken.None, expectBody: false);
        }
        catch (MatCloudException ex)
        {
            _logger.LogInformation("MatCloud could not be told that the bridge ended ({Message}); it is closed here anyway.", ex.Message);
        }
        finally
        {
            _changing.Release();
        }

        return Current;
    }

    /// <summary>The code of <see cref="MatCloudBridgeCodes"/> for a refusal of <see cref="OpenAsync"/>.</summary>
    public static string CodeOf(MatCloudException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Status switch
        {
            null => exception.InnerException is null ? MatCloudBridgeCodes.NotConnected : MatCloudBridgeCodes.Unreachable,
            HttpStatusCode.Unauthorized => MatCloudBridgeCodes.Lost,
            HttpStatusCode.Forbidden => MatCloudBridgeCodes.NotAllowed,
            HttpStatusCode.NotFound => MatCloudBridgeCodes.Unsupported,
            HttpStatusCode.BadRequest => MatCloudBridgeCodes.NameInvalid,
            HttpStatusCode.Conflict => MatCloudBridgeCodes.NameTaken,
            _ => MatCloudBridgeCodes.Failed,
        };
    }

    public override void Dispose()
    {
        _connection.Changed -= OnConnectionChanged;
        base.Dispose();
    }

    // ---- the loop --------------------------------------------------------------------------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // ApplicationStopping comes before the web server drains its connections: ours must be gone by then, or they would hold the shutdown up.
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _lifetime.ApplicationStopping);
        var stop = stopping.Token;
        if (!await StartedAsync(stop))
        {
            return;
        }

        Run? run = null;
        var failures = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                CancellationToken wake;
                lock (_gate)
                {
                    wake = _wake.Token;
                    _nextAttemptAt = null;
                }

                using var turn = CancellationTokenSource.CreateLinkedTokenSource(stop, wake);
                TimeSpan pause;
                try
                {
                    var next = await PrepareAsync(turn.Token);
                    if (next.Target is { } target)
                    {
                        run ??= new Run(stop, WatchProblemAsync);
                        next = await ConnectAsync(target, run, turn.Token);
                    }

                    if (next.Lived >= _options.Times.Stable)
                    {
                        failures = 0;
                    }

                    pause = next.Pause ?? _options.Times.BackoffFor(failures++);
                    if (next.EndsRun)
                    {
                        run?.End();
                        run = null;
                    }
                }
                catch (OperationCanceledException) when (turn.IsCancellationRequested)
                {
                    pause = TimeSpan.Zero;
                }
                catch (Exception ex)
                {
                    // Nothing here may end the app: an unhandled exception of a hosted service stops the host.
                    _logger.LogWarning(ex, "The bridge to MatCloud failed.");
                    Fail(MatCloudBridgeCodes.Failed, "Die Brücke ist fehlgeschlagen.");
                    run?.End();
                    run = null;
                    pause = _options.Times.BackoffFor(failures++);
                }

                if (pause > TimeSpan.Zero && !turn.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        _nextAttemptAt = DateTimeOffset.UtcNow + pause;
                    }
                }

                if (pause != TimeSpan.Zero)
                {
                    await Task.Delay(pause, turn.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                if (wake.IsCancellationRequested)
                {
                    // Something changed (switched off, another name, another token, a problem): what ran on the old state ends now.
                    failures = 0;
                    run?.End();
                    run = null;
                }
            }
        }
        finally
        {
            run?.End();
            lock (_gate)
            {
                _connectedSince = null;
            }
        }
    }

    /// <summary>Everything before the connection: is it wanted, is the app connected to MatCloud, may it be reachable, does the name still belong to this device.</summary>
    private async Task<Step> PrepareAsync(CancellationToken ct)
    {
        Kept kept;
        lock (_gate)
        {
            kept = Read();
            if (!kept.Wanted)
            {
                _problem = null;
            }
        }

        if (!kept.Wanted)
        {
            return Step.UntilWoken;
        }

        var access = await _connection.GetAccessAsync(ct);
        if (access is null)
        {
            _logger.LogInformation("The app is no longer connected to MatCloud: the bridge is off.");
            TurnOff(null);
            return Step.UntilWoken;
        }

        if (access.Token is null)
        {
            Fail(MatCloudBridgeCodes.Lost, access.LostReason ?? "Die Verbindung mit MatCloud ist nicht mehr gültig. Bitte neu verbinden.");
            return Step.UntilWoken;
        }

        var problem = await FindProblemAsync(ct);
        lock (_gate)
        {
            _problem = problem;
            if (problem is not null)
            {
                _error = null;
            }
        }

        if (problem is not null || LocalAddress(out _) is not { } local)
        {
            return Step.After(_options.Times.Check);
        }

        if (kept.Server != access.Server || (kept.DeviceId != access.DeviceId && kept.UserName != access.UserName))
        {
            // Another account or another MatCloud: the app does not appear at an address there without being asked.
            _logger.LogInformation("The app is connected to another account of MatCloud: the bridge is off.");
            TurnOff(new Fault(MatCloudBridgeCodes.OtherAccount, "Die App ist mit einem anderen Konto verbunden. Bitte die Brücke neu einschalten."));
            return Step.UntilWoken;
        }

        if (kept.DeviceId != access.DeviceId && await TakeAgainAsync(access, ct) is { } refused)
        {
            return refused;
        }

        return new Step(null, Target: new Target(access.Server, access.Token, local));
    }

    /// <summary>The app was connected again and is a new device for MatCloud: the name is taken for it. Null when that worked.</summary>
    private async Task<Step?> TakeAgainAsync(MatCloudAccess access, CancellationToken ct)
    {
        await _changing.WaitAsync(ct);
        try
        {
            Kept kept;
            lock (_gate)
            {
                kept = Read();
            }

            if (kept is not { Wanted: true, Name: { } name })
            {
                return Step.After(TimeSpan.Zero);
            }

            await TakeAsync(name, access, ct);
            return null;
        }
        catch (MatCloudException ex)
        {
            Fail(CodeOf(ex), ex.Message);
            return ex.Status is null or >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests ? Step.Retry : Step.After(_options.Times.Refused);
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary><c>PUT /api/v1/bridge</c>, and what it answered is kept.</summary>
    private async Task TakeAsync(string name, MatCloudAccess? access, CancellationToken ct)
    {
        var status = await _connection.CallAsync<StatusBody>(HttpMethod.Put, Route, JsonContent.Create(new { name }, options: MatCloudConnection.Json), ct);
        if (access is null || status?.Name is null || PublicAddress(status.Address) is not { } address)
        {
            throw new MatCloudException("MatCloud hat keine Adresse geschickt.", HttpStatusCode.OK);
        }

        lock (_gate)
        {
            _takes++;
            _answer = new Answer(status.Available, status.Domain, status.Name, null);
            Write(new Kept { Wanted = true, Name = status.Name, Address = address, Server = access.Server, UserName = access.UserName, DeviceId = access.DeviceId });
            _error = null;
        }
    }

    /// <summary>One control connection, from the handshake to its end.</summary>
    private async Task<Step> ConnectAsync(Target target, Run run, CancellationToken turn)
    {
        WebSocket socket;
        try
        {
            socket = await OpenSocketAsync(target, null, turn);
        }
        catch (MatCloudBridgeConnectException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            await _connection.RefuseTokenAsync(target.Token, turn);
            Fail(MatCloudBridgeCodes.Lost, "Die Verbindung mit MatCloud ist nicht mehr gültig. Bitte neu verbinden.");
            return Step.After(_options.Times.Refused);
        }
        catch (MatCloudBridgeConnectException ex) when (ex.Status == HttpStatusCode.Forbidden)
        {
            // A WebSocket shows no body: the reason comes from the status.
            await AskAsync(turn);
            string? reason;
            lock (_gate)
            {
                reason = _answer is { Available: false } ? _answer.Reason?.Message : null;
            }

            Fail(MatCloudBridgeCodes.NotAllowed, reason ?? "MatCloud erlaubt diesem Konto keine Brücke.");
            return Step.After(_options.Times.Refused);
        }
        catch (MatCloudBridgeConnectException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            // Removed in MatCloud by its owner or an administrator: taking the name again would undo that.
            _logger.LogInformation("The bridge was removed in MatCloud: it is off.");
            TurnOff(new Fault(MatCloudBridgeCodes.Removed, "Die Brücke wurde in MatCloud entfernt. Bitte neu einschalten."));
            return Step.UntilWoken;
        }
        catch (MatCloudBridgeConnectException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            Fail(MatCloudBridgeCodes.Unsupported, "Diese MatCloud kennt noch keine Brücken.");
            return Step.After(_options.Times.Refused);
        }
        catch (Exception ex) when (ex is MatCloudBridgeConnectException or TimeoutException)
        {
            _logger.LogDebug(ex, "The bridge could not reach MatCloud.");
            Fail(MatCloudBridgeCodes.Unreachable, Unreachable(target.Server));
            return Step.Retry;
        }

        var watch = Stopwatch.StartNew();
        var fault = new Fault(MatCloudBridgeCodes.Closed, "MatCloud hat die Verbindung beendet.");
        using (socket)
        {
            lock (_gate)
            {
                _connectedSince = DateTimeOffset.UtcNow;
                _error = null;
            }

            _logger.LogInformation("The bridge to MatCloud is open.");
            using var connected = CancellationTokenSource.CreateLinkedTokenSource(turn);
            var asked = AskAsync(connected.Token); // the operator may have given the bridge domain another name
            try
            {
                await MatCloudBridgeTunnel.ServeAsync(socket, id => StartStream(target, id, run.Token), _options.Times.Silence, turn);
            }
            catch (TimeoutException)
            {
                fault = new Fault(MatCloudBridgeCodes.Silent, "MatCloud antwortet nicht mehr.");
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or InvalidDataException)
            {
                _logger.LogDebug(ex, "The control connection of the bridge broke.");
            }
            finally
            {
                lock (_gate)
                {
                    _connectedSince = null;
                }

                await connected.CancelAsync();
                await asked.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        _logger.LogInformation("The bridge to MatCloud is down ({Reason}); it tries again.", fault.Code);
        Fail(fault.Code, fault.Message);
        return Step.Retry with { Lived = watch.Elapsed };
    }

    // ---- one stream ------------------------------------------------------------------------------------------------------------------

    private void StartStream(Target target, string id, CancellationToken run)
    {
        lock (_gate)
        {
            if (_streams >= MaxStreams)
            {
                return; // MatCloud gives up on a stream nobody picks up.
            }

            _streams++;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RunStreamAsync(target, id, run);
            }
            catch (Exception ex)
            {
                if (!run.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "A stream of the bridge failed.");
                }
            }
            finally
            {
                lock (_gate)
                {
                    _streams--;
                }
            }
        }, CancellationToken.None);
    }

    private async Task RunStreamAsync(Target target, string id, CancellationToken run)
    {
        using var app = new TcpClient { NoDelay = true };
        var reached = true;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(run))
        {
            limit.CancelAfter(_options.Times.LocalConnect);
            try
            {
                await app.ConnectAsync(target.Local.IdnHost, target.Local.Port, limit.Token);
            }
            catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !run.IsCancellationRequested))
            {
                _logger.LogDebug(ex, "The app's own server does not answer the bridge.");
                reached = false;
            }
        }

        using var socket = await OpenSocketAsync(target, id, run);
        if (reached)
        {
            await MatCloudBridgeTunnel.PipeAsync(socket, app.Client, _options.Times.Linger, _options.Times.Drain, run);
        }
        else
        {
            await MatCloudBridgeTunnel.RefuseAsync(socket, _options.Times.LocalConnect, run);
        }
    }

    private async Task<WebSocket> OpenSocketAsync(Target target, string? id, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_options.Times.Connect);
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer " + target.Token,
            [MatCloudConnection.ProtocolHeader] = MatCloudConnection.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["User-Agent"] = _connection.UserAgent,
        };
        try
        {
            return await _options.Connect(MatCloudBridgeTunnel.Address(target.Server, id), headers, limit.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && limit.IsCancellationRequested && ex is OperationCanceledException or MatCloudBridgeConnectException { Status: null })
        {
            throw new TimeoutException("MatCloud did not answer in time.", ex);
        }
    }

    // ---- what speaks against it ------------------------------------------------------------------------------------------------------

    private async Task WatchProblemAsync(CancellationToken run)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_options.Times.Check, run);
                if (await FindProblemAsync(run) is { } problem)
                {
                    _logger.LogInformation("The app must not be reachable ({Code}): the bridge closes.", problem.Code);
                    lock (_gate)
                    {
                        _problem = problem;
                    }

                    Wake();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<Fault?> FindProblemAsync(CancellationToken ct)
    {
        if (_options.Problem is { } ask)
        {
            try
            {
                await using var scope = _services.CreateAsyncScope();
                if (await ask(scope.ServiceProvider, ct) is { Length: > 0 } sentence)
                {
                    return new Fault(MatCloudBridgeCodes.App, sentence);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "The app could not say whether it may be reachable: the bridge stays closed.");
                return new Fault(MatCloudBridgeCodes.CheckFailed, "Die App konnte nicht geprüft werden.");
            }
        }

        LocalAddress(out var fault);
        return fault;
    }

    /// <summary>The app's own http address; null with the reason, or without one while the server is still starting.</summary>
    private Uri? LocalAddress(out Fault? fault)
    {
        fault = null;
        IEnumerable<string> addresses = [_options.LocalUrl ?? string.Empty];
        if (string.IsNullOrWhiteSpace(_options.LocalUrl))
        {
            if (!_lifetime.ApplicationStarted.IsCancellationRequested)
            {
                return null;
            }

            addresses = _services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        }

        var https = false;
        foreach (var address in addresses)
        {
            if (LocalFrom(address) is { } local)
            {
                return local;
            }

            https |= address.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        fault = https
            ? new Fault(MatCloudBridgeCodes.HttpsOnly, "Die App ist nur über https erreichbar. Bitte auch eine http-Adresse einrichten.")
            : new Fault(MatCloudBridgeCodes.NoAddress, "Die App hat keine http-Adresse. Bitte eine einrichten.");
        return null;
    }

    /// <summary>An address of Kestrel as one to connect to: any-addresses become loopback; null for https, socket files and nonsense.</summary>
    internal static Uri? LocalFrom(string? address)
    {
        const string scheme = "http://";
        if (address is null || !address.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = address[scheme.Length..];
        if (rest.StartsWith('+') || rest.StartsWith('*'))
        {
            rest = "127.0.0.1" + rest[1..];
        }

        if (!Uri.TryCreate(scheme + rest, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || uri.Host.Equals("unix", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Kestrel listens on [::] for both kinds of addresses.
        return IPAddress.TryParse(uri.IdnHost, out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            ? new UriBuilder(uri) { Host = "127.0.0.1" }.Uri
            : uri;
    }

    // ---- the state -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>GET /api/v1/bridge</c> for the state. MatCloud is right about the name and the address of this device: what it says is kept (another bridge domain, or a rename
    /// whose answer was lost). Failures become the reason.
    /// </summary>
    private async Task AskAsync(CancellationToken ct)
    {
        Answer answer;
        string? address = null;
        MatCloudAccess? access = null;
        int takes;
        lock (_gate)
        {
            takes = _takes;
        }

        try
        {
            access = await _connection.GetAccessAsync(ct);
            var status = await _connection.CallAsync<StatusBody>(HttpMethod.Get, Route, null, ct, _options.Times.Ask)
                ?? throw new MatCloudException("MatCloud hat nicht geantwortet.", HttpStatusCode.NoContent);
            answer = new Answer(status.Available, status.Domain, status.Name, status.Available ? null : new Fault(MatCloudBridgeCodes.NotAllowed, status.Reason ?? "MatCloud bietet diesem Konto keine Brücke an."));
            address = PublicAddress(status.Address);
        }
        catch (MatCloudException ex)
        {
            answer = CodeOf(ex) switch
            {
                MatCloudBridgeCodes.Unsupported => new Answer(false, null, null, new Fault(MatCloudBridgeCodes.Unsupported, "Diese MatCloud kennt noch keine Brücken.")),
                MatCloudBridgeCodes.NotAllowed => new Answer(false, null, null, new Fault(MatCloudBridgeCodes.NotAllowed, ex.Message)),
                var code => new Answer(null, null, null, new Fault(code, ex.Message)),
            };
        }

        lock (_gate)
        {
            if (takes != _takes)
            {
                return; // a PUT was answered meanwhile, and its answer is newer
            }

            _answer = answer;
            var kept = Read();
            if (address is not null && answer.Name is { } name && kept.Wanted && kept.DeviceId == access?.DeviceId && (kept.Name != name || kept.Address != address))
            {
                Write(kept with { Name = name, Address = address });
            }
        }
    }

    private void OnConnectionChanged()
    {
        lock (_gate)
        {
            _answer = null;
        }

        Wake();
    }

    /// <summary>The bridge is no longer wanted here; the name stays for the field.</summary>
    private void TurnOff(Fault? why)
    {
        lock (_gate)
        {
            var kept = Read();
            if (kept.Wanted)
            {
                Write(kept with { Wanted = false });
            }

            _connectedSince = null;
            _problem = null;
            _error = why;
            _errorAt = DateTimeOffset.UtcNow;
        }

        Wake();
    }

    private void Fail(string code, string message)
    {
        lock (_gate)
        {
            _error = new Fault(code, message);
            _errorAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>The loop looks at everything again at once, and what runs on the old state ends.</summary>
    private void Wake()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            old = _wake;
            _wake = new CancellationTokenSource();
        }

        _ = old.CancelAsync();
    }

    private async Task<bool> StartedAsync(CancellationToken stop)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var a = _lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await using var b = stop.Register(() => started.TrySetCanceled(stop));
        await ((Task)started.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return !stop.IsCancellationRequested;
    }

    /// <summary>Under <see cref="_gate"/>. A file that cannot be read counts as none: the bridge is then off.</summary>
    private Kept Read()
    {
        if (_kept is null)
        {
            _kept = new Kept();
            try
            {
                if (_path is not null && File.Exists(_path))
                {
                    _kept = JsonSerializer.Deserialize<Kept>(File.ReadAllText(_path), FileJson) ?? _kept;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "{File} cannot be read: the bridge is off.", FileName);
            }
        }

        return _kept;
    }

    /// <summary>Under <see cref="_gate"/>. Counts at once; a file that cannot be written only costs the state after the next start.</summary>
    private void Write(Kept kept)
    {
        _kept = kept;
        if (_path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(kept, FileJson));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "{File} cannot be written: the bridge forgets this change with the next start.", FileName);
        }
    }

    private static string? PublicAddress(string? address)
        => Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? address!.TrimEnd('/') : null;

    private static string Unreachable(string server) => $"MatCloud ({new Uri(server).Authority}) ist nicht erreichbar.";

    /// <summary><c>matplatform/bridge.json</c>: that the bridge is wanted, its name, and for which account and device it was taken. Nothing secret.</summary>
    private sealed record Kept
    {
        public bool Wanted { get; init; }

        public string? Name { get; init; }

        public string? Address { get; init; }

        public string? Server { get; init; }

        public string? UserName { get; init; }

        public long DeviceId { get; init; }
    }

    private sealed record StatusBody(bool Available, string? Domain, string? Name, string? Address, bool Connected, string? Reason);

    private sealed record Fault(string Code, string Message);

    private sealed record Answer(bool? Available, string? Domain, string? Name, Fault? Reason);

    private sealed class Target(string server, string token, Uri local)
    {
        public string Server { get; } = server;

        public string Token { get; } = token;

        public Uri Local { get; } = local;
    }

    /// <summary>What comes next: connect (<see cref="Target"/>), or a pause (null: the back-off). Only the back-off keeps the open streams.</summary>
    private sealed record Step(TimeSpan? Pause, Target? Target = null, TimeSpan Lived = default)
    {
        public static readonly Step Retry = new((TimeSpan?)null);

        public static readonly Step UntilWoken = new(Timeout.InfiniteTimeSpan);

        public static Step After(TimeSpan pause) => new(pause);

        public bool EndsRun => Pause is not null;
    }

    /// <summary>The time the app is reachable without a break in what it rests on; its end ends every stream. A dropped control connection does not end it.</summary>
    private sealed class Run
    {
        private readonly CancellationTokenSource _end;

        public Run(CancellationToken stop, Func<CancellationToken, Task> watch)
        {
            _end = CancellationTokenSource.CreateLinkedTokenSource(stop);
            Token = _end.Token;
            _ = watch(Token);
        }

        public CancellationToken Token { get; }

        public void End() => _ = _end.CancelAsync().ContinueWith(_ => _end.Dispose(), TaskScheduler.Default);
    }
}

/// <summary>Registers <see cref="MatCloudBridge"/>.</summary>
public static class MatCloudBridgeExtensions
{
    /// <summary>
    /// Adds <see cref="MatCloudBridge"/> (docs/BRIDGE.md) beside <see cref="MatCloudConnectionExtensions.AddMatCloudConnection"/>, which must be there too. It does nothing until an
    /// administrator opens the bridge (<see cref="MatCloudBridge.OpenAsync"/>).
    /// </summary>
    public static IServiceCollection AddMatCloudBridge(this IServiceCollection services, Action<MatCloudBridgeOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new MatCloudBridgeOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton<MatCloudBridge>();
        services.AddHostedService(provider => provider.GetRequiredService<MatCloudBridge>());
        return services;
    }
}

using System.IO;
using System.Net.Http;
using System.Net;
using Connector.Access.Client;
using Connector.Access.Contracts;
using Connector.CommonAccess.Runtime;
using Connector.Network;
using Platform.Connector.Core;

namespace Connector.Desktop.Services;

// Deployment configuration belongs to the machine-protected admin bundle,
// never the per-user app or WebView. Enrollment credentials remain separate.
public sealed class CommonAccessRuntime : ICommonConnectorRequestTransport, IOverlayAwareConnectorRequestTransport
{
    private readonly CommonConnectorConnectionCoordinator? _coordinator;
    private readonly IConnectorEnrollmentClient? _enrollmentClient;
    private readonly INetworkOverlayClient? _overlayClient;
    private readonly IProtectedServiceNetworkGate? _protectedNetworkGate;
    private readonly ProtectedControlPlaneRequestTransport _requestTransport;
    private readonly string _statePath;
    private readonly Uri? _controlPlaneBaseUri;
    private readonly Uri? _netBirdManagementUri;
    private ManagedOverlayDestinationPolicy _smbDestinations = new([]);
    public IReadOnlyList<string> LegacyEncryptedSmbShares { get; private set; } = Array.Empty<string>();
    private int _selected;
    private int _readyObserved;
    private int _vpnSetupRequired;
    private int _clockSkewMinutes;
    private CommonConnectorProvisioningProgress? _wait;
    private string? _waitOutcome;
    // The runtime assigns this only after it owns the connection lifecycle
    // mutex.  A request that was in flight for the preceding session must not
    // be able to invalidate the replacement session.
    private long _accessSessionGeneration;
    private long _readyObservedGeneration;
    private NetworkOverlaySnapshot? _lastOverlay;

    private CommonAccessRuntime(string statePath, CommonConnectorConnectionCoordinator? coordinator,
        Uri? controlPlaneBaseUri, Uri? netBirdManagementUri,
        IConnectorEnrollmentClient? enrollmentClient = null,
        INetworkOverlayClient? overlayClient = null,
        IProtectedServiceNetworkGate? protectedNetworkGate = null)
    {
        _statePath = statePath;
        _coordinator = coordinator;
        _controlPlaneBaseUri = controlPlaneBaseUri;
        _netBirdManagementUri = netBirdManagementUri;
        _enrollmentClient = enrollmentClient;
        _overlayClient = overlayClient;
        _protectedNetworkGate = protectedNetworkGate;
        _requestTransport = new ProtectedControlPlaneRequestTransport(OpenProtectedServiceAsync);
        _selected = File.Exists(statePath) ? 1 : 0;
    }

    public bool IsSelected => Volatile.Read(ref _selected) != 0;
    public bool HasStoredCredential => File.Exists(_statePath);
    public bool IsConfigured => _coordinator is not null;
    public CommonConnectorConnectionSnapshot? Current => _coordinator?.Current;
    public bool IsReady => IsSelected && IsCurrentSnapshotReady(Current);
    public Uri ControlPlaneBaseUri => _controlPlaneBaseUri ??
        throw new InvalidOperationException("Сервис заданий не настроен администратором.");
    public bool IsSmbDestinationAllowed(IPAddress address) => IsReady && _smbDestinations.Contains(address);
    /// <summary>The latest overlay state observed by a protected request (or by the connection itself).</summary>
    public NetworkOverlaySnapshot? LastOverlay => Volatile.Read(ref _lastOverlay) ?? Current?.Overlay;
    /// <summary>Overlay address of the protected control plane: the gateway this computer reaches the server through.</summary>
    public Uri? GatewayUri => _controlPlaneBaseUri;
    public string DisplayStatus => !IsConfigured ? "Подключение не настроено" :
        Volatile.Read(ref _vpnSetupRequired) != 0 ? "Требуется установка защищённого подключения" :
        Wait is not null ? "Подключение…" :
        ProblemText is { } problem ? problem :
        Volatile.Read(ref _clockSkewMinutes) is > 0 and var skewMinutes && Current?.DiagnosticCode == "clock_skew"
            ? ClockSkewText(skewMinutes) : Current?.Status switch
    {
        CommonConnectorConnectionStatus.Ready => "Подключено",
        CommonConnectorConnectionStatus.EnrollmentRequired => "Требуется вход",
        CommonConnectorConnectionStatus.Enrolling or CommonConnectorConnectionStatus.ConnectingOverlay => "Подключение…",
        CommonConnectorConnectionStatus.AwaitingVpnAuthorization or CommonConnectorConnectionStatus.AccessPending => "Ожидает выдачи доступа",
        CommonConnectorConnectionStatus.Revoked => "Доступ отозван",
        CommonConnectorConnectionStatus.Denied => "Нет доступа",
        CommonConnectorConnectionStatus.Failed => "Не удалось подключиться",
        _ => "Не подключено"
    };

    /// <summary>
    /// The server-side provisioning wait of the running connect: phase, elapsed time and whether it
    /// already continues in the background. Null when no connect waits for the server.
    /// </summary>
    public CommonConnectorProvisioningProgress? Wait => Volatile.Read(ref _wait);

    /// <summary>Raised on every wait report and when the wait ends.</summary>
    public event Action? WaitChanged;

    /// <summary>
    /// The user-facing text of a definitive outcome no retry resolves (denial, a disabled device,
    /// server configuration, NetBird failing locally); null otherwise.
    /// </summary>
    public string? ProblemText => Wait is null
        ? ProblemTextFor(Volatile.Read(ref _waitOutcome) ??
            (Current is { Status: not CommonConnectorConnectionStatus.Ready } current ? current.DiagnosticCode : null))
        : null;

    public static string? ProblemTextFor(string? code) => code switch
    {
        "access_denied" or "access_not_granted" => "Доступ не выдан. Обратитесь к администратору компании.",
        "device_not_active" => "Этот компьютер отключён администратором. Обратитесь к администратору компании.",
        "provider_configuration" or "vpn_not_configured" =>
            "Защищённое подключение не настроено на сервере. Обратитесь к администратору компании.",
        "netbird_up_failed_repeatedly" =>
            "Не удалось запустить NetBird на этом компьютере. Перезагрузите компьютер и повторите подключение; если не поможет — сохраните диагностику и обратитесь к администратору.",
        _ => null,
    };

    public static string? NetworkFailureText(Exception exception) => exception switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } =>
            "Не удалось получить адрес сервера через DNS. Проверьте сеть или обратитесь к администратору.",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            "Не удалось проверить защищенное соединение с сервером. Проверьте дату и время и обратитесь к администратору сети, если ошибка повторится.",
        _ => null,
    };

    /// <summary>
    /// Completes when the connect finished (true) or its server wait went to the background
    /// (false), so startup work does not wait for the server behind a background connect.
    /// </summary>
    public async Task<bool> SettleOrBackgroundAsync(Task completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        var backgrounded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnWait()
        {
            if (Wait?.Background == true) backgrounded.TrySetResult();
        }
        WaitChanged += OnWait;
        try
        {
            OnWait();
            return await Task.WhenAny(completion, backgrounded.Task).ConfigureAwait(false) == completion;
        }
        finally { WaitChanged -= OnWait; }
    }

    internal void PublishWait(CommonConnectorProvisioningProgress? wait)
    {
        if (ReferenceEquals(Interlocked.Exchange(ref _wait, wait), wait)) return;
        RaiseWaitChanged();
    }

    /// <summary>
    /// Local diagnostic journal for pilots: phases and transient failure descriptors
    /// (type, status, local code) only, never messages, bodies or credentials.
    /// </summary>
    public Action<string>? DiagnosticLog { get; set; }

    /// <summary>
    /// Raised once when a previously observed Ready connection becomes invalid.
    /// Handlers must synchronously close admission; longer cleanup may continue asynchronously.
    /// </summary>
    public event Action<CommonAccessInvalidation>? ReadyInvalidated;

    public bool ShouldUse(string? token = null) => IsSelected ||
        token?.StartsWith("cea1.", StringComparison.Ordinal) == true;

    public void Select() => Volatile.Write(ref _selected, 1);

    /// <summary>
    /// Binds subsequent Ready observations to a lifecycle session owned by the
    /// desktop composition.  This is deliberately separate from request
    /// cancellation: a queued, cancelled connect never changes the session.
    /// </summary>
    public void BeginSession(long generation)
    {
        if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
        Volatile.Write(ref _accessSessionGeneration, generation);
    }

    public bool HasPermission(string mode, string moduleId, ConnectorPermission permission)
    {
        var profile = Current?.AccessProfile;
        var product = mode == "platform" ? ConnectorProduct.Platform : ConnectorProduct.Structura;
        return IsReady && profile is not null && profile.ExpiresAtUtc > DateTimeOffset.UtcNow &&
            profile.Modules.Any(grant => grant.Product == product && grant.ModuleId == moduleId && grant.Permissions.Contains(permission));
    }

    public string[] AvailablePages(string mode) => new[] { "services", "tekla", "attributes", "folders", "converters", "agr", "bridge", "autocad" }
        .Where(page => HasPermission(mode, page == "bridge" ? "tekla" : page, ConnectorPermission.Read)).ToArray();

    public static CommonAccessRuntime Create(string runtimeRoot)
    {
        var runtime = CreateFromDeployment(CommonAccessDeploymentFactory.OpenProduction(runtimeRoot));
        runtime.Select(); // Production 1.1 never starts a second legacy session, even without machine config.
        return runtime;
    }

    internal static CommonAccessRuntime CreateForFixture(string runtimeRoot, string applicationDirectory) =>
        CreateFromDeployment(CommonAccessDeploymentFactory.OpenFixture(runtimeRoot, applicationDirectory));

    private static CommonAccessRuntime CreateFromDeployment(CommonAccessDeployment deployment)
    {
        return new CommonAccessRuntime(deployment.StateFilePath, deployment.Coordinator,
            deployment.ControlPlaneBaseUri, deployment.NetBirdManagementUri,
            deployment.EnrollmentClient, deployment.OverlayClient, deployment.ProtectedNetworkGate)
            { _smbDestinations = deployment.SmbDestinations, LegacyEncryptedSmbShares = deployment.LegacyEncryptedSmbShares };
    }

    /// <summary>
    /// Exposes configured, already-created runtime ports. Availability here does not assert
    /// live network readiness or upgrade safety; the composition performs those checks.
    /// This does not read a token or start an elevated helper.
    /// </summary>
    internal CommonAccessUpgradePortsResult TryGetUpgradeRuntimePorts()
    {
        if (_coordinator is null || _enrollmentClient is null || _overlayClient is null || _protectedNetworkGate is null)
            return CommonAccessUpgradePortsResult.Unavailable(CommonAccessUpgradePortsBlocker.DeploymentNotConfigured);

        return CommonAccessUpgradePortsResult.Available(new CommonAccessUpgradeRuntimePorts(
            _enrollmentClient, _overlayClient, _protectedNetworkGate, this, _smbDestinations));
    }

    public async Task ConnectAsync(string? token, bool reconnect, CancellationToken cancellationToken,
        Action<string>? progress = null, Func<CancellationToken, ValueTask>? confirmReady = null)
    {
        Select();
        var coordinator = RequireCoordinator();
        Volatile.Write(ref _clockSkewMinutes, 0);
        Volatile.Write(ref _waitOutcome, null);
        try
        {
            try
            {
                // Older machine deployments have no URI pin. They can resume the
                // server-bound device identity, but a new one-time token is accepted
                // only while the local daemon is known to be unregistered.
                progress?.Invoke("Проверяем сетевые компоненты…");
                await coordinator.EnsureOverlayAvailableAsync(_netBirdManagementUri,
                    allowUnpinnedRegistered: reconnect, cancellationToken: cancellationToken);
                Volatile.Write(ref _vpnSetupRequired, 0);
            }
            catch (NetworkGateException)
            {
                Volatile.Write(ref _vpnSetupRequired, 1);
                throw;
            }
            progress?.Invoke(reconnect ? "Восстанавливаем вход и защищённое соединение…" :
                "Вход подтверждён. Настраиваем защищённое соединение…");
            if (!reconnect && (string.IsNullOrWhiteSpace(token) || token.Length > 4096))
                throw new InvalidOperationException("Нужен токен подключения.");
            // First sign-in schedules provider work asynchronously. The wait keeps the
            // same durable device (the browser token is used once), retries transient
            // server/network failures and continues in the background past its
            // foreground budget; Ready still needs all providers and a reachable route.
            string? reportedPhase = null;
            string? reportedDiagnostic = null;
            string? reportedFailure = null;
            var wasBackground = false;
            void Report(CommonConnectorProvisioningProgress wait)
            {
                var phase = PhaseText(wait.Phase);
                if (phase != reportedPhase) progress?.Invoke(phase);
                if (phase != reportedPhase || wait.DiagnosticCode != reportedDiagnostic)
                    Log($"Common connection wait phase {PhaseName(wait.Phase)} ({wait.DiagnosticCode}) at {wait.Elapsed.TotalSeconds:F1}s.");
                // One line per distinct failure: a server busy for minutes is not a journal flood.
                if (wait.TransientFailure is { } failure && failure != reportedFailure)
                {
                    Log($"Common connection wait transient {failure} in phase {PhaseName(wait.Phase)} at {wait.Elapsed.TotalSeconds:F1}s.");
                    reportedFailure = failure;
                }
                if (wait.Background && !wasBackground)
                    Log($"Common connection wait continues in background after {wait.Elapsed.TotalSeconds:F1}s.");
                (reportedPhase, reportedDiagnostic, wasBackground) = (phase, wait.DiagnosticCode, wait.Background);
                PublishWait(wait);
            }
            await CommonConnectorProvisioningWaiter.WaitAsync(
                reconnect
                    ? ct => coordinator.ResumeAndConnectAsync(ct)
                    : ct => coordinator.EnrollAndConnectAsync(token!, Environment.MachineName, ct),
                ct => coordinator.ResumeAndConnectAsync(ct),
                async ct => { await coordinator.DisconnectAsync(ct); }, cancellationToken,
                confirmReady: confirmReady, progress: Report);
        }
        catch (ConnectorClockSkewException exception)
        {
            Volatile.Write(ref _clockSkewMinutes, ClockSkewMinutes(exception.Skew));
            throw;
        }
        catch (CommonConnectorWaitEndedException exception)
        {
            Volatile.Write(ref _waitOutcome, exception.Code);
            Log($"Common connection wait ended ({exception.Code}).");
            throw;
        }
        finally
        {
            PublishWait(null);
            ObserveConnectionState(Volatile.Read(ref _accessSessionGeneration));
        }
    }

    /// <summary>The server phase as the window shows it.</summary>
    public static string PhaseText(CommonConnectorConnectionPhase phase) => phase switch
    {
        CommonConnectorConnectionPhase.Access => "Выдаём доступ…",
        CommonConnectorConnectionPhase.Network => "Подключаем защищённую сеть (NetBird)…",
        _ => "Проверяем соединение…",
    };

    public static string PhaseName(CommonConnectorConnectionPhase phase) => phase switch
    {
        CommonConnectorConnectionPhase.Access => "access",
        CommonConnectorConnectionPhase.Network => "network",
        _ => "verify",
    };

    private void Log(string line)
    {
        try { DiagnosticLog?.Invoke(line); } catch { /* The journal cannot break a connection. */ }
    }

    private void RaiseWaitChanged()
    {
        if (WaitChanged is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
            try { handler(); } catch { /* Observers cannot strand the wait. */ }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_coordinator is not null) await _coordinator.DisconnectAsync(cancellationToken);
        }
        finally { ObserveConnectionState(Volatile.Read(ref _accessSessionGeneration)); }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _clockSkewMinutes, 0);
        Volatile.Write(ref _waitOutcome, null);
        try
        {
            await RequireCoordinator().SignOutAsync(cancellationToken);
        }
        catch (ConnectorClockSkewException exception)
        {
            Volatile.Write(ref _clockSkewMinutes, ClockSkewMinutes(exception.Skew));
            throw;
        }
        finally { ObserveConnectionState(Volatile.Read(ref _accessSessionGeneration)); }
    }

    public async ValueTask<ProtectedServiceRoute> OpenProtectedServiceAsync(
        string serviceId,
        string relativeUri,
        CancellationToken cancellationToken)
    {
        var requestGeneration = Volatile.Read(ref _accessSessionGeneration);
        ObserveConnectionState(requestGeneration);
        try
        {
            var route = await RequireCoordinator().OpenProtectedServiceAsync(serviceId, relativeUri, cancellationToken)
                .ConfigureAwait(false);
            // Display facts only (address, NetBird version, direct/relayed route); the route itself stays private.
            Volatile.Write(ref _lastOverlay, route.Overlay);
            return route;
        }
        finally { ObserveConnectionState(requestGeneration); }
    }

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativeUri, object? body,
        IReadOnlyDictionary<string, string> managedHeaders, CancellationToken cancellationToken)
        => _requestTransport.SendAsync(method, relativeUri, body, managedHeaders, cancellationToken);

    public Task<ProtectedConnectorResponse> SendWithOverlayAsync(HttpMethod method, string relativeUri, object? body,
        IReadOnlyDictionary<string, string> managedHeaders, CancellationToken cancellationToken)
        => _requestTransport.SendWithOverlayAsync(method, relativeUri, body, managedHeaders, cancellationToken);

    private CommonConnectorConnectionCoordinator RequireCoordinator() => _coordinator ??
        throw new InvalidOperationException("Подключение нового типа ещё не настроено администратором.");

    private void ObserveConnectionState(long requestGeneration)
    {
        var snapshot = Current;
        if (IsSelected && IsCurrentSnapshotReady(snapshot))
        {
            // A completion from a previous connection cannot claim Ready for
            // the replacement session that started while it was in flight.
            if (requestGeneration == Volatile.Read(ref _accessSessionGeneration))
            {
                Volatile.Write(ref _readyObservedGeneration, requestGeneration);
                Volatile.Write(ref _readyObserved, 1);
            }
            return;
        }
        if (snapshot is null || Interlocked.Exchange(ref _readyObserved, 0) == 0) return;

        var invalidation = new CommonAccessInvalidation(
            Volatile.Read(ref _readyObservedGeneration), snapshot);
        var handlers = ReadyInvalidated;
        if (handlers is null) return;
        foreach (Action<CommonAccessInvalidation> handler in handlers.GetInvocationList())
        {
            try { handler(invalidation); }
            catch { }
        }
    }

    /// <summary>A server rejection is not trusted while the clocks disagree; the user fixes the clock.</summary>
    public static string ClockSkewText(TimeSpan skew) => ClockSkewText(ClockSkewMinutes(skew));

    private static string ClockSkewText(int minutes) =>
        $"Время на компьютере расходится с сервером на {minutes} мин. Исправьте время Windows и повторите.";

    private static int ClockSkewMinutes(TimeSpan skew) =>
        (int)Math.Clamp(Math.Ceiling(skew.Duration().TotalMinutes), 1, int.MaxValue);

    private static bool IsCurrentSnapshotReady(CommonConnectorConnectionSnapshot? snapshot) =>
        snapshot is { Status: CommonConnectorConnectionStatus.Ready, AccessProfile: { } profile } &&
        profile.ExpiresAtUtc > DateTimeOffset.UtcNow;

}

internal enum CommonAccessUpgradePortsBlocker
{
    DeploymentNotConfigured = 1,
}

internal sealed record CommonAccessUpgradeRuntimePorts(
    IConnectorEnrollmentClient EnrollmentClient,
    INetworkOverlayClient OverlayClient,
    IProtectedServiceNetworkGate ProtectedNetworkGate,
    ICommonConnectorRequestTransport Transport,
    ManagedOverlayDestinationPolicy SmbDestinations);

internal sealed record CommonAccessUpgradePortsResult(
    CommonAccessUpgradeRuntimePorts? Ports, CommonAccessUpgradePortsBlocker? Blocker)
{
    internal bool IsAvailable => Ports is not null && Blocker is null;
    internal static CommonAccessUpgradePortsResult Available(CommonAccessUpgradeRuntimePorts ports) => new(ports, null);
    internal static CommonAccessUpgradePortsResult Unavailable(CommonAccessUpgradePortsBlocker blocker) => new(null, blocker);
}

/// <summary>
/// A Ready-to-invalid transition is permanently associated with the session
/// that originally observed Ready, not with whichever connect happens to be
/// current when a delayed protected request completes.
/// </summary>
public sealed record CommonAccessInvalidation(
    long SessionGeneration,
    CommonConnectorConnectionSnapshot Snapshot);

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// On-demand LAN HTTP upload server backed by TcpListener with one-time 6-digit token auth,
/// per-IP/global 403 circuit breaker, streaming multipart/form-data ingestion into
/// ImportStagingQueue, and 5-minute idle auto-stop.
/// </summary>
[GlobalClass]
public partial class LanSaveUploadServer : RefCounted
{
    private const int DefaultIdleTimeoutSeconds = 300;
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxPartHeaderBytes = 16 * 1024;
    private const int MaxFormFieldBytes = 64 * 1024;
    private const int MaxConcurrentClients = 8;
    private const int MaxConcurrentClientsPerIp = 3;
    private const int MaxConcurrentPulls = 2;
    private const int MaxNonFileMultipartFields = 32;
    private const int MaxChunkedUploadTotalSeconds = 180;
    private const int MaxBoundaryBytes = 128;
    private const long DefaultMaxHttpRequestBytes = 128L * 1024L * 1024L + 4L * 1024L * 1024L;
    private const long ModMaxHttpRequestBytes = 512L * 1024L * 1024L + 4L * 1024L * 1024L;
    private const int PeerModsListTimeoutMs = 30_000;
    private const long MaxPullSingleEntryBytes = 32L * 1024L * 1024L;
    private const long MaxPullTotalArchiveBytes = 128L * 1024L * 1024L;
    private const long MaxShareableModZipBytes = 512L * 1024L * 1024L;
    private const int MaxShareableModsCount = 64;
    private const int MaxModMetaCacheEntries = 128;
    private const int MinUploadThroughputWindowMs = 15_000;
    private const long MinUploadThroughputBytesPerWindow = 64L * 1024L;
    private const int AuthFailureDelayMs = 500;
    private const int SocketIoTimeoutMs = 15_000;
    private const int ScanPortStart = 18080;
    private const int ScanPortEnd = 18120;

    private readonly object _lifecycleLock = new();
    private readonly ImportStagingQueue _stagingQueue = new();
    private readonly ConcurrentQueue<ImportBatchPayload> _completedBatches = new();
    private readonly ConcurrentDictionary<int, TcpClient> _activeClients = new();
    private readonly ConcurrentDictionary<int, Task> _clientTasks = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly SemaphoreSlim _fastRejectSlots = new(8, 8);
    private readonly SemaphoreSlim _pullSlots = new(MaxConcurrentPulls, MaxConcurrentPulls);
    private readonly List<(string Ip, string Source)> _externalLanCandidates = new();
    private readonly AuthFailureTracker _authFailures = new();
    private int _disposed;

    private TcpListener? _listener;
    private TcpListener? _loopbackListener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _loopbackAcceptTask;
    private Task? _watchdogTask;
    private Task _pendingDrainTask = Task.CompletedTask;
    private const long TokenTtlMs = 10 * 60 * 1000L;
    private const int MaxConsecutiveTokenFailures = 10;

    private string _token = "";
    private long _tokenIssuedAtTicksMs;
    private int _consecutiveAuthFailures;
    private int _port;
    private int _clientIdSeq;
    private int _uploadedCount;
    private long _lastActivityTicksMs;
    private long _idleTimeoutMs = DefaultIdleTimeoutSeconds * 1000L;
    private int _headerReadTimeoutMs = SocketIoTimeoutMs;
    private long _maxHttpRequestBytes = DefaultMaxHttpRequestBytes;
    private bool _timedOut;
    private string _saveDirectory = "";
    private string _modsDirectory = "";
    private string _transferMode = "save";
    private readonly ConcurrentDictionary<string, (long Length, long LastWriteTicks, string Sha256, bool HasScripts)> _modMetaCache = new(StringComparer.OrdinalIgnoreCase);
    private string _resolvedStagingRoot = "";
    private string _deviceName = "";
    private string _platform = "";
    private string _appVersion = "";

    public string LastError { get; private set; } = "";

    public void SetStagingRoot(string rootPath)
    {
        _stagingQueue.SetStagingRoot(rootPath);
        string resolved = _stagingQueue.GetStagingRoot();
        lock (_lifecycleLock)
        {
            _resolvedStagingRoot = resolved;
        }
    }

    public void SetSaveDirectory(string saveDir)
    {
        lock (_lifecycleLock)
        {
            _saveDirectory = string.IsNullOrWhiteSpace(saveDir) ? "" : saveDir.Trim();
        }
    }

    public void SetModsDirectory(string modsDir)
    {
        lock (_lifecycleLock)
        {
            _modsDirectory = string.IsNullOrWhiteSpace(modsDir) ? "" : modsDir.Trim();
        }
    }

    public void SetTransferMode(string mode)
    {
        bool isMod = string.Equals((mode ?? "").Trim(), "mod", StringComparison.OrdinalIgnoreCase);
        lock (_lifecycleLock)
        {
            _transferMode = isMod ? "mod" : "save";
            SetAllowLargeModUploads(isMod);
        }
    }

    public void SetDeviceIdentity(string deviceName, string platform, string appVersion)
    {
        lock (_lifecycleLock)
        {
            _deviceName = LanPeerDiscoveryProtocol.SanitizeLabel(deviceName, LanPeerDiscoveryProtocol.MaxDeviceNameLength);
            _platform = LanPeerDiscoveryProtocol.NormalizePlatform(platform);
            _appVersion = LanPeerDiscoveryProtocol.SanitizeLabel(appVersion, LanPeerDiscoveryProtocol.MaxVersionLength);
        }
    }

    public void SetIdleTimeoutSeconds(int seconds)
    {
        int clamped = Math.Max(1, seconds);
        Interlocked.Exchange(ref _idleTimeoutMs, clamped * 1000L);
    }

    public void SetHeaderReadTimeoutMs(int timeoutMs)
    {
        int clamped = Math.Max(10, timeoutMs);
        Interlocked.Exchange(ref _headerReadTimeoutMs, clamped);
    }

    public void SetAllowLargeModUploads(bool allow)
    {
        Interlocked.Exchange(ref _maxHttpRequestBytes, allow ? ModMaxHttpRequestBytes : DefaultMaxHttpRequestBytes);
    }

    public void SetExternalLanCandidatesJson(string candidatesJson)
    {
        var parsed = ParseExternalLanCandidatesJson(candidatesJson);
        lock (_lifecycleLock)
        {
            _externalLanCandidates.Clear();
            _externalLanCandidates.AddRange(parsed);
        }
    }

    public bool IsRunning()
    {
        lock (_lifecycleLock)
        {
            return _listener != null && _cts != null && !_cts.IsCancellationRequested;
        }
    }

    public int GetPort()
    {
        lock (_lifecycleLock)
        {
            return _port;
        }
    }

    internal IPEndPoint? GetBoundEndpoint()
    {
        lock (_lifecycleLock)
        {
            return _listener?.LocalEndpoint as IPEndPoint;
        }
    }

    public string GetToken()
    {
        lock (_lifecycleLock)
        {
            return _token;
        }
    }

    public Godot.Collections.Dictionary StartServer()
    {
        LastError = "";
        if (Volatile.Read(ref _disposed) != 0)
        {
            LastError = "服务已释放";
            return BuildStartFailureResult(LastError, "DISPOSED");
        }
        StopServer();
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                LastError = "服务已释放";
                return BuildStartFailureResult(LastError, "DISPOSED");
            }
            while (_completedBatches.TryDequeue(out _)) { }
            _uploadedCount = 0;
            _timedOut = false;
            _authFailures.Clear();

            TcpListener? listener = null;
            TcpListener? loopbackListener = null;
            try
            {
                var candidates = CaptureLanCandidates(
                    _externalLanCandidates, OperatingSystem.IsAndroid(), OperatingSystem.IsIOS());
                string bindError = "";
                SocketError result = TryBindLanCandidates(candidates,
                    address => TryBindBestListener(address, out listener, out bindError), out string source);
                if (result != SocketError.Success || listener == null)
                {
                    LastError = bindError;
                    return BuildStartFailureResult(LastError, result == SocketError.AccessDenied ? "EACCES" : "BIND_FAILED");
                }

                var endpoint = (IPEndPoint)listener.LocalEndpoint;
                int boundPort = endpoint.Port;
                // Bind loopback alongside the selected private LAN interface without exposing VPN/public NICs via Any.
                if (!IPAddress.IsLoopback(endpoint.Address))
                {
                    TryBindSinglePort(IPAddress.Loopback, boundPort, out loopbackListener, out _);
                }

                string token = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000)
                    .ToString("D6", CultureInfo.InvariantCulture);

                var cts = new CancellationTokenSource();
                _listener = listener;
                _loopbackListener = loopbackListener;
                _cts = cts;
                _port = boundPort;
                _token = token;
                _tokenIssuedAtTicksMs = System.Environment.TickCount64;
                _consecutiveAuthFailures = 0;
                _resolvedStagingRoot = _stagingQueue.GetStagingRoot();
                TouchActivity();

                var perIpCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                var perIpGate = new object();
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts, perIpCounts, perIpGate));
                if (loopbackListener != null)
                {
                    TcpListener lb = loopbackListener;
                    _loopbackAcceptTask = Task.Run(() => AcceptLoopAsync(lb, cts, perIpCounts, perIpGate));
                }
                _watchdogTask = Task.Run(() => WatchdogLoopAsync(cts.Token));

                return BuildStartSuccessResult(endpoint, source, token);
            }
            catch (SocketException ex)
            {
                StoppedServerResources res = DetachServerUnsafe();
                try { listener?.Stop(); } catch { }
                try { loopbackListener?.Stop(); } catch { }
                _pendingDrainTask = ScheduleDrainAndDispose(res, _pendingDrainTask, disposeSemaphores: false);
                string code = IsAccessDeniedSocketError(ex) ? "EACCES" : "SOCKET_ERROR";
                LastError = code == "EACCES"
                    ? "缺少网络监听权限（EACCES），请确认已授予 INTERNET 网络权限"
                    : $"无法启动局域网上传服务: {PathRedactor.Redact(ex.Message)}";
                return BuildStartFailureResult(LastError, code);
            }
            catch (Exception ex)
            {
                StoppedServerResources res = DetachServerUnsafe();
                try { listener?.Stop(); } catch { }
                try { loopbackListener?.Stop(); } catch { }
                _pendingDrainTask = ScheduleDrainAndDispose(res, _pendingDrainTask, disposeSemaphores: false);
                LastError = $"无法启动局域网上传服务: {PathRedactor.Redact(ex.Message)}";
                return BuildStartFailureResult(LastError, "START_FAILED");
            }
        }
    }

    internal static Godot.Collections.Dictionary BuildStartSuccessResult(IPEndPoint endpoint, string source, string token)
    {
        bool hasLanIp = !IPAddress.IsLoopback(endpoint.Address);
        string url = hasLanIp ? $"http://{endpoint}/?token={token}" : "";
        var urls = new Godot.Collections.Array();
        var sources = new Godot.Collections.Array();
        if (hasLanIp)
        {
            urls.Add(url);
            sources.Add(source);
        }

        return new Godot.Collections.Dictionary
        {
            ["ok"] = true,
            ["url"] = url,
            ["token"] = token,
            ["port"] = endpoint.Port,
            ["all_urls"] = urls,
            ["url_sources"] = sources,
            ["has_lan_ip"] = hasLanIp,
            ["lan_source"] = hasLanIp ? source : "none",
            ["error_code"] = "",
            ["error"] = "",
        };
    }

    private static Godot.Collections.Dictionary BuildStartFailureResult(string error, string errorCode)
    {
        return new Godot.Collections.Dictionary
        {
            ["ok"] = false,
            ["url"] = "",
            ["token"] = "",
            ["port"] = 0,
            ["all_urls"] = new Godot.Collections.Array(),
            ["url_sources"] = new Godot.Collections.Array(),
            ["has_lan_ip"] = false,
            ["lan_source"] = "none",
            ["error_code"] = errorCode,
            ["error"] = error,
        };
    }

    private static SocketError TryBindBestListener(
        IPAddress bindAddress,
        out TcpListener? listener,
        out string errorMessage)
    {
        listener = null;
        errorMessage = "";

        SocketException? lastSocketEx = null;
        for (int i = 0; i <= (ScanPortEnd - ScanPortStart) + 1; i++)
        {
            int candidatePort = i <= (ScanPortEnd - ScanPortStart) ? ScanPortStart + i : 0;
            if (TryBindSinglePort(bindAddress, candidatePort, out listener, out SocketException? sockEx))
                return SocketError.Success;
            if (sockEx != null)
            {
                lastSocketEx = sockEx;
                if (IsAccessDeniedSocketError(sockEx))
                {
                    errorMessage = "缺少网络监听权限（EACCES），请确认已授予 INTERNET 网络权限";
                    return SocketError.AccessDenied;
                }
                if (sockEx.SocketErrorCode == SocketError.AddressNotAvailable)
                    break;
            }
        }

        errorMessage = lastSocketEx != null
            ? $"无法启动局域网上传服务（端口绑定失败）: {PathRedactor.Redact(lastSocketEx.Message)}"
            : "无法启动局域网上传服务（端口绑定失败）";
        return lastSocketEx?.SocketErrorCode ?? SocketError.SocketError;
    }

    private static bool TryBindSinglePort(IPAddress bindAddress, int port, out TcpListener? listener, out SocketException? socketError)
    {
        listener = null;
        socketError = null;

        IPAddress effectiveBind = bindAddress.AddressFamily == AddressFamily.InterNetwork
            && (IPAddress.IsLoopback(bindAddress) || LanPeerDiscoveryProtocol.IsRfc1918Ipv4(bindAddress))
            ? bindAddress
            : IPAddress.Loopback;

        TcpListener? v4Candidate = null;
        try
        {
            v4Candidate = new TcpListener(effectiveBind, port);
            if (OperatingSystem.IsWindows())
            {
                v4Candidate.Server.ExclusiveAddressUse = true;
            }
            else
            {
                v4Candidate.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            v4Candidate.Start();
            listener = v4Candidate;
            socketError = null;
            return true;
        }
        catch (SocketException ex)
        {
            try { v4Candidate?.Stop(); } catch { }
            socketError = ex;
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            try { v4Candidate?.Stop(); } catch { }
            return false;
        }
    }

    private static bool IsAccessDeniedSocketError(SocketException ex) =>
        ex.SocketErrorCode == SocketError.AccessDenied || ex.ErrorCode == 13 || ex.NativeErrorCode == 13;

    public void StopServer()
    {
        StoppedServerResources res;
        lock (_lifecycleLock)
        {
            res = DetachServerUnsafe();
            _pendingDrainTask = ScheduleDrainAndDispose(res, _pendingDrainTask, disposeSemaphores: false);
        }
    }

    public string PollLatestBatchJson()
    {
        CheckIdleTimeout();
        if (_completedBatches.TryDequeue(out ImportBatchPayload? batch))
        {
            return JsonSerializer.Serialize(batch, PresentationJsonContext.SaveIndented.ImportBatchPayload);
        }
        return "";
    }

    public Godot.Collections.Dictionary PollServerStatus()
    {
        CheckIdleTimeout();
        lock (_lifecycleLock)
        {
            bool running = _listener != null && _cts != null && !_cts.IsCancellationRequested;
            return new Godot.Collections.Dictionary
            {
                ["running"] = running,
                ["port"] = running ? _port : 0,
                ["token"] = running ? _token : "",
                ["timed_out"] = _timedOut,
                ["uploaded_count"] = Volatile.Read(ref _uploadedCount),
                ["pending_notify_count"] = _completedBatches.Count,
                ["last_error"] = LastError,
            };
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            lock (_lifecycleLock)
            {
                StoppedServerResources res = DetachServerUnsafe();
                _pendingDrainTask = ScheduleDrainAndDispose(res, _pendingDrainTask, disposeSemaphores: true);
            }
        }
        base.Dispose(disposing);
    }

    private sealed class StoppedServerResources
    {
        public CancellationTokenSource? Cts;
        public TcpListener? Listener;
        public TcpListener? LoopbackListener;
        public Task? AcceptTask;
        public Task? LoopbackAcceptTask;
        public Task? WatchdogTask;
        public TcpClient[] Clients = Array.Empty<TcpClient>();
        public Task[] ClientTasks = Array.Empty<Task>();
    }

    private StoppedServerResources DetachServerUnsafe()
    {
        var res = new StoppedServerResources
        {
            Cts = _cts,
            Listener = _listener,
            LoopbackListener = _loopbackListener,
            AcceptTask = _acceptTask,
            LoopbackAcceptTask = _loopbackAcceptTask,
            WatchdogTask = _watchdogTask,
            Clients = new List<TcpClient>(_activeClients.Values).ToArray(),
            ClientTasks = new List<Task>(_clientTasks.Values).ToArray(),
        };

        _cts = null;
        _listener = null;
        _loopbackListener = null;
        _acceptTask = null;
        _loopbackAcceptTask = null;
        _watchdogTask = null;
        _port = 0;
        _token = "";
        _tokenIssuedAtTicksMs = 0;
        _consecutiveAuthFailures = 0;
        _authFailures.Clear();
        _activeClients.Clear();
        _clientTasks.Clear();

        if (res.Cts != null)
        {
            try { res.Cts.Cancel(); } catch { }
        }
        if (res.Listener != null)
        {
            try { res.Listener.Stop(); } catch { }
        }
        if (res.LoopbackListener != null)
        {
            try { res.LoopbackListener.Stop(); } catch { }
        }
        foreach (TcpClient c in res.Clients)
        {
            try { c.Close(); } catch { }
        }

        return res;
    }

    private Task ScheduleDrainAndDispose(StoppedServerResources res, Task priorDrainTask, bool disposeSemaphores)
    {
        var toWait = new List<Task>(res.ClientTasks.Length + 4);
        if (!priorDrainTask.IsCompleted) toWait.Add(priorDrainTask);
        if (res.AcceptTask != null) toWait.Add(res.AcceptTask);
        if (res.LoopbackAcceptTask != null) toWait.Add(res.LoopbackAcceptTask);
        if (res.WatchdogTask != null) toWait.Add(res.WatchdogTask);
        foreach (Task t in res.ClientTasks)
        {
            if (t != null) toWait.Add(t);
        }

        if (toWait.Count == 0)
        {
            try { res.Cts?.Dispose(); } catch { }
            if (disposeSemaphores)
            {
                DisposeSemaphoresSafe();
            }
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            try
            {
                Task all = Task.WhenAll(toWait);
                Task completed = await Task.WhenAny(all, Task.Delay(5000)).ConfigureAwait(false);
                if (completed == all)
                {
                    await all.ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                try { res.Cts?.Dispose(); } catch { }
                if (disposeSemaphores)
                {
                    DisposeSemaphoresSafe();
                }
            }
        }, CancellationToken.None);
    }

    private void DisposeSemaphoresSafe()
    {
        try { _clientSlots.Dispose(); } catch { }
        try { _fastRejectSlots.Dispose(); } catch { }
        try { _pullSlots.Dispose(); } catch { }
    }

    private static string ExtractRemoteIp(TcpClient client)
    {
        try
        {
            if (client.Client.RemoteEndPoint is IPEndPoint endpoint)
            {
                IPAddress addr = endpoint.Address.IsIPv4MappedToIPv6
                    ? endpoint.Address.MapToIPv4()
                    : endpoint.Address;
                return addr.ToString();
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
        return "unknown";
    }

    private static bool TryAcquirePerIpSlot(Dictionary<string, int> perIpCounts, object perIpGate, string remoteIp)
    {
        lock (perIpGate)
        {
            perIpCounts.TryGetValue(remoteIp, out int count);
            if (count >= MaxConcurrentClientsPerIp)
            {
                return false;
            }
            perIpCounts[remoteIp] = count + 1;
            return true;
        }
    }

    private static void ReleasePerIpSlot(Dictionary<string, int> perIpCounts, object perIpGate, string remoteIp)
    {
        lock (perIpGate)
        {
            if (!perIpCounts.TryGetValue(remoteIp, out int count))
            {
                return;
            }
            if (count <= 1)
            {
                perIpCounts.Remove(remoteIp);
            }
            else
            {
                perIpCounts[remoteIp] = count - 1;
            }
        }
    }

    private async Task AcceptLoopAsync(
        TcpListener listener,
        CancellationTokenSource serverCts,
        Dictionary<string, int> perIpCounts,
        object perIpGate)
    {
        CancellationToken ct = serverCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested
                        || ex.SocketErrorCode is SocketError.OperationAborted
                            or SocketError.NotSocket
                            or SocketError.InvalidArgument
                            or SocketError.NetworkDown)
                    {
                        break;
                    }
                    try
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                string remoteIp = ExtractRemoteIp(client);
                long retryAfterMs = _authFailures.RemainingLockoutMs(remoteIp);
                if (retryAfterMs > 0)
                {
                    DispatchFastReject(client, 429, retryAfterMs, ct);
                    continue;
                }

                if (!TryAcquirePerIpSlot(perIpCounts, perIpGate, remoteIp))
                {
                    DispatchFastReject(client, 503, 0, ct);
                    continue;
                }

                bool acquired;
                try
                {
                    acquired = await _clientSlots.WaitAsync(100, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    ReleasePerIpSlot(perIpCounts, perIpGate, remoteIp);
                    try { client.Close(); } catch { }
                    break;
                }
                catch (ObjectDisposedException)
                {
                    ReleasePerIpSlot(perIpCounts, perIpGate, remoteIp);
                    try { client.Close(); } catch { }
                    break;
                }
                if (!acquired)
                {
                    ReleasePerIpSlot(perIpCounts, perIpGate, remoteIp);
                    try { client.Close(); } catch { }
                    continue;
                }

                int clientId = Interlocked.Increment(ref _clientIdSeq);
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool acceptedIntoActive = false;
                lock (_lifecycleLock)
                {
                    if (!ct.IsCancellationRequested && ReferenceEquals(_cts, serverCts))
                    {
                        _activeClients[clientId] = client;
                        Task clientTask = Task.Run(
                            () => HandleClientSafeAsync(clientId, client, remoteIp, perIpCounts, perIpGate, ct, registered.Task),
                            CancellationToken.None);
                        _clientTasks[clientId] = clientTask;
                        acceptedIntoActive = true;
                    }
                }
                registered.TrySetResult();
                if (!acceptedIntoActive)
                {
                    ReleasePerIpSlot(perIpCounts, perIpGate, remoteIp);
                    try { client.Close(); } catch { }
                    try { _clientSlots.Release(); } catch (ObjectDisposedException) { }
                    break;
                }
            }
        }
        finally
        {
            StoppedServerResources? detached = null;
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_cts, serverCts) || ReferenceEquals(_listener, listener))
                {
                    detached = DetachServerUnsafe();
                    // Avoid self-waiting on AcceptTask when tearing down from the accept loop itself.
                    detached.AcceptTask = null;
                    _pendingDrainTask = ScheduleDrainAndDispose(detached, _pendingDrainTask, disposeSemaphores: false);
                }
            }
            if (detached == null)
            {
                try { listener.Stop(); } catch { }
            }
        }
    }

    private async Task HandleClientSafeAsync(
        int clientId,
        TcpClient client,
        string remoteIp,
        Dictionary<string, int> perIpCounts,
        object perIpGate,
        CancellationToken ct,
        Task registeredTask)
    {
        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = SocketIoTimeoutMs;
            client.SendTimeout = SocketIoTimeoutMs;
            using NetworkStream stream = client.GetStream();
            bool sentResponse = await HandleHttpRequestAsync(stream, remoteIp, ct).ConfigureAwait(false);
            if (sentResponse && !ct.IsCancellationRequested)
            {
                await LingeringCloseDrainAsync(client, stream, ct).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Malformed or aborted peer sockets close cleanly without bringing down the listener.
        }
        finally
        {
            await registeredTask.ConfigureAwait(false);
            lock (_lifecycleLock)
            {
                _activeClients.TryRemove(clientId, out _);
                _clientTasks.TryRemove(clientId, out _);
            }
            ReleasePerIpSlot(perIpCounts, perIpGate, remoteIp);
            try { client.Close(); } catch { }
            try { _clientSlots.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static async Task LingeringCloseDrainAsync(TcpClient client, NetworkStream stream, CancellationToken ct)
    {
        // RFC 9112 §9.6 lingering close: send FIN and drain residual peer bytes briefly so closing does not emit TCP RST.
        const int DrainBudgetMs = 250;
        const int MaxDrainBytes = 4 * 1024 * 1024;
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return;
        }

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drainCts.CancelAfter(DrainBudgetMs);
        byte[] discard = new byte[8192];
        int totalDrained = 0;

        try
        {
            while (totalDrained < MaxDrainBytes)
            {
                int read = await stream.ReadAsync(discard, drainCts.Token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }
                totalDrained += read;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static readonly HashSet<string> PeerModSaveExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system.json",
        "system.sav",
        "save_system.json",
        "save_manifest.json",
        "hbox_localstorage.json",
        "global.rpgsave",
        "common.rpgsave",
        "config.rpgsave",
    };

    private static bool ValidateOpenModZipStream(FileStream modStream, CancellationToken ct)
    {
        modStream.Position = 0;
        if (!ModVfs.TryPreflightZipEntryCount(modStream, ModVfs.MaxZipEntriesPerArchive, out _, out Encoding zipEncoding))
        {
            return false;
        }
        ct.ThrowIfCancellationRequested();
        modStream.Position = 0;
        using var archive = new ZipArchive(modStream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: zipEncoding);
        if (archive.Entries.Count > ModVfs.MaxZipEntriesPerArchive)
        {
            return false;
        }
        int fileCount = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string fullName = entry.FullName;
            if (string.IsNullOrEmpty(fullName))
            {
                continue;
            }
            if (!ModVfs.IsSafeArchiveEntryPath(fullName, out string safePath))
            {
                return false;
            }
            if (fullName.EndsWith('/') || fullName.EndsWith('\\'))
            {
                continue;
            }
            string lower = safePath.ToLowerInvariant();
            int slash = lower.LastIndexOf('/');
            string fileName = slash >= 0 ? lower[(slash + 1)..] : lower;
            int dot = fileName.LastIndexOf('.');
            string ext = dot >= 0 ? fileName[dot..] : "";
            if (ext is ".sav" or ".rpgsave"
                || PeerModSaveExactFileNames.Contains(fileName)
                || (ext == ".json" && (fileName.StartsWith("save_", StringComparison.Ordinal)
                    || fileName.StartsWith("slot_", StringComparison.Ordinal))))
            {
                return false;
            }
            fileCount++;
        }
        return fileCount > 0;
    }

    private static bool HasZipFileMagic(string filePath)
    {
        try
        {
            Span<byte> hdr = stackalloc byte[4];
            using var fs = new FileStream(filePath, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite);
            if (fs.Read(hdr) < 4)
                return false;
            return hdr[0] == 0x50 && hdr[1] == 0x4B
                && ((hdr[2] == 0x03 && hdr[3] == 0x04)
                    || (hdr[2] == 0x05 && hdr[3] == 0x06)
                    || (hdr[2] == 0x07 && hdr[3] == 0x08));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ComputeFileSha256Hex(string filePath, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(filePath, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite, 65536);
        byte[] buf = new byte[65536];
        int read;
        while ((read = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buf, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    internal static bool IsNativeTransferableSaveFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains('\0'))
            return false;
        string lower = fileName.Trim().ToLowerInvariant();
        if (lower.EndsWith(".tmp", StringComparison.Ordinal)
            || lower.EndsWith(".bak", StringComparison.Ordinal)
            || lower == "bg_resume.json"
            || lower == "bg_resume.json.bak")
        {
            return false;
        }
        if (lower is "quicksave.json" or "system.json" or "system2.json")
            return true;
        if (lower.StartsWith("save_", StringComparison.Ordinal) && lower.EndsWith(".json", StringComparison.Ordinal) && lower.Length == 12)
        {
            return IsAsciiTwoDigitsRange1To99(lower.AsSpan(5, 2));
        }
        if (lower.StartsWith("save", StringComparison.Ordinal))
        {
            int extLen = lower.EndsWith(".jpeg", StringComparison.Ordinal) ? 5
                : lower.EndsWith(".jpg", StringComparison.Ordinal) ? 4
                : 0;
            if (extLen > 0)
            {
                ReadOnlySpan<char> digits = lower.AsSpan(4, lower.Length - 4 - extLen);
                return IsAsciiDigitsRange1To99(digits);
            }
        }
        return false;
    }

    private static bool IsAsciiTwoDigitsRange1To99(ReadOnlySpan<char> span)
    {
        if (span.Length != 2 || !char.IsAsciiDigit(span[0]) || !char.IsAsciiDigit(span[1]))
            return false;
        int val = (span[0] - '0') * 10 + (span[1] - '0');
        return val >= 1 && val <= 99;
    }

    private static bool IsAsciiDigitsRange1To99(ReadOnlySpan<char> span)
    {
        if (span.Length is < 1 or > 2)
            return false;
        int val = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiDigit(span[i]))
                return false;
            val = val * 10 + (span[i] - '0');
        }
        return val >= 1 && val <= 99;
    }

    private bool IsTokenExpiredUnsafe() =>
        _tokenIssuedAtTicksMs > 0 && System.Environment.TickCount64 - _tokenIssuedAtTicksMs >= TokenTtlMs;

    private void RotateTokenUnsafe()
    {
        _token = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000)
            .ToString("D6", CultureInfo.InvariantCulture);
        _tokenIssuedAtTicksMs = System.Environment.TickCount64;
        _consecutiveAuthFailures = 0;
    }

    private static bool IsTokenValid(string expected, string provided)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(provided))
        {
            return false;
        }

        byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }

    private static bool IsLoopbackAddress(string remoteIp)
    {
        if (!IPAddress.TryParse(remoteIp, out IPAddress? address))
        {
            return false;
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return IPAddress.IsLoopback(address);
    }
}

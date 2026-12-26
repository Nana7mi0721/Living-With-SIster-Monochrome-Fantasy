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
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _watchdogTask;
    private Task _pendingDrainTask = Task.CompletedTask;
    private string _token = "";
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
        }
        SetAllowLargeModUploads(isMod);
    }

    public int GetShareableModCount()
    {
        string modsDir;
        lock (_lifecycleLock)
        {
            modsDir = _modsDirectory;
        }
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            return 0;
        string fullRoot = Path.GetFullPath(modsDir);
        int count = 0;
        foreach (string leaf in CollectShareableModZipNames(fullRoot))
        {
            string fullPath = Path.GetFullPath(Path.Combine(fullRoot, leaf));
            if (!ImportStagingQueue.IsPathInsideDirectory(fullPath, fullRoot))
                continue;
            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0 || info.Length > MaxShareableModZipBytes)
                    continue;
                if (TryValidateShareableModZip(leaf, fullPath, info, requireSha256: false, CancellationToken.None, out _, out _))
                    count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
            }
        }
        return count;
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

    /// <summary>Staged ZIP ceiling for the active transfer mode; save mode must not accept Mod-sized archives.</summary>
    private long GetMaxZipBytesForCurrentMode()
    {
        bool isModMode;
        lock (_lifecycleLock)
        {
            isModMode = string.Equals(_transferMode, "mod", StringComparison.OrdinalIgnoreCase);
        }
        return LanUploadLimits.GetMaxZipBytes(isModMode);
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
            try
            {
                if (!TryBindBestListener(out listener, out int boundPort, out string errorCode, out string bindError)
                    || listener == null)
                {
                    LastError = bindError;
                    return BuildStartFailureResult(LastError, errorCode);
                }

                string token = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000)
                    .ToString("D6", CultureInfo.InvariantCulture);

                var cts = new CancellationTokenSource();
                _listener = listener;
                _cts = cts;
                _port = boundPort;
                _token = token;
                _resolvedStagingRoot = _stagingQueue.GetStagingRoot();
                TouchActivity();

                var perIpCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                var perIpGate = new object();
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts, perIpCounts, perIpGate));
                _watchdogTask = Task.Run(() => WatchdogLoopAsync(cts.Token));

                List<(string Ip, string Source)> candidates = GetEffectiveLanCandidatesUnsafe();
                var allUrls = new Godot.Collections.Array();
                var urlSources = new Godot.Collections.Array();
                foreach ((string ip, string source) in candidates)
                {
                    allUrls.Add($"http://{ip}:{boundPort}/?token={token}");
                    urlSources.Add(source);
                }
                string primaryUrl = allUrls.Count > 0 ? allUrls[0].AsString() : "";
                string primarySource = urlSources.Count > 0 ? urlSources[0].AsString() : "none";

                return new Godot.Collections.Dictionary
                {
                    ["ok"] = true,
                    ["url"] = primaryUrl,
                    ["token"] = token,
                    ["port"] = boundPort,
                    ["all_urls"] = allUrls,
                    ["url_sources"] = urlSources,
                    ["has_lan_ip"] = !string.IsNullOrEmpty(primaryUrl),
                    ["lan_source"] = primarySource,
                    ["error_code"] = "",
                    ["error"] = "",
                };
            }
            catch (SocketException ex)
            {
                StoppedServerResources res = DetachServerUnsafe();
                try { listener?.Stop(); } catch { }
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
                _pendingDrainTask = ScheduleDrainAndDispose(res, _pendingDrainTask, disposeSemaphores: false);
                LastError = $"无法启动局域网上传服务: {PathRedactor.Redact(ex.Message)}";
                return BuildStartFailureResult(LastError, "START_FAILED");
            }
        }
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

    private static bool TryBindBestListener(
        out TcpListener? listener,
        out int boundPort,
        out string errorCode,
        out string errorMessage)
    {
        listener = null;
        boundPort = 0;
        errorCode = "";
        errorMessage = "";

        SocketException? lastSocketEx = null;
        for (int i = 0; i <= (ScanPortEnd - ScanPortStart) + 1; i++)
        {
            int candidatePort = i <= (ScanPortEnd - ScanPortStart) ? ScanPortStart + i : 0;
            if (TryBindSinglePort(candidatePort, out TcpListener? cand, out SocketException? sockEx) && cand != null)
            {
                listener = cand;
                boundPort = ((IPEndPoint)cand.LocalEndpoint).Port;
                return true;
            }
            if (sockEx != null)
            {
                lastSocketEx = sockEx;
                if (IsAccessDeniedSocketError(sockEx))
                {
                    errorCode = "EACCES";
                    errorMessage = "缺少网络监听权限（EACCES），请确认已授予 INTERNET 网络权限";
                    return false;
                }
            }
        }

        errorCode = "BIND_FAILED";
        errorMessage = lastSocketEx != null
            ? $"无法启动局域网上传服务（端口绑定失败）: {lastSocketEx.Message}"
            : "无法启动局域网上传服务（端口绑定失败）";
        return false;
    }

    private static bool TryBindSinglePort(int port, out TcpListener? listener, out SocketException? socketError)
    {
        listener = null;
        socketError = null;

        TcpListener? dualCandidate = null;
        try
        {
            dualCandidate = TcpListener.Create(port);
            dualCandidate.Server.DualMode = true;
            if (OperatingSystem.IsWindows())
            {
                dualCandidate.Server.ExclusiveAddressUse = true;
            }
            else
            {
                dualCandidate.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            dualCandidate.Start();
            listener = dualCandidate;
            return true;
        }
        catch (SocketException ex)
        {
            try { dualCandidate?.Stop(); } catch { }
            socketError = ex;
            if (IsAccessDeniedSocketError(ex) || ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException)
        {
            try { dualCandidate?.Stop(); } catch { }
        }

        TcpListener? v4Candidate = null;
        try
        {
            v4Candidate = new TcpListener(IPAddress.Any, port);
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
        public Task? AcceptTask;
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
            AcceptTask = _acceptTask,
            WatchdogTask = _watchdogTask,
            Clients = new List<TcpClient>(_activeClients.Values).ToArray(),
            ClientTasks = new List<Task>(_clientTasks.Values).ToArray(),
        };

        _cts = null;
        _listener = null;
        _acceptTask = null;
        _watchdogTask = null;
        _port = 0;
        _token = "";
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
        foreach (TcpClient c in res.Clients)
        {
            try { c.Close(); } catch { }
        }

        return res;
    }

    private Task ScheduleDrainAndDispose(StoppedServerResources res, Task priorDrainTask, bool disposeSemaphores)
    {
        var toWait = new List<Task>(res.ClientTasks.Length + 3);
        if (!priorDrainTask.IsCompleted) toWait.Add(priorDrainTask);
        if (res.AcceptTask != null) toWait.Add(res.AcceptTask);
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

    private void TouchActivity()
    {
        Interlocked.Exchange(ref _lastActivityTicksMs, System.Environment.TickCount64);
    }

    private void CheckIdleTimeout()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        long timeoutMs = Interlocked.Read(ref _idleTimeoutMs);
        long lastMs = Interlocked.Read(ref _lastActivityTicksMs);
        long nowMs = System.Environment.TickCount64;
        if (nowMs - lastMs < timeoutMs)
        {
            return;
        }

        StoppedServerResources? stopped = null;
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _listener == null || _cts == null || _cts.IsCancellationRequested)
            {
                return;
            }
            long recheckLast = Interlocked.Read(ref _lastActivityTicksMs);
            long recheckNow = System.Environment.TickCount64;
            if (recheckNow - recheckLast >= Interlocked.Read(ref _idleTimeoutMs))
            {
                _timedOut = true;
                stopped = DetachServerUnsafe();
                // Called from WatchdogLoopAsync or caller thread; avoid self-waiting on WatchdogTask.
                stopped.WatchdogTask = null;
                _pendingDrainTask = ScheduleDrainAndDispose(stopped, _pendingDrainTask, disposeSemaphores: false);
            }
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                CheckIdleTimeout();
            }
        }
        catch (OperationCanceledException)
        {
        }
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

    private void DispatchFastReject(TcpClient client, int statusCode, long retryAfterMs, CancellationToken ct)
    {
        bool acquired;
        try
        {
            acquired = _fastRejectSlots.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            try { client.Close(); } catch { }
            return;
        }
        if (!acquired)
        {
            try { client.Close(); } catch { }
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                client.NoDelay = true;
                client.SendTimeout = 1000;
                using NetworkStream stream = client.GetStream();
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeCts.CancelAfter(1000);
                if (statusCode == 429)
                {
                    await WriteRateLimitResponseAsync(stream, json: false, retryAfterMs, writeCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await WriteTextResponseAsync(stream, 503, "Service Unavailable", "503 Service Unavailable: 同一设备并发连接数过多", writeCts.Token).ConfigureAwait(false);
                }
                try
                {
                    client.Client.Shutdown(SocketShutdown.Send);
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    drainCts.CancelAfter(50);
                    byte[] discard = new byte[1024];
                    await stream.ReadAsync(discard, drainCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
                {
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                try { client.Close(); } catch { }
                try { _fastRejectSlots.Release(); } catch (ObjectDisposedException) { }
            }
        }, CancellationToken.None);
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

    private async Task<bool> HandleHttpRequestAsync(NetworkStream stream, string remoteIp, CancellationToken ct)
    {
        byte[] headerBuf = new byte[MaxHeaderBytes];
        (int filled, int headerEnd) = await ReadHttpHeadersAsync(stream, headerBuf, ct).ConfigureAwait(false);
        if (filled < 0)
        {
            return false;
        }

        if (headerEnd < 0)
        {
            await WriteTextResponseAsync(stream, 431, "Request Header Fields Too Large", "请求头过大", ct).ConfigureAwait(false);
            return true;
        }

        string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
        int bodyOffset = headerEnd + 4;
        var initialBody = new ArraySegment<byte>(headerBuf, bodyOffset, filled - bodyOffset);

        if (!TryParseHttpHeaders(headerText, out string method, out string path, out string queryToken, out string rawQuery, out Dictionary<string, string> headers))
        {
            await WriteTextResponseAsync(stream, 400, "Bad Request", "HTTP 请求格式无效", ct).ConfigureAwait(false);
            return true;
        }

        if ((string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            && (string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/apple-touch-icon", StringComparison.OrdinalIgnoreCase)))
        {
            await WriteNoContentResponseAsync(stream, ct).ConfigureAwait(false);
            return true;
        }

        bool isUploadPath = string.Equals(path, "/upload", StringComparison.Ordinal);
        bool isMetaPath = string.Equals(path, "/api/meta", StringComparison.Ordinal);
        bool isPullPath = string.Equals(path, "/api/pull/saves.zip", StringComparison.Ordinal);
        bool isPeerModsPath = string.Equals(path, "/api/peer/mods", StringComparison.Ordinal);
        bool isPeerModsDownloadPath = string.Equals(path, "/api/peer/mods/download", StringComparison.Ordinal);
        bool isApiPath = isUploadPath || isMetaPath || isPullPath || isPeerModsPath || isPeerModsDownloadPath;
        string headerToken = headers.TryGetValue("X-Upload-Token", out string? hdrToken) && !string.IsNullOrEmpty(hdrToken)
            ? hdrToken
            : (headers.TryGetValue("X-Pairing-Pin", out string? pinToken) ? pinToken : "");
        string providedToken = isApiPath
            ? headerToken
            : (!string.IsNullOrEmpty(queryToken) ? queryToken : headerToken);

        string activeToken;
        lock (_lifecycleLock)
        {
            activeToken = _token;
        }

        long remainingLockoutMs = _authFailures.RemainingLockoutMs(remoteIp);
        if (remainingLockoutMs > 0)
        {
            await WriteRateLimitResponseAsync(stream, isApiPath, remainingLockoutMs, ct).ConfigureAwait(false);
            return true;
        }

        if (!IsTokenValid(activeToken, providedToken))
        {
            AuthFailureResult failure = _authFailures.RegisterFailure(remoteIp);
            if (failure.Locked)
            {
                await WriteRateLimitResponseAsync(stream, isApiPath, failure.RetryAfterMs, ct).ConfigureAwait(false);
                return true;
            }
            if (!IsLoopbackAddress(remoteIp))
            {
                try { await Task.Delay(AuthFailureDelayMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            if (isApiPath)
            {
                await WriteJsonResponseAsync(stream, 403, "Forbidden", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "配对码无效或已过期",
                }, ct).ConfigureAwait(false);
            }
            else
            {
                await WriteTextResponseAsync(stream, 403, "Forbidden", "403 Forbidden: 上传口令无效或已过期", ct).ConfigureAwait(false);
            }
            return true;
        }

        _authFailures.Reset(remoteIp);
        TouchActivity();

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && string.Equals(path, "/", StringComparison.Ordinal))
        {
            long maxZipMiB = Interlocked.Read(ref _maxHttpRequestBytes) > DefaultMaxHttpRequestBytes ? 512 : 128;
            bool isModMode;
            lock (_lifecycleLock)
            {
                isModMode = string.Equals(_transferMode, "mod", StringComparison.OrdinalIgnoreCase);
            }
            string html = BuildUploadPageHtml(activeToken, maxZipMiB, isModMode || maxZipMiB > 128);
            await WriteHtmlResponseAsync(stream, 200, "OK", html, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && isUploadPath)
        {
            await HandleUploadPostAsync(stream, headers, initialBody, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isMetaPath)
        {
            await HandlePeerMetaGetAsync(stream, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isPullPath)
        {
            await HandlePullSavesZipGetAsync(stream, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isPeerModsPath)
        {
            await HandlePeerModsListGetAsync(stream, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isPeerModsDownloadPath)
        {
            await HandlePeerModDownloadGetAsync(stream, rawQuery, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(path, "/", StringComparison.Ordinal) || isApiPath)
        {
            await WriteTextResponseAsync(stream, 405, "Method Not Allowed", "不支持的请求方法", ct).ConfigureAwait(false);
            return true;
        }

        await WriteTextResponseAsync(stream, 404, "Not Found", "404 Not Found", ct).ConfigureAwait(false);
        return true;
    }

    private async Task HandleUploadPostAsync(
        NetworkStream stream,
        Dictionary<string, string> headers,
        ArraySegment<byte> initialBody,
        CancellationToken ct)
    {
        if (!headers.TryGetValue("Content-Type", out string? contentType)
            || !TryExtractMultipartBoundary(contentType, out string boundary))
        {
            await WriteJsonResponseAsync(stream, 400, "Bad Request", new LanUploadResponseDto
            {
                Ok = false,
                Error = "必须使用 multipart/form-data 上传并携带有效的 boundary",
            }, ct).ConfigureAwait(false);
            return;
        }

        bool isChunked = headers.TryGetValue("Transfer-Encoding", out string? te)
            && te.Contains("chunked", StringComparison.OrdinalIgnoreCase);

        long contentLength = -1;
        if (!isChunked)
        {
            if (!headers.TryGetValue("Content-Length", out string? lenHeader)
                || !long.TryParse(lenHeader, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength)
                || contentLength < 0)
            {
                await WriteJsonResponseAsync(stream, 411, "Length Required", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "缺少有效的 Content-Length",
                }, ct).ConfigureAwait(false);
                return;
            }

            long maxRequestBytes = Interlocked.Read(ref _maxHttpRequestBytes);
            if (contentLength > maxRequestBytes)
            {
                await WriteJsonResponseAsync(stream, 413, "Content Too Large", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "上传总大小超出服务器允许上限",
                }, ct).ConfigureAwait(false);
                return;
            }
        }

        string stagingRoot;
        lock (_lifecycleLock)
        {
            stagingRoot = _resolvedStagingRoot;
        }
        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            stagingRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "lwsmf_import_staging"));
        }
        long preflightBytes = contentLength > 0 ? contentLength : 0L;
        long preflightFloor = isChunked
            ? ImportStagingQueue.UnknownLengthDiskFloorBytes
            : 4096L;
        if (!ImportStagingQueue.TryCheckDiskSpace(stagingRoot, preflightBytes, out _, out string spaceErr, preflightFloor))
        {
            await WriteJsonResponseAsync(stream, 507, "Insufficient Storage", new LanUploadResponseDto
            {
                Ok = false,
                Error = spaceErr,
            }, ct).ConfigureAwait(false);
            return;
        }

        long maxRequestBytesLimit = Interlocked.Read(ref _maxHttpRequestBytes);
        TimeSpan uploadTotalTimeout = TimeSpan.FromSeconds(
            maxRequestBytesLimit > DefaultMaxHttpRequestBytes ? 600 : MaxChunkedUploadTotalSeconds);
        // Account bytes and advance idle activity strictly once at the bodyStream layer
        // so slow-but-healthy large uploads are neither double-counted nor starved of TouchActivity.
        var throughputWatchdog = new LanUploadThroughputWatchdog(
            MinUploadThroughputWindowMs,
            MinUploadThroughputBytesPerWindow,
            onWindowAdvanced: TouchActivity);
        using Stream bodyStream = isChunked
            ? new ChunkedHttpBodyStream(stream, initialBody, maxRequestBytesLimit, uploadTotalTimeout, throughputWatchdog)
            : new LanBoundedHttpBodyStream(stream, initialBody, contentLength, uploadTotalTimeout, throughputWatchdog);

        string batchId = Guid.NewGuid().ToString("N");
        string batchDir = Path.GetFullPath(Path.Combine(stagingRoot, batchId));
        var stagedFiles = new List<ImportBatchFilePayload>();
        var warnings = new List<string>();
        int nonFileFields = 0;
        bool committed = false;
        StagingBatchLease? batchLease = null;

        try
        {
            StagingOperationResult leaseRes = ImportStagingQueue.TryAcquireBatchLease(stagingRoot, batchId, out batchLease);
            if (!leaseRes.Ok || batchLease == null)
            {
                throw new UploadRejectException(leaseRes.RecommendedHttpStatus, leaseRes.RecommendedHttpReason, leaseRes.Error);
            }

            var reader = new MultipartStreamReader(bodyStream, boundary, touchActivity: null, throughputWatchdog: null);
            if (!reader.MoveToFirstPart())
            {
                throw new UploadRejectException(400, "Bad Request", "未解析到有效的 multipart 数据");
            }

            while (reader.HasCurrentPart)
            {
                ct.ThrowIfCancellationRequested();
                TouchActivity();

                Dictionary<string, string> partHeaders = reader.ReadPartHeaders(MaxPartHeaderBytes);
                partHeaders.TryGetValue("Content-Disposition", out string? disp);
                partHeaders.TryGetValue("Content-Type", out string? partMime);

                if (!TryParseContentDisposition(disp, out bool hasFilename, out string rawFileName))
                {
                    throw new UploadRejectException(400, "Bad Request", "缺少有效的 Content-Disposition 头");
                }

                if (!hasFilename)
                {
                    nonFileFields++;
                    if (nonFileFields > MaxNonFileMultipartFields)
                    {
                        throw new UploadRejectException(400, "Bad Request", $"非文件表单字段数量超过上限（{MaxNonFileMultipartFields}）");
                    }
                    reader.DrainCurrentPart(MaxFormFieldBytes);
                }
                else if (rawFileName.Length == 0)
                {
                    nonFileFields++;
                    if (nonFileFields > MaxNonFileMultipartFields)
                    {
                        throw new UploadRejectException(400, "Bad Request", $"非文件表单字段数量超过上限（{MaxNonFileMultipartFields}）");
                    }
                    reader.DrainCurrentPart(1024);
                }
                else
                {
                    if (stagedFiles.Count >= ImportStagingQueue.MaxFilesPerBatch)
                    {
                        throw new UploadRejectException(400, "Bad Request", $"单批次最多只能上传 {ImportStagingQueue.MaxFilesPerBatch} 个文件");
                    }

                    if (!ImportStagingQueue.TrySanitizeFileName(rawFileName, out string safeName, out string nameErr))
                    {
                        throw new UploadRejectException(400, "Bad Request", nameErr);
                    }

                    using Stream partStream = reader.OpenPartBodyStream();
                    StagingOperationResult stageRes = ImportStagingQueue.StageStreamWithResult(
                        partStream,
                        stagingRoot,
                        batchId,
                        safeName,
                        string.IsNullOrWhiteSpace(partMime) ? "application/octet-stream" : partMime,
                        -1,
                        GetMaxZipBytesForCurrentMode());
                    if (!stageRes.Ok || stageRes.StagedFile == null)
                    {
                        throw new UploadRejectException(stageRes.RecommendedHttpStatus, stageRes.RecommendedHttpReason, stageRes.Error);
                    }
                    ImportBatchFilePayload stagedFile = stageRes.StagedFile;

                    if (stagedFile.DetectedMagic == "unknown")
                    {
                        warnings.Add($"文件 {stagedFile.DisplayName} 未匹配到已知存档魔数，将在导入向导中二次核验。");
                    }
                    stagedFiles.Add(stagedFile);
                }

                if (!reader.AdvanceAfterPartEnd())
                {
                    break;
                }
            }

            if (stagedFiles.Count == 0)
            {
                throw new UploadRejectException(400, "Bad Request", "未收到任何有效存档文件");
            }

            var batch = new ImportBatchPayload
            {
                SchemaVersion = ImportStagingQueue.CurrentSchemaVersion,
                BatchId = batchId,
                Source = "lan_http_upload",
                TimestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Files = stagedFiles,
                Warnings = warnings,
            };

            StagingOperationResult enqueueRes = _stagingQueue.EnqueueBatchWithResult(batch, stagingRoot);
            if (!enqueueRes.Ok)
            {
                throw new UploadRejectException(enqueueRes.RecommendedHttpStatus, enqueueRes.RecommendedHttpReason, enqueueRes.Error);
            }
            committed = true;

            _completedBatches.Enqueue(batch);
            Interlocked.Increment(ref _uploadedCount);
            TouchActivity();

            await WriteJsonResponseAsync(stream, 200, "OK", new LanUploadResponseDto
            {
                Ok = true,
                BatchId = batchId,
                FileCount = stagedFiles.Count,
                Error = "",
                Warnings = warnings,
            }, ct).ConfigureAwait(false);
        }
        catch (UploadRejectException ex)
        {
            await WriteJsonResponseAsync(stream, ex.StatusCode, ex.ReasonPhrase, new LanUploadResponseDto
            {
                Ok = false,
                Error = PathRedactor.Redact(ex.Message),
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            await WriteJsonResponseAsync(stream, 400, "Bad Request", new LanUploadResponseDto
            {
                Ok = false,
                Error = $"上传数据中断或格式无效: {PathRedactor.Redact(ex.Message)}",
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!committed)
            {
                CleanupPartialBatchDir(batchDir, stagingRoot);
            }
            batchLease?.Dispose();
        }
    }

    private async Task HandlePeerMetaGetAsync(NetworkStream stream, CancellationToken ct)
    {
        string saveDir;
        string modsDir;
        string deviceName;
        string platform;
        string appVersion;
        lock (_lifecycleLock)
        {
            saveDir = _saveDirectory;
            modsDir = _modsDirectory;
            deviceName = _deviceName;
            platform = _platform;
            appVersion = _appVersion;
        }

        List<string> files = CollectNativeTransferableSaveFileNames(saveDir);
        int slotCount = CountSlotSaveFiles(files);
        int modCount = CollectShareableModZipNames(modsDir).Count;
        var dto = new LanPeerMetaDto
        {
            Ok = true,
            DeviceName = string.IsNullOrEmpty(deviceName)
                ? LanPeerDiscoveryProtocol.BuildDefaultDeviceName(platform, "")
                : deviceName,
            Platform = string.IsNullOrEmpty(platform) ? "desktop" : platform,
            SaveCount = slotCount > 0 ? slotCount : files.Count,
            ModCount = modCount,
            Files = files,
            Version = appVersion,
        };
        await WriteMetaJsonResponseAsync(stream, dto, ct).ConfigureAwait(false);
    }

    private async Task HandlePeerModsListGetAsync(NetworkStream stream, CancellationToken ct)
    {
        bool acquiredPullSlot;
        try
        {
            acquiredPullSlot = _pullSlots.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!acquiredPullSlot)
        {
            await WriteJsonResponseAsync(stream, 503, "Service Unavailable", new LanUploadResponseDto
            {
                Ok = false,
                Error = "当前已有过多设备正在读取 Mod 列表，请稍后重试",
            }, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            string modsDir;
            string deviceName;
            string platform;
            lock (_lifecycleLock)
            {
                modsDir = _modsDirectory;
                deviceName = _deviceName;
                platform = _platform;
            }

            List<LanPeerModItemDto> items;
            using (var listCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                listCts.CancelAfter(PeerModsListTimeoutMs);
                try
                {
                    items = BuildShareableModList(modsDir, listCts.Token, out HashSet<string> visitedLeaves);
                    EvictStaleModMetaCache(visitedLeaves);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await WriteJsonResponseAsync(stream, 503, "Service Unavailable", new LanUploadResponseDto
                    {
                        Ok = false,
                        Error = "生成 Mod 列表超时，请稍后重试",
                    }, ct).ConfigureAwait(false);
                    return;
                }
            }
            var dto = new LanPeerModListDto
            {
                Ok = true,
                DeviceName = string.IsNullOrEmpty(deviceName)
                    ? LanPeerDiscoveryProtocol.BuildDefaultDeviceName(platform, "")
                    : deviceName,
                Platform = string.IsNullOrEmpty(platform) ? "desktop" : platform,
                Mods = items,
                Error = "",
            };
            await WriteModListJsonResponseAsync(stream, dto, ct).ConfigureAwait(false);
        }
        finally
        {
            try { _pullSlots.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Drop cached metadata for archives that were deleted or renamed since the last listing and enforce cache budget.</summary>
    private void EvictStaleModMetaCache(HashSet<string> liveLeaves)
    {
        foreach (string key in _modMetaCache.Keys)
        {
            if (!liveLeaves.Contains(key))
            {
                _modMetaCache.TryRemove(key, out _);
            }
        }
        TrimModMetaCacheBudget();
    }

    private void TrimModMetaCacheBudget()
    {
        if (_modMetaCache.Count <= MaxModMetaCacheEntries)
        {
            return;
        }
        int toRemove = _modMetaCache.Count - MaxModMetaCacheEntries;
        foreach (string key in _modMetaCache.Keys)
        {
            if (toRemove <= 0)
            {
                break;
            }
            if (_modMetaCache.TryRemove(key, out _))
            {
                toRemove--;
            }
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

    private async Task HandlePeerModDownloadGetAsync(NetworkStream stream, string rawQuery, CancellationToken ct)
    {
        string modsDir;
        lock (_lifecycleLock)
        {
            modsDir = _modsDirectory;
        }

        string requestedName = LanHttpRequestParser.ExtractQueryParam(rawQuery, "name").Trim();
        if (!LanPeerDiscoveryProtocol.IsSafePeerModLeafName(requestedName))
        {
            await WriteJsonResponseAsync(stream, 400, "Bad Request", new LanUploadResponseDto
            {
                Ok = false,
                Error = "Mod 文件名非法或包含路径穿越字符",
            }, ct).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
        {
            await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
            {
                Ok = false,
                Error = "对方未配置可分享的 Mod 目录",
            }, ct).ConfigureAwait(false);
            return;
        }

        string fullModsDir = Path.GetFullPath(modsDir);
        string candidatePath = Path.GetFullPath(Path.Combine(fullModsDir, requestedName));
        if (!ImportStagingQueue.IsPathInsideDirectory(candidatePath, fullModsDir))
        {
            await WriteJsonResponseAsync(stream, 400, "Bad Request", new LanUploadResponseDto
            {
                Ok = false,
                Error = "拒绝访问 Mod 目录外的文件",
            }, ct).ConfigureAwait(false);
            return;
        }

        bool acquiredPullSlot;
        try
        {
            acquiredPullSlot = _pullSlots.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!acquiredPullSlot)
        {
            await WriteJsonResponseAsync(stream, 503, "Service Unavailable", new LanUploadResponseDto
            {
                Ok = false,
                Error = "当前已有过多设备正在拉取文件，请稍后重试",
            }, ct).ConfigureAwait(false);
            return;
        }

        FileStream? modStream = null;
        var responseCommitState = new LanResponseCommitState();
        try
        {
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(candidatePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "未找到指定的 Mod 压缩包",
                }, ct).ConfigureAwait(false);
                return;
            }
            if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
            {
                await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "未找到指定的 Mod 压缩包",
                }, ct).ConfigureAwait(false);
                return;
            }

            // Open a single read-locked handle and perform size, magic, archive validation, and streaming against it.
            modStream = new FileStream(candidatePath, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            long openLength = modStream.Length;
            if (openLength <= 0 || openLength > MaxShareableModZipBytes)
            {
                responseCommitState.MarkCommitted();
                await WriteJsonResponseAsync(stream, 413, "Content Too Large", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "目标 Mod 压缩包体积超出 512 MiB 上限",
                }, ct).ConfigureAwait(false);
                return;
            }

            byte[] hdr = new byte[4];
            int hdrRead = await modStream.ReadAsync(hdr.AsMemory(0, 4), ct).ConfigureAwait(false);
            bool validMagic = hdrRead == 4 && hdr[0] == 0x50 && hdr[1] == 0x4B
                && ((hdr[2] == 0x03 && hdr[3] == 0x04)
                    || (hdr[2] == 0x05 && hdr[3] == 0x06)
                    || (hdr[2] == 0x07 && hdr[3] == 0x08));
            if (!validMagic)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "目标文件不是有效的 .zip 压缩包",
                }, ct).ConfigureAwait(false);
                return;
            }

            bool validArchive;
            try
            {
                validArchive = ValidateOpenModZipStream(modStream, ct);
            }
            catch (InvalidDataException)
            {
                validArchive = false;
            }
            if (!validArchive)
            {
                await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "未找到指定的 Mod 压缩包",
                }, ct).ConfigureAwait(false);
                return;
            }

            modStream.Position = 0;
            TouchActivity();
            await WriteFileDownloadResponseAsync(
                stream,
                requestedName,
                modStream,
                openLength,
                ct,
                TouchActivity,
                responseCommitState.MarkCommitted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A committed 200 response must never be followed by a second status line on the same stream.
            if (!responseCommitState.CanWriteErrorResponse)
            {
                return;
            }
            await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
            {
                Ok = false,
                Error = "目标 Mod 文件不可访问",
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (modStream != null)
            {
                await modStream.DisposeAsync().ConfigureAwait(false);
            }
            try { _pullSlots.Release(); } catch (ObjectDisposedException) { }
        }
    }

    internal static List<string> CollectShareableModZipNames(string modsDir)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            return names;
        try
        {
            string fullRoot = Path.GetFullPath(modsDir);
            foreach (string fullPath in Directory.EnumerateFiles(fullRoot))
            {
                if (names.Count >= MaxShareableModsCount)
                    break;
                string leaf = Path.GetFileName(fullPath);
                if (!LanPeerDiscoveryProtocol.IsSafePeerModLeafName(leaf))
                    continue;
                if (!ImportStagingQueue.IsPathInsideDirectory(fullPath, fullRoot))
                    continue;
                var info = new FileInfo(fullPath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (info.Length <= 0 || info.Length > MaxShareableModZipBytes)
                    continue;
                if (!HasZipFileMagic(fullPath))
                    continue;
                names.Add(leaf);
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return names;
    }

    private List<LanPeerModItemDto> BuildShareableModList(string modsDir, CancellationToken ct, out HashSet<string> visitedLeaves)
    {
        var list = new List<LanPeerModItemDto>();
        visitedLeaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            return list;
        string fullRoot = Path.GetFullPath(modsDir);
        foreach (string leaf in CollectShareableModZipNames(fullRoot))
        {
            ct.ThrowIfCancellationRequested();
            visitedLeaves.Add(leaf);
            string fullPath = Path.GetFullPath(Path.Combine(fullRoot, leaf));
            if (!ImportStagingQueue.IsPathInsideDirectory(fullPath, fullRoot))
                continue;
            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0 || info.Length > MaxShareableModZipBytes)
                    continue;
                if (!TryValidateShareableModZip(leaf, fullPath, info, requireSha256: true, ct, out string sha, out bool hasScripts))
                    continue;
                list.Add(new LanPeerModItemDto
                {
                    Name = leaf,
                    SizeBytes = info.Length,
                    Sha256 = sha,
                    HasScripts = hasScripts,
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
            }
        }
        return list;
    }

    private bool TryValidateShareableModZip(
        string leaf,
        string fullPath,
        FileInfo info,
        bool requireSha256,
        CancellationToken ct,
        out string sha256,
        out bool hasScripts)
    {
        sha256 = "";
        hasScripts = false;
        long writeTicks = info.LastWriteTimeUtc.Ticks;
        if (_modMetaCache.TryGetValue(leaf, out var cached)
            && cached.Length == info.Length
            && cached.LastWriteTicks == writeTicks)
        {
            sha256 = cached.Sha256;
            hasScripts = cached.HasScripts;
            return true;
        }

        ct.ThrowIfCancellationRequested();
        ModZipInspectionResult inspect = ModVfs.InspectZipArchive(fullPath);
        ct.ThrowIfCancellationRequested();
        if (!inspect.Ok || inspect.HasSaveSignature)
        {
            _modMetaCache.TryRemove(leaf, out _);
            return false;
        }

        hasScripts = inspect.HasScriptChanges;
        if (requireSha256)
        {
            sha256 = ComputeFileSha256Hex(fullPath, ct);
            if (!_modMetaCache.ContainsKey(leaf) && _modMetaCache.Count >= MaxModMetaCacheEntries)
            {
                TrimModMetaCacheBudget();
            }
            _modMetaCache[leaf] = (info.Length, writeTicks, sha256, hasScripts);
        }
        return true;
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

    private async Task HandlePullSavesZipGetAsync(NetworkStream stream, CancellationToken ct)
    {
        string saveDir;
        string stagingRoot;
        lock (_lifecycleLock)
        {
            saveDir = _saveDirectory;
            stagingRoot = _resolvedStagingRoot;
        }
        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            stagingRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "lwsmf_import_staging"));
        }

        if (string.IsNullOrWhiteSpace(saveDir) || !Directory.Exists(saveDir))
        {
            await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
            {
                Ok = false,
                Error = "对方未配置可同步的存档目录",
            }, ct).ConfigureAwait(false);
            return;
        }

        List<string> files = CollectNativeTransferableSaveFileNames(saveDir);
        if (files.Count == 0)
        {
            await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
            {
                Ok = false,
                Error = "对方当前暂无可同步的存档文件",
            }, ct).ConfigureAwait(false);
            return;
        }

        string pullTempDir = ImportStagingQueue.GetPullTempDirectory(stagingRoot);
        long estimatedPullBytes = EstimateTransferableSaveBytes(saveDir, files);
        if (!ImportStagingQueue.TryCheckDiskSpace(
            pullTempDir,
            estimatedPullBytes,
            out _,
            out string spaceErr,
            ImportStagingQueue.MinimumDiskHeadroomBytes))
        {
            await WriteJsonResponseAsync(stream, 507, "Insufficient Storage", new LanUploadResponseDto
            {
                Ok = false,
                Error = spaceErr,
            }, ct).ConfigureAwait(false);
            return;
        }

        bool acquiredPullSlot;
        try
        {
            acquiredPullSlot = _pullSlots.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!acquiredPullSlot)
        {
            await WriteJsonResponseAsync(stream, 503, "Service Unavailable", new LanUploadResponseDto
            {
                Ok = false,
                Error = "当前已有过多设备正在拉取存档，请稍后重试",
            }, ct).ConfigureAwait(false);
            return;
        }

        string tempZipPath = "";
        try
        {
            long zipLength;
            try
            {
                if (!BuildNativeSavesZipToTempFile(saveDir, files, pullTempDir, ct, TouchActivity, out tempZipPath, out zipLength) || zipLength <= 0)
                {
                    await WriteJsonResponseAsync(stream, 404, "Not Found", new LanUploadResponseDto
                    {
                        Ok = false,
                        Error = "对方当前暂无可同步的存档文件",
                    }, ct).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                await WriteJsonResponseAsync(stream, 500, "Internal Server Error", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = $"打包存档失败: {PathRedactor.Redact(ex.Message)}",
                }, ct).ConfigureAwait(false);
                return;
            }

            TouchActivity();
            await WriteFileDownloadResponseAsync(stream, "lwsmf_lan_saves.zip", tempZipPath, zipLength, ct, TouchActivity).ConfigureAwait(false);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempZipPath))
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            }
            try
            {
                if (Directory.Exists(pullTempDir))
                {
                    using var entries = Directory.EnumerateFileSystemEntries(pullTempDir).GetEnumerator();
                    if (!entries.MoveNext())
                    {
                        Directory.Delete(pullTempDir, recursive: false);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            try { _pullSlots.Release(); } catch (ObjectDisposedException) { }
        }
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

    internal static List<string> CollectNativeTransferableSaveFileNames(string saveDir)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(saveDir) || !Directory.Exists(saveDir))
            return names;
        try
        {
            foreach (string fullPath in Directory.EnumerateFiles(saveDir))
            {
                string leaf = Path.GetFileName(fullPath);
                if (!IsNativeTransferableSaveFileName(leaf))
                    continue;
                var info = new FileInfo(fullPath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (info.Length <= 0 || info.Length > MaxPullSingleEntryBytes)
                    continue;
                names.Add(leaf);
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return names;
    }

    private static int CountSlotSaveFiles(List<string> fileNames)
    {
        int count = 0;
        foreach (string name in fileNames)
        {
            string lower = name.ToLowerInvariant();
            if (lower == "quicksave.json" || (lower.StartsWith("save_", StringComparison.Ordinal) && lower.EndsWith(".json", StringComparison.Ordinal)))
                count++;
        }
        return count;
    }

    private static long EstimateTransferableSaveBytes(string saveDir, List<string> fileNames)
    {
        long total = 0;
        string fullRoot = Path.GetFullPath(saveDir);
        foreach (string leaf in fileNames)
        {
            string fullPath = Path.GetFullPath(Path.Combine(fullRoot, leaf));
            if (!ImportStagingQueue.IsPathInsideDirectory(fullPath, fullRoot))
                continue;
            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0)
                    continue;
                total = Math.Min(MaxPullTotalArchiveBytes, total + info.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return total;
    }

    private static bool BuildNativeSavesZipToTempFile(
        string saveDir,
        List<string> fileNames,
        string pullTempDir,
        CancellationToken ct,
        Action? touchActivity,
        out string tempZipPath,
        out long zipLength)
    {
        tempZipPath = "";
        zipLength = 0;
        string fullRoot = Path.GetFullPath(saveDir);
        string tempDir = !string.IsNullOrWhiteSpace(pullTempDir)
            ? Path.GetFullPath(pullTempDir)
            : Path.Combine(Path.GetTempPath(), "lwsmf_pull_tmp");
        Directory.CreateDirectory(tempDir);
        string candidatePath = Path.Combine(tempDir, $"pull_{Guid.NewGuid():N}.zip");
        byte[] copyBuf = new byte[65536];
        long totalUncompressed = 0;
        int added = 0;

        try
        {
            using (var outFs = new FileStream(candidatePath, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None, 65536))
            using (var zip = new ZipArchive(outFs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (string leaf in fileNames)
                {
                    ct.ThrowIfCancellationRequested();
                    string fullPath = Path.GetFullPath(Path.Combine(fullRoot, leaf));
                    if (!ImportStagingQueue.IsPathInsideDirectory(fullPath, fullRoot))
                        continue;
                    var info = new FileInfo(fullPath);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (info.Length <= 0 || info.Length > MaxPullSingleEntryBytes)
                        continue;
                    if (totalUncompressed + info.Length > MaxPullTotalArchiveBytes)
                        throw new InvalidDataException("存档包总大小超过 128 MiB 限制");

                    ZipArchiveEntry entry = zip.CreateEntry(leaf, CompressionLevel.Fastest);
                    using Stream src = new FileStream(fullPath, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite);
                    using Stream dst = entry.Open();
                    long entryWritten = 0;
                    int n;
                    while ((n = src.Read(copyBuf, 0, copyBuf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        entryWritten += n;
                        totalUncompressed += n;
                        if (entryWritten > MaxPullSingleEntryBytes)
                            throw new InvalidDataException($"单个存档文件 {leaf} 超过 32 MiB 限制");
                        if (totalUncompressed > MaxPullTotalArchiveBytes)
                            throw new InvalidDataException("存档包总大小超过 128 MiB 限制");
                        dst.Write(copyBuf, 0, n);
                        touchActivity?.Invoke();
                    }
                    added++;
                }
            }

            if (added <= 0)
            {
                try { if (File.Exists(candidatePath)) File.Delete(candidatePath); } catch { }
                return false;
            }

            zipLength = new FileInfo(candidatePath).Length;
            tempZipPath = candidatePath;
            return true;
        }
        catch
        {
            try { if (File.Exists(candidatePath)) File.Delete(candidatePath); } catch { }
            throw;
        }
    }

    private static void CleanupPartialBatchDir(string batchDir, string stagingRoot)
    {
        if (!ImportStagingQueue.IsPathInsideDirectory(batchDir, stagingRoot))
        {
            return;
        }
        try
        {
            if (Directory.Exists(batchDir))
            {
                Directory.Delete(batchDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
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

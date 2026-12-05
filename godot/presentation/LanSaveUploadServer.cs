using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public sealed class LanUploadResponseDto
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("batch_id")]
    public string BatchId { get; set; } = "";

    [JsonPropertyName("file_count")]
    public int FileCount { get; set; }

    [JsonPropertyName("error")]
    public string Error { get; set; } = "";

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();
}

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
    private const int MaxBoundaryBytes = 128;
    private const long MaxHttpRequestBytes = 128L * 1024L * 1024L + 4L * 1024L * 1024L;
    private const int AuthFailureDelayMs = 500;
    private const int SocketIoTimeoutMs = 15_000;
    private const int ScanPortStart = 18080;
    private const int ScanPortEnd = 18120;

    private static readonly string[] VirtualAdapterKeywords =
    [
        "vethernet", "vmware", "virtualbox", "vbox", "wsl", "hyper-v",
        "docker", "br-", "veth", "tailscale", "zerotier", "utun", "wintun",
        "hamachi", "loopback", "teredo", "isatap", "pseudo",
        "rmnet", "ccmni", "pdp_ip", "awdl", "llw", "anpi", "ipsec",
    ];

    private static readonly string[] VirtualAdapterTokenKeywords =
    [
        "tun", "tap", "ppp", "ap1",
    ];

    internal readonly record struct LanAdapterDescriptor(
        string Name,
        string Description,
        string Ip,
        bool IsOperational,
        bool IsLoopbackOrTunnel,
        bool IsWireless,
        bool IsEthernet,
        bool HasGateway);

    private readonly object _lifecycleLock = new();
    private readonly ImportStagingQueue _stagingQueue = new();
    private readonly ConcurrentQueue<ImportBatchPayload> _completedBatches = new();
    private readonly ConcurrentDictionary<int, TcpClient> _activeClients = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly List<(string Ip, string Source)> _externalLanCandidates = new();
    private readonly AuthFailureTracker _authFailures = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _watchdogTask;
    private string _token = "";
    private int _port;
    private int _clientIdSeq;
    private int _uploadedCount;
    private long _lastActivityUtcMs;
    private long _idleTimeoutMs = DefaultIdleTimeoutSeconds * 1000L;
    private int _headerReadTimeoutMs = SocketIoTimeoutMs;
    private bool _timedOut;

    public string LastError { get; private set; } = "";

    public void SetStagingRoot(string rootPath)
    {
        _stagingQueue.SetStagingRoot(rootPath);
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
        lock (_lifecycleLock)
        {
            StopServerUnsafe();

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
                TouchActivity();

                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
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
                StopServerUnsafe();
                try { listener?.Stop(); } catch { }
                string code = IsAccessDeniedSocketError(ex) ? "EACCES" : "SOCKET_ERROR";
                LastError = code == "EACCES"
                    ? "缺少网络监听权限（EACCES），请确认已授予 INTERNET 网络权限"
                    : $"无法启动局域网上传服务: {ex.Message}";
                return BuildStartFailureResult(LastError, code);
            }
            catch (Exception ex)
            {
                StopServerUnsafe();
                try { listener?.Stop(); } catch { }
                LastError = $"无法启动局域网上传服务: {ex.Message}";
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
            if (!OperatingSystem.IsWindows())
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
            if (IsAccessDeniedSocketError(ex))
            {
                socketError = ex;
                return false;
            }
            socketError = ex;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException)
        {
            try { dualCandidate?.Stop(); } catch { }
        }

        TcpListener? v4Candidate = null;
        try
        {
            v4Candidate = new TcpListener(IPAddress.Any, port);
            if (!OperatingSystem.IsWindows())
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
        lock (_lifecycleLock)
        {
            StopServerUnsafe();
        }
    }

    public string PollLatestBatchJson()
    {
        CheckIdleTimeout();
        if (_completedBatches.TryDequeue(out ImportBatchPayload? batch))
        {
            return JsonSerializer.Serialize(batch, LwsmfJsonContext.SaveIndented.ImportBatchPayload);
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
        if (disposing)
        {
            StopServer();
            _clientSlots.Dispose();
        }
        base.Dispose(disposing);
    }

    private void StopServerUnsafe()
    {
        CancellationTokenSource? cts = _cts;
        TcpListener? listener = _listener;
        Task? acceptTask = _acceptTask;

        _cts = null;
        _listener = null;
        _acceptTask = null;
        _watchdogTask = null;
        _port = 0;
        _token = "";
        _authFailures.Clear();

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (listener != null)
        {
            try { listener.Stop(); } catch { }
        }

        foreach (KeyValuePair<int, TcpClient> entry in _activeClients)
        {
            try { entry.Value.Close(); } catch { }
        }
        _activeClients.Clear();

        if (acceptTask != null)
        {
            try { acceptTask.Wait(200); } catch { }
        }

        cts?.Dispose();
    }

    private void TouchActivity()
    {
        Interlocked.Exchange(ref _lastActivityUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private void CheckIdleTimeout()
    {
        long timeoutMs = Interlocked.Read(ref _idleTimeoutMs);
        long lastMs = Interlocked.Read(ref _lastActivityUtcMs);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (nowMs - lastMs < timeoutMs)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (_listener == null || _cts == null || _cts.IsCancellationRequested)
            {
                return;
            }
            long recheckLast = Interlocked.Read(ref _lastActivityUtcMs);
            long recheckNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (recheckNow - recheckLast >= Interlocked.Read(ref _idleTimeoutMs))
            {
                _timedOut = true;
                StopServerUnsafe();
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

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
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
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            if (!_clientSlots.Wait(0))
            {
                try { client.Close(); } catch { }
                continue;
            }

            int clientId = Interlocked.Increment(ref _clientIdSeq);
            _activeClients[clientId] = client;
            _ = Task.Run(() => HandleClientSafeAsync(clientId, client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientSafeAsync(int clientId, TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = SocketIoTimeoutMs;
            client.SendTimeout = SocketIoTimeoutMs;
            string remoteIp = "unknown";
            try
            {
                remoteIp = client.Client.RemoteEndPoint is IPEndPoint endpoint
                    ? endpoint.Address.ToString()
                    : "unknown";
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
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
            _activeClients.TryRemove(clientId, out _);
            try { client.Close(); } catch { }
            _clientSlots.Release();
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

        if (!TryParseHttpHeaders(headerText, out string method, out string path, out string queryToken, out Dictionary<string, string> headers))
        {
            await WriteTextResponseAsync(stream, 400, "Bad Request", "HTTP 请求格式无效", ct).ConfigureAwait(false);
            return true;
        }

        bool isUploadPath = string.Equals(path, "/upload", StringComparison.Ordinal);
        string headerToken = headers.TryGetValue("X-Upload-Token", out string? hdrToken) ? hdrToken : "";
        string providedToken = isUploadPath
            ? headerToken
            : (!string.IsNullOrEmpty(queryToken) ? queryToken : headerToken);

        string activeToken;
        lock (_lifecycleLock)
        {
            activeToken = _token;
        }

        if (_authFailures.IsLocked(remoteIp))
        {
            await WriteRateLimitResponseAsync(stream, isUploadPath, _authFailures.RemainingLockoutMs(remoteIp), ct).ConfigureAwait(false);
            return true;
        }

        if (!IsTokenValid(activeToken, providedToken))
        {
            AuthFailureResult failure = _authFailures.RegisterFailure(remoteIp);
            if (failure.Locked)
            {
                await WriteRateLimitResponseAsync(stream, isUploadPath, failure.RetryAfterMs, ct).ConfigureAwait(false);
                return true;
            }
            if (!IsLoopbackAddress(remoteIp))
            {
                try { await Task.Delay(AuthFailureDelayMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            if (isUploadPath)
            {
                await WriteJsonResponseAsync(stream, 403, "Forbidden", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "上传口令无效或已过期",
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
            string html = BuildUploadPageHtml(activeToken);
            await WriteHtmlResponseAsync(stream, 200, "OK", html, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && string.Equals(path, "/upload", StringComparison.Ordinal))
        {
            await HandleUploadPostAsync(stream, headers, initialBody, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(path, "/", StringComparison.Ordinal) || string.Equals(path, "/upload", StringComparison.Ordinal))
        {
            await WriteTextResponseAsync(stream, 405, "Method Not Allowed", "不支持的请求方法", ct).ConfigureAwait(false);
            return true;
        }

        await WriteTextResponseAsync(stream, 404, "Not Found", "404 Not Found", ct).ConfigureAwait(false);
        return true;
    }

    private async Task<(int Filled, int HeaderEnd)> ReadHttpHeadersAsync(NetworkStream stream, byte[] headerBuf, CancellationToken ct)
    {
        // NetworkStream.ReadAsync ignores Socket.ReceiveTimeout, so enforce a linked CTS to bound slow-loris headers.
        int timeoutMs = Volatile.Read(ref _headerReadTimeoutMs);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        int filled = 0;
        while (filled < MaxHeaderBytes)
        {
            int read = await stream.ReadAsync(headerBuf.AsMemory(filled, MaxHeaderBytes - filled), timeoutCts.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                return (-1, -1);
            }
            filled += read;
            int headerEnd = FindHeaderTerminator(headerBuf.AsSpan(0, filled));
            if (headerEnd >= 0)
            {
                return (filled, headerEnd);
            }
        }
        return (filled, -1);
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

            if (contentLength > MaxHttpRequestBytes)
            {
                await WriteJsonResponseAsync(stream, 413, "Content Too Large", new LanUploadResponseDto
                {
                    Ok = false,
                    Error = "上传总大小超出服务器允许上限",
                }, ct).ConfigureAwait(false);
                return;
            }
        }

        string stagingRoot = _stagingQueue.GetStagingRoot();
        long preflightBytes = contentLength > 0 ? contentLength : 4096L;
        if (!ImportStagingQueue.TryCheckDiskSpace(stagingRoot, preflightBytes, out _, out string spaceErr))
        {
            await WriteJsonResponseAsync(stream, 507, "Insufficient Storage", new LanUploadResponseDto
            {
                Ok = false,
                Error = spaceErr,
            }, ct).ConfigureAwait(false);
            return;
        }

        using Stream bodyStream = isChunked
            ? new ChunkedHttpBodyStream(stream, initialBody, MaxHttpRequestBytes)
            : new BoundedHttpBodyStream(stream, initialBody, contentLength);

        string batchId = Guid.NewGuid().ToString("N");
        string batchDir = Path.GetFullPath(Path.Combine(stagingRoot, batchId));
        var stagedFiles = new List<ImportBatchFilePayload>();
        var warnings = new List<string>();

        try
        {
            var reader = new MultipartStreamReader(bodyStream, boundary, TouchActivity);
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
                    reader.DrainCurrentPart(MaxFormFieldBytes);
                }
                else if (rawFileName.Length == 0)
                {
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
                    if (!ImportStagingQueue.StageStream(
                        partStream,
                        stagingRoot,
                        batchId,
                        safeName,
                        string.IsNullOrWhiteSpace(partMime) ? "application/octet-stream" : partMime,
                        -1,
                        out ImportBatchFilePayload? stagedFile,
                        out string stageErr) || stagedFile == null)
                    {
                        int status = stageErr.Contains("上限", StringComparison.Ordinal) ? 413
                            : stageErr.Contains("磁盘剩余空间", StringComparison.Ordinal) ? 507
                            : 400;
                        string reason = status == 413 ? "Content Too Large"
                            : status == 507 ? "Insufficient Storage"
                            : "Bad Request";
                        throw new UploadRejectException(status, reason, stageErr);
                    }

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

            if (!_stagingQueue.EnqueueBatch(batch))
            {
                throw new UploadRejectException(500, "Internal Server Error", _stagingQueue.LastError);
            }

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
            CleanupPartialBatchDir(batchDir, stagingRoot);
            await WriteJsonResponseAsync(stream, ex.StatusCode, ex.ReasonPhrase, new LanUploadResponseDto
            {
                Ok = false,
                Error = ex.Message,
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CleanupPartialBatchDir(batchDir, stagingRoot);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            CleanupPartialBatchDir(batchDir, stagingRoot);
            await WriteJsonResponseAsync(stream, 400, "Bad Request", new LanUploadResponseDto
            {
                Ok = false,
                Error = $"上传数据中断或格式无效: {ex.Message}",
            }, ct).ConfigureAwait(false);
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

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span)
    {
        ReadOnlySpan<byte> crlfcrlf = "\r\n\r\n"u8;
        return span.IndexOf(crlfcrlf);
    }

    private static bool TryParseHttpHeaders(
        string headerText,
        out string method,
        out string path,
        out string queryToken,
        out Dictionary<string, string> headers)
    {
        method = "";
        path = "";
        queryToken = "";
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string[] lines = headerText.Split(["\r\n"], StringSplitOptions.None);
        if (lines.Length == 0 || lines.Length > 65)
        {
            return false;
        }

        string[] requestParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestParts.Length < 2)
        {
            return false;
        }

        method = requestParts[0].Trim();
        string rawTarget = requestParts[1].Trim();
        if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(rawTarget))
        {
            return false;
        }

        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            string query = rawTarget[(qIdx + 1)..];
            queryToken = ExtractQueryParam(query, "token");
        }
        else
        {
            path = rawTarget;
        }

        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) return false;
            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();
            headers[key] = val;
        }

        return true;
    }

    private static string ExtractQueryParam(string query, string paramName)
    {
        if (string.IsNullOrEmpty(query)) return "";
        string[] pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (string pair in pairs)
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
            if (string.Equals(k, paramName, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            }
        }
        return "";
    }

    private static bool TryExtractMultipartBoundary(string contentType, out string boundary)
    {
        boundary = "";
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        List<string> segments = SplitHeaderParameters(contentType);
        if (segments.Count == 0 || !segments[0].Trim().Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (int i = 1; i < segments.Count; i++)
        {
            string seg = segments[i].Trim();
            if (!seg.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string raw = UnquoteHeaderValue(seg["boundary=".Length..].Trim());
            if (raw.Length > 0 && raw.Length <= MaxBoundaryBytes && IsAsciiNoControl(raw))
            {
                boundary = raw;
                return true;
            }
        }
        return false;
    }

    private static bool IsAsciiNoControl(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x20 || c > 0x7E) return false;
        }
        return true;
    }

    private static bool TryParseContentDisposition(string? headerValue, out bool hasFilename, out string fileName)
    {
        hasFilename = false;
        fileName = "";
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return false;
        }

        List<string> parts = SplitHeaderParameters(headerValue);
        if (parts.Count == 0 || !parts[0].Trim().Equals("form-data", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? quotedFileName = null;
        string? extFileName = null;

        for (int i = 1; i < parts.Count; i++)
        {
            string seg = parts[i].Trim();
            if (seg.StartsWith("filename*=", StringComparison.OrdinalIgnoreCase))
            {
                hasFilename = true;
                string raw = seg["filename*=".Length..].Trim();
                int tick = raw.IndexOf("''", StringComparison.Ordinal);
                string encoded = tick >= 0 ? raw[(tick + 2)..] : raw;
                try { extFileName = Uri.UnescapeDataString(encoded); } catch { extFileName = encoded; }
            }
            else if (seg.StartsWith("filename=", StringComparison.OrdinalIgnoreCase))
            {
                hasFilename = true;
                string raw = seg["filename=".Length..].Trim();
                quotedFileName = UnquoteHeaderValue(raw);
            }
        }

        if (hasFilename)
        {
            fileName = !string.IsNullOrEmpty(extFileName) ? extFileName : (quotedFileName ?? "");
        }
        return true;
    }

    private static List<string> SplitHeaderParameters(string headerValue)
    {
        var result = new List<string>();
        bool inQuotes = false;
        bool escaped = false;
        int start = 0;

        for (int i = 0; i < headerValue.Length; i++)
        {
            char c = headerValue[i];
            if (inQuotes)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ';')
                {
                    result.Add(headerValue[start..i]);
                    start = i + 1;
                }
            }
        }
        result.Add(headerValue[start..]);
        return result;
    }

    private static string UnquoteHeaderValue(string raw)
    {
        if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"')
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length - 2);
        for (int i = 1; i < raw.Length - 1; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length - 1)
            {
                sb.Append(raw[++i]);
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private List<(string Ip, string Source)> GetEffectiveLanCandidatesUnsafe()
    {
        if (_externalLanCandidates.Count > 0)
        {
            return new List<(string Ip, string Source)>(_externalLanCandidates);
        }

        bool isAndroid = OperatingSystem.IsAndroid();
        bool isIos = OperatingSystem.IsIOS();
        var descriptors = new List<LanAdapterDescriptor>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                bool isOperational = nic.OperationalStatus == OperationalStatus.Up
                    || (isAndroid && nic.OperationalStatus == OperationalStatus.Unknown);
                bool isLoopbackOrTunnel = nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel;
                bool isWireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                bool isEthernet = nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet;

                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }
                catch (PlatformNotSupportedException)
                {
                    continue;
                }

                // Android 11+ throws PlatformNotSupportedException on netlink gateway enumeration.
                bool hasGateway = false;
                if (!isAndroid)
                {
                    try
                    {
                        foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                        {
                            if (gw.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(gw.Address))
                            {
                                hasGateway = true;
                                break;
                            }
                        }
                    }
                    catch (PlatformNotSupportedException)
                    {
                        hasGateway = false;
                    }
                    catch (NetworkInformationException)
                    {
                        hasGateway = false;
                    }
                }

                UnicastIPAddressInformationCollection unicastAddresses;
                try
                {
                    unicastAddresses = props.UnicastAddresses;
                }
                catch (NetworkInformationException)
                {
                    continue;
                }
                catch (PlatformNotSupportedException)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation uni in unicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    descriptors.Add(new LanAdapterDescriptor(
                        nic.Name ?? "",
                        nic.Description ?? "",
                        uni.Address.ToString(),
                        isOperational,
                        isLoopbackOrTunnel,
                        isWireless,
                        isEthernet,
                        hasGateway));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }

        return SelectPreferredLanCandidates(descriptors, isAndroid, isIos);
    }

    internal static List<(string Ip, string Source)> SelectPreferredLanCandidates(
        IEnumerable<LanAdapterDescriptor> adapters,
        bool isAndroid,
        bool isIos)
    {
        var scored = new List<(int Score, string Ip, string Source)>();
        foreach (LanAdapterDescriptor nic in adapters)
        {
            if (!nic.IsOperational || nic.IsLoopbackOrTunnel)
            {
                continue;
            }
            if (IsVirtualAdapter(nic.Name) || IsVirtualAdapter(nic.Description))
            {
                continue;
            }
            if (!TryNormalizeLanIpv4(nic.Ip, out string normalizedIp, out byte[] bytes))
            {
                continue;
            }

            int nicScore = nic.HasGateway ? 100 : 0;
            string nameLower = (nic.Name ?? "").ToLowerInvariant();
            string source = "fallback";

            if (isAndroid)
            {
                if (nameLower.StartsWith("wlan", StringComparison.Ordinal) || nameLower.StartsWith("eth", StringComparison.Ordinal))
                {
                    nicScore += 50;
                    source = "wifi";
                }
                else if (nameLower.StartsWith("ap", StringComparison.Ordinal)
                    || nameLower.StartsWith("softap", StringComparison.Ordinal)
                    || nameLower.StartsWith("swlan", StringComparison.Ordinal))
                {
                    nicScore += 25;
                    source = "hotspot";
                }
                else if (nic.IsWireless)
                {
                    nicScore += 40;
                    source = "wifi";
                }
                else if (nic.IsEthernet)
                {
                    nicScore += 35;
                }
            }
            else if (isIos)
            {
                if (nameLower.StartsWith("en", StringComparison.Ordinal))
                {
                    nicScore += 50;
                    source = "wifi";
                }
                else if (nameLower.StartsWith("bridge", StringComparison.Ordinal))
                {
                    nicScore += 25;
                    source = "hotspot";
                }
                else if (nic.IsWireless)
                {
                    nicScore += 40;
                    source = "wifi";
                }
                else if (nic.IsEthernet)
                {
                    nicScore += 35;
                }
            }
            else
            {
                if (nic.IsWireless)
                {
                    nicScore += 40;
                    source = "wifi";
                }
                else if (nic.IsEthernet)
                {
                    nicScore += 35;
                }
            }

            int addrScore = nicScore;
            if (bytes[0] == 192 && bytes[1] == 168) addrScore += 30;
            else if (bytes[0] == 10) addrScore += 20;
            else if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) addrScore += 15;

            scored.Add((addrScore, normalizedIp, source));
        }

        scored.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Ip, b.Ip);
        });

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(string Ip, string Source)>(scored.Count);
        foreach ((_, string ip, string source) in scored)
        {
            if (seen.Add(ip))
            {
                result.Add((ip, source));
            }
        }
        return result;
    }

    internal static List<(string Ip, string Source)> ParseExternalLanCandidatesJson(string? candidatesJson)
    {
        var result = new List<(string Ip, string Source)>();
        if (string.IsNullOrWhiteSpace(candidatesJson))
        {
            return result;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(candidatesJson);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void TryAdd(string? rawIp, string source)
            {
                if (TryNormalizeLanIpv4(rawIp, out string normalizedIp, out _) && seen.Add(normalizedIp))
                {
                    result.Add((normalizedIp, source));
                }
            }

            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement elem in root.EnumerateArray())
                {
                    if (elem.ValueKind == JsonValueKind.String)
                    {
                        TryAdd(elem.GetString(), "native");
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("wifi", out JsonElement wifiEl) && wifiEl.ValueKind == JsonValueKind.String)
                {
                    TryAdd(wifiEl.GetString(), "wifi");
                }
                if (root.TryGetProperty("hotspot", out JsonElement hotspotEl) && hotspotEl.ValueKind == JsonValueKind.String)
                {
                    TryAdd(hotspotEl.GetString(), "hotspot");
                }
                foreach (JsonProperty prop in root.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "wifi", StringComparison.Ordinal)
                        || string.Equals(prop.Name, "hotspot", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        TryAdd(prop.Value.GetString(), "native");
                    }
                }
            }
        }
        catch (JsonException)
        {
            result.Clear();
        }

        return result;
    }

    private static bool TryNormalizeLanIpv4(string? rawIp, out string normalizedIp, out byte[] bytes)
    {
        normalizedIp = "";
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(rawIp))
        {
            return false;
        }
        if (!IPAddress.TryParse(rawIp.Trim(), out IPAddress? ip)
            || ip.AddressFamily != AddressFamily.InterNetwork
            || IPAddress.IsLoopback(ip))
        {
            return false;
        }

        byte[] rawBytes = ip.GetAddressBytes();
        if (rawBytes.Length != 4)
        {
            return false;
        }
        // Exclude unspecified (0.0.0.0), link-local (169.254.0.0/16), and multicast/reserved (>=224).
        if (rawBytes[0] == 0 || (rawBytes[0] == 169 && rawBytes[1] == 254) || rawBytes[0] >= 224)
        {
            return false;
        }

        bytes = rawBytes;
        normalizedIp = ip.ToString();
        return true;
    }

    private static bool IsVirtualAdapter(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (string kw in VirtualAdapterKeywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        foreach (string token in VirtualAdapterTokenKeywords)
        {
            if (ContainsAdapterToken(text, token))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsAdapterToken(string text, string token)
    {
        int start = 0;
        while (start < text.Length)
        {
            int idx = text.IndexOf(token, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            bool prevOk = idx == 0 || !char.IsLetter(text[idx - 1]);
            int afterIdx = idx + token.Length;
            bool nextOk = afterIdx >= text.Length
                || (!char.IsLetter(text[afterIdx]) && !(char.IsDigit(token[^1]) && char.IsDigit(text[afterIdx])));
            if (prevOk && nextOk)
            {
                return true;
            }

            start = idx + 1;
        }
        return false;
    }

    private static async Task WriteHtmlResponseAsync(NetworkStream stream, int statusCode, string reason, string html, CancellationToken ct)
    {
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(html);
        await WriteRawResponseAsync(stream, statusCode, reason, "text/html; charset=utf-8", body, ct).ConfigureAwait(false);
    }

    private static async Task WriteTextResponseAsync(NetworkStream stream, int statusCode, string reason, string text, CancellationToken ct)
    {
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(text);
        await WriteRawResponseAsync(stream, statusCode, reason, "text/plain; charset=utf-8", body, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonResponseAsync(NetworkStream stream, int statusCode, string reason, LanUploadResponseDto dto, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(dto, LwsmfJsonContext.Default.LanUploadResponseDto);
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(json);
        await WriteRawResponseAsync(stream, statusCode, reason, "application/json; charset=utf-8", body, ct).ConfigureAwait(false);
    }

    private static async Task WriteRateLimitResponseAsync(NetworkStream stream, bool json, long retryAfterMs, CancellationToken ct)
    {
        long retryAfterSeconds = Math.Max(1, (Math.Max(0, retryAfterMs) + 999) / 1000);
        string extraHeaders = $"Retry-After: {retryAfterSeconds}\r\n";
        if (json)
        {
            var dto = new LanUploadResponseDto
            {
                Ok = false,
                Error = "鉴权失败次数过多，请稍后重新扫码",
            };
            string serialized = JsonSerializer.Serialize(dto, LwsmfJsonContext.Default.LanUploadResponseDto);
            byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(serialized);
            await WriteRawResponseAsync(stream, 429, "Too Many Requests", "application/json; charset=utf-8", body, ct, extraHeaders).ConfigureAwait(false);
            return;
        }

        byte[] textBody = AtomicFileIo.Utf8NoBom.GetBytes("429 Too Many Requests: 鉴权失败次数过多，请稍后重新扫码");
        await WriteRawResponseAsync(stream, 429, "Too Many Requests", "text/plain; charset=utf-8", textBody, ct, extraHeaders).ConfigureAwait(false);
    }

    internal static string BuildBinaryDownloadHeaders(string fileName, long contentLength)
    {
        string raw = fileName ?? "";
        int lastSep = raw.LastIndexOfAny(['/', '\\']);
        string leaf = lastSep >= 0 ? raw[(lastSep + 1)..] : raw;
        if (!ImportStagingQueue.TrySanitizeFileName(leaf, out string safeName, out _) || string.IsNullOrEmpty(safeName))
        {
            safeName = "save_export.bin";
        }

        var asciiBuilder = new StringBuilder(safeName.Length);
        foreach (char c in safeName)
        {
            if (c >= 0x20 && c <= 0x7E && c != '"' && c != '\\' && c != ';')
            {
                asciiBuilder.Append(c);
            }
            else
            {
                asciiBuilder.Append('_');
            }
        }
        string asciiName = asciiBuilder.ToString();
        string utf8EncodedName = Uri.EscapeDataString(safeName);

        return
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            $"Content-Disposition: attachment; filename=\"{asciiName}\"; filename*=UTF-8''{utf8EncodedName}\r\n" +
            $"Content-Length: {Math.Max(0, contentLength)}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Connection: close\r\n\r\n";
    }

    private static async Task WriteBinaryDownloadResponseAsync(
        NetworkStream stream,
        string fileName,
        byte[] body,
        CancellationToken ct)
    {
        string header = BuildBinaryDownloadHeaders(fileName, body.Length);
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteRawResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        CancellationToken ct,
        string extraHeaders = "")
    {
        string header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            extraHeaders +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static string BuildUploadPageHtml(string token)
    {
        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>妹相随 ～黑白世界的缤纷冒险～ 局域网传档</title>
<style>
  * { box-sizing: border-box; }
  body {
    margin: 0; padding: 20px; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
    background: #14171f; color: #eef2f8; display: flex; justify-content: center; align-items: center; min-height: 100vh;
  }
  .card {
    width: 100%; max-width: 520px; background: #1e2330; border: 1px solid #343d52;
    border-radius: 14px; padding: 24px; box-shadow: 0 12px 32px rgba(0,0,0,0.45);
  }
  h1 { margin: 0 0 8px; font-size: 20px; text-align: center; }
  .hint { margin: 0 0 18px; font-size: 13px; color: #9aa7bd; text-align: center; line-height: 1.5; }
  .dropzone {
    border: 2px dashed #4a5a7a; border-radius: 10px; padding: 28px 16px; text-align: center;
    background: #181c26; cursor: pointer; transition: border-color 0.2s, background 0.2s;
  }
  .dropzone.dragover { border-color: #6ea8fe; background: #222a3a; }
  .dropzone p { margin: 0 0 10px; font-size: 15px; }
  .sub { font-size: 12px; color: #8c98ad; }
  .file-list { margin: 14px 0; max-height: 160px; overflow-y: auto; font-size: 13px; color: #cfd7e6; }
  .file-item { padding: 4px 8px; background: #161a23; border-radius: 6px; margin-bottom: 6px; word-break: break-all; }
  button {
    width: 100%; padding: 12px; font-size: 16px; font-weight: 600; border: none; border-radius: 8px;
    background: #3b76e1; color: #fff; cursor: pointer; margin-top: 8px;
  }
  button:disabled { background: #364156; color: #8995ab; cursor: not-allowed; }
  .progress-wrap { width: 100%; height: 10px; background: #12151d; border-radius: 999px; overflow: hidden; margin-top: 14px; display: none; }
  .progress-bar { width: 0%; height: 100%; background: #4ea1ff; transition: width 0.1s; }
  .status { margin-top: 12px; font-size: 14px; text-align: center; min-height: 22px; color: #b7c3d9; }
  .status.ok { color: #67d992; }
  .status.warn { color: #ffd166; }
  .status.err { color: #ff7b7b; }
  .wechat-mask {
    position: fixed; inset: 0; background: rgba(12, 15, 22, 0.94); z-index: 9999;
    display: none; align-items: center; justify-content: center; padding: 20px;
  }
  .wechat-mask.active { display: flex; }
  .wechat-box {
    width: 100%; max-width: 440px; background: #1e2330; border: 1px solid #4a5a7a;
    border-radius: 14px; padding: 22px; text-align: center; box-shadow: 0 14px 36px rgba(0,0,0,0.6);
  }
  .wechat-arrow { font-size: 24px; color: #ffd166; margin-bottom: 8px; }
  .wechat-box h2 { margin: 0 0 10px; font-size: 18px; color: #fff; }
  .wechat-box p { margin: 0 0 14px; font-size: 14px; color: #cfd7e6; line-height: 1.6; text-align: left; }
  .wechat-copy-hint { margin-top: 10px; font-size: 13px; color: #9aa7bd; min-height: 18px; }
  .btn-secondary { background: #2c3548; border: 1px solid #4a5a7a; margin-top: 10px; font-size: 14px; padding: 10px; }
</style>
</head>
<body>
<div id="wechatMask" class="wechat-mask" role="dialog" aria-modal="true" aria-labelledby="wechatTitle">
  <div class="wechat-box">
    <div class="wechat-arrow">↗ 请点击右上角「···」</div>
    <h2 id="wechatTitle">请在系统浏览器中打开</h2>
    <p>微信内置浏览器会限制本地文件选择与局域网上传。请点击右上角 <strong>···</strong> 菜单，选择<strong>「在默认浏览器中打开」</strong>或<strong>「在 Safari 中打开」</strong>。</p>
    <button id="copyUrlBtn" type="button">复制本页链接</button>
    <div id="wechatCopyHint" class="wechat-copy-hint"></div>
  </div>
</div>
<div class="card">
  <h1>局域网存档上传</h1>
  <p class="hint">支持拖拽或选择 .sav / .rpgsave / .json / .zip 存档（单档上限 32 MiB，ZIP 上限 128 MiB，最多 20 个文件）。请保持游戏停留在扫码页面。</p>
  <div id="dropzone" class="dropzone">
    <p>点击选择存档文件，或拖拽文件到此区域</p>
    <div class="sub">Token 已绑定 · 上传过程仅在本地局域网传输</div>
    <input id="fileInput" type="file" multiple accept=".sav,.rpgsave,.json,.zip" style="display:none">
  </div>
  <div id="fileList" class="file-list"></div>
  <button id="uploadBtn" type="button" disabled>开始上传到游戏</button>
  <div id="progressWrap" class="progress-wrap"><div id="progressBar" class="progress-bar"></div></div>
  <div id="status" class="status">尚未选择文件</div>
</div>
<script>
(function() {
  var token = "{{token}}";
  var dropzone = document.getElementById("dropzone");
  var fileInput = document.getElementById("fileInput");
  var fileList = document.getElementById("fileList");
  var uploadBtn = document.getElementById("uploadBtn");
  var progressWrap = document.getElementById("progressWrap");
  var progressBar = document.getElementById("progressBar");
  var statusEl = document.getElementById("status");
  var selectedFiles = [];
  var renderToken = 0;

  function setStatus(msg, cls) {
    statusEl.textContent = msg;
    statusEl.className = "status" + (cls ? " " + cls : "");
  }

  function isZipMagicBytes(buf) {
    if (!buf || buf.byteLength < 4) return false;
    var b = new Uint8Array(buf);
    if (b[0] !== 0x50 || b[1] !== 0x4B) return false;
    return (b[2] === 0x03 && b[3] === 0x04)
      || (b[2] === 0x05 && b[3] === 0x06)
      || (b[2] === 0x07 && b[3] === 0x08);
  }

  function renderFiles(files) {
    var MAX_REGULAR_BYTES = 32 * 1024 * 1024;
    var MAX_ZIP_BYTES = 128 * 1024 * 1024;
    renderToken += 1;
    var myToken = renderToken;
    selectedFiles = [];
    fileList.innerHTML = "";
    var hardError = "";
    var midSizeFiles = [];
    for (var i = 0; i < files.length; i++) {
      var f = files[i];
      selectedFiles.push(f);
      var div = document.createElement("div");
      div.className = "file-item";
      var sizeText = f.size >= 1048576
        ? ((f.size / 1048576).toFixed(2) + " MiB")
        : ((f.size / 1024).toFixed(1) + " KB");
      div.textContent = f.name + " (" + sizeText + ")";
      if (f.size <= 0 && !hardError) {
        hardError = f.name + " 为空文件（0 字节），无法导入。";
      } else if (f.size > MAX_ZIP_BYTES && !hardError) {
        hardError = f.name + " 超出单文件上限（128 MiB），请检查后再上传。";
      } else if (f.size > MAX_REGULAR_BYTES && f.size <= MAX_ZIP_BYTES) {
        midSizeFiles.push(f);
      }
      fileList.appendChild(div);
    }
    if (selectedFiles.length === 0) {
      uploadBtn.disabled = true;
      setStatus("尚未选择文件", "");
      return;
    }
    if (selectedFiles.length > 20) {
      uploadBtn.disabled = true;
      setStatus("单次最多上传 20 个文件，请减少选择数量。", "err");
      return;
    }
    if (hardError) {
      uploadBtn.disabled = true;
      setStatus(hardError, "err");
      return;
    }
    if (midSizeFiles.length === 0) {
      uploadBtn.disabled = false;
      setStatus("已选择 " + selectedFiles.length + " 个文件，点击下方按钮开始上传。", "");
      return;
    }

    var canProbeMagic = typeof Promise === "function" && typeof Uint8Array === "function"
      && midSizeFiles[0] && typeof midSizeFiles[0].slice === "function"
      && typeof Blob !== "undefined" && Blob.prototype && typeof Blob.prototype.arrayBuffer === "function";
    if (!canProbeMagic) {
      uploadBtn.disabled = false;
      setStatus("非 .zip 后缀且超过 32 MiB，将由服务端按文件头魔数裁决。", "warn");
      return;
    }

    uploadBtn.disabled = true;
    setStatus("正在校验大文件魔数头...", "");
    Promise.all(midSizeFiles.map(function(file) {
      return file.slice(0, 4).arrayBuffer().then(isZipMagicBytes);
    })).then(function(results) {
      if (myToken !== renderToken) return;
      for (var k = 0; k < results.length; k++) {
        if (!results[k]) {
          uploadBtn.disabled = true;
          setStatus(midSizeFiles[k].name + " 非 ZIP 格式且超出常规 32 MiB 上限，请检查后再上传。", "err");
          return;
        }
      }
      uploadBtn.disabled = false;
      setStatus("检测到 ZIP 魔数，适用 128 MiB 上限，点击下方按钮开始上传。", "ok");
    }).catch(function() {
      if (myToken !== renderToken) return;
      uploadBtn.disabled = false;
      setStatus("非 .zip 后缀且超过 32 MiB，将由服务端按文件头魔数裁决。", "warn");
    });
  }

  dropzone.addEventListener("click", function() { fileInput.click(); });
  fileInput.addEventListener("change", function() { renderFiles(fileInput.files); });
  dropzone.addEventListener("dragover", function(e) { e.preventDefault(); dropzone.classList.add("dragover"); });
  dropzone.addEventListener("dragleave", function() { dropzone.classList.remove("dragover"); });
  dropzone.addEventListener("drop", function(e) {
    e.preventDefault();
    dropzone.classList.remove("dragover");
    if (e.dataTransfer && e.dataTransfer.files) {
      renderFiles(e.dataTransfer.files);
    }
  });

  uploadBtn.addEventListener("click", function() {
    if (selectedFiles.length === 0) return;
    var formData = new FormData();
    for (var i = 0; i < selectedFiles.length; i++) {
      formData.append("files", selectedFiles[i], selectedFiles[i].name);
    }
    uploadBtn.disabled = true;
    progressWrap.style.display = "block";
    progressBar.style.width = "0%";
    setStatus("正在上传，请勿离开游戏画面...", "");

    var xhr = new XMLHttpRequest();
    xhr.open("POST", "/upload", true);
    xhr.setRequestHeader("X-Upload-Token", token);
    xhr.upload.onprogress = function(e) {
      if (e.lengthComputable && e.total > 0) {
        var pct = Math.min(100, Math.round((e.loaded / e.total) * 100));
        progressBar.style.width = pct + "%";
        setStatus("正在上传... " + pct + "%", "");
      }
    };
    xhr.onload = function() {
      uploadBtn.disabled = false;
      var msg = "";
      try {
        var data = JSON.parse(xhr.responseText || "{}");
        if (xhr.status >= 200 && xhr.status < 300 && data.ok) {
          progressBar.style.width = "100%";
          setStatus("上传成功！共接收 " + data.file_count + " 个文件，请在游戏内确认导入。", "ok");
          return;
        }
        msg = data.error || ("上传失败 (HTTP " + xhr.status + ")");
      } catch (err) {
        msg = "上传失败 (HTTP " + xhr.status + ")";
      }
      setStatus(msg, "err");
    };
    xhr.onerror = function() {
      uploadBtn.disabled = false;
      setStatus("网络连接中断，请确认手机与电脑处于同一局域网且游戏保持前台。", "err");
    };
    xhr.send(formData);
  });

  var wechatMask = document.getElementById("wechatMask");
  var copyUrlBtn = document.getElementById("copyUrlBtn");
  var wechatCopyHint = document.getElementById("wechatCopyHint");
  if (/MicroMessenger/i.test(navigator.userAgent || "") && wechatMask) {
    wechatMask.classList.add("active");
  }
  function copyTextFallback(text) {
    try {
      var ta = document.createElement("textarea");
      ta.value = text;
      ta.setAttribute("readonly", "");
      ta.style.position = "fixed";
      ta.style.left = "-9999px";
      document.body.appendChild(ta);
      ta.select();
      var copied = document.execCommand("copy");
      document.body.removeChild(ta);
      if (copied) return true;
    } catch (e) {}
    return false;
  }
  if (copyUrlBtn) {
    copyUrlBtn.addEventListener("click", function() {
      var currentUrl = window.location.href;
      function markCopied(ok) {
        if (!wechatCopyHint) return;
        wechatCopyHint.textContent = ok
          ? "链接已复制，请切换至系统浏览器粘贴打开。"
          : "请长按或手动复制弹窗中的链接，并在系统浏览器中打开。";
      }
      if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
        navigator.clipboard.writeText(currentUrl).then(function() {
          markCopied(true);
        }, function() {
          if (copyTextFallback(currentUrl)) {
            markCopied(true);
          } else {
            window.prompt("请复制下方链接并在系统浏览器中打开：", currentUrl);
            markCopied(false);
          }
        });
      } else if (copyTextFallback(currentUrl)) {
        markCopied(true);
      } else {
        window.prompt("请复制下方链接并在系统浏览器中打开：", currentUrl);
        markCopied(false);
      }
    });
  }
})();
</script>
</body>
</html>
""";
    }

    private sealed class UploadRejectException(int statusCode, string reasonPhrase, string message) : Exception(message)
    {
        public int StatusCode { get; } = statusCode;
        public string ReasonPhrase { get; } = reasonPhrase;
    }

    private sealed class BoundedHttpBodyStream : Stream
    {
        private readonly NetworkStream _inner;
        private readonly byte[] _initialBuffer;
        private int _initialPos;
        private readonly int _initialEnd;
        private long _remaining;

        public BoundedHttpBodyStream(NetworkStream inner, ArraySegment<byte> initial, long contentLength)
        {
            _inner = inner;
            _initialBuffer = initial.Array ?? Array.Empty<byte>();
            _initialPos = initial.Offset;
            _initialEnd = initial.Offset + initial.Count;
            _remaining = contentLength;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0 || count <= 0)
            {
                return 0;
            }

            int toRead = (int)Math.Min(count, _remaining);
            if (_initialPos < _initialEnd)
            {
                int avail = _initialEnd - _initialPos;
                int copy = Math.Min(toRead, avail);
                Buffer.BlockCopy(_initialBuffer, _initialPos, buffer, offset, copy);
                _initialPos += copy;
                _remaining -= copy;
                return copy;
            }

            int read = _inner.Read(buffer, offset, toRead);
            if (read <= 0)
            {
                throw new IOException("unexpected EOF before Content-Length reached");
            }
            _remaining -= read;
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ChunkedHttpBodyStream : Stream
    {
        private readonly NetworkStream _inner;
        private readonly byte[] _initialBuffer;
        private int _initialPos;
        private readonly int _initialEnd;
        private readonly long _maxTotalBytes;
        private long _totalRead;
        private long _chunkRemaining;
        private bool _needChunkCrlf;
        private bool _eof;

        public ChunkedHttpBodyStream(NetworkStream inner, ArraySegment<byte> initial, long maxTotalBytes)
        {
            _inner = inner;
            _initialBuffer = initial.Array ?? Array.Empty<byte>();
            _initialPos = initial.Offset;
            _initialEnd = initial.Offset + initial.Count;
            _maxTotalBytes = maxTotalBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_eof || count <= 0)
            {
                return 0;
            }

            if (_chunkRemaining == 0)
            {
                if (_needChunkCrlf)
                {
                    ExpectCrlf();
                    _needChunkCrlf = false;
                }

                string line = ReadAsciiLine(128);
                int semi = line.IndexOf(';');
                string hex = (semi >= 0 ? line[..semi] : line).Trim();
                if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long chunkSize) || chunkSize < 0)
                {
                    throw new InvalidDataException("invalid HTTP chunk size");
                }
                if (chunkSize == 0)
                {
                    _eof = true;
                    return 0;
                }
                _chunkRemaining = chunkSize;
                _needChunkCrlf = true;
            }

            int toRead = (int)Math.Min(count, _chunkRemaining);
            int read = ReadRawBytes(buffer, offset, toRead);
            if (read <= 0)
            {
                throw new IOException("unexpected EOF inside HTTP chunk");
            }
            _chunkRemaining -= read;
            _totalRead += read;
            if (_totalRead > _maxTotalBytes)
            {
                throw new InvalidDataException("chunked request exceeds maximum size");
            }
            return read;
        }

        private int ReadRawBytes(byte[] buffer, int offset, int count)
        {
            if (_initialPos < _initialEnd)
            {
                int copy = Math.Min(count, _initialEnd - _initialPos);
                Buffer.BlockCopy(_initialBuffer, _initialPos, buffer, offset, copy);
                _initialPos += copy;
                return copy;
            }
            return _inner.Read(buffer, offset, count);
        }

        private int ReadByteRaw()
        {
            if (_initialPos < _initialEnd)
            {
                return _initialBuffer[_initialPos++];
            }
            return _inner.ReadByte();
        }

        private string ReadAsciiLine(int maxLen)
        {
            Span<byte> lineBuf = stackalloc byte[maxLen];
            int idx = 0;
            while (true)
            {
                int b = ReadByteRaw();
                if (b < 0) throw new IOException("unexpected EOF reading chunk header");
                if (b == '\n')
                {
                    int len = idx > 0 && lineBuf[idx - 1] == '\r' ? idx - 1 : idx;
                    return Encoding.ASCII.GetString(lineBuf[..len]);
                }
                if (idx >= maxLen) throw new InvalidDataException("chunk header line too long");
                lineBuf[idx++] = (byte)b;
            }
        }

        private void ExpectCrlf()
        {
            int first = ReadByteRaw();
            if (first == '\r')
            {
                if (ReadByteRaw() != '\n') throw new InvalidDataException("invalid chunk terminator");
                return;
            }
            if (first != '\n')
            {
                throw new InvalidDataException("missing chunk CRLF");
            }
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class MultipartStreamReader
    {
        private readonly Stream _body;
        private readonly byte[] _dashBoundary;
        private readonly byte[] _crlfDashBoundary;
        private readonly Action _touchActivity;
        private readonly byte[] _buf;
        private int _pos;
        private int _len;
        private bool _eof;

        public bool HasCurrentPart { get; private set; }

        public MultipartStreamReader(Stream body, string boundary, Action touchActivity)
        {
            _body = body;
            _touchActivity = touchActivity;
            _dashBoundary = Encoding.ASCII.GetBytes("--" + boundary);
            _crlfDashBoundary = Encoding.ASCII.GetBytes("\r\n--" + boundary);
            _buf = new byte[128 * 1024 + _crlfDashBoundary.Length + 16];
        }

        public bool MoveToFirstPart()
        {
            EnsureAvailable(_dashBoundary.Length + 2);
            if (_len - _pos >= _dashBoundary.Length
                && _buf.AsSpan(_pos, _dashBoundary.Length).SequenceEqual(_dashBoundary))
            {
                _pos += _dashBoundary.Length;
                return ConsumeBoundarySuffix();
            }

            while (true)
            {
                int idx = _buf.AsSpan(_pos, _len - _pos).IndexOf(_crlfDashBoundary);
                if (idx >= 0)
                {
                    _pos += idx + _crlfDashBoundary.Length;
                    return ConsumeBoundarySuffix();
                }

                if (_eof || _len - _pos > MaxPartHeaderBytes)
                {
                    return false;
                }

                if (!FillBuffer())
                {
                    return false;
                }
            }
        }

        public Dictionary<string, string> ReadPartHeaders(int maxHeaderBytes)
        {
            int headerEnd = -1;
            while (true)
            {
                headerEnd = _buf.AsSpan(_pos, _len - _pos).IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    break;
                }
                if (_len - _pos >= maxHeaderBytes)
                {
                    throw new UploadRejectException(400, "Bad Request", "multipart part 请求头过大");
                }
                if (_eof || !FillBuffer())
                {
                    throw new InvalidDataException("truncated multipart part headers");
                }
            }

            string headerText = Encoding.UTF8.GetString(_buf, _pos, headerEnd);
            _pos += headerEnd + 4;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] lines = headerText.Split(["\r\n"], StringSplitOptions.None);
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    throw new UploadRejectException(400, "Bad Request", "multipart part 请求头格式无效");
                }
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
            return headers;
        }

        public Stream OpenPartBodyStream() => new MultipartPartBodyStream(this);

        public void DrainCurrentPart(int maxBytes)
        {
            byte[] scratch = new byte[4096];
            int total = 0;
            while (true)
            {
                int r = ReadPartBody(scratch, 0, scratch.Length);
                if (r <= 0) break;
                total += r;
                if (total > maxBytes)
                {
                    throw new UploadRejectException(400, "Bad Request", "表单字段超出长度限制");
                }
            }
        }

        public bool AdvanceAfterPartEnd()
        {
            EnsureAvailable(_crlfDashBoundary.Length + 2);
            if (_len - _pos < _crlfDashBoundary.Length
                || !_buf.AsSpan(_pos, _crlfDashBoundary.Length).SequenceEqual(_crlfDashBoundary))
            {
                throw new InvalidDataException("expected multipart boundary");
            }
            _pos += _crlfDashBoundary.Length;
            return ConsumeBoundarySuffix();
        }

        internal int ReadPartBody(byte[] dest, int offset, int count)
        {
            if (count <= 0) return 0;

            while (true)
            {
                if (!_eof)
                {
                    EnsureAvailable(_crlfDashBoundary.Length);
                }

                int avail = _len - _pos;
                int idx = _buf.AsSpan(_pos, avail).IndexOf(_crlfDashBoundary);
                if (idx >= 0)
                {
                    if (idx == 0)
                    {
                        return 0;
                    }
                    int toCopy = Math.Min(count, idx);
                    Buffer.BlockCopy(_buf, _pos, dest, offset, toCopy);
                    _pos += toCopy;
                    _touchActivity();
                    return toCopy;
                }

                if (_eof)
                {
                    throw new InvalidDataException("multipart 数据截断，缺少结束分隔符");
                }

                int safeCount = avail - (_crlfDashBoundary.Length - 1);
                if (safeCount > 0)
                {
                    int toCopy = Math.Min(count, safeCount);
                    Buffer.BlockCopy(_buf, _pos, dest, offset, toCopy);
                    _pos += toCopy;
                    _touchActivity();
                    return toCopy;
                }

                FillBuffer();
            }
        }

        private bool ConsumeBoundarySuffix()
        {
            EnsureAvailable(2);
            int avail = _len - _pos;
            if (avail >= 2 && _buf[_pos] == (byte)'-' && _buf[_pos + 1] == (byte)'-')
            {
                _pos += 2;
                HasCurrentPart = false;
                return false;
            }
            if (avail >= 2 && _buf[_pos] == (byte)'\r' && _buf[_pos + 1] == (byte)'\n')
            {
                _pos += 2;
                HasCurrentPart = true;
                return true;
            }
            if (avail >= 1 && _buf[_pos] == (byte)'\n')
            {
                _pos += 1;
                HasCurrentPart = true;
                return true;
            }
            HasCurrentPart = false;
            return false;
        }

        private void EnsureAvailable(int minBytes)
        {
            while (_len - _pos < minBytes && !_eof)
            {
                if (!FillBuffer())
                {
                    break;
                }
            }
        }

        private bool FillBuffer()
        {
            if (_eof) return false;
            if (_pos > 0)
            {
                int unread = _len - _pos;
                if (unread > 0)
                {
                    Buffer.BlockCopy(_buf, _pos, _buf, 0, unread);
                }
                _pos = 0;
                _len = unread;
            }

            if (_len >= _buf.Length)
            {
                return false;
            }

            int read = _body.Read(_buf, _len, _buf.Length - _len);
            if (read <= 0)
            {
                _eof = true;
                return false;
            }
            _len += read;
            return true;
        }

        private sealed class MultipartPartBodyStream(MultipartStreamReader owner) : Stream
        {
            private readonly MultipartStreamReader _owner = owner;
            private bool _done;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_done) return 0;
                int r = _owner.ReadPartBody(buffer, offset, count);
                if (r == 0) _done = true;
                return r;
            }

            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}

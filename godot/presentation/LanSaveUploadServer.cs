using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    private const int MaxBoundaryBytes = 128;
    private const long DefaultMaxHttpRequestBytes = 128L * 1024L * 1024L + 4L * 1024L * 1024L;
    private const long ModMaxHttpRequestBytes = 512L * 1024L * 1024L + 4L * 1024L * 1024L;
    private const int AuthFailureDelayMs = 500;
    private const int SocketIoTimeoutMs = 15_000;
    private const int ScanPortStart = 18080;
    private const int ScanPortEnd = 18120;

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
    private long _maxHttpRequestBytes = DefaultMaxHttpRequestBytes;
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
            long maxZipMiB = Interlocked.Read(ref _maxHttpRequestBytes) > DefaultMaxHttpRequestBytes ? 512 : 128;
            string html = BuildUploadPageHtml(activeToken, maxZipMiB);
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
            ? new ChunkedHttpBodyStream(stream, initialBody, Interlocked.Read(ref _maxHttpRequestBytes))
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
}

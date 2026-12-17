using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// AOT-safe HTTP client for pulling native save archives from a discovered LAN peer
/// using its 6-digit X-Upload-Token pairing code, bypassing system HTTP proxies and
/// staging downloaded archives into ImportStagingQueue for overwrite confirmation.
/// </summary>
[GlobalClass]
public partial class LanPeerClient : RefCounted
{
    private const long MaxPullZipBytes = 128L * 1024L * 1024L;
    private const int MaxMetaResponseBytes = 64 * 1024;
    private const int MaxErrorResponseBytes = 16 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan IdleReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TotalPullTimeout = TimeSpan.FromSeconds(180);

    internal TimeSpan? TotalPullTimeoutOverride { get; set; }
    public bool AllowLoopbackForTesting { get; set; }

    public void SetAllowLoopbackForTesting(bool enabled)
    {
        AllowLoopbackForTesting = enabled;
    }

    private sealed class PullOutcome
    {
        public bool Ok;
        public string BatchJson = "";
        public string PeerName = "";
        public int SaveCount;
        public string Error = "";

        public Godot.Collections.Dictionary ToGodotDictionary() => new()
        {
            ["ok"] = Ok,
            ["batch_json"] = BatchJson,
            ["peer_name"] = PeerName,
            ["save_count"] = SaveCount,
            ["error"] = Error,
        };
    }

    private readonly LanPullGenerationGate<PullOutcome> _pullGate = new();

    public bool IsPulling() => _pullGate.IsInFlight;

    public bool StartPullFromPeer(string ip, int port, string token, string stagingRoot = "")
    {
        string trimmedIp = (ip ?? "").Trim();
        string trimmedToken = (token ?? "").Trim();
        bool allowLoopback = AllowLoopbackForTesting;
        if (port < 1 || port > 65535)
        {
            _pullGate.TrySetImmediateFailure(BuildFailure("目标设备地址或端口无效"));
            return false;
        }
        if (!LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4(trimmedIp, out _, out string host, allowLoopback))
        {
            _pullGate.TrySetImmediateFailure(BuildFailure("仅支持连接局域网私网 IPv4 地址（10/8、172.16/12、192.168/16）"));
            return false;
        }
        if (trimmedToken.Length != 6)
        {
            _pullGate.TrySetImmediateFailure(BuildFailure("请输入对方屏幕上显示的 6 位数字配对码"));
            return false;
        }
        for (int i = 0; i < trimmedToken.Length; i++)
        {
            if (!char.IsAsciiDigit(trimmedToken[i]))
            {
                _pullGate.TrySetImmediateFailure(BuildFailure("配对码必须为 6 位数字"));
                return false;
            }
        }

        string effectiveStagingRoot = string.IsNullOrWhiteSpace(stagingRoot)
            ? new ImportStagingQueue().GetStagingRoot()
            : stagingRoot;

        if (!_pullGate.TryBeginPull(out long generation, out CancellationTokenSource? cts) || cts == null)
            return false;

        _ = Task.Run(() => ExecutePullAsync(generation, host, port, trimmedToken, effectiveStagingRoot, allowLoopback, cts), CancellationToken.None);
        return true;
    }

    public void CancelPull()
    {
        _pullGate.CancelPull();
    }

    public Godot.Collections.Dictionary PollPullResult()
    {
        return _pullGate.TryTakeCompletedResult(out PullOutcome? res) && res != null
            ? res.ToGodotDictionary()
            : new Godot.Collections.Dictionary();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelPull();
        }
        base.Dispose(disposing);
    }

    private void SetCompletedResult(long generation, PullOutcome result)
    {
        _pullGate.TrySetCompletedResult(generation, result);
    }

    private static PullOutcome BuildFailure(string error) => new()
    {
        Ok = false,
        BatchJson = "",
        PeerName = "",
        SaveCount = 0,
        Error = PathRedactor.Redact(error),
    };

    private async Task ExecutePullAsync(
        long generation,
        string host,
        int port,
        string token,
        string stagingRootOverride,
        bool allowLoopback,
        CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        TimeSpan totalTimeout = TotalPullTimeoutOverride ?? TotalPullTimeout;
        if (totalTimeout > TimeSpan.Zero)
        {
            totalCts.CancelAfter(totalTimeout);
        }
        CancellationToken pullCt = totalCts.Token;
        StagingBatchLease? batchLease = null;
        string activeBatchDir = "";
        string activeStagingRoot = "";
        bool batchCommitted = false;
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = ConnectTimeout,
                ConnectCallback = async (context, connectCt) =>
                {
                    if (!LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4(context.DnsEndPoint.Host, out IPAddress targetIp, out _, allowLoopback))
                    {
                        throw new HttpRequestException("仅支持连接局域网私网 IPv4 地址");
                    }
                    var socket = new System.Net.Sockets.Socket(
                        System.Net.Sockets.AddressFamily.InterNetwork,
                        System.Net.Sockets.SocketType.Stream,
                        System.Net.Sockets.ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };
                    try
                    {
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(connectCt);
                        timeoutCts.CancelAfter(ConnectTimeout);
                        await socket.ConnectAsync(new IPEndPoint(targetIp, context.DnsEndPoint.Port), timeoutCts.Token).ConfigureAwait(false);
                        return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            };
            using var http = new System.Net.Http.HttpClient(handler)
            {
                Timeout = RequestTimeout,
            };

            string baseUrl = $"http://{host}:{port}";

            // Step 1: Verify pairing code & read peer metadata via /api/meta (hard cap 64 KiB).
            using var metaReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/meta");
            metaReq.Headers.Add("X-Upload-Token", token);
            using HttpResponseMessage metaResp = await http.SendAsync(metaReq, HttpCompletionOption.ResponseHeadersRead, pullCt).ConfigureAwait(false);
            using CancellationTokenRegistration metaReg = pullCt.Register(() => { try { metaResp.Dispose(); } catch { } });
            if (!metaResp.IsSuccessStatusCode)
            {
                SetCompletedResult(generation, BuildFailure(FormatHttpFailure(metaResp.StatusCode, await TryReadServerErrorAsync(metaResp, pullCt).ConfigureAwait(false))));
                return;
            }

            if (metaResp.Content.Headers.ContentLength is long metaLen && metaLen > MaxMetaResponseBytes)
            {
                SetCompletedResult(generation, BuildFailure("对方设备元数据响应超过 64 KiB 上限"));
                return;
            }

            string peerName = host;
            int saveCount = 0;
            try
            {
                await using Stream metaStream = await metaResp.Content.ReadAsStreamAsync(pullCt).ConfigureAwait(false);
                (bool metaReadOk, byte[] metaBytes) = await TryReadBoundedAsync(metaStream, MaxMetaResponseBytes, pullCt, IdleReadTimeout).ConfigureAwait(false);
                if (!metaReadOk)
                {
                    SetCompletedResult(generation, BuildFailure("对方设备元数据响应超过 64 KiB 上限"));
                    return;
                }
                LanPeerMetaDto? meta = JsonSerializer.Deserialize(metaBytes, LwsmfJsonContext.Default.LanPeerMetaDto);
                if (meta != null)
                {
                    if (!string.IsNullOrWhiteSpace(meta.DeviceName))
                        peerName = meta.DeviceName;
                    saveCount = meta.SaveCount;
                }
            }
            catch (JsonException)
            {
            }

            // Step 2: Pull native saves archive via /api/pull/saves.zip and stage into ImportStagingQueue.
            using var pullReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/pull/saves.zip");
            pullReq.Headers.Add("X-Upload-Token", token);
            using HttpResponseMessage pullResp = await http.SendAsync(pullReq, HttpCompletionOption.ResponseHeadersRead, pullCt).ConfigureAwait(false);
            using CancellationTokenRegistration pullReg = pullCt.Register(() => { try { pullResp.Dispose(); } catch { } });
            if (!pullResp.IsSuccessStatusCode)
            {
                SetCompletedResult(generation, BuildFailure(FormatHttpFailure(pullResp.StatusCode, await TryReadServerErrorAsync(pullResp, pullCt).ConfigureAwait(false))));
                return;
            }

            if (pullResp.Content.Headers.ContentLength is long contentLen && contentLen > MaxPullZipBytes)
            {
                SetCompletedResult(generation, BuildFailure("对方存档压缩包体积超过 128 MiB 限制"));
                return;
            }

            var stagingQueue = new ImportStagingQueue();
            stagingQueue.SetStagingRoot(stagingRootOverride);
            string stagingRoot = stagingQueue.GetStagingRoot();
            string batchId = Guid.NewGuid().ToString("N");
            string batchDir = Path.GetFullPath(Path.Combine(stagingRoot, batchId));
            activeStagingRoot = stagingRoot;
            activeBatchDir = batchDir;

            StagingOperationResult leaseRes = ImportStagingQueue.TryAcquireBatchLease(stagingRoot, batchId, out batchLease);
            if (!leaseRes.Ok || batchLease == null)
            {
                SetCompletedResult(generation, BuildFailure(string.IsNullOrEmpty(leaseRes.Error) ? "暂存队列配额不足" : leaseRes.Error));
                return;
            }

            await using Stream zipStream = await pullResp.Content.ReadAsStreamAsync(pullCt).ConfigureAwait(false);
            long expectedPullBytes = pullResp.Content.Headers.ContentLength ?? -1;
            StagingOperationResult stageRes = await ImportStagingQueue.StageStreamAsyncWithResult(
                    zipStream,
                    stagingRoot,
                    batchId,
                    "lwsmf_peer_saves.zip",
                    "application/zip",
                    expectedPullBytes,
                    pullCt,
                    IdleReadTimeout,
                    maxZipBytesOverride: MaxPullZipBytes).ConfigureAwait(false);
            if (!stageRes.Ok || stageRes.StagedFile == null)
            {
                CleanupBatchDirSafe(batchDir, stagingRoot);
                SetCompletedResult(generation, BuildFailure(string.IsNullOrEmpty(stageRes.Error) ? "暂存对方存档失败" : stageRes.Error));
                return;
            }
            ImportBatchFilePayload stagedFile = stageRes.StagedFile;

            if (!string.Equals(stagedFile.DetectedMagic, "zip", StringComparison.Ordinal))
            {
                CleanupBatchDirSafe(batchDir, stagingRoot);
                SetCompletedResult(generation, BuildFailure("对方返回的存档包不是有效的 ZIP 压缩格式"));
                return;
            }

            if (stagedFile.SizeBytes > MaxPullZipBytes)
            {
                CleanupBatchDirSafe(batchDir, stagingRoot);
                SetCompletedResult(generation, BuildFailure("对方存档压缩包体积超过 128 MiB 限制"));
                return;
            }

            var batch = new ImportBatchPayload
            {
                SchemaVersion = ImportStagingQueue.CurrentSchemaVersion,
                BatchId = batchId,
                Source = "lan_peer_pull",
                TimestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Files = new List<ImportBatchFilePayload> { stagedFile },
                Warnings = new List<string>(),
            };
            StagingOperationResult enqueueRes = stagingQueue.EnqueueBatchWithResult(batch, stagingRoot);
            if (!enqueueRes.Ok)
            {
                CleanupBatchDirSafe(batchDir, stagingRoot);
                SetCompletedResult(generation, BuildFailure(string.IsNullOrEmpty(enqueueRes.Error) ? "写入导入队列失败" : enqueueRes.Error));
                return;
            }
            batchCommitted = true;

            string batchJson = JsonSerializer.Serialize(batch, PresentationJsonContext.SaveIndented.ImportBatchPayload);
            SetCompletedResult(generation, new PullOutcome
            {
                Ok = true,
                BatchJson = batchJson,
                PeerName = peerName,
                SaveCount = saveCount,
                Error = "",
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetCompletedResult(generation, BuildFailure("已取消连接对方设备"));
        }
        catch (OperationCanceledException)
        {
            SetCompletedResult(generation, BuildFailure("连接或传输超时，请重试"));
        }
        catch (HttpRequestException ex)
        {
            SetCompletedResult(generation, BuildFailure($"无法连接到对方设备，请确认双方在同一 Wi-Fi 且未关闭传档页（{PathRedactor.Redact(ex.Message)}）"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            if (ct.IsCancellationRequested)
                SetCompletedResult(generation, BuildFailure("已取消连接对方设备"));
            else if (totalCts.IsCancellationRequested)
                SetCompletedResult(generation, BuildFailure("连接或传输超时，请重试"));
            else
                SetCompletedResult(generation, BuildFailure($"拉取对方存档时连接中断: {PathRedactor.Redact(ex.Message)}"));
        }
        catch (Exception ex)
        {
            SetCompletedResult(generation, BuildFailure($"拉取对方存档失败: {PathRedactor.Redact(ex.Message)}"));
        }
        finally
        {
            if (!batchCommitted && !string.IsNullOrEmpty(activeBatchDir) && !string.IsNullOrEmpty(activeStagingRoot))
            {
                CleanupBatchDirSafe(activeBatchDir, activeStagingRoot);
            }
            batchLease?.Dispose();
            _pullGate.CompleteExecution(cts);
        }
    }

    private static void CleanupBatchDirSafe(string batchDir, string stagingRoot)
    {
        if (!ImportStagingQueue.IsPathInsideDirectory(batchDir, stagingRoot))
            return;
        try
        {
            if (Directory.Exists(batchDir))
                Directory.Delete(batchDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<(bool WithinLimit, byte[] Data)> TryReadBoundedAsync(
        Stream stream,
        int maxBytes,
        CancellationToken ct,
        TimeSpan idleReadTimeout)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        byte[] buf = new byte[Math.Min(maxBytes + 1, 8192)];
        int total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(idleReadTimeout);
                try
                {
                    read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("读取响应超时");
                }
            }
            if (read <= 0)
                break;
            total += read;
            if (total > maxBytes)
                return (false, Array.Empty<byte>());
            ms.Write(buf, 0, read);
        }
        return (true, ms.ToArray());
    }

    private static async Task<string> TryReadServerErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            await using Stream errStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            (bool withinLimit, byte[] bytes) = await TryReadBoundedAsync(errStream, MaxErrorResponseBytes, ct, IdleReadTimeout).ConfigureAwait(false);
            if (!withinLimit || bytes.Length == 0)
                return "";
            string raw = System.Text.Encoding.UTF8.GetString(bytes);
            if (string.IsNullOrWhiteSpace(raw))
                return "";
            if (raw.TrimStart().StartsWith('{'))
            {
                LanUploadResponseDto? dto = JsonSerializer.Deserialize(raw, PresentationJsonContext.Default.LanUploadResponseDto);
                if (dto != null && !string.IsNullOrWhiteSpace(dto.Error))
                    return dto.Error;
            }
            return LanPeerDiscoveryProtocol.SanitizeLabel(raw, 120);
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return "";
        }
    }

    private static string FormatHttpFailure(HttpStatusCode status, string serverErr)
    {
        if (!string.IsNullOrWhiteSpace(serverErr))
            return serverErr;
        return status switch
        {
            HttpStatusCode.Forbidden => "6 位配对码错误或已过期，请核对对方屏幕",
            HttpStatusCode.TooManyRequests => "配对码错误次数过多，请稍后重试",
            HttpStatusCode.NotFound => "对方当前暂无可拉取的存档文件",
            _ => $"对方返回错误（HTTP {(int)status}）",
        };
    }
}

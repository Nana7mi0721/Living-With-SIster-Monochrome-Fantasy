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
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private bool _inFlight;
    private Godot.Collections.Dictionary? _completedResult;

    public bool IsPulling()
    {
        lock (_gate)
        {
            return _inFlight;
        }
    }

    public bool StartPullFromPeer(string ip, int port, string token, string stagingRoot = "")
    {
        string trimmedIp = (ip ?? "").Trim();
        string trimmedToken = (token ?? "").Trim();
        if (!IPAddress.TryParse(trimmedIp, out IPAddress? parsedIp) || port < 1 || port > 65535)
        {
            SetCompletedResult(BuildFailure("目标设备地址或端口无效"));
            return false;
        }
        if (trimmedToken.Length != 6)
        {
            SetCompletedResult(BuildFailure("请输入对方屏幕上显示的 6 位数字配对码"));
            return false;
        }
        for (int i = 0; i < trimmedToken.Length; i++)
        {
            if (!char.IsAsciiDigit(trimmedToken[i]))
            {
                SetCompletedResult(BuildFailure("配对码必须为 6 位数字"));
                return false;
            }
        }

        if (parsedIp.IsIPv4MappedToIPv6)
            parsedIp = parsedIp.MapToIPv4();
        string host = parsedIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{parsedIp}]"
            : parsedIp.ToString();

        CancellationToken ct;
        lock (_gate)
        {
            if (_inFlight)
                return false;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            ct = _cts.Token;
            _inFlight = true;
            _completedResult = null;
        }

        _ = Task.Run(() => ExecutePullAsync(host, port, trimmedToken, stagingRoot ?? "", ct), CancellationToken.None);
        return true;
    }

    public void CancelPull()
    {
        lock (_gate)
        {
            if (_cts != null)
            {
                try { _cts.Cancel(); } catch { }
            }
            _inFlight = false;
        }
    }

    public Godot.Collections.Dictionary PollPullResult()
    {
        lock (_gate)
        {
            if (_completedResult == null)
                return new Godot.Collections.Dictionary();
            Godot.Collections.Dictionary res = _completedResult;
            _completedResult = null;
            return res;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelPull();
            lock (_gate)
            {
                _cts?.Dispose();
                _cts = null;
            }
        }
        base.Dispose(disposing);
    }

    private void SetCompletedResult(Godot.Collections.Dictionary result)
    {
        lock (_gate)
        {
            _inFlight = false;
            _completedResult = result;
        }
    }

    private static Godot.Collections.Dictionary BuildFailure(string error) => new()
    {
        ["ok"] = false,
        ["batch_json"] = "",
        ["peer_name"] = "",
        ["save_count"] = 0,
        ["error"] = error,
    };

    private async Task ExecutePullAsync(string host, int port, string token, string stagingRootOverride, CancellationToken ct)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = ConnectTimeout,
            };
            using var http = new System.Net.Http.HttpClient(handler)
            {
                Timeout = RequestTimeout,
            };

            string baseUrl = $"http://{host}:{port}";

            // Step 1: Verify pairing code & read peer metadata via /api/meta.
            using var metaReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/meta");
            metaReq.Headers.Add("X-Upload-Token", token);
            using HttpResponseMessage metaResp = await http.SendAsync(metaReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!metaResp.IsSuccessStatusCode)
            {
                SetCompletedResult(BuildFailure(FormatHttpFailure(metaResp.StatusCode, await TryReadServerErrorAsync(metaResp, ct).ConfigureAwait(false))));
                return;
            }

            string peerName = host;
            int saveCount = 0;
            try
            {
                await using Stream metaStream = await metaResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                LanPeerMetaDto? meta = await JsonSerializer.DeserializeAsync(metaStream, LwsmfJsonContext.Default.LanPeerMetaDto, ct).ConfigureAwait(false);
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
            using HttpResponseMessage pullResp = await http.SendAsync(pullReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!pullResp.IsSuccessStatusCode)
            {
                SetCompletedResult(BuildFailure(FormatHttpFailure(pullResp.StatusCode, await TryReadServerErrorAsync(pullResp, ct).ConfigureAwait(false))));
                return;
            }

            if (pullResp.Content.Headers.ContentLength is long contentLen && contentLen > MaxPullZipBytes)
            {
                SetCompletedResult(BuildFailure("对方存档压缩包体积超过 128 MiB 限制"));
                return;
            }

            var stagingQueue = new ImportStagingQueue();
            if (!string.IsNullOrWhiteSpace(stagingRootOverride))
                stagingQueue.SetStagingRoot(stagingRootOverride);
            string stagingRoot = stagingQueue.GetStagingRoot();
            string batchId = Guid.NewGuid().ToString("N");

            await using Stream zipStream = await pullResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            if (!ImportStagingQueue.StageStream(
                    zipStream,
                    stagingRoot,
                    batchId,
                    "lwsmf_peer_saves.zip",
                    "application/zip",
                    MaxPullZipBytes,
                    out ImportBatchFilePayload? stagedFile,
                    out string stageErr) || stagedFile == null)
            {
                SetCompletedResult(BuildFailure(string.IsNullOrEmpty(stageErr) ? "暂存对方存档失败" : stageErr));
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
            if (!stagingQueue.EnqueueBatch(batch))
            {
                SetCompletedResult(BuildFailure(string.IsNullOrEmpty(stagingQueue.LastError) ? "写入导入队列失败" : stagingQueue.LastError));
                return;
            }

            string batchJson = JsonSerializer.Serialize(batch, LwsmfJsonContext.SaveIndented.ImportBatchPayload);
            SetCompletedResult(new Godot.Collections.Dictionary
            {
                ["ok"] = true,
                ["batch_json"] = batchJson,
                ["peer_name"] = peerName,
                ["save_count"] = saveCount,
                ["error"] = "",
            });
        }
        catch (OperationCanceledException)
        {
            SetCompletedResult(BuildFailure("已取消连接对方设备"));
        }
        catch (HttpRequestException ex)
        {
            SetCompletedResult(BuildFailure($"无法连接到对方设备，请确认双方在同一 Wi-Fi 且未关闭传档页（{ex.Message}）"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            SetCompletedResult(BuildFailure($"拉取对方存档时连接中断: {ex.Message}"));
        }
    }

    private static async Task<string> TryReadServerErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            string raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
                return "";
            if (raw.TrimStart().StartsWith('{'))
            {
                LanUploadResponseDto? dto = JsonSerializer.Deserialize(raw, LwsmfJsonContext.Default.LanUploadResponseDto);
                if (dto != null && !string.IsNullOrWhiteSpace(dto.Error))
                    return dto.Error;
            }
            return LanPeerDiscoveryProtocol.SanitizeLabel(raw, 120);
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException)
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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class LanSaveUploadServer
{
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
}

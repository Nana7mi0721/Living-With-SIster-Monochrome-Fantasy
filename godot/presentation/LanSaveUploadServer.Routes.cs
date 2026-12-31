using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class LanSaveUploadServer
{
    public int GetShareableModCount()
    {
        string modsDir;
        lock (_lifecycleLock)
        {
            if (_transferMode != "mod")
                return 0;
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
        bool isMetaPath = path is "/api/meta" or "/api/peer/meta";
        bool isPullPath = path is "/api/pull/saves.zip" or "/api/pull-saves";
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
        bool tokenExpired;
        bool isModMode;
        string sharedDirectory;
        long maxRequestBytes;
        lock (_lifecycleLock)
        {
            tokenExpired = IsTokenExpiredUnsafe();
            if (tokenExpired)
                _token = "";
            activeToken = _token;
            isModMode = _transferMode == "mod";
            sharedDirectory = isModMode ? _modsDirectory : _saveDirectory;
            maxRequestBytes = Interlocked.Read(ref _maxHttpRequestBytes);
        }

        long remainingLockoutMs = _authFailures.RemainingLockoutMs(remoteIp);
        if (remainingLockoutMs > 0)
        {
            await WriteRateLimitResponseAsync(stream, isApiPath, remainingLockoutMs, ct).ConfigureAwait(false);
            return true;
        }

        if (tokenExpired || !IsTokenValid(activeToken, providedToken))
        {
            lock (_lifecycleLock)
            {
                if (!tokenExpired && ++_consecutiveAuthFailures >= MaxConsecutiveTokenFailures)
                    RotateTokenUnsafe();
            }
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
        lock (_lifecycleLock) { _consecutiveAuthFailures = 0; }
        if (isModMode ? isPullPath : isPeerModsPath || isPeerModsDownloadPath)
        {
            await WriteJsonResponseAsync(stream, 403, "Forbidden", new LanUploadResponseDto
            {
                Ok = false,
                Error = "当前传输模式不允许此操作",
            }, ct).ConfigureAwait(false);
            return true;
        }
        TouchActivity();

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && string.Equals(path, "/", StringComparison.Ordinal))
        {
            long maxZipMiB = maxRequestBytes > DefaultMaxHttpRequestBytes ? 512 : 128;
            byte[] nonceBytes = new byte[16];
            System.Security.Cryptography.RandomNumberGenerator.Fill(nonceBytes);
            string cspNonce = Convert.ToBase64String(nonceBytes);
            string html = BuildUploadPageHtml(activeToken, maxZipMiB, isModMode || maxZipMiB > 128, cspNonce);
            await WriteHtmlResponseAsync(stream, 200, "OK", html, ct, cspNonce).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && isUploadPath)
        {
            await HandleUploadPostAsync(stream, headers, initialBody, isModMode,
                isModMode ? maxRequestBytes : DefaultMaxHttpRequestBytes, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isMetaPath)
        {
            await HandlePeerMetaGetAsync(stream, isModMode, sharedDirectory, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isPullPath)
        {
            await HandlePullSavesZipGetAsync(stream, sharedDirectory, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isPeerModsPath)
        {
            await HandlePeerModsListGetAsync(stream, sharedDirectory, ct).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && isPeerModsDownloadPath)
        {
            await HandlePeerModDownloadGetAsync(stream, sharedDirectory, rawQuery, ct).ConfigureAwait(false);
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

    private async Task HandlePeerMetaGetAsync(NetworkStream stream, bool isModMode, string sharedDirectory, CancellationToken ct)
    {
        string deviceName;
        string platform;
        string appVersion;
        lock (_lifecycleLock)
        {
            deviceName = _deviceName;
            platform = _platform;
            appVersion = _appVersion;
        }

        List<string> files = isModMode ? [] : CollectNativeTransferableSaveFileNames(sharedDirectory);
        int slotCount = CountSlotSaveFiles(files);
        int modCount = isModMode ? CollectShareableModZipNames(sharedDirectory).Count : 0;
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

    private async Task HandlePeerModsListGetAsync(NetworkStream stream, string modsDir, CancellationToken ct)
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
            string deviceName;
            string platform;
            lock (_lifecycleLock)
            {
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

    private async Task HandlePeerModDownloadGetAsync(NetworkStream stream, string modsDir, string rawQuery, CancellationToken ct)
    {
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

    private async Task HandlePullSavesZipGetAsync(NetworkStream stream, string saveDir, CancellationToken ct)
    {
        string stagingRoot;
        lock (_lifecycleLock)
        {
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
}

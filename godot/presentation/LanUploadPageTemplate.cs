using Godot;

namespace Lwsmf.Presentation;

public partial class LanSaveUploadServer : RefCounted
{
    internal static string BuildUploadPageHtml(string token, long maxZipMiB = 128, bool modMode = false, string cspNonce = "")
    {
        string nonceAttr = string.IsNullOrEmpty(cspNonce) ? "" : $" nonce=\"{cspNonce}\"";
        string pageTitle = modMode ? "妹相随 ～黑白世界的缤纷冒险～ 局域网导入 Mod" : "妹相随 ～黑白世界的缤纷冒险～ 局域网传档";
        string heading = modMode ? "局域网导入 Mod" : "局域网存档上传";
        string hintText = modMode
            ? $"支持拖拽或选择 Mod 压缩包（.zip，上限 {maxZipMiB} MiB），上传后自动安装到 Mod 目录。请保持游戏停留在扫码页面。"
            : $"支持拖拽或选择 .sav / .rpgsave / .json / .zip 存档或 Mod 压缩包（单档上限 32 MiB，ZIP 上限 {maxZipMiB} MiB，最多 20 个文件）。请保持游戏停留在扫码页面。";
        string dropText = modMode ? "点击选择 Mod 压缩包（.zip），或拖拽文件到此区域" : "点击选择存档文件，或拖拽文件到此区域";
        string acceptAttr = modMode ? ".zip" : ".sav,.rpgsave,.json,.zip";
        string uploadBtnText = modMode ? "开始上传 Mod 到游戏" : "开始上传到游戏";
        int uploadTimeoutMs = modMode ? 600_000 : 180_000;
        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>{{pageTitle}}</title>
<style{{nonceAttr}}>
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
  <h1>{{heading}}</h1>
  <p class="hint">{{hintText}}</p>
  <div id="dropzone" class="dropzone">
    <p>{{dropText}}</p>
    <div class="sub">Token 已绑定 · 上传过程仅在本地局域网传输</div>
    <input id="fileInput" type="file" multiple accept="{{acceptAttr}}" style="display:none">
  </div>
  <div id="fileList" class="file-list"></div>
  <button id="uploadBtn" type="button" disabled>{{uploadBtnText}}</button>
  <button id="cancelBtn" type="button" class="btn-secondary" style="display:none">取消上传</button>
  <div id="progressWrap" class="progress-wrap"><div id="progressBar" class="progress-bar"></div></div>
  <div id="status" class="status">尚未选择文件</div>
</div>
<script{{nonceAttr}}>
(function() {
  var initialPageUrl = window.location.href;
  try {
    if (window.history && typeof window.history.replaceState === "function" && window.location && window.location.search) {
      window.history.replaceState(null, "", "/");
    }
  } catch (e) {}
  var token = {{System.Text.Json.JsonSerializer.Serialize(token, PresentationJsonContext.Default.String)}};
  var UPLOAD_TIMEOUT_MS = {{uploadTimeoutMs}};
  var dropzone = document.getElementById("dropzone");
  var fileInput = document.getElementById("fileInput");
  var fileList = document.getElementById("fileList");
  var uploadBtn = document.getElementById("uploadBtn");
  var cancelBtn = document.getElementById("cancelBtn");
  var progressWrap = document.getElementById("progressWrap");
  var progressBar = document.getElementById("progressBar");
  var statusEl = document.getElementById("status");
  var selectedFiles = [];
  var renderToken = 0;
  var activeXhr = null;

  function finishUpload(clearSelection) {
    activeXhr = null;
    if (cancelBtn) cancelBtn.style.display = "none";
    if (clearSelection) {
      selectedFiles = [];
      fileInput.value = "";
      fileList.innerHTML = "";
      uploadBtn.disabled = true;
    } else {
      uploadBtn.disabled = selectedFiles.length === 0;
    }
  }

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
    var MAX_ZIP_BYTES = {{maxZipMiB}} * 1024 * 1024;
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
        hardError = f.name + " 超出单文件上限（{{maxZipMiB}} MiB），请检查后再上传。";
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
      setStatus("检测到 ZIP 魔数，适用 {{maxZipMiB}} MiB 上限，点击下方按钮开始上传。", "ok");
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

  if (cancelBtn) {
    cancelBtn.addEventListener("click", function() {
      if (activeXhr) {
        activeXhr.abort();
      }
    });
  }

  uploadBtn.addEventListener("click", function() {
    if (selectedFiles.length === 0 || activeXhr) return;
    var formData = new FormData();
    for (var i = 0; i < selectedFiles.length; i++) {
      formData.append("files", selectedFiles[i], selectedFiles[i].name);
    }
    uploadBtn.disabled = true;
    if (cancelBtn) cancelBtn.style.display = "block";
    progressWrap.style.display = "block";
    progressBar.style.width = "0%";
    setStatus("正在上传，请勿离开游戏画面...", "");

    var xhr = new XMLHttpRequest();
    activeXhr = xhr;
    xhr.open("POST", "/upload", true);
    xhr.timeout = UPLOAD_TIMEOUT_MS;
    xhr.setRequestHeader("X-Upload-Token", token);
    xhr.upload.onprogress = function(e) {
      if (e.lengthComputable && e.total > 0) {
        var pct = Math.min(100, Math.round((e.loaded / e.total) * 100));
        progressBar.style.width = pct + "%";
        setStatus("正在上传... " + pct + "%", "");
      }
    };
    xhr.onload = function() {
      var msg = "";
      try {
        var data = JSON.parse(xhr.responseText || "{}");
        if (xhr.status >= 200 && xhr.status < 300 && data.ok) {
          progressBar.style.width = "100%";
          finishUpload(true);
          setStatus("上传成功！共接收 " + data.file_count + " 个文件，请在游戏内确认导入。", "ok");
          return;
        }
        msg = data.error || ("上传失败 (HTTP " + xhr.status + ")");
      } catch (err) {
        msg = "上传失败 (HTTP " + xhr.status + ")";
      }
      finishUpload(false);
      setStatus(msg, "err");
    };
    xhr.onerror = function() {
      finishUpload(false);
      setStatus("网络连接中断，请确认手机与电脑处于同一局域网且游戏保持前台。", "err");
    };
    xhr.ontimeout = function() {
      finishUpload(false);
      setStatus("上传超时，请检查网络连接后重试。", "err");
    };
    xhr.onabort = function() {
      finishUpload(false);
      setStatus("已取消上传。", "warn");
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
      var currentUrl = initialPageUrl || window.location.href;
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
}

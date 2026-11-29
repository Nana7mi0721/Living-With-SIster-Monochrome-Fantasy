# iOS CI 冷导入与 GitHub 拉取重试修复报告

日期：2026-11-29

基线：`6420ce3`（修复前）

## 问题

`release_packager.bat` 的 iOS 引擎壳拉取连续失败，表现为两个独立故障：

1. GitHub Actions `ios-unsigned.yml` 在 `Build engine-only unsigned IPA` 步骤失败：
   `SCRIPT ERROR: Parse Error: Could not find type "VmController" in the current scope.`
2. 本机轮询 workflow 时抛出：
   `http.client.IncompleteRead(71128 bytes read, 47545 more expected)`。

## 根因

### 1. 干净 CI 缺少 C# 全局类的 Debug 程序集

本机存在 `godot/.godot/global_script_class_cache.cfg`，其中已注册 `VmController`；该目录被 `.gitignore` 排除，干净 CI 不存在。iOS 打包脚本先构建 `Release`，随即执行 Godot headless `--import`。此时 GDScript 的静态类型引用（如 `GameRoot.gd` 的 `VmController`）早于 C# 全局类注册被解析，导致 import 返回 1。

隔离复现结果：

| 方案 | 结果 |
| :--- | :--- |
| 仅 `Release` + 干净 `.godot` | 失败，缺少全部 C# 全局类 |
| 仅 `Debug` | 成功 |
| `--build-solutions` 单次调用 | 仍失败，需二次 import |
| `Release` 后连续 import 两次 | 第二次仍失败 |
| `Release` + 额外 `Debug` | 成功，缓存包含 `VmController` |

### 2. GitHub 响应被中途截断

`IncompleteRead` 表示 HTTP `Content-Length` 未读满，连接被服务端或中间网络设备提前关闭。原 `request_json` 只捕获 `HTTPError/URLError`，没有处理 `http.client.IncompleteRead`、`RemoteDisconnected`、连接重置和超时，因此直接抛栈退出。

## 修复

- `tools/package_ios.sh`：在 Release 构建后、Godot import 前额外构建 Debug 程序集。Release 继续用于导出，Debug 仅用于 headless editor 注册 C# 全局类。
- `tools/mobile/github_ios_ci.py`：
  - GET/HEAD 请求对 `IncompleteRead`、`RemoteDisconnected`、连接重置、超时、TLS 错误、JSON 截断进行有限次指数退避重试；
  - 对 HTTP 429/500/502/503/504 重试，并尊重 `Retry-After`；
  - 非幂等 POST 不自动重试；
  - 产物下载校验 `Content-Length`，半截文件在重试前删除。
- `tools/mobile/test_mobile_tools.py`：新增截断 JSON、截断下载、404 不重试三类回归用例，并校验 iOS 脚本在 import 前构建 Debug。

## 验证

- `dotnet build godot/Lwsmf.csproj -c Release`：0 警告 / 0 错误。
- `python -m unittest tools.mobile.test_mobile_tools`：38 项通过。
- 隔离干净缓存 import：`Release + Debug` 返回 0，生成的全局类缓存包含 `VmController`。
- `bash tools/godot_check.sh`：36/38。仅 `Smoke` 与 `M13 slot 1` 失败；两者均由本机 `work/retail_backup/Save/SaveData01.sav` 被真实进度覆盖触发（387,265 B，测试基线 366,146 B），与本轮工具链修改无关，已在 `docs/godot/RELEASE.md` 记录。
- `LWsmf_RENDER=1 bash tools/godot_check.sh`：OpenGL3 的 `DialogDrawTest` 与 `PictureRoundtripTest` 通过；其余同样为上述 36/38 边界。


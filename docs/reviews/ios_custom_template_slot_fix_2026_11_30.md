# iOS 定制模板相机槽位误注入修复与模板生成报告

- **基线提交**：`42730b5`（`release_packager.bat` 显示 iOS 仅有官方模板）
- **日期**：2026-11-30
- **适用范围**：`tools/templates/build_custom_template.py`、`.github/workflows/custom-templates.yml`

## 1. 结论

现有 iOS 定制模板构建流程会把主引擎静态库同时写入 `libgodot.ios` 与 `libgodot_camera.ios` 两个 arm64 槽位，导致模板体积异常增大，并可能让 Xcode 在同时链接两个 xcframework 时遇到重复符号。现已将注入范围收窄为主引擎库，并要求每次替换必须恰好命中一个条目。

## 2. 根因

`inject_ios_static_lib()` 原先只根据 `.a`、`release`、`arm64`、`libgodot` 等宽泛条件匹配。对 Godot 4.7.2 的官方 `ios.zip` 而言，以下条目都会命中：

- `libgodot.ios.release.xcframework/ios-arm64/libgodot.a`
- `libgodot_camera.ios.release.xcframework/ios-arm64/libgodot_camera.a`

实际一次构建把 `144,122,904 B` 主引擎库写入了两个槽位，而官方相机库仅 `84,240 B`。由此生成的 `ios.zip` 为 `234,327,551 B`，反而大于官方 `209,219,913 B` 模板。

## 3. 修复

- 注入条件排除 `libgodot_camera`、`visionos` 与 `xros`，只允许真机 iOS Release 主引擎库命中。
- 将“至少命中一个”收紧为“必须恰好命中一个”，结构不符时直接失败，避免静默生成错误模板。
- `custom-templates.yml` 新增产物结构门禁，校验主引擎库与相机库均存在、尺寸关系合理且内容不相同。
- `test_mobile_tools.py` 增加相机库、visionOS 条目保持原样以及仅含相机库时必须失败的回归用例。

## 4. 生成与验真

推送修复后，`custom-templates.yml` Run [`#46456123862`](https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/runs/46456123862) 的 iOS job 通过，日志包含 `IOS_TEMPLATE_VERIFY_OK`，随后 iOS 定制模板烟测成功。最终产物：

- `ios.zip`：`198,141,201 B`
- SHA-256：`d3b4763fb273cc01ab4d613dde0da4b220f619749f7e52183baabde9d4d6484e`
- 主引擎库：`144,122,904 B`，已替换
- 相机库：`84,240 B`，与官方模板逐字节一致
- ZIP：92 个条目，CRC 检查通过
- 相对官方模板缩小 `11,078,712 B`；相对错误产物缩小 `36,186,350 B`

随后 `ios-unsigned.yml` Run [`#46459691526`](https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/runs/46459691526) 成功：

- `custom-ios-tpl` 精确缓存命中 `cache-hit=true`
- 日志确认 `auto-detected custom iOS template`
- 新引擎壳：`22,891,997 B`，SHA-256 `a243ae75ed6a9ddc953594929ecea1813e7e6c64663fd49a667e970c175d5164`
- 相比旧官方模板引擎壳 `31,178,723 B` 缩小 `8,286,726 B`（约 26.6%）

`python tools/release_tui.py --check` 现显示 `定制 2D Mono 模板 = OK`、`iOS: 188.96 MiB`，且 iOS 引擎壳指向本次定制模板产物。

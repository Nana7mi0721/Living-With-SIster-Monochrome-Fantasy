# 第三方格式研究参考（Vendor References）

本目录仅保留 WOLF RPG 数据格式研究所需的上游工具源码与说明，全部为开发期
离线参考，不参与游戏运行时构建，也不随发行安装包分发。

| 工具 | 上游仓库 | 用途 | 许可与收录状态 |
| :--- | :--- | :--- | :--- |
| WolfDec | <https://github.com/Sinflower/WolfDec> | `.wolf` 包解密与解包参考实现 | 上游未提供明确 LICENSE，且含 DxLib 派生代码；仅记录来源，不再收录源码 |
| WolfTL | <https://github.com/Sinflower/WolfTL> | `.dat` / `.mps` 翻译数据提取参考实现 | 仓库内附 `LICENSE`，按上游许可保留 |
| WolfSave | <https://github.com/Sinflower/WolfSave> | WOLF 存档结构解析参考实现 | 仓库内附 `LICENSE`（MIT），按上游许可保留 |

上游地址与许可状态以对应仓库当前 README / LICENSE 为准。若需重新引入
WolfDec 源码，必须先确认上游许可并补充完整的版权与许可文件。

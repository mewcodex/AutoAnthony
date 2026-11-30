# 东尼算法（Auto-Anthonyology）

[English](README.md) | [简体中文](README.zh-CN.md)

![东尼算法模组图片](ChaosMode/assets/mod_image.png)

东尼算法是一个《杀戮尖塔 2》卡池随机模组，灵感来自《以撒的结合》的 DELETE THIS 挑战。每局开始时，
模组会把原版卡牌拆成可复用的 unit operation，再重新组装出包含名称、卡图、升级、目标和实际效果的新卡池。

模组目前处于开放测试阶段，适配《杀戮尖塔 2》`0.114.x`，支持战士、猎手、故障机器人、亡灵契约师、
储君、愚者以及两种无色卡池。

当前开发版本：**0.3.174**。接口与组件行为变化请参阅双语 [API 更新记录](https://github.com/mewcodex/AutoAnthony/wiki/API-更新记录)。
可直接下载[最新 Release](https://github.com/mewcodex/AutoAnthony/releases/latest)，或查看[114版适配记录](docs/game-v0.114-migration.md)。

## 主要功能

- 按角色替换卡池，沿用稳定卡槽并参考原版稀有度和费用分布。
- 将完整结构化卡牌定义写入本局快照，保证读档和联机时效果稳定。
- 提供终极混乱、数值平衡/激进、数值随机、添加东尼算法/原版卡牌、替换初始卡、随机卡图和三种惊喜模式。
- “拆解原版卡”可让尚未重组的原版卡也使用已审阅的组件逻辑渲染描述，不改变其本体执行逻辑。
- 安装 Card Tinkering 衍生模组后，可在设置中开启“随时编辑”，从战斗外（包括战斗奖励页）的卡组页面进入工匠台。
- 使用带版本的 `OperationRuntimeSpec` 执行卡牌，不依赖中文或英文描述判断游戏逻辑。
- 提供组件 API v3，允许其他角色模组注册组件池、出率、数值与关键词策略、语义标记、稳定本地化 ID、
  运行时处理器、提示和随机卡槽位。
- 提供 v114 非多人原版卡的 660 条只读拆解记录；配套编辑器可选地编辑全部 567 张角色/无色原版牌，且不会
  替换原版卡池或转换未修改的牌。

## 安装

可直接订阅 [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028)，或将构建后的
`AutoAnthony` 文件夹复制到游戏的 `mods` 目录。多人游戏的所有参与者应使用兼容版本的东尼算法及角色模组。
房主提供生成设置和完整随机卡池，客户端安装这份定义，不再各自重新生成一套卡池。

## 构建

需要安装 .NET 10 SDK、Python 3、PowerShell，并准备《杀戮尖塔 2》`0.114.x`：

```powershell
$env:STS2_GAME_DIR = "C:\path\to\Slay the Spire 2"
.\build.ps1
```

成品输出到 `ChaosMode/build/AutoAnthony`。构建过程会验证结构化组件目录、运行规格、执行路由、本地化边界，
并编译一个模拟外部模组的 API 契约项目。

运行 `.\deploy.ps1` 可以构建并安装到游戏的 `mods/AutoAnthony` 目录。传入 `-UploaderRoot <目录>`
也会同步到该目录下的 `AutoAnthony/content`，传入 `-PackagePath <目录>` 则使用已构建的成品。
部署会在切换前准备好两个目的地。上传创意工坊仍是单独的步骤。

单独运行生成器自检：

```powershell
dotnet run --project .\ChaosCardGenerator\ChaosCardGenerator.csproj -c Release -- --self-test
```

## 组件 API

升级到当前游戏版本时，可先阅读 [113版与愚者](https://github.com/mewcodex/AutoAnthony/wiki/113版与愚者)，
了解重新编译要求、旋律元数据、原生变量绑定、本卡减费估值与存档兼容规则。

请从 [组件 API Wiki 中文首页](https://github.com/mewcodex/AutoAnthony/wiki/组件-API-概览) 开始阅读。
仓库内还提供简明契约 [COMPONENT_API.md](COMPONENT_API.md) 和不依赖角色框架的
[`WatcherComponentAdapter.cs.txt`](examples/WatcherComponentAdapter.cs.txt) 示例。

卡牌编辑类配套模组另请参阅
[卡牌编辑与设置 API](https://github.com/mewcodex/AutoAnthony/wiki/卡牌编辑与设置-API)。

API 只依赖稳定的 ASCII 标识符和结构化运行数据，不要求 BaseLib、RitsuLib 或某一种角色模组框架。

## 目录结构

- `ChaosMode/`：游戏运行时、解释器、存档、设置和 Harmony 补丁。
- `ChaosCardGenerator/`：独立生成器、平衡模型、组件目录、升级逻辑和审计逻辑。
- `CardTinkering/`：可选卡牌编辑衍生模组源码及其东尼算法接口适配。
- `ApiContractSmoke/`：以外部模组身份编译的 API 契约测试。
- `tests/`：生成器及运行时专项回归，包括多人开局准备和星费缓存。
- `scripts/`：目录、执行、本地化边界和数值估值审计脚本。
- `*_unit_operations.md`：经人工审核并嵌入生成器的双语组件拆解数据。
- `audits/structured_operation_refactor/`：构建所需的结构化兼容审计基线。
- `tools/pack_godot_pck.py`：构建时使用的最小 Godot 4 PCK 打包工具。

## 参与开发

不要让游戏逻辑依赖本地化描述。新增 operation 时需要同时提供结构化运行规格、价值模型、执行路由、中英文
文本投影以及相应审计覆盖。提交前请运行完整构建和生成器自检。

## 作者

作者：Alriph。GitHub 仓库以 `mewcodex` 账号维护。

## 许可证

[MIT](LICENSE)

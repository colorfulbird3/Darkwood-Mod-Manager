# Darkwood Mod Manager (DMM)

**作者 / Author** · [colorfulbird3](https://github.com/colorfulbird3/)

DMM 是《阴暗森林》（Darkwood）的 Windows 模组管理器。它可以导入 BepInEx 插件、切换单人和联机整合包，并在尝试新模组前备份存档。

DMM manages BepInEx plugins for Darkwood on Windows. Keep separate solo and co-op profiles and back up saves before trying new mods.

[GitHub Releases](https://github.com/colorfulbird3/Darkwood-Mod-Manager/releases) · [Nexus Mods](https://www.nexusmods.com/darkwood/mods/52) · [Mod DB](https://www.moddb.com/games/darkwood/downloads/darkwood-mod-manager-dmm-v011-windows-x64) · [截图 / Screenshots](https://www.nexusmods.com/darkwood/mods/52?tab=images)

**同一作者的项目 / Also by colorfulbird3** · [Darkwood Multiplayer Framework (DMF)](https://github.com/colorfulbird3/Darkwood-Multiplayer-framework) · [Nexus Mods](https://www.nexusmods.com/darkwood/mods/53) · [Mod DB](https://www.moddb.com/mods/darkwood-multiplayer-framework-dmf)

DMM 可独立使用。需要合作联机时可另装 DMF。DMM works on its own. Install DMF separately for co-op.

[下载 v0.2.0（Windows x64）](https://github.com/colorfulbird3/Darkwood-Mod-Manager/releases/download/v0.2.0/Darkwood-Mod-Manager-v0.2.0-win-x64.zip) · [English](README_EN.md) · [模组兼容性](docs/compatibility.md) · [从源码构建](#从源码构建)

## v0.2.0 · 模组市场与联机工具

在首页拖入 ZIP 或文件夹，或从市场下载到 MOD 库。联机前，在「整合包工具」里与队友交换 JSON，先核对插件版本和配置，再检查快捷键冲突。配置编辑器保存前会备份原文件。下载管理可查看最近 50 个任务。

[安装与升级、Nexus 下载及安全检查](docs/v0.2.0.md) · [市场使用说明](MARKET.txt)


![DMM 首页，单人探索整合包启用了三个模组](docs/home.png)

## 第一次使用

下载上方的 Windows x64 压缩包，解压到单独的文件夹，运行 `Darkwood Mod Manager.exe`。压缩包自带 .NET 运行时，支持简体中文和英文。

1. 彻底退出游戏并备份存档。完整解压 DMM，保留程序旁的 BepInEx 压缩包，无需自行解压它。首次确认开始管理时，纯净游戏会离线安装 BepInEx 5.4.23.5。已有可用的 BepInEx 5（包括 DMF）会直接复用。
2. 打开 DMM，核对游戏和存档文件夹。游戏文件夹是能看到 `Darkwood.exe` 的那一层。
3. 在 **设置** 里点 **开始管理**。已有的 `BepInEx/plugins` 和 `BepInEx/config` 会保存为第一个整合包。如果之前装过模组，可以给它起名叫「原有配置」。
4. 在首页点 **选择 ZIP 文件**，也可以选择解压后的文件夹。确认预览里的模组名和版本，再添加到当前整合包。
5. 打开 Steam，在 DMM 首页点 **启动 Darkwood**。

游戏更新后缺少组件时，可在 **设置** 里点 **用随附版本修复**。不同版本或其他加载器请先核对。启动补丁和翻译 ZIP 请用 **设置 → 导入共享补丁或翻译 ZIP**，所有整合包共用。

模组需要自行下载。导入前请确认来源，插件会在游戏里运行。

## 换一套模组玩

在 **整合包** 页面点 **新建空整合包**，或者从现有的整合包点 **复制为新整合包**。建好后点 **切换到此整合包**，再去 **MOD** 页面调整开关。已经导入过的模组可以从 **MOD库** 添加。

切换整合包只会换掉插件和配置。**不同整合包共用你选择的存档目录。** 要试会改动物品或剧情的模组，先到 **存档 → 立即备份**。

DMM 默认把模组库、整合包和备份放在 `%LOCALAPPDATA%\DarkwoodModManager`。管理期间请保留这个目录，也不要手动替换游戏里的插件文件夹。

## 遇到问题

- **导入时找不到插件**　检查压缩包里有没有 BepInEx 插件。只有 `patchers`、替换游戏文件或附带独立安装器的模组，先看[兼容性说明](docs/compatibility.md)。
- **游戏更新后模组都没了**　先打开 **安全体检**，看 BepInEx 是否完整，再检查首页选中的整合包。
- **只在某个整合包下崩溃**　复制一份整合包，在副本里逐个禁用最近添加的模组，原来的组合可以保留。

[反馈问题](https://github.com/colorfulbird3/Darkwood-Mod-Manager/issues)时，请写明 DMM、游戏和模组的版本，以及出错前做了什么。可以附上 DMM **日志** 页或 `BepInEx/LogOutput.log` 里的相关几行。请先遮掉用户名、本机路径和联机地址。

## 从源码构建

在 Windows 上安装 .NET 7 SDK，在仓库根目录用 PowerShell 运行以下命令。

```powershell
dotnet build DarkwoodModManager.sln -c Release
& '.\src\Desktop\bin\Release\net7.0-windows\Darkwood Mod Manager.exe'
```

移动程序时请保留输出目录里的配套文件。离线回归测试用 `.\tools\test.ps1` 运行，测试会在临时目录里建立模拟安装，无需游戏本体。

DMM 可以单独使用，不依赖 [DMF 联机框架](https://github.com/colorfulbird3/Darkwood-Multiplayer-framework)。本项目由玩家维护，与 Acid Wizard Studio 无隶属关系。

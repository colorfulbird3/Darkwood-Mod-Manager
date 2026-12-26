# Darkwood Mod Manager (DMM)

**作者 / Author** · [colorfulbird3](https://github.com/colorfulbird3/)

DMM 是《阴暗森林》（Darkwood）的 Windows 模组管理器。它可以导入 BepInEx 插件、切换单人和联机整合包，并在尝试新模组前备份存档。

DMM manages BepInEx plugins for Darkwood on Windows. Keep separate solo and co-op profiles and back up saves before trying new mods.

[GitHub Releases](https://github.com/colorfulbird3/Darkwood-Mod-Manager/releases) · [Nexus Mods](https://www.nexusmods.com/darkwood/mods/52) · [Mod DB](https://www.moddb.com/games/darkwood/downloads/darkwood-mod-manager-dmm-v011-windows-x64) · [截图 / Screenshots](https://www.nexusmods.com/darkwood/mods/52?tab=images)

**同一作者的项目 / Also by colorfulbird3** · [Darkwood Multiplayer Framework (DMF)](https://github.com/colorfulbird3/Darkwood-Multiplayer-framework) · [Nexus Mods](https://www.nexusmods.com/darkwood/mods/53) · [Mod DB](https://www.moddb.com/mods/darkwood-multiplayer-framework-dmf)

DMM 可独立使用。需要合作联机时可另装 DMF。DMM works on its own. Install DMF separately for co-op.

[Download v0.2.0 (Windows x64)](https://github.com/colorfulbird3/Darkwood-Mod-Manager/releases/download/v0.2.0/Darkwood-Mod-Manager-v0.2.0-win-x64.zip) · [简体中文](README.md) · [Compatibility](docs/compatibility.md#compatibility)

## v0.2.0 · Market and co-op tools

Drop a ZIP or folder on Home or download to your library. Before joining a game, exchange JSON reports with your teammates and review version, config and key conflicts. Editing a config creates a backup. Downloads keeps the last 50 jobs.

[Installation, Nexus downloads and integrity checks](docs/v0.2.0.md#english) · [Market guide](MARKET.txt)


The desktop interface is in Simplified Chinese.

Keep a profile for solo play and another for co-op. Each profile remembers its mod versions, enabled plugins and configuration files. Close the game before switching profiles.

![DMM home screen with three plugins enabled in a solo profile](docs/home.png)

Download the Windows x64 ZIP above, extract it to a separate folder and run `Darkwood Mod Manager.exe`. The .NET runtime is included.

## First setup

1. Exit the game and back up your saves. Keep the included BepInEx ZIP beside DMM. Start managing installs BepInEx 5.4.23.5 offline on clean installations or reuses a working BepInEx 5 installation, including DMF.
2. Check the game and save folders in DMM. The game folder should contain `Darkwood.exe`.
3. Open **设置** (Settings) and click **开始管理** (Start managing). DMM captures the existing `BepInEx/plugins` and `BepInEx/config` folders as your first profile.
4. On the home screen, use **选择 ZIP 文件** (Choose ZIP) or **选择文件夹** (Choose folder). Check the preview before adding the mod to the current profile. You can also use the built-in market.
5. Open Steam and click **启动 Darkwood** (Launch Darkwood).

## Profiles and saves

Open **整合包** (Profiles). Choose **新建空整合包** (New empty profile) or **复制为新整合包** (Duplicate). Select **切换到此整合包** (Switch to this profile), then use **MOD** to toggle plugins. Reuse imported versions from **MOD库** (Library).

**Profiles share the same save folder.** Before trying a mod that changes items or story progress, go to **存档 → 立即备份** (Saves → Back up now).

DMM keeps the library, profiles and backups in `%LOCALAPPDATA%\DarkwoodModManager` by default. Keep that directory in place while DMM manages the game. Avoid replacing the plugin folder by hand.

## Troubleshooting

If mods stop loading after a game update, check **安全体检** (Diagnostics) and the active profile. If only one profile crashes, duplicate it and disable recent additions one at a time.

When [reporting a problem](https://github.com/colorfulbird3/Darkwood-Mod-Manager/issues), include the DMM, game and mod versions and steps to reproduce it. Paste the relevant lines from **日志** (Logs) or `BepInEx/LogOutput.log` after removing personal paths, usernames and network addresses.

DMM works independently of [DMF](https://github.com/colorfulbird3/Darkwood-Multiplayer-framework). This is an unofficial community project, unaffiliated with Acid Wizard Studio.

## Build and run

Install the .NET 7 SDK on Windows and run these commands in PowerShell from the repository root.

```powershell
dotnet build DarkwoodModManager.sln -c Release
& '.\src\Desktop\bin\Release\net7.0-windows\Darkwood Mod Manager.exe'
```

Keep the executable together with the other files in the output folder. To run the offline test suite, use `.\tools\test.ps1`. It creates a mock installation in a temporary directory and does not require Darkwood.

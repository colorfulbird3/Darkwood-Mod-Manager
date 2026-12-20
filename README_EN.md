# Darkwood Mod Manager

**作者 / Author** · [colorfulbird3](https://github.com/colorfulbird3)

[Download v0.1.1 (Windows x64)](https://github.com/colorfulbird3/Darkwood-Mod-Manager/releases/download/v0.1.1/Darkwood-Mod-Manager-v0.1.1-win-x64.zip) · [简体中文](README.md) · [Compatibility](docs/compatibility.md#compatibility)

DMM manages local BepInEx 5 mods for the Windows Steam version of Darkwood. The desktop interface is in Simplified Chinese.

Keep a profile for solo play and another for co-op. Each profile remembers its mod versions, enabled plugins and configuration files. Close the game before switching profiles.

![DMM home screen with three plugins enabled in a solo profile](docs/home.png)

Download the Windows x64 ZIP above, extract it to a separate folder and run `Darkwood Mod Manager.exe`. The .NET runtime is included.

## First setup

1. Exit the game and back up your saves. Keep the included BepInEx ZIP beside DMM. Start managing installs BepInEx 5.4.23.5 offline on clean installations or reuses a working BepInEx 5 installation, including DMF.
2. Check the game and save folders in DMM. The game folder should contain `Darkwood.exe`.
3. Open **设置** (Settings) and click **开始管理** (Start managing). DMM captures the existing `BepInEx/plugins` and `BepInEx/config` folders as your first profile.
4. On the home screen, use **选择 ZIP 文件** (Choose ZIP) or **选择文件夹** (Choose folder). Check the preview before adding the mod to the current profile. Download mods yourself from sources you trust.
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

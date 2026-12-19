# 模组兼容性

[返回首页](../README.md) · [English](#compatibility)

DMM 管理的是 BepInEx 5 插件。导入成功说明 DMM 识别了安装包，游戏是否加载插件还要看 `BepInEx/LogOutput.log`。同名模组的不同版本也可能有不同的目录结构。

| 模组 | 版本 | 已验证的范围 |
| --- | --- | --- |
| [Gun Flashlight](https://www.nexusmods.com/darkwood/mods/49) | 1.0.0 | ZIP 导入、游戏加载，未测试光效 |
| [Safezone Sprinting](https://www.nexusmods.com/darkwood/mods/19) | 1.0.0 | 根目录 DLL 导入、游戏加载，未测试冲刺 |
| [Darkwood Item Spawner](https://www.nexusmods.com/darkwood/mods/33) | 1.0.0 | 嵌套目录导入、游戏加载，未测试生成界面 |
| [Forest Order](https://github.com/AlphaChop-x/Darkwood-ForestOrder) | 0.7.0 | 与以上三个插件一起进入第一章，连续整理背包 25 次，测试物品数量和耐久保持不变 |

以上记录来自开发版 DMM 的本地无窗口游戏测试。列表中的模组均需另行下载。

## 哪些包要特别留意

- **只有 `BepInEx/patchers`**。DMM 目前无法直接导入。请按作者说明安装，不要把补丁 DLL 挪到 `plugins`。切换整合包也不会关闭手动安装的启动补丁。
- **带有额外的资源目录**。例如 Configuration Manager 19.1 可以加载，但它的 `BepInEx/Translation` 会被放到 `BepInEx/plugins/Translation`，翻译可能不生效。请核对作者给出的目录结构。
- **替换游戏文件或带独立安装器**。涉及 `Assembly-CSharp.dll` 等游戏文件时，空整合包也无法撤销这些改动。
- **RAR 或 7z**。先手动解压，再用「选择文件夹」导入插件目录。

## Compatibility

[Back to the English README](../README_EN.md)

The table above records local, headless Darkwood tests with a development build. Gun Flashlight, Safezone Sprinting and Darkwood Item Spawner imported and loaded. Lighting, sprinting and the spawner UI were not tested. With Forest Order added, the game entered Chapter 1 and 25 consecutive inventory sorts preserved the quantities and durability of the test items.

- Packages containing only `BepInEx/patchers` cannot be imported. Follow the author's instructions. Do not move patchers into `plugins`. Switching profiles does not disable manually installed patchers.
- Check extra resource folders against the author's instructions. Configuration Manager 19.1 loads, but DMM places its `BepInEx/Translation` folder under `BepInEx/plugins/Translation`, which may prevent translations from loading.
- An empty profile cannot undo game file replacements such as a modified `Assembly-CSharp.dll` or changes made by an external installer.
- Extract RAR and 7z archives first, then import the plugin folder.

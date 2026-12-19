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

- 在设置中选择「导入共享补丁或翻译 ZIP」，可安装 BepInEx/patchers 和 BepInEx/Translation。启动补丁会执行代码，请确认来源。切换整合包不会卸载它们，不覆盖已有不同文件。
- Configuration Manager 19.1 先正常导入插件，再用上面的方法选同一 ZIP 导入翻译。旧版已安装的文件不会自动迁移。
- **替换游戏文件或带独立安装器**。涉及 `Assembly-CSharp.dll` 等游戏文件时，空整合包也无法撤销这些改动。
- **RAR 或 7z**。先手动解压，再用「选择文件夹」导入插件目录。

## Compatibility

[Back to the English README](../README_EN.md)

The table above records local, headless Darkwood tests with a development build. Gun Flashlight, Safezone Sprinting and Darkwood Item Spawner imported and loaded. Lighting, sprinting and the spawner UI were not tested. With Forest Order added, the game entered Chapter 1 and 25 consecutive inventory sorts preserved the quantities and durability of the test items.

- In Settings choose 导入共享补丁或翻译 ZIP to install BepInEx/patchers or BepInEx/Translation globally. Only use trusted packages. Switching profiles does not remove these files.
- For Configuration Manager 19.1, import the plugin normally, then select the same ZIP in Settings to install translations.
- An empty profile cannot undo game file replacements such as a modified `Assembly-CSharp.dll` or changes made by an external installer.
- Extract RAR and 7z archives first, then import the plugin folder.

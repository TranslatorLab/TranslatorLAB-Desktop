# Unity Mono x64 · 离线语言包

在开发者窗口选择 **Unity Mono x64 · EXE → BepInEx 5 · Offline**。选中有权处理的 Windows 64 位 Unity Mono 游戏主程序，使用本地 HY 制作语言包。选择游戏外的新 ZIP 路径。可勾选旧包复用并选择自己制作的同一项目语言包。旧包仅读取词库，不导入其中的程序。

## 安装与检查

- 阅读 ZIP 内 TranslatorLAB-report.txt。在新的离线游戏副本里测试，保持原始安装和存档不变。语言包包含可执行插件，只使用可信来源。
- 未发现已知加载器标志时，导出器附带 TranslatorLAB 自带的 BepInEx 5 x64 运行文件。仅在干净副本中合并 ZIP 至主程序所在目录。不得覆盖其他加载器。
- 检测到 BepInEx、MelonLoader 或常见加载器文件时，只附带插件、数据和说明。需要已有兼容的 BepInEx 5，其他加载器不能直接代替。若有同名插件或配置，先备份。不要将两个加载器混装。
- 游戏直接启动时，插件检查 BepInEx/config/TranslatorLAB-Mono.json 中的项目目录名和词条。无需启动翻译器或下载模型。用翻译器启动时优先使用实时会话。
- 版本更新时重新扫描新 EXE，旧包的目录名和语言对必须匹配。原文和标签一致才能沿用。目录名无法证明游戏身份，勿混用不同项目的语言包。

## 支持边界

只读扫描托管程序集字符串和序列化资源，排除通用文档与实时会话记录。输出包含原文和译文，分发前审阅内部字符串及授权范围。扫描启发式规则可能收录非显示文字，也可能漏掉运行时生成的文字、图片或自定义数据。字体和排版需另外验证。暂不支持 IL2CPP、32 位和受保护的联网游戏。打包时最多 20 万条、64 MiB 词库。Unity 编辑器 CSV 工作流仍可单独使用。

## Contributor notes

CreatorUnity uses the asset and managed metadata readers without executing game assemblies. The ZIP carries the current trusted plugin and a data-only dictionary. The offline reader matches the data folder, then uses the same lookup path as the live bridge. Port zero keeps the network worker off. Standalone mode bypasses the progress and missed-text queues. Use TL_MATRIX_MONO only with a trusted translator build, never a game directory. MonoProbe loads the translator assembly for an in-memory readback. No game code is run. Review the license and corresponding source before redistribution.

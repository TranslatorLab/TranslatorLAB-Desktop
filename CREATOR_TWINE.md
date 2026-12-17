# Twine 2 · SugarCube 2

## 1.4.117 · Twine 旧包与原文切换

选择 Twine 2 / SugarCube 2，勾选沿用旧版 ZIP。先选新版原始 HTML，再选同一作品、相同语言的可信旧包。输出到新 ZIP。新页面按 Ctrl + Shift + L 可以在译文和原文间切换，输入框和编辑区不响应。重新打开默认显示译文。

旧包仅读取 report.txt 和译文页内的 JSON 对照表。按显示文字归一化空白后精确匹配，重用时不会使用旧游戏里的脚本、场景、跳转或媒体。旧版报告可能缺少源语言，不能验证该项。若原始故事无 IFID 则比较作品名，连名称也没有时不能证明是同一作品。更换语境后应复核同文异义的译文。

For updates, select the new original HTML and a trusted ZIP of the same story and language pair. The new HTML uses the current story and runtime. Press Ctrl + Shift + L outside text fields to toggle translated captions. The choice lasts until reload.

在「文件 → 开发者 · 制作语言包」选择 **Twine 2 · SugarCube 2 · HTML**，然后选择源语言、目标语言和模型。选择作者有权翻译的原始 UTF-8 网页，在项目目录之外保存 ZIP。单个输入上限为 64 MiB。

- 在测试副本中，把压缩包里的 `TranslatorLAB-语言代码.html` 放到原 HTML 旁边，保留图片、音乐等目录。打开新文件查看译文。原网页仍可使用。
- 每个作品建议放在单独的文件夹，避免同语言导出文件重名。网页包含原游戏和脚本，只打开可信文件。分享前请确认有权分发原作。
- 本地 HY 模型在本机处理。选择外部 API 时，程序会把候选文本发送给所选服务，可能产生费用。静态分析无法保证识别所有自定义语法。私密项目请使用本地模型。
- 在副本里检查对话、选项、跳转、音频、存档及字体。浏览器可能按文件位置隔离本地存储。切勿依靠更换文件名来迁移存档。
- report.txt 记录段落和候选数量。统计的是去重后的候选，不能用来推算完整剧情覆盖率。

## 适配范围

保留原故事数据、宏、变量和链接目标。导出时读取普通段落、双括号链接、部分按钮和链接宏、部分以 dialogue 结尾且第二个参数为双引号字面量的宏。运行时仅在指定故事区域替换完整的可见文本节点，按原文精确匹配。表单、代码和脚本不参与显示替换。同一句原文共享译文，动态拼接、图中文字、部分自定义界面可能保留原文。对限制内联脚本的网页，导出器会在检测到策略时停止。Harlowe、Snowman 和旧版 SugarCube 需要各自的适配。

## For developers

Choose **Twine 2 · SugarCube 2 · HTML** in the language pack creator. Select the original UTF-8 HTML (up to 64 MiB). Extract the new HTML next to the original in a separate test copy and keep relative media paths intact. Use local HY for private projects. Remote models receive candidate text and may incur charges.

The standalone HTML includes the original game and its scripts. Only open trusted stories and obtain redistribution rights. Dynamic or split text nodes may remain untranslated. Review routing, saves, typography and media before distributing.

[Twine 2 HTML format](https://github.com/iftechfoundation/twine-specs/blob/master/twine-2-htmloutput-spec.md) · [SugarCube 2 documentation](https://www.motoslave.net/sugarcube/2/docs/)

- Core/CreatorTwine.cs scans story data and embeds an escaped JSON table.
- bridge/twine/captions.js updates visible text nodes only. It has no dependency on the desktop app or a network service.
- tests/bridge/twine_memory_probe.js uses mock DOM objects and runs only the renderer. Set TL_MATRIX_TWINE=1 for an in-memory ZIP round trip via tools/ReadOnlyMatrix.


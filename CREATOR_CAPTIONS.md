# 独立离线字幕包

## 1.4.130 · 地点代号和独立阅读器

重新导出即可在新包中使用更新的自包含阅读器。玩家无需另装 .NET 10。旧包不会自动替换。

对英文或自动识别的短句，本地 HY 在明确的地点名称后保护单字母代号。复用上次字幕时会检查对应字母是否仍在译文里。遗漏的句子会重新翻译。该检查无法判定字母与地点一一对应，也不会清理其他游戏缓存。

## 从区域字幕录入

可用于缺少专用文字桥的游戏，包括无法读取静态文本的 TKPK 和 MPQ 项目。只收录显示过且成功翻译的内容，不能代替整项目扫描。

1. 打开区域字幕，选好原文语言、目标语言和选区。勾选“录入字幕包，结束后校对并导出”。默认关闭。
2. 输入可公开的项目名。可用汉字、字母、数字、空格、点、短横线和下划线，最长 60 个字符。请不要填写个人信息。不同项目请取不同的名称。
3. 如果需要累积多个章节，勾选沿用旧版 ZIP，再选择同名、同语言方向的区域字幕包。工具只读取表，不执行旧包内程序。原文在合并空白后完全一致时直接复用旧译文。请排除过时内容。
4. 只选择游戏窗口，避开聊天、个人资料和输入区。文字在内存中暂存，最多 20,000 条，包含旧包条目。相同原文只保留一份。错误提示、未翻译内容、超过 512 字符的原文和超过 2048 字符的译文不会录入新条目。
5. 关闭字幕窗，搜索和校对文字。选中一条可编辑译文或取消勾选。搜索只筛选列表，隐藏的已勾选项仍会导出。分享前逐条检查。点击 ZIP 选择游戏目录之外的新文件名。放弃或退出不会自动保存草稿。
6. 将包解压在独立目录。阅读器运行条件和方法见下方“给玩家”。阅读器提供预设区域，原来的自定义选区不会保存。相同原文有多个含义时需要人工取舍。请确认内容与再分发授权。

## Unity IL2CPP、经典 MPQ 和 TKPK 静态资源扫描

TKPK 目前支持部分 Windows x64 项目。选择与 data 文件夹同级的原始 EXE。只读取已知布局中的成组对白、设置与菜单，不解包 .assets。动态文字、存档和玩家输入不属于这张表。若未找到条目，请使用区域字幕录入。

部分 Unity 项目会把界面和字幕存成没有扩展名的表格。工具按已知列结构读取显示文字，支持带引号的换行和逗号。

MPQ 项目选择与 data 文件夹同级的 EXE。扫描器从已知的经典 MPQ v0 文件读取未压缩的界面标签、提示、任务分类、区域、阵营、技能和法术文字。未知版本、动态模板、压缩或加密的文件正文及服务器发送的内容不会加入静态表。此时可以从区域字幕录入。

## 给制作人

在开发者导出中选择 Unity IL2CPP / MPQ / TKPK · EXE → Windows OCR · Offline，指定原始 EXE、源语言、目标语言和游戏目录以外的输出位置。制作时使用本机模型。请在分享前确认有权分发游戏译文。

更新项目时可选择上次的 ZIP。工具按 EXE 基名和语言对检查旧表，只复用当前扫描中仍存在且原文完全一致的项目。不同游戏可能共用同名 EXE，请只选择同一项目的旧包。需重译时留空。包内 report.txt 记录总数及复用量。

## 给玩家

1. 将 ZIP 解压到独立文件夹，保留 TranslatorLab.Captions.exe 与 TranslatorLAB-captions.json 在同一层。无需把文件复制进游戏。
2. 使用支持窗口捕获的 Windows x64 并安装原文语言对应的 Windows OCR 组件。打开字幕程序，选择画面原文语言及区域。默认取底部 40%，可换成底部 60%、全窗口或顶部 40%。
3. 点“选择游戏窗口”，只选需要翻译的窗口。译文在独立置顶窗口显示。点“停止字幕”后可重新选择。

识别与查表在本机完成。字幕工具无需本地大模型，不保存画面。系统无法识别的字不会自动补全。静态词表可能缺少运行时生成的内容，未匹配的识别文本会保留原文。不会替换游戏里的文字。独占全屏、复杂背景和动态字体尚未实测。

## 开发检查

Core/CreatorCaptions.cs 输出表和阅读器。Core/CaptionLookup.cs 在导出端及阅读器间共享。先匹配整段，再从长到短拼接至多六行。表格式为 TranslatorLAB-Captions-1，限制 64 MiB、十万条。阅读器 --verify 只检验同目录表，成功返回 0，无需选择窗口。

## Adding a static caption source

Implement `ICaptionSource` in Core. Route the original executable through `CaptionRoute.Source`. Keep source detection separate from launch and installation. The source provides two views of the same local resources.

- `VisibleLines` returns distinct display strings for the offline pack. Use `CaptionLookup.Normalize`, preserve case, reject private data and dynamic placeholders, and limit keys to 512 characters.
- `Read` builds the correction index. Ambiguous glyph matches must leave the OCR reading unchanged. Support cancellation during parsing and return an empty index when the resource type is unavailable.

Read only documented display fields. Bound file counts, offsets, memory and parser work. Keep source data read-only and never execute a project script. Use synthetic positive and negative fixtures in the test project. Verify the exported ZIP in memory with CaptionPackProbe, including a second pass with zero new requests. Use ScreenMatrix for synthetic frame tests. Share aggregate counts and original fixtures only.

For MPQ, see `MpqCaptionSource.cs` and `MpqCaptionTests.cs`. Each supported WDBC schema specifies its exact record width in 32-bit fields and the zero-based string offset columns. For new layouts, verify the string block boundaries and include a test with an incompatible record width.

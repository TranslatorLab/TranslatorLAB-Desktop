# Godot 4 · 制作语言包

## 1.4.125 · Godot 奖励说明

来自 Godot CSV 的属性说明，例如 `+20 health and +2 speed.` 或 `+{amount} gold.`，只翻译数值或变量前缀后的文字。前缀由程序拼回，内文的附加数值若不一致，译文会被拒绝。仅接受单行简单句，不接受函数、运算式或动态脚本。没有放宽 Unity 表格规则。

这类译文仅在游戏使用的 PO 中提供，新增的 CSV 目标单元格刻意留空。原表已有的文字、标记或公式不会被清理，使用不可信项目的 CSV 时请按纯文本导入。旧版 ZIP 复用需存在同名 CSV，并匹配键名、原文、语言方向和数值前缀。仅按数据读取目标 PO 的字面消息，不复制旧版脚本或配置。修改原文后会重新翻译正文。

验证入口 GodotBonusTests.cs、tools/ReadOnlyMatrix/GodotProbe.cs 和 tests/bridge/godot_bonus_probe.gd。后者仅用于隔离工程，用自建测试表 A、B、D 三条奖励说明和 C 一条公式样例生成 test.po。

## 1.4.124 · Godot 文本翻译资源

在开发者工具的 Unity / Godot 表格入口，选择单个 .tres 文件、PCK 或带内嵌 PCK 的 Windows EXE。单文件模式只读所选表。选择整包时会按键匹配原有语言，保留已有译文。选择旧 ZIP 时也沿用原有表格的精确复用规则。

支持 Godot 4.4–4.6 标准 Translation 的 format=3 文本资源，包括字符串键值对及 4.6 中无上下文、单词形的数组条目。只识别消息、语言和资源名，不执行脚本或加载对象。优化哈希表、外部依赖、复数和语境变体应由作者在原项目中处理。包内最多探测前 4096 个普通 .tres 的前 40 字节，匹配的翻译资源参与既有的总计 100 份、16 MiB、25 万条目上限。

独立包内若有 Godot/Portable，可在副本中把该目录的内容放到游戏程序旁。部分引擎启动时无法直接登记 .tres，程序会将原配置引用的完整普通文本表转换成 original-N.po 并在 override.cfg 中引用，保留原语言。如果缺少原文件、原有项目配置不适合追加或无法无损保留词条，只提供编辑器用的 PO 和表格。不要覆盖已有配置。分享前确认有权分发源语言文字。

回归入口 tests/bridge/godot_text_probe.gd。仅在隔离空项目内运行自建脚本。create 生成含 120 份无关资源的测试 PCK，check 与 hy 分别读取固定译文和本机模型输出。portable 需要用生成的独立配置和 PO 在另一个目录启动测试 PCK，验证中文和切回英文。禁止用游戏脚本替代该测试。

## 1.4.118 · Unity 与 Godot 语言表复用

在开发者窗口选择 Unity / Godot 表格，勾选沿用旧译文。先选当前 CSV 或 Godot 资源，再选同一项目以前导出的 ZIP。另存新包，核对 report.txt 的 Reused 数量。Unity 需将 CSV 导入编辑器，Godot 可使用重新生成的 PO。旧包中的脚本和配置不会被导入。

旧包根目录要有同名 CSV，并有对应的原文列与目标语言列。行号和列顺序可以改变。按条目键和完整原文匹配，Unity 有 ID 时还要对应同一个 ID。新版已有译文优先，重复键、重复 ID、格式标签异常或公式开头的旧译文不沿用。每份旧表最多 32 MiB，匹配表合计最多 128 MiB。只选择可信的同项目导出包，表名和键不能验证项目身份。

Select a previous ZIP from the same project. Reuse matches the root CSV filename, language columns, exact key and source, and Unity ID when present. Review the new report and import the newly generated table. Current translations take priority over the ZIP.

## 1.4.112 · Godot 原生翻译资源

在开发者窗口选择表格格式后，除了 CSV、PCK、EXE，还可打开单个 .translation、.po、.mo。已有同键译文随同一包读入时会保留。单文件模式只读取选中的文件，不搜索相邻目录。ZIP 内的 godot-messages.csv 是还原表，编辑器可直接添加 PO。源语言不明确时手动选择。

GodotCompiledCatalog 只按数据解析 Godot 4.4–4.6 生成的未压缩 RSRC Translation、UTF-8 PO 和小端 GNU MO 0。每次扫描至多 100 个原生资源、16 MiB 原生输入及 25 万条消息。哈希优化资源、加密包、脚本对象、上下文、复数、模糊词条与冲突键不自动合并。普通 CSV 路径保持独立。

测试见 GodotCompiledCatalogTests 和 tests/bridge/godot_compiled_probe.gd。在隔离空项目中以官方 Godot --headless --script godot_compiled_probe.gd -- create 生成不含 CSV 的 out.pck，确定性夹具将 Hello 和 Farewell 分别译为你好和再见，输出 check.po。本机模型结果保存为 hy.po。用相同脚本的 -- check 和 -- hy 分别验证。禁止执行游戏脚本。

Open a single standard .translation, .po or .mo file, or select a Godot pack with several locales. Only plain messages with intact keys are recovered. Use the source table for hashed resources, contexts, plurals and ambiguous entries. No neighboring files are scanned in single-file mode.

## 1.4.111 · Godot 实时翻译

实时翻译入口 GodotGameAdapter 检查 Windows x64、引擎标识和资源目录。GodotLocalizationPack.LiveVersion 共享只读 PCK 解析，支持部分 Godot 4.4–4.6 自包含导出。识别内嵌包、同名 .pck 和 .exe.pck。游戏名称及发行版本仅用于个别游戏的特殊段落和人工词条。GameReplica.Fingerprint 把 PCK 内容纳入资料库版本。

ConfigureLaunch 仅向资料库写入校验后的运行副本、LiveBridge.gd 和 override.cfg。已有覆盖、禁用覆盖、明显需要外部扩展、加密或不支持的结构会跳过。任意脚本、自绘及额外磁盘资源依赖无法全部静态识别。未改动游戏目录，实际运行时游戏本身仍可能使用其原存档位置。

桥接修订 3。GodotLiveTests 只使用无执行代码的 PE 头和模拟 PCK。tests/bridge/godot_live_probe.gd 与 godot_loopback_probe.gd 在隔离的官方无窗口引擎中测试。不得将现有游戏项目、存档或第三方脚本作为测试环境。

复测时将 TEMP 和 TMP 指向工作区的临时目录，运行 `python -B tests/bridge/godot_live_memory.py <官方编辑器主程序路径>`。脚本创建空项目，仅使用自编控件和本机模拟响应，两个检查均通过才能验收。另用独立 PCK 复测私有副本时要检查运行文件与资源包的摘要。

## 1.4.110 · Godot 翻译资源

1. 先查看 ZIP 里的 report.txt。Godot 表有可用译文时，Godot 目录下会有一个 PO 文件，沿用原表键名，保留人工译文。跨表同键不同译文会从 PO 排除。编辑器中进入项目设置 → 本地化 → 翻译，添加 PO。检查目标字体及已有同语言翻译的优先级。复杂分支、自定义反转义、带反斜杠的键请用原始 CSV 校对。
2. 若有 Godot/Portable，先创建独立游戏副本。仅将其中的 override.cfg 和 TranslatorLAB 文件夹一起复制到副本的可执行文件旁。已有同名文件或目录时不要覆盖。工作目录必须是该副本的程序目录，避免用其他目录作为快捷方式起始位置。移走这两项即可撤销。不要直接把 ZIP 解压覆盖游戏。
3. 这项可选测试依赖 Godot 4 的标准翻译键、配置覆盖和磁盘资源读取。自定义 CSV、启动时锁定语言、缺少目标字体或禁用外部文件的项目可能无效。没有 Portable 时使用编辑器导入，原包不变。

The optional Godot/Portable folder targets Godot 4 builds that honor overrides and use standard translation keys. Copy both items beside the executable in a separate game copy, only if neither already exists. Launch with that directory as the working directory. Remove the two additions to revert. Custom loaders and forced locales may ignore them. For editor projects, add the PO under Project Settings → Localization → Translations. Check report.txt for conflicting keys.

[Godot gettext](https://docs.godotengine.org/en/stable/tutorials/i18n/localization_using_gettext.html) · [Godot project settings](https://github.com/godotengine/godot/blob/4.6.2-stable/core/config/project_settings.cpp) · [Translation server](https://github.com/godotengine/godot/blob/4.6.2-stable/core/string/translation_server.cpp)


## 1.4.109 · Unity 与 Godot 本地化表格

导出 Unity 或 Godot 本地化 CSV 时，支持批量的模型每批最多处理 30 条，具体数量还受模型容量和字节数限制。相同模板可以共用译文。例如两行 Welcome 后面的人名变量不同，会按每一行原有的变量恢复。键、ID、注释、已有译文不进入翻译请求。

CreatorCsv.Prepare 在表格内先保护常用变量、样式、换行与格式串，CreatorBatch.PrepareAsync 使用同一套行筛选规则。保护模板的进度键与旧版原始请求隔离，纯文本沿用原进度。标记错序、缺失或新增时不写入该译文。公式、复杂分支、超过 128 个标记或含保留前缀 __RPT_ 的内容请人工检查。

Batch-capable providers can translate up to 30 entries per request within their capacity. Common placeholders, tags and line breaks are restored per cell. Check skipped cells, especially formulas, complex branching formats, reserved __RPT_ markers and cells with more than 128 tokens.

1. 打开「开发者 · 制作语言包」，选择 **Unity / Godot · CSV | Godot · PCK / EXE**。设置原文、目标语言和翻译模型。使用本机模型时，项目文本留在本机。选择外部 API 会把需要翻译的文字发送给指定服务，可能产生费用。
2. 优先选工程中的本地化 CSV。只有导出版本时，也可选择独立 .pck 或内嵌资源的 Windows .exe。程序仅读取资源目录、可识别的翻译表和有限的项目配置字段，不启动游戏。支持 Godot 4 的 PCK v2、v3，最多 100 份表格，合计不超过 16 MiB。
3. 在项目之外保存 ZIP。先看 report.txt 中的翻译和跳过计数。空白、格式不支持、占位符被改动、已经有译文的单元格会跳过。重复键或字段数有误的记录可能被省略。
4. 解压到空目录，按键名把目标列合并进项目副本，保留未导出的记录。检查目标语言、换行、变量、字体和界面尺寸，再在 Godot 中重新导入并构建。不要直接用导出表覆盖原表。

如果仅有无法还原键名的优化资源，请回到工程选择原始 CSV。本功能不能直接替换已发布游戏里的资源。

## Godot 4 localization workflow

Select **Unity / Godot · CSV | Godot · PCK / EXE** in the language pack creator. Prefer the project's original UTF-8 localization CSV. If only a build is available, select a standalone PCK or Windows executable containing a plain PCK v2 or v3. TranslatorLAB reads the directory, eligible CSV resources and bounded project settings without executing game code. The pack limit is 100 CSV files totaling 16 MiB. Remote providers receive the text to translate and may charge for usage.

Save the ZIP outside the project and review report.txt. Existing translations are retained. Unsupported formats or invalid placeholders may leave cells blank. Duplicate keys and malformed records can be omitted. Merge the target column by key in a separate project copy. Check locale mapping, fonts, wrapping and placeholders before reimporting and rebuilding in Godot. For hash-only optimized resources, select the original CSV from the editor project.

[Godot localization tables](https://docs.godotengine.org/en/stable/tutorials/i18n/localization_using_spreadsheets.html) · [Godot pack reader](https://github.com/godotengine/godot/blob/4.6/core/io/file_access_pack.cpp)

## Headless regression fixture

Use a clean temporary directory and the official standalone Godot 4.6.2 engine. Never point this test at a game or a third-party project. Build a scene-free test PCK with PCKPacker, a project.binary referencing only an English PO (HELLO maps to Welcome), and tests/bridge/godot_catalog_probe.gd saved as probe.gd. Use a CSV with the five IDs in the probe and a deterministic translation stub matching its expected Chinese values. Keep MANUAL as an existing translation. Generate the PO and config with CreatorCsv. Run the two commands from separate temporary directories containing identical fixture.pck files. Only the second directory contains the two additional items from Godot/Portable.

```
godot --headless --main-pack fixture.pck --script res://probe.gd --quit-after 2 -- original
godot --headless --main-pack fixture.pck --script res://probe.gd --quit-after 2 -- portable
```

Check for a zero exit code and passed=true on both runs, and all=true on the portable run.

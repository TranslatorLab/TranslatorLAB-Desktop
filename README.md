# TranslatorLAB 边玩边译 · Ren'Py & RPG Maker Game Translator

## [⬇ 下载 Windows 版 · Download for Windows](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/latest/download/TranslatorLAB-Windows-x64.zip)

**免费 · Windows 10 / 11 x64 · ZIP 812 MB · v1.4.177**　[备用下载页 · Releases](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/latest)

**游戏没有中文？选项看不懂，不知道下一步该选什么？** 用 TranslatorLAB 边玩边翻译剧情对白、分支选项和部分菜单。支持 F95Zone（F95）和 Steam 上常见的 Ren’Py、RPG Maker MV/MZ 等引擎。下载本地模型后即可离线翻译。

**Playing a visual novel without a translation?** Read dialogue, choices and menus in your language as you play. TranslatorLAB is a free Windows game translator for Ren'Py, RPG Maker MV/MZ and other engines used by games on F95Zone and Steam. Download the local AI model once to translate offline.

**[查游戏名 · Tested games](GAMES.md)**　·　[查引擎 · Engines](#engines)　·　[反馈问题 · Report a bug](https://github.com/TranslatorLab/TranslatorLAB-Desktop/issues/new?template=compatibility.yml)　·　[自愿赞助 · Support](https://ko-fi.com/translatorlab)

## 翻译后，游戏里看到什么？ · Before and after

![一起上车还是留下？ · The last choice | English → 简体中文](docs/showcase/night-10.png)

左边是英文原文，右边是中文语言包。**对白和两个选项一起变成中文**，原来的画面和按钮位置不变。[看其余 9 组实机对比 ↓](#gallery)

这是原创 Godot 游戏样例《Night Line 03》的运行截图。译文由 TranslatorLAB 本地模型生成，导出语言包后在游戏中加载。具体游戏可能采用不同方式，有些只能显示独立字幕。

These are in-engine screenshots of our original Godot demo, *Night Line 03*. The right side uses a Chinese pack exported by TranslatorLAB. Games using screen OCR show separate captions.

## 我玩的游戏能翻译吗？ · Will it work with my game?

先在 [游戏索引](GAMES.md) 按 **Ctrl + F** 搜游戏名。没搜到也可以看下表，或直接选择游戏的启动文件试试。能否读取文字取决于游戏版本和制作方式。

<a id="engines"></a>

| 引擎 · Engine | 能帮你做什么？ · What can I translate? | 测试过的游戏举例 · Examples checked |
| --- | --- | --- |
| **Ren’Py (RenPy)** | 实时翻译对白、分支选项和部分界面。作者可导出独立语言包。Dialogue, choices, UI and language packs. | Desert Stalker · My Pleasure · A Wife and Mother · The Escort – Special Edition |
| **RPG Maker MV / MZ** | 翻译事件对白、选项和部分任务文字。Event dialogue, choices and quest text. | Anna – Exciting Affection、退魔女神（均为 MV / both MV） |
| **Unity Mono** | 读取兼容的界面文字，可制作离线词库。Supported UI text and offline dictionaries. | Cabin Corpse VN · Veil |
| **Unity IL2CPP** | 部分版本支持直接读取，也可尝试画面字幕。Selected builds or screen captions. | Mode [LIFE] · Flower in the Night（字幕测试 / captions） |
| **Godot** | 翻译部分界面和内嵌语言表。Selected UI and embedded language tables. | AsmodeusDesire |
| **Twine 2 / SugarCube 2** | 为兼容的 HTML 互动故事制作译文。Translate compatible HTML stories. | [查看适用条件 · Check your story](CREATOR_TWINE.md) |

以上游戏示例来自只读数据测试，未启动游戏。**[逐款查看测试范围和已知限制](GAMES.md)**。同一引擎的不同游戏可能使用不同插件、字体或封包。

Examples are based on read-only data tests. See [what was checked for each game](GAMES.md) before assuming a particular version works.

## 第一次怎么用？ · Quick start

1. 下载 ZIP，右键选择 **全部解压**。无需 GitHub 账号。
2. 打开 **TranslatorLAB** 文件夹，双击 **`TranslatorLAB.exe`**，选择界面语言。
3. 点击 **下载模型**（默认模型另需约 1.35 GB），选好翻译语言，再选择游戏启动文件。

Extract the ZIP, open **`TranslatorLAB/TranslatorLAB.exe`** and choose your language. Download the default model in the app (about 1.35 GB), choose your translation languages and select the game executable.

**软件界面 · TranslatorLAB for Windows**

![TranslatorLAB 1.4.132 软件主界面，展示游戏列表、原文和本地译文记录](docs/showcase/desktop.png)

*新版客户端的界面预览，使用内置示例记录。App preview with sample data.*

**游戏能打开，但没有译文？** 试试「区域字幕」，框住对白区域。它从画面识别文字，适合无法直接读取的对白。字幕单独显示，不会替换画面里的原文。

**No translation appears?** Select the dialogue area for screen OCR. Translations appear as separate captions.

## 可选的画面增强 · Optional DLSS5 visual enhancement

**[1.4.177 更新说明 · Release notes](RELEASE_NOTES_v1.4.177.md)**

**查看剩余额度。** 试译成功后，Codex 按返回的时间窗口显示剩余百分比。DeepSeek 显示余额和币种。主界面单独显示本次连接剩余请求。发生翻译请求后每分钟最多自动查询一次，手动刷新不发送试译。

**Check remaining usage.** After a successful test, Codex shows the percentage left in each reported time window. DeepSeek displays a currency balance. A separate bar tracks session requests. After activity the app checks usage at most once a minute. You can also refresh it without a new test translation.

**本机网页游戏。** 完整解压后，从「添加游戏项目」选择可信游戏目录里的 index.html 或 .htm 入口，源语言选自动或英语。可离线预翻，或在独立网页窗口边玩边译。按 **Ctrl + Shift + L** 显示原文。独立存档与浏览器存档分开。画布、图片文字、外部服务、文件导入导出和依赖服务器的游戏可能无法使用。

**Local HTML games.** Extract a trusted game and add its HTML entry page. Select Auto or English as the source. Pretranslate or play in the separate game window. **Ctrl + Shift + L** toggles translation. Saves are separate from browser saves. Canvas, text in images, external services, file transfers and server-dependent games may be unavailable.

**安装独立 Ren’Py 语言包。** 向导和快速说明默认采用目标语言，向导也可从 38 种语言中切换。只使用可信来源的语言包。退出游戏，右键 ZIP 选择「全部解压」。打开 Install.exe，选择同版本游戏的启动程序并确认。正常启动游戏，在主菜单按 **Ctrl + Shift + L** 切换语言。已安装的不同内容不会被覆盖。没有安装器的旧包可将解压后的 game 目录内容合并到同版本游戏的 game 目录，遇到同名文件先停止。未译部分可能仍显示原文。

**Install a standalone Ren’Py language pack.** Setup and quick instructions use the target language. The wizard supports 38 languages. Use trusted packs only. Close the game, right-click the ZIP and choose **Extract All**. Run Install.exe and select the matching game executable. Confirm, launch the game and press **Ctrl + Shift + L** at the main menu. For older packs without the installer, merge the contents of the extracted game folder into the original game folder. Stop if files conflict. Missing translations may remain in the original language.

**选择翻译服务。** 选中游戏，打开底部模型菜单。默认使用本地 HY。也可以用本机 Codex CLI 登录，或填写 DeepSeek、豆包、Claude、Gemini、Grok、OpenAI 等服务的 API 密钥。选择「试译并接入」将发送一句固定样例，占用一次可能收费的请求。预设默认中度思考，快速模式可能额外计费。连接成功后，在线预翻、启动游戏或重译会发送文本，可能产生费用。停止后可切换服务。「全部离线翻译」始终使用 HY。

**Choose a translation service.** Select a game and open the model menu. Local HY is the default. To translate online, sign in through Codex CLI or enter an API key for DeepSeek, Doubao, Claude, Gemini, Grok, OpenAI or a compatible service. **Test and connect** sends one fixed sample and uses one potentially billable request. Presets request Medium reasoning. Fast mode may cost more. Applying the service to this project lets pretranslation, live translation and retries send text to the provider. Charges may apply. Stop before switching. **Translate all offline** always uses HY.

更新日志底部可直接访问 Ko-fi。「更多游戏」会用默认浏览器打开 F95Zone 游戏列表。

The Ko-fi link stays visible below update news. **More games** opens the F95Zone game list in your default browser.

**RPG Maker MV/MZ 翻译修复。** 改善画面上的事件标题、确认问句和咒语翻译，保留原有编号。长章漏句或跨行错位时，软件会重译相关行。翻译分组会区分单行失败和整章未写入。

**RPG Maker MV/MZ 翻譯修正。** 改善畫面上的事件標題、確認問句和咒語翻譯，保留原有編號。長章漏句或跨行錯位時，軟體會重譯相關行。翻譯分組會區分單行失敗和整章未寫入。

**RPG Maker MV/MZ translation fixes.** Improve on-screen event titles, confirmation prompts and chants while preserving numbers. Retry missing or misplaced lines in long chapters. Translation groups now distinguish failed lines from unsaved chapters.

**Ren’Py 角色名校对。** 修改角色译名后，已确认关联的剧情和选项机翻同步更新，整句人工校对保留。

**Ren’Py name corrections.** Editing a character updates matched machine-translated dialogue and choices while preserving whole-line edits.

**Ren’Py 角色状态。** 低语、呼喊及内心独白沿用角色表中的译名，并保留单独校对的完整标签。

**Ren’Py speaker states.** Whispering, shouting and thoughts use the translated character name. Edited captions keep their own wording.

**Ren’Py 角色名与选项。** 界面沿用已确认的角色译名。离线顺序翻译选项时会参考同一分支前面的对白。

**Ren’Py names and choices.** Reuse confirmed names on screen and translate options with the preceding dialogue from the same branch.

**Ren’Py 多语言游戏。** 修复指定英语后离线任务停止，以及自动识别混入扩展包其他语言的问题。

**Multilingual Ren’Py games.** Offline translation can read compiled English layers and match localized add-on dialogue by ID.

**角色名翻译。** 修复整批保留英文原名的问题。重新翻译时自动补齐受影响的姓名，保留人工校对。

**Character names.** Copied English names are retried when translating to Chinese. Manual corrections are preserved.

**引擎诊断隔离。** Ren’Py 编译警告单独保留，跳过翻译和进度统计。

**Engine diagnostics.** Ren’Py compiler reports stay available locally and are excluded from translation and progress.

**自动识别语言。** Ren’Py 项目优先英文，其次日文。自带译文逐项核对，缺少的内容继续翻译。

**Automatic language selection.** Ren’Py projects prefer English, then Japanese. Verified bundled translations are reused and gaps remain eligible for translation.

**对话选项。** 角色名、菜单与界面之后优先翻译对话选项。可以展开分组，逐条对照和校对。

**Dialogue choices.** Choices follow names and menus by default. Expand the group to compare and edit each translation.

**顺序翻译与校对。** 默认先翻译角色名和界面。展开分组后，可在原文旁校对并保存译文。

**Ordered translation and review.** Names and UI take priority by default. Expand groups to compare translations and save corrections.

**离线识别动态角色名。** 提前读取脚本里的候选称呼，合并重复姓名，并在带图标或字体样式的姓名栏中复用译名。

**Dynamic speaker labels.** Collect script-defined names offline and reuse translations across repeated and styled labels.

**分组对照与单章重试。** 打开分组查看原文和译文，按章节查看每行状态。可筛选翻译失败的章节并单独重试。

**Compare translations and retry chapters.** Open a group to compare source and translated lines. Filter failed chapters and retry a single chapter.

**主屏分组进度。** 查看角色名、菜单、章节与段落的翻译进度，跟踪并行翻译中的章节。原有日志在“运行记录”里。

**Translation groups.** Track names, menus, story chapters and lines, including chapters translating in parallel. Open Activity to search the full log.

**离线翻译时也能玩游戏。** 可以启动正在翻译的游戏或另一款游戏。右键点击左侧游戏名即可打开游戏目录、将游戏排到当前任务之后，或单独启用默认关闭的 DLSS5。

**Play while translating offline.** Launch the same game or a different one. Right-click its name to open the folder, move it next in the queue or enable DLSS5 for that game. DLSS5 is off by default.

在没有运行翻译任务时，点击 **编辑 → DLSS5 画面增强 → 安装 DLSS5**。软件会从 [Merserk 的 v7.0 发布页](https://github.com/Merserk/dlss5-visual-enhancer/releases/tag/v7.0) 下载约 543 MB，核对文件后安装，再测试显卡。请预留至少 1.5 GB 空间。兼容的 RTX 显卡和部分 Ren’Py 游戏可用。只需翻译可以跳过这一步。

When translation is stopped, open **Edit → DLSS5 visual enhancement → Install DLSS5**. The app downloads about 543 MB from [Merserk’s v7.0 release](https://github.com/Merserk/dlss5-visual-enhancer/releases/tag/v7.0), verifies the archive, installs the runtime and tests your GPU. Allow at least 1.5 GB of free space. This optional community add-on works with compatible RTX GPUs and select Ren’Py games. Translation works without it.

这是社区实验性功能，画面效果随场景变化。第三方运行库独立下载，含未签名组件。This experimental community integration uses a separate third-party download that includes an unsigned component. Results vary by scene. [组件来源与限制 · Components and limitations](tools/dlss5/THIRD_PARTY.md)

**旧版用户**　[一键升级到 1.4.170](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/download/v1.4.170/TranslatorLAB-Upgrade-1.4.170.exe)。请退出翻译器和相关游戏，运行工具并确认原安装目录。资料库、翻译记录、模型和设置会保留。1.4.170 更换了更新签名密钥，完成这次升级后即可在「帮助」中检查更新。[支持版本、恢复与校验](tools/Upgrade170/README.md)

**Upgrading from 1.4.169 or earlier?** [Download the one-time upgrader](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/download/v1.4.170/TranslatorLAB-Upgrade-1.4.170.exe). Close TranslatorLAB and related games, then confirm your existing installation folder. Your library, translation history, models and settings stay in place. This step switches to the new signing key for future in-app updates. [Supported versions and verification](tools/Upgrade170/README.md)

**检查后续更新** 打开「帮助 → 检查更新」。Getting an update? Open **Help → Check for updates**. [更新内容 · What's new](RELEASE_NOTES_v1.4.171.md)

从 1.4.140 起，「帮助 → 检查更新」还能修复损坏的程序文件。下载中断后可以续传。 [Update and recovery guide](tools/RECOVERY.md)

---

<a id="gallery"></a>

## 更多实机对比 · In-game gallery

以下 9 组与页首 1 组来自同一款示例游戏。每组均在 Godot 4.5.1 中分别截取英文和中文画面，再并排加上语言标记。30 条文字中，人工校对了第 3 组的“联系站长”。点击图片可查看大图。

These nine pairs and the opening example show ten scenes from the same game. Each pair combines two Godot captures. One of the 30 translations was edited for clarity (“Call the station master”). Click an image to enlarge it.

### 末班车的出发时间 · Last departure

![末班车的出发时间 · Last departure | English → 简体中文](docs/showcase/night-01.png)

### 轨道旁的银钥匙 · The silver key

![轨道旁的银钥匙 · The silver key | English → 简体中文](docs/showcase/night-02.png)

### 红灯与下一步行动 · Red signal

![红灯与下一步行动 · Red signal | English → 简体中文](docs/showcase/night-03.png)

### 单程车票 · One-way ticket

![单程车票 · One-way ticket | English → 简体中文](docs/showcase/night-04.png)

### 隧道积水，绕路还是返回？ · Flooded tunnel

![隧道积水，绕路还是返回？ · Flooded tunnel | English → 简体中文](docs/showcase/night-05.png)

### 远处的灯塔 · The lighthouse

![远处的灯塔 · The lighthouse | English → 简体中文](docs/showcase/night-06.png)

### 燃料与路线 · Fuel and route

![燃料与路线 · Fuel and route | English → 简体中文](docs/showcase/night-07.png)

### 一封来信 · The letter

![一封来信 · The letter | English → 简体中文](docs/showcase/night-08.png)

### 风暴过后的车厢 · After the storm

![风暴过后的车厢 · After the storm | English → 简体中文](docs/showcase/night-09.png)

[⬇ 下载 Windows 版 · Download for Windows](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/latest/download/TranslatorLAB-Windows-x64.zip) · [查看其他游戏测试记录 · Tested games](GAMES.md)

---

## Creator guides · 开发者语言包指南

[Ren’Py](CREATOR_RENPY.md) · [SDK dialogue tables](CREATOR_DIALOGUE.md) · [RPG Maker](CREATOR_RPGMAKER.md) · [Unity](CREATOR_UNITY.md) · [Godot](CREATOR_GODOT.md) · [Twine](CREATOR_TWINE.md) · [Standalone captions · 独立字幕](CREATOR_CAPTIONS.md)

<details>
<summary><strong>开发与贡献 · Developers and AI contributors</strong></summary>

## Where to contribute · 从哪里参与

| I want to… · 我想… | Start here · 入口 |
| --- | --- |
| Fix missing dialogue or choices · 修复漏译 | [Engine map](ENGINES.md) → [Core](src/TranslatorLab.Core) → [Tests](tests/TranslatorLab.App.Tests) |
| Improve a local or paid API connection · 改进模型接口 | [ChatAdapter.cs and offline tests](https://github.com/TranslatorLab/Models/tree/main/adapter) · Run `dotnet run --project adapter` from the Models repository with fake responses and no key. |
| Recommend a model · 推荐新模型 | [Model proposal](https://github.com/TranslatorLab/Models/issues/new?template=model.yml) · Include a model card, license, language pair and a short original example. |
| Correct one button or translate the app · 修改菜单或界面译文 | [Game menus](https://github.com/TranslatorLab/Languages/tree/main/menus) · [Interface](https://github.com/TranslatorLab/Languages/tree/main/locales) |
| Help without writing code · 不写代码也能参与 | [Open an issue](https://github.com/TranslatorLab/TranslatorLAB-Desktop/issues/new) with the app version, engine, language pair, a made-up example and the expected result. |

## Working with an AI assistant · 用 AI 协助开发

Open a fork in your coding assistant. Start with [AGENTS.md](AGENTS.md), [contribution guidelines](CONTRIBUTING.md) and [security guidance](SECURITY.md). Try this prompt with a small example of your own.

> Read AGENTS.md and ENGINES.md. Trace one Ren’Py choice from capture to display. Add a synthetic test for “Open [door]” → “打开 [door]” that checks the placeholder survives exactly once. If it fails, fix the responsible module. Run the relevant tests and show the diff, results and remaining limits. Do not run a game, call a paid service or publish anything.

在自己的分叉中打开项目，可以把下面这段交给 AI。把例句换成你遇到的问题，提交前亲自检查改动。

> 阅读 AGENTS.md 和 ENGINES.md，追踪一条 Ren’Py 选项从读取到显示的过程。用自写例句“Open [door]”→“打开 [door]”添加测试，确认占位符原样保留且只出现一次。若测试失败，修复负责的模块。运行相关测试，列出改动、结果和未验证范围。不要启动游戏、调用付费服务或发布文件。

Review the diff before opening a [pull request](https://github.com/TranslatorLab/TranslatorLAB-Desktop/compare). Include the test command and outcome. Keep games, saves, API keys, private logs and personal paths out of prompts and commits. The maintainer reviews contributions and signs official releases.

请在 PR 中附上测试命令和结果。不要把游戏文件、存档、密钥、私人日志或个人路径发给 AI 或提交到仓库。维护者负责审核合并及官方签名发布。反馈和贡献均免费，赞助完全自愿。欢迎按 GPL-3.0-only 分叉，请保留署名并明确标示非官方版本。

## Build the desktop solution

Use Windows x64, PowerShell and the .NET 8 SDK selected by global.json. Building the standalone viewer separately requires .NET 10 SDK 10.0.300 or a compatible feature band. Run its build from src/TranslatorLab.Captions. Restore NuGet packages and run from the repository root.

~~~powershell
dotnet build TranslatorLab.sln -c Release -p:Platform=x64
dotnet test tests/TranslatorLab.App.Tests -c Release
python -B -m unittest discover -s tests/bridge -p "test_*.py"
~~~

The bridge suite also uses Node.js. Some historical probes skip when their optional fixtures are unavailable. The desktop build verifies the source and can run the UI preview. Building a full runtime distribution needs additional dependencies described in [BUILD.md](BUILD.md).

</details>

## Privacy and governance

Ordinary launches use local translation. After a successful test, DeepSeek checks account credit and Codex asks the signed CLI for remaining usage limits. Other presets link to usage dashboards. Session request limits are separate from account credit. Online model downloads and update checks use the configured public hosts. An API session can send game text, including pretranslation, to a provider you choose and may cost money. API keys stay in memory unless you opt to save a preset key, encrypted for your Windows account. Custom keys are never saved. Codex CLI manages its own sign-in. Do not submit copyrighted game assets, saves or private logs.

Contributions are reviewed by the maintainer. Donations fund maintenance and testing and are optional. No donation is required to report a bug or contribute code. No contributor payment is promised by opening a pull request.

The project's original software is licensed under [GPL-3.0-only](LICENSE). Keep attribution and document modifications. Forks are welcome. Do not misrepresent a fork as an official release. See [NOTICE.txt](NOTICE.txt) and [SECURITY.md](SECURITY.md).


## 参与 DLSS5 桥接开发 · Contribute to the DLSS5 bridge

[场景与缓存 / Scenes](bridge/renpy8/dlss5.rpy) · [视频 / Video](bridge/renpy8/dlss5_video.rpy) · [引擎兼容 / Compatibility](bridge/renpy8/dlss5_compat.rpy) · [主机 / Host](tools/dlss5/host.py) · [开发与测试 / Guide](docs/DLSS5-bridge.md)

欢迎提交能复现黑屏、切场中断、视频交接或输入问题的最小测试。运行桥接单元测试无需私有显卡运行库。

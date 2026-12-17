# TranslatorLAB · 边玩边译

## [⬇ 下载 Windows 版 · Download for Windows](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/latest/download/TranslatorLAB-Windows-x64.zip)

**免费 · Windows 10 / 11 x64 · ZIP 805 MB · v1.4.131**　[下载备用页 · Release page](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/latest)

边玩游戏，边看译文。支持翻译对白、选项和菜单，部分游戏还可以制作独立语言包。无需注册 GitHub 账号。

1. 点击上方下载，右键 ZIP 选择 **全部解压**，放到自己能写入的文件夹。
2. 打开解压后的 **TranslatorLAB** 文件夹，双击 **`EnCn.LiveTranslator.exe`**，选择界面语言。
3. 首次使用本地翻译时，点击 **下载模型**（默认模型另需约 1.13 GB）。下载完成后，选择游戏的启动文件，开始翻译。

**Play with translated dialogue, choices and menus.** Download the ZIP above, extract the whole folder, then open **`TranslatorLAB/EnCn.LiveTranslator.exe`**. Choose your language. For local translation, download the default model in the app (about 1.13 GB), then choose your game executable. No GitHub account required.

[支持哪些游戏？ · Supported engines](ENGINES.md) · [反馈问题 · Report a bug](https://github.com/TranslatorLab/TranslatorLAB-Desktop/issues/new) · [自愿赞助 · Support development](https://ko-fi.com/translatorlab)

**已有旧版？** 打开「帮助 → 检查更新」。Getting an update? Open **Help → Check for updates**. [更新内容 · What's new](RELEASE_NOTES_v1.4.131.md)

---

## Creator guides · 开发者语言包指南

[Ren’Py](CREATOR_RENPY.md) · [SDK dialogue tables](CREATOR_DIALOGUE.md) · [RPG Maker](CREATOR_RPGMAKER.md) · [Unity](CREATOR_UNITY.md) · [Godot](CREATOR_GODOT.md) · [Twine](CREATOR_TWINE.md) · [Standalone captions · 独立字幕](CREATOR_CAPTIONS.md)

<details>
<summary><strong>开发与贡献 · Developers and AI contributors</strong></summary>

## Where to contribute · 从哪里参与

| I want to… · 我想… | Start here · 入口 |
| --- | --- |
| Fix missing dialogue or choices · 修复漏译 | [Engine map](ENGINES.md) → [Core](src/EnCn.LiveTranslator.Core) → [Tests](tests/EnCn.LiveTranslator.App.Tests) |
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
dotnet build EnCn.LiveTranslator.sln -c Release -p:Platform=x64
dotnet test tests/EnCn.LiveTranslator.App.Tests -c Release
python -B -m unittest discover -s tests/bridge -p "test_*.py"
~~~

The bridge suite also uses Node.js. Some historical probes skip when their optional fixtures are unavailable. The desktop build verifies the source and can run the UI preview. Building a full runtime distribution needs additional dependencies described in [BUILD.md](BUILD.md).

</details>

## Privacy and governance

Ordinary launches use local translation. Online model downloads and update checks use the configured public hosts. An API session can send game text, including pretranslation, to a provider you choose and may cost money. Keys are session-only. Do not submit copyrighted game assets, saves or private logs.

Contributions are reviewed by the maintainer. Donations fund maintenance and testing and are optional. No donation is required to report a bug or contribute code. No contributor payment is promised by opening a pull request.

The project's original software is licensed under [GPL-3.0-only](LICENSE). Keep attribution and document modifications. Forks are welcome. Do not misrepresent a fork as an official release. See [NOTICE.txt](NOTICE.txt) and [SECURITY.md](SECURITY.md).

# TranslatorLAB · 边玩边译

Free, local-first game translation for Windows x64. Play in your own language, prepare translations ahead of a scene, or export a standalone language pack for a Ren’Py project.

免费开源的游戏翻译工具。可使用本机 HY 模型，也可为单次游戏选择兼容的 API。程序保留原始游戏，工作数据放在本机资料库中。欢迎用自己制作的最小样例报告问题。

[Create language packs · 制作语言包](CREATOR.md) · [Developers](CONTRIBUTING.md) · [Engine support](ENGINES.md) · [Language packs](https://github.com/TranslatorLab/Languages) · [Model adapters](https://github.com/TranslatorLab/Models) · [Signed updates](https://github.com/TranslatorLab/Updates) · [Optional tips](https://ko-fi.com/translatorlab)

## Start here

* **Players** — The public update repository contains incremental patches. A patch alone cannot install the client. The source tree excludes large model weights, private runtimes and third-party game files.
* **Ren’Py authors** — Choose a project, choose source and target languages, run offline translation and wait for completion. Use File → Export Ren’Py language pack. Extract the ZIP into a test copy of the same version, merge the game directory and verify the language menu. Check the reported conflicts before distribution.
* **Translators** — Help label game menus or improve interface wording in [Languages](https://github.com/TranslatorLab/Languages). You can contribute a single button.
* **Model authors** — Propose a model URL or contribute an adapter in [Models](https://github.com/TranslatorLab/Models). Never put API credentials in an issue.
* **Engine developers** — Start with the [engine map](ENGINES.md) and a data-only fixture. A supported engine does not guarantee every game or engine version works.

## Build the desktop solution

Use Windows x64, PowerShell and the .NET SDK selected by global.json. Restore NuGet packages and run from the repository root.

~~~powershell
dotnet build EnCn.LiveTranslator.sln -c Release -p:Platform=x64
dotnet test tests/EnCn.LiveTranslator.App.Tests -c Release
python -B -m unittest discover -s tests/bridge -p "test_*.py"
~~~

The bridge suite also uses Node.js. Some historical probes skip when their optional fixtures are unavailable. The desktop build verifies the source and can run the UI preview. Building a full runtime distribution needs additional dependencies described in [BUILD.md](BUILD.md).

## Privacy and governance

Ordinary launches use local translation. Online model downloads and update checks use the configured public hosts. An API session can send game text, including pretranslation, to a provider you choose and may cost money. Keys are session-only. Do not submit copyrighted game assets, saves or private logs.

Contributions are reviewed by the maintainer. Donations fund maintenance and testing and are optional. No donation is required to report a bug or contribute code. No contributor payment is promised by opening a pull request.

The project's original software is licensed under [GPL-3.0-only](LICENSE). Keep attribution and document modifications. Forks are welcome. Do not misrepresent a fork as an official release. See [NOTICE.txt](NOTICE.txt) and [SECURITY.md](SECURITY.md).
